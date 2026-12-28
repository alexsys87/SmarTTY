using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace SmarTTY.Ssh;

internal static class AuthorizedKeysManager
{

    // How long the remote script that appends a key or rewrites the file may take; it only copies a few lines.
    private static readonly TimeSpan AppendTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The home directory of the user. RunCommandChecked returns null both for a failed command and for a lost
    /// connection, so the lost connection is reported as such instead of as a missing home directory.
    /// </summary>
    private static string GetHomeDirectory(SshSession sshSession)
    {
        string homeDir = AuthorizedKeysFile.PickHomeDirectory(sshSession.RunCommandChecked("pwd", requireSuccess: true));
        if (homeDir == null)
        {
            sshSession.ThrowIfConnectionLost();
            throw new RemoteOperationException("Failed to detect home directory");
        }
        return homeDir;
    }

    /// <summary>
    /// True when the key is accepted by the server. Anything that makes the answer unknown (no file, no permission, a
    /// failing command) counts as "not accepted"; a lost connection is not an answer and is thrown.
    /// </summary>
    public static bool IsKeyAuthorized(SshSession sshSession, byte[] keyBlob)
    {
        if (sshSession.RemoteOs == RemoteOsKind.Windows)
        {
            return WindowsAuthorizedKeys.IsKeyAuthorized(sshSession, keyBlob);
        }
        try
        {
            string homeDir = AuthorizedKeysFile.PickHomeDirectory(sshSession.RunCommandChecked("pwd", requireSuccess: true));
            if (homeDir == null)
            {
                sshSession.ThrowIfConnectionLost();
                return false;
            }
            string homeAuthKeysPath = homeDir + "/.ssh/authorized_keys";
            List<string> dropbearFiles = GetDropbearRootKeyFiles(sshSession);
            if (dropbearFiles.Count > 0)
            {
                if (!FileHoldsKey(sshSession, homeAuthKeysPath, keyBlob))
                {
                    return false;
                }
                // Dropbear reads the keys of root from another file: a key that is only in ~/.ssh is not accepted there.
                return dropbearFiles.All(path => FileHoldsKey(sshSession, path, keyBlob));
            }
            // OpenSSH can be told another file (or several) with AuthorizedKeysFile in sshd_config. A key that is only
            // in ~/.ssh is not accepted then: sshd never reads that file.
            List<string> configuredFiles = GetConfiguredAuthorizedKeysFiles(sshSession, homeDir);
            if (configuredFiles != null)
            {
                return configuredFiles.Any(path => FileHoldsKey(sshSession, path, keyBlob));
            }
            return FileHoldsKey(sshSession, homeAuthKeysPath, keyBlob);
        }
        catch (IOException) when (sshSession.IsConnectionClosed)
        {
            throw;
        }
        catch
        {
            sshSession.ThrowIfConnectionLost();
            return false;
        }
    }

    private static bool FileHoldsKey(SshSession sshSession, string path, byte[] keyBlob)
    {
        try
        {
            using ScpDownloadStream stream = sshSession.OpenDownload(path);
            using StreamReader streamReader = new StreamReader(stream);
            while (!streamReader.EndOfStream)
            {
                string line = streamReader.ReadLine();
                if (line == null)
                {
                    break;
                }
                if (AuthorizedKeysFile.LineHoldsKey(line, keyBlob))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            // No scp program (or no such file): try cat below, unless the connection is gone.
            sshSession.ThrowIfConnectionLost();
        }
        // OpenWrt and other minimal systems have no scp program: read the file with cat instead, otherwise the check would
        // always fail and the key would be appended again on every connection.
        List<string> lines = sshSession.RunCommandChecked("cat " + ScpChannelStream.QuotePath(path), requireSuccess: true);
        if (lines == null)
        {
            // A missing or unreadable file holds no key; a lost connection is not "no key".
            sshSession.ThrowIfConnectionLost();
            return false;
        }
        return lines.Any(line => AuthorizedKeysFile.LineHoldsKey(line, keyBlob));
    }

    /// <summary>
    /// Dropbear (OpenWrt and other embedded systems) takes the authorized keys of root from /etc/dropbear/authorized_keys and
    /// ignores ~/.ssh/authorized_keys, so a key that was set up only in the home directory is rejected on the next connection.
    /// </summary>
    private static List<string> GetDropbearRootKeyFiles(SshSession sshSession)
    {
        List<string> files = new List<string>();
        try
        {
            if (sshSession.ServerVersion?.IndexOf("dropbear", StringComparison.OrdinalIgnoreCase) >= 0
                && sshSession.RunCommandChecked("id -u", requireSuccess: true)?.Any(line => line.Trim() == "0") == true
                && sshSession.RunCommandChecked("test -d /etc/dropbear", requireSuccess: true) != null)
            {
                files.Add("/etc/dropbear/authorized_keys");
            }
            else
            {
                // A null above also means "the connection is gone", which is not "this host has no such file".
                sshSession.ThrowIfConnectionLost();
            }
        }
        catch (IOException) when (sshSession.IsConnectionClosed)
        {
            throw;
        }
        catch
        {
        }
        return files;
    }

    private const string SshdConfigPath = "/etc/ssh/sshd_config";

    /// <summary>
    /// The effective StrictModes setting of sshd_config. A missing or unreadable config means the OpenSSH default (yes).
    /// A lost connection is thrown.
    /// </summary>
    private static bool IsStrictModesEnabled(SshSession sshSession)
    {
        List<string> configLines;
        try
        {
            configLines = ReadSshdConfig(sshSession, SshdConfigPath, 0, new HashSet<string>(StringComparer.Ordinal));
        }
        catch (IOException) when (sshSession.IsConnectionClosed)
        {
            throw;
        }
        catch
        {
            sshSession.ThrowIfConnectionLost();
            return true;
        }
        if (configLines == null)
        {
            return true;
        }
        return AuthorizedKeysFile.ParseStrictModes(configLines);
    }

    private sealed class ModeAndOwner
    {
        public int Mode;
        public int Owner;
    }

    private sealed class StrictModeRepairResult
    {
        public readonly List<string> Repaired = new List<string>();
        public readonly List<string> Problems = new List<string>();
    }

    /// <summary>
    /// OpenSSH with StrictModes yes refuses a key when the key file, its directory or any parent directory is writable
    /// by group or others (or is owned by neither the user nor root). The installation already sets .ssh to 700 and the
    /// key file to 600, but a home directory with unusual permissions (for example /root with mode 1777 on an embedded
    /// system) still makes sshd reject the key. Remove such write bits when needed; ownership problems are reported,
    /// not changed.
    /// </summary>
    private static StrictModeRepairResult RepairStrictModesIfNeeded(SshSession sshSession)
    {
        StrictModeRepairResult result = new StrictModeRepairResult();
        if (!IsStrictModesEnabled(sshSession))
        {
            return result;
        }
        string homeDir = GetHomeDirectory(sshSession);
        List<string> keyFiles = GetUnixKeyFiles(sshSession, homeDir);
        if (keyFiles.Any(path => path.StartsWith("/etc/dropbear/", StringComparison.Ordinal)))
        {
            // Dropbear does not use the StrictModes rules of OpenSSH.
            return result;
        }
        int? currentUserId = null;
        try
        {
            string idText = GetRemoteUserId(sshSession);
            if (int.TryParse(idText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsedUserId))
            {
                currentUserId = parsedUserId;
            }
        }
        catch (IOException) when (sshSession.IsConnectionClosed)
        {
            throw;
        }
        catch
        {
            sshSession.ThrowIfConnectionLost();
        }
        HashSet<string> seenPaths = new HashSet<string>(StringComparer.Ordinal);
        List<string> paths = new List<string>();
        foreach (string keyFile in keyFiles)
        {
            string current = keyFile;
            while (!string.IsNullOrEmpty(current) && seenPaths.Add(current))
            {
                paths.Add(current);
                if (current == "/")
                {
                    break;
                }
                int slash = current.LastIndexOf('/');
                if (slash < 0)
                {
                    break;
                }
                current = slash == 0 ? "/" : current.Substring(0, slash);
            }
        }
        foreach (string path in paths)
        {
            ModeAndOwner info = GetModeAndOwner(sshSession, path);
            if (info == null)
            {
                continue;
            }
            string modeText = Convert.ToString(info.Mode, 8);
            if ((info.Mode & 0x12) != 0)
            {
                if (path == "/")
                {
                    result.Problems.Add("/ is writable by group or others (" + modeText + ")");
                }
                else if (sshSession.RunCommandChecked("chmod go-w " + ScpChannelStream.QuotePath(path), requireSuccess: true) != null)
                {
                    result.Repaired.Add(path + " (" + modeText + ")");
                }
                else
                {
                    sshSession.ThrowIfConnectionLost();
                    result.Problems.Add(path + " is writable by group or others (" + modeText + "), and removing those write permissions failed");
                }
            }
            if (info.Owner != 0 && (currentUserId == null || info.Owner != currentUserId.Value))
            {
                result.Problems.Add(path + " is owned by uid " + info.Owner + ", not by the user or root");
            }
        }
        return result;
    }

    private static ModeAndOwner GetModeAndOwner(SshSession sshSession, string path)
    {
        List<string> output = sshSession.RunCommandChecked("stat -c '%a %u' " + ScpChannelStream.QuotePath(path), requireSuccess: true);
        if (output == null)
        {
            sshSession.ThrowIfConnectionLost();
            return null;
        }
        string line = output.Select(item => item.Trim()).FirstOrDefault(item => item.Length > 0);
        if (line == null)
        {
            return null;
        }
        string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }
        try
        {
            return new ModeAndOwner
            {
                Mode = Convert.ToInt32(parts[0], 8),
                Owner = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The key files named by AuthorizedKeysFile in /etc/ssh/sshd_config, with %h/%u/%U expanded and relative paths
    /// made relative to the home directory. Null when the config cannot be read or has no active directive (the
    /// default ~/.ssh/authorized_keys applies then). An empty list means "AuthorizedKeysFile none".
    /// </summary>
    private static List<string> GetConfiguredAuthorizedKeysFiles(SshSession sshSession, string homeDir)
    {
        List<string> configLines;
        try
        {
            configLines = ReadSshdConfig(sshSession, SshdConfigPath, 0, new HashSet<string>(StringComparer.Ordinal));
        }
        catch (IOException) when (sshSession.IsConnectionClosed)
        {
            throw;
        }
        catch
        {
            sshSession.ThrowIfConnectionLost();
            return null;
        }
        if (configLines == null)
        {
            return null;
        }
        List<string> configured = AuthorizedKeysFile.ParseAuthorizedKeysFiles(configLines, out bool found);
        if (!found)
        {
            return null;
        }
        if (configured.Count == 0)
        {
            return configured;
        }
        bool needUserName = configured.Any(path => path.Contains("%u", StringComparison.Ordinal));
        bool needUserId = configured.Any(path => path.Contains("%U", StringComparison.Ordinal));
        string userName = needUserName ? GetRemoteUserName(sshSession) : null;
        string numericUserId = needUserId ? GetRemoteUserId(sshSession) : null;
        return AuthorizedKeysFile.ExpandAuthorizedKeysPaths(configured, homeDir, userName, numericUserId);
    }

    private static string GetRemoteUserName(SshSession sshSession)
    {
        List<string> output = sshSession.RunCommandChecked("id -un", requireSuccess: true);
        if (output == null)
        {
            sshSession.ThrowIfConnectionLost();
            throw new RemoteOperationException("Failed to detect the user name for AuthorizedKeysFile");
        }
        string name = output.Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0);
        if (name == null)
        {
            throw new RemoteOperationException("Failed to detect the user name for AuthorizedKeysFile");
        }
        return name;
    }

    private static string GetRemoteUserId(SshSession sshSession)
    {
        List<string> output = sshSession.RunCommandChecked("id -u", requireSuccess: true);
        if (output == null)
        {
            sshSession.ThrowIfConnectionLost();
            throw new RemoteOperationException("Failed to detect the user id for AuthorizedKeysFile");
        }
        string id = output.Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0);
        if (id == null)
        {
            throw new RemoteOperationException("Failed to detect the user id for AuthorizedKeysFile");
        }
        return id;
    }

    /// <summary>
    /// The lines of an sshd_config with its Include files put at the places where they are included. A file that
    /// cannot be read is left out (the default configuration is assumed); a lost connection is thrown.
    /// </summary>
    private static List<string> ReadSshdConfig(SshSession sshSession, string path, int depth, HashSet<string> visited)
    {
        if (depth > 8 || !visited.Add(path))
        {
            return null;
        }
        List<string> lines = ReadFileLines(sshSession, path);
        if (lines == null)
        {
            return null;
        }
        List<string> expanded = new List<string>();
        foreach (string line in lines)
        {
            if (AuthorizedKeysFile.TryParseDirective(line, out string keyword, out List<string> arguments)
                && keyword.Equals("Include", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string pattern in arguments)
                {
                    string resolvedPattern = pattern.StartsWith("/", StringComparison.Ordinal) ? pattern : "/etc/ssh/" + pattern;
                    List<string> matchedFiles = ListIncludeFiles(sshSession, resolvedPattern);
                    if (matchedFiles == null)
                    {
                        continue;
                    }
                    foreach (string matchedPath in matchedFiles)
                    {
                        try
                        {
                            List<string> included = ReadSshdConfig(sshSession, matchedPath, depth + 1, visited);
                            if (included != null)
                            {
                                expanded.AddRange(included);
                            }
                        }
                        catch (IOException) when (sshSession.IsConnectionClosed)
                        {
                            throw;
                        }
                        catch
                        {
                            sshSession.ThrowIfConnectionLost();
                        }
                    }
                }
            }
            else
            {
                expanded.Add(line);
            }
        }
        return expanded;
    }

    private static List<string> ListIncludeFiles(SshSession sshSession, string pattern)
    {
        try
        {
            List<string> output = sshSession.RunCommandChecked("ls -1d " + AuthorizedKeysFile.QuoteGlobPattern(pattern), requireSuccess: true);
            if (output != null)
            {
                return output.Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
            }
            sshSession.ThrowIfConnectionLost();
        }
        catch (IOException) when (sshSession.IsConnectionClosed)
        {
            throw;
        }
        catch
        {
            sshSession.ThrowIfConnectionLost();
        }
        return null;
    }

    /// <summary>
    /// The key files (of a Unix host) that hold the key now: the configured ones (or the one in the home directory by
    /// default) and, for root on Dropbear, its own file. Tells afterwards which files an installation added the key to,
    /// and so what taking it out again may touch.
    /// </summary>
    private static HashSet<string> FilesHoldingKey(SshSession sshSession, byte[] keyBlob)
    {
        HashSet<string> holding = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            string homeDir = AuthorizedKeysFile.PickHomeDirectory(sshSession.RunCommandChecked("pwd", requireSuccess: true));
            if (homeDir == null)
            {
                sshSession.ThrowIfConnectionLost();
                return holding;
            }
            foreach (string path in GetUnixKeyFiles(sshSession, homeDir))
            {
                if (FileHoldsKey(sshSession, path, keyBlob))
                {
                    holding.Add(path);
                }
            }
        }
        catch (IOException) when (sshSession.IsConnectionClosed)
        {
            throw;
        }
        catch
        {
            sshSession.ThrowIfConnectionLost();
        }
        return holding;
    }

    /// <summary>
    /// The files sshd reads on a Unix host: the Dropbear root file together with the home one (as before), the files
    /// named by AuthorizedKeysFile in sshd_config when it is set, or ~/.ssh/authorized_keys by default.
    /// </summary>
    private static List<string> GetUnixKeyFiles(SshSession sshSession, string homeDir)
    {
        string homeAuthKeysPath = homeDir + "/.ssh/authorized_keys";
        List<string> dropbearFiles = GetDropbearRootKeyFiles(sshSession);
        if (dropbearFiles.Count > 0)
        {
            List<string> both = new List<string> { homeAuthKeysPath };
            both.AddRange(dropbearFiles);
            return both;
        }
        List<string> configuredFiles = GetConfiguredAuthorizedKeysFiles(sshSession, homeDir);
        if (configuredFiles != null)
        {
            return configuredFiles;
        }
        return new List<string> { homeAuthKeysPath };
    }

    /// <param name="keepFiles">Files (full paths) that the key stays in: where it was before it was installed.</param>
    public static void RemoveAuthorizedKey(SshSession sshSession, byte[] keyBlob, ISet<string> keepFiles = null)
    {
        if (sshSession.RemoteOs == RemoteOsKind.Windows)
        {
            WindowsAuthorizedKeys.Remove(sshSession, keyBlob);
            return;
        }
        string homeDir = GetHomeDirectory(sshSession);
        // Dropbear reads the keys of root from its own file, so the key is still accepted as long as it is there: a failure
        // in any file is an error. Every file gets its turn first, so that one failure does not leave the key in the others.
        List<string> failures = new List<string>();
        foreach (string path in GetRemovalKeyFiles(sshSession, homeDir))
        {
            if (keepFiles != null && keepFiles.Contains(path))
            {
                // The key was there before the installation: it stays.
                continue;
            }
            TryRemoveKeyFromFile(sshSession, path, keyBlob, failures);
        }
        if (failures.Count > 0)
        {
            throw new RemoteOperationException(string.Join(Environment.NewLine, failures));
        }
    }

    private static List<string> GetRemovalKeyFiles(SshSession sshSession, string homeDir)
    {
        string homeAuthKeysPath = homeDir + "/.ssh/authorized_keys";
        List<string> dropbearFiles = GetDropbearRootKeyFiles(sshSession);
        if (dropbearFiles.Count > 0)
        {
            // Dropbear files first (the existing order), the home file last.
            List<string> both = new List<string>(dropbearFiles) { homeAuthKeysPath };
            return both;
        }
        List<string> configuredFiles = GetConfiguredAuthorizedKeysFiles(sshSession, homeDir);
        if (configuredFiles != null)
        {
            return configuredFiles;
        }
        return new List<string> { homeAuthKeysPath };
    }

    private static void TryRemoveKeyFromFile(SshSession sshSession, string path, byte[] keyBlob, List<string> failures)
    {
        try
        {
            RemoveKeyFromFile(sshSession, path, keyBlob);
        }
        catch (Exception exception)
        {
            // A lost connection ends the whole removal; it is not a failure of this file.
            sshSession.ThrowIfConnectionLost();
            failures.Add(exception.Message);
        }
    }

    /// <summary>
    /// The lines of the file, or null when there is no such file. Read with scp and, where the server has no scp program
    /// (OpenWrt and other minimal systems), with cat. Throws when the file exists and cannot be read.
    /// </summary>
    private static List<string> ReadFileLines(SshSession sshSession, string path)
    {
        try
        {
            List<string> lines = new List<string>();
            using ScpDownloadStream stream = sshSession.OpenDownload(path);
            using StreamReader streamReader = new StreamReader(stream);
            string line;
            while ((line = streamReader.ReadLine()) != null)
            {
                lines.Add(line);
            }
            return lines;
        }
        catch
        {
            // No scp program (or no such file): try cat below, unless the connection is gone.
            sshSession.ThrowIfConnectionLost();
        }
        string quotedPath = ScpChannelStream.QuotePath(path);
        List<string> output = sshSession.RunCommandChecked("cat " + quotedPath, requireSuccess: true);
        if (output != null)
        {
            return output;
        }
        sshSession.ThrowIfConnectionLost();
        if (sshSession.RunCommandChecked("test -e " + quotedPath, requireSuccess: true) == null)
        {
            sshSession.ThrowIfConnectionLost();
            return null;
        }
        throw new RemoteOperationException("Cannot read " + path);
    }

    private static void RemoveKeyFromFile(SshSession sshSession, string authKeysPath, byte[] keyBlob)
    {
        List<string> lines = ReadFileLines(sshSession, authKeysPath);
        if (lines == null)
        {
            // No file, no key.
            return;
        }
        // Only the lines of this very key go away: other keys (with or without a comment), comments and blank lines stay.
        List<string> remaining = AuthorizedKeysFile.RemoveKey(lines, keyBlob, out bool removed);
        if (!removed)
        {
            return;
        }
        StringBuilder text = new StringBuilder();
        foreach (string line in remaining)
        {
            text.Append(line).Append('\n');
        }
        byte[] data = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text.ToString());
        if (UploadWithScp(sshSession, authKeysPath + ".smartty", data))
        {
            string quotedPath = ScpChannelStream.QuotePath(authKeysPath);
            if (sshSession.RunCommandChecked("mv " + ScpChannelStream.QuotePath(authKeysPath + ".smartty") + " " + quotedPath, requireSuccess: true) != null)
            {
                return;
            }
            sshSession.ThrowIfConnectionLost();
            throw new Exception("Cannot rename authorized_keys file " + authKeysPath);
        }
        // OpenWrt and other minimal systems have no scp program: a remote script writes and moves the file instead.
        string command = "sh -c " + ScpChannelStream.QuotePath(AuthorizedKeysFile.ReplaceScript) + " sh " + ScpChannelStream.QuotePath(authKeysPath) + " " + data.Length;
        if (RunScriptWithInput(sshSession, command, data, "Timed out while writing " + authKeysPath, "Cannot write " + authKeysPath + ": "))
        {
            return;
        }
        // The server closed the channel without an exit status: only reading the file back tells whether it was replaced.
        sshSession.ThrowIfConnectionLost();
        List<string> written = ReadFileLines(sshSession, authKeysPath);
        if (written != null && AuthorizedKeysFile.ContainsKey(written, keyBlob))
        {
            throw new RemoteOperationException("The key is still in " + authKeysPath + " after removing it");
        }
    }

    /// <summary>Stores the data in the file with scp. False when that did not work (no scp program); a lost connection is thrown.</summary>
    private static bool UploadWithScp(SshSession sshSession, string path, byte[] data)
    {
        try
        {
            using ScpChannelStream scpChannelStream = sshSession.OpenUpload(path, data.Length, default(DateTime), Convert.ToInt32("600", 8));
            scpChannelStream.Write(data, 0, data.Length);
            return true;
        }
        catch
        {
            sshSession.ThrowIfConnectionLost();
            return false;
        }
    }

    /// <summary>
    /// Adds the key to the authorized keys of the user (and to the Dropbear file of root where the server reads it from)
    /// and checks that the server will now accept it. Throws when the key could not be installed, so that the caller
    /// does not switch a profile to public key authentication that has no key on the server.
    /// </summary>
    /// <param name="confirmCleanup">
    /// Asked when a failed attempt left an incomplete copy of the key line at the end of a file (an append that ran out
    /// of space): it gets the question for the user and returns whether the line may be removed. Without it nothing is
    /// removed.
    /// </param>
    public static void AppendAuthorizedKey(SshSession sshSession, string keyString, Func<string, bool> confirmCleanup = null)
    {
        byte[] keyBlob = AuthorizedKeysFile.ParseKeyBlob(keyString)
            ?? throw new ArgumentException("The line is not a public key", nameof(keyString));
        if (sshSession.RemoteOs == RemoteOsKind.Windows)
        {
            // No sh, chmod or mv there: the key files are written over SFTP. Nothing is appended in place, so there is no
            // incomplete line to offer to clean up.
            WindowsAuthorizedKeys.Append(sshSession, keyString, keyBlob);
            return;
        }
        AppendKeyCore(sshSession, keyString, keyBlob, confirmCleanup);
    }

    /// <summary>Adds the key to every key file of a Unix host and returns the files it was meant for.</summary>
    private static List<string> AppendKeyCore(SshSession sshSession, string keyString, byte[] keyBlob, Func<string, bool> confirmCleanup)
    {
        List<string> touchedFiles = new List<string>();
        try
        {
            return InstallKey(sshSession, keyString, keyBlob, touchedFiles);
        }
        catch (Exception exception) when (confirmCleanup != null && touchedFiles.Count > 0 && !sshSession.IsConnectionClosed)
        {
            string note = OfferCleanup(sshSession, touchedFiles, keyString, confirmCleanup);
            if (note == null)
            {
                throw;
            }
            throw new RemoteOperationException(exception.Message + Environment.NewLine + note);
        }
    }

    /// <summary>
    /// Installs the key unless it is already authorized and then proves that the server lets the key in: reading it back
    /// from authorized_keys only shows that the line is there, not that sshd accepts it (a home directory that is writable
    /// by others, a server that does not take this key type, a different file in AuthorizedKeysFile). When the login does
    /// not work the key that this call added is taken out again, a key that was there before is left alone, and the call
    /// throws, so that the caller keeps the password authentication of the profile.
    /// </summary>
    /// <param name="checkLogin">
    /// Signs in with the new key on a fresh connection: returns null when the server accepted it, otherwise the reason.
    /// </param>
    public static void InstallKeyAndVerifyLogin(SshSession sshSession, string keyString, Func<string> checkLogin, Func<string, bool> confirmCleanup = null)
    {
        byte[] keyBlob = AuthorizedKeysFile.ParseKeyBlob(keyString)
            ?? throw new ArgumentException("The line is not a public key", nameof(keyString));
        bool added = !IsKeyAuthorized(sshSession, keyBlob);
        // On Dropbear the key counts as authorized only when both files hold it, so "added" can also mean that one of them had it already:
        // taking the key out again must leave that one alone.
        HashSet<string> keptFiles = added && sshSession.RemoteOs != RemoteOsKind.Windows ? FilesHoldingKey(sshSession, keyBlob) : null;
        List<string> installedFiles = null;
        if (added)
        {
            if (sshSession.RemoteOs == RemoteOsKind.Windows)
            {
                WindowsAuthorizedKeys.Append(sshSession, keyString, keyBlob);
            }
            else
            {
                installedFiles = AppendKeyCore(sshSession, keyString, keyBlob, confirmCleanup);
            }
        }
        string problem = checkLogin();
        if (problem == null)
        {
            return;
        }
        // The verification may have failed because the main connection dropped too: then nothing can be cleaned up.
        sshSession.ThrowIfConnectionLost();
        StrictModeRepairResult strictModeResult = new StrictModeRepairResult();
        if (sshSession.RemoteOs != RemoteOsKind.Windows)
        {
            try
            {
                strictModeResult = RepairStrictModesIfNeeded(sshSession);
                if (strictModeResult.Repaired.Count > 0)
                {
                    // The permissions OpenSSH StrictModes complained about are fixed: try the login again before giving up.
                    string retryProblem = checkLogin();
                    if (retryProblem == null)
                    {
                        return;
                    }
                    problem = retryProblem;
                }
            }
            catch (IOException) when (sshSession.IsConnectionClosed)
            {
                throw;
            }
            catch (Exception exception)
            {
                sshSession.ThrowIfConnectionLost();
                strictModeResult.Problems.Add("the key permissions could not be checked: " + exception.Message);
            }
        }
        string note = string.Empty;
        if (strictModeResult.Repaired.Count > 0)
        {
            note += Environment.NewLine + "StrictModes: removed group/other write permission from: " + string.Join(", ", strictModeResult.Repaired) + ".";
        }
        foreach (string strictProblem in strictModeResult.Problems)
        {
            note += Environment.NewLine + "StrictModes: " + strictProblem + ".";
        }
        if (installedFiles != null && installedFiles.Count > 0)
        {
            note += Environment.NewLine + "The key was written to: " + string.Join(", ", installedFiles) + ".";
        }
        if (added)
        {
            try
            {
                RemoveAuthorizedKey(sshSession, keyBlob, keptFiles);
                note += Environment.NewLine + "The key was removed from the server again.";
            }
            catch (Exception exception)
            {
                sshSession.ThrowIfConnectionLost();
                note += Environment.NewLine + "The key could not be removed from the server again: " + exception.Message;
            }
        }
        throw new RemoteOperationException("The server does not accept the key for login: " + problem + note);
    }

    private static List<string> InstallKey(SshSession sshSession, string keyString, byte[] keyBlob, List<string> touchedFiles)
    {
        string homeDir = GetHomeDirectory(sshSession);
        List<string> targets = GetUnixKeyFiles(sshSession, homeDir);
        if (targets.Count == 0)
        {
            throw new RemoteOperationException("sshd_config sets AuthorizedKeysFile to none; public key authentication is disabled on the server.");
        }
        string homeSshDir = homeDir.TrimEnd('/') + "/.ssh";
        HashSet<string> ensuredDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in targets)
        {
            EnsureKeyDirectory(sshSession, homeDir, path, ensuredDirectories);
        }
        // The key may already be there when only the Dropbear file lacks it: do not add it twice.
        foreach (string path in targets)
        {
            if (!FileHoldsKey(sshSession, path, keyBlob))
            {
                touchedFiles.Add(path);
                AppendLine(sshSession, path, keyString);
            }
        }
        if (ensuredDirectories.Contains(homeSshDir))
        {
            SetMode(sshSession, "700", ScpChannelStream.QuotePath(homeSshDir));
        }
        foreach (string path in targets)
        {
            SetMode(sshSession, "600", ScpChannelStream.QuotePath(path));
        }
        // The scripts above can end without having stored the key (full flash, a channel that was closed early):
        // only reading it back tells whether the server will accept it.
        if (!IsKeyAuthorized(sshSession, keyBlob))
        {
            throw new RemoteOperationException("The key was not found in authorized_keys after adding it");
        }
        return targets;
    }

    /// <summary>
    /// Makes sure the directory of a key file exists. The .ssh directory of the home is created with mode 700 (its
    /// message stays the one the installation always gave); another directory, such as /etc/ssh, must exist or is
    /// created with its parents, without changing the mode of a directory that is already there.
    /// </summary>
    private static void EnsureKeyDirectory(SshSession sshSession, string homeDir, string keyFilePath, HashSet<string> ensuredDirectories)
    {
        int slash = keyFilePath.LastIndexOf('/');
        if (slash <= 0)
        {
            return;
        }
        string directory = keyFilePath.Substring(0, slash);
        if (!ensuredDirectories.Add(directory))
        {
            return;
        }
        string quotedDirectory = ScpChannelStream.QuotePath(directory);
        bool isHomeSshDirectory = string.Equals(directory, homeDir.TrimEnd('/') + "/.ssh", StringComparison.Ordinal);
        string command = isHomeSshDirectory
            ? "test -d " + quotedDirectory + " || mkdir -m 700 " + quotedDirectory
            : "test -d " + quotedDirectory + " || mkdir -p -m 700 " + quotedDirectory;
        if (sshSession.RunCommandChecked(command, requireSuccess: true) == null)
        {
            sshSession.ThrowIfConnectionLost();
            throw new RemoteOperationException(isHomeSshDirectory ? "Cannot access .ssh directory" : "Cannot access directory " + directory);
        }
    }

    /// <summary>
    /// After a failed installation: for every file that was appended to, looks for an incomplete copy of the key line at
    /// its end and, if the user agrees, cuts it off. Returns a sentence for the error message, or null when there was
    /// nothing to offer or the user declined. Never throws: the failure of the installation is what the caller reports.
    /// </summary>
    private static string OfferCleanup(SshSession sshSession, List<string> files, string keyString, Func<string, bool> confirmCleanup)
    {
        List<string> notes = new List<string>();
        foreach (string path in files)
        {
            try
            {
                List<string> lines = sshSession.RunCommandChecked("cat " + ScpChannelStream.QuotePath(path), requireSuccess: true);
                string fragment = lines?.LastOrDefault(line => !string.IsNullOrEmpty(line));
                if (!AuthorizedKeysFile.IsIncompleteCopy(fragment, keyString))
                {
                    continue;
                }
                string preview = fragment.Length > 40 ? fragment.Substring(0, 40) + "..." : fragment;
                if (!confirmCleanup("The failed attempt left an incomplete key line at the end of " + path + ":" + Environment.NewLine
                    + preview + Environment.NewLine + "Remove this line?"))
                {
                    continue;
                }
                int byteCount = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetByteCount(fragment);
                string command = "sh -c " + ScpChannelStream.QuotePath(AuthorizedKeysFile.RemoveTailScript) + " sh "
                    + ScpChannelStream.QuotePath(path) + " " + byteCount + " " + ScpChannelStream.QuotePath(fragment);
                notes.Add(sshSession.RunCommandChecked(command, requireSuccess: true) != null
                    ? "The incomplete line was removed from " + path + "."
                    : "The incomplete line could not be removed from " + path + " (the file has changed or is read-only).");
            }
            catch (Exception exception)
            {
                notes.Add("The incomplete line in " + path + " was not removed: " + exception.Message);
            }
        }
        return notes.Count == 0 ? null : string.Join(Environment.NewLine, notes);
    }

    /// <summary>chmod is best effort (some file systems have no modes); the read-back of the key decides.</summary>
    private static void SetMode(SshSession sshSession, string mode, string quotedPath)
    {
        if (sshSession.RunCommandChecked("chmod " + mode + " " + quotedPath, requireSuccess: true) == null)
        {
            sshSession.ThrowIfConnectionLost();
        }
    }

    /// <summary>
    /// Appends the line to the file with a remote script, waits for the script to finish and throws if it failed or was
    /// cut short. Closing the channel right after the end of the input would cancel the script before it wrote anything.
    /// </summary>
    private static void AppendLine(SshSession sshSession, string path, string line)
    {
        // "sh -c" keeps this working whatever the login shell of the user is.
        string appendCommand = "sh -c " + ScpChannelStream.QuotePath(AuthorizedKeysFile.AppendScript) + " sh " + ScpChannelStream.QuotePath(path);
        byte[] data = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(line + "\n");
        // A server that closes the channel without an exit status says nothing about success: that case is left to the
        // read-back of the key in AppendAuthorizedKey.
        RunScriptWithInput(sshSession, appendCommand, data, "Timed out while adding the key to " + path, "Cannot add the key to " + path + ": ");
    }

    /// <summary>
    /// Runs the command with the data as its input, waits for it to finish and throws if it failed, was cut short or did
    /// not finish in time. Returns true when the server reported the exit status 0; false when it closed the channel
    /// without reporting an exit status (the command may or may not have done its work).
    /// </summary>
    private static bool RunScriptWithInput(SshSession sshSession, string command, byte[] data, string timeoutMessage, string failurePrefix)
    {
        using SshShellChannel sshShellChannel = sshSession.OpenShellChannel(command, extendedDataMode: ExtendedDataMode.Merge);
        try
        {
            if (data.Length > 0)
            {
                sshShellChannel.Input.Write(data, 0, data.Length);
            }
            sshShellChannel.SendEof();
        }
        catch (IOException)
        {
            sshSession.ThrowIfConnectionLost();
            throw;
        }
        if (!sshShellChannel.WaitEof(AppendTimeout))
        {
            sshSession.ThrowIfConnectionLost();
            throw new RemoteOperationException(timeoutMessage);
        }
        if (sshShellChannel.ClosedByConnectionLoss)
        {
            throw new IOException("The connection to the server was lost.");
        }
        // A reported failure or a signal is an error right here.
        bool failed = sshShellChannel.Failure != null
            || sshShellChannel.ExitSignal != null
            || (sshShellChannel.HasExitStatus && sshShellChannel.ExitStatus != 0);
        if (!failed)
        {
            return sshShellChannel.HasExitStatus;
        }
        string output = string.Empty;
        try
        {
            using StreamReader reader = new StreamReader(sshShellChannel.Output);
            output = reader.ReadToEnd().Trim();
        }
        catch
        {
        }
        string reason = output.Length > 0 ? output
            : sshShellChannel.Failure?.Message
            ?? (sshShellChannel.ExitSignal != null ? "terminated by signal " + sshShellChannel.ExitSignal : "exit status " + sshShellChannel.ExitStatus);
        throw new RemoteOperationException(failurePrefix + reason);
    }
}
