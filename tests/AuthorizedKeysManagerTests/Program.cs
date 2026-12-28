using System;
using System.IO;
using System.Linq;
using System.Text;
using SmarTTY;
using SmarTTY.Ssh;

// Checks of the public key installation against a stand-in session: the append script must be waited for, its failure
// must be reported, and the key must be read back, so that a profile is never switched to a key that is not on the server.
// Run with: dotnet run --project tests/AuthorizedKeysManagerTests
internal static class Program
{
    private static int _passed;

    private static void Check(bool condition, string name)
    {
        if (!condition)
        {
            throw new Exception("FAIL: " + name);
        }
        _passed++;
        Console.WriteLine("PASS: " + name);
    }

    private static Exception Catch(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            return exception;
        }
        return null;
    }

    private static byte[] Blob(int seed)
    {
        byte[] blob = new byte[4 + 11 + 32];
        blob[3] = 11;
        Encoding.ASCII.GetBytes("ssh-ed25519").CopyTo(blob, 4);
        for (int i = 0; i < 32; i++)
        {
            blob[15 + i] = (byte)(seed * 31 + i);
        }
        return blob;
    }

    private static string KeyLine(byte[] blob)
    {
        return "ssh-ed25519 " + Convert.ToBase64String(blob) + " me@host";
    }

    private static int Main()
    {
        byte[] key = Blob(1);
        byte[] other = Blob(2);
        string line = KeyLine(key);
        const string home = "/root/.ssh/authorized_keys";
        const string dropbear = "/etc/dropbear/authorized_keys";

        // A normal installation stores the key and verifies it.
        SshSession session = new SshSession();
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.Files[home].Trim() == line, "install: the key is stored in authorized_keys");
        Check(AuthorizedKeysManager.IsKeyAuthorized(session, key), "install: the key is reported as authorized");

        // The other keys of the file stay, and a key already there is not added twice.
        session = new SshSession();
        session.Files[home] = KeyLine(other);
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.Files[home] == KeyLine(other) + "\n" + line + "\n", "install: another key stays, the new one follows");
        session.AppendedPaths.Clear();
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.AppendedPaths.Count == 0, "install: a key that is already there is not appended again");

        // Dropbear root: both files get the key.
        session = new SshSession { IsDropbearRoot = true };
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.Files[home].Contains(line) && session.Files[dropbear].Contains(line), "dropbear: the key is in the home file and in /etc/dropbear");

        // OpenSSH with AuthorizedKeysFile pointing somewhere else (for example a shared /etc/ssh/authorized_keys):
        // the key must go to that file, and a key in ~/.ssh must not count as authorized.
        const string sshdConfig = "/etc/ssh/sshd_config";
        const string systemKeys = "/etc/ssh/authorized_keys";
        session = new SshSession();
        session.Files[sshdConfig] = "Port 22\nAuthorizedKeysFile " + systemKeys + " # custom location\n";
        session.Files[home] = line + "\n";
        Check(!AuthorizedKeysManager.IsKeyAuthorized(session, key), "custom: a key only in ~/.ssh is not authorized when sshd_config names another file");
        session.Files[home] = KeyLine(other) + "\n";
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.Files[systemKeys] == line + "\n", "custom: the key is installed in the file sshd_config names");
        Check(session.Files[home] == KeyLine(other) + "\n", "custom: the default home file is left alone");
        Check(session.Commands.Contains("chmod 600 '" + systemKeys + "'"), "custom: the configured file is chmod 600");
        Check(AuthorizedKeysManager.IsKeyAuthorized(session, key), "custom: the installed key is authorized");
        session.Files[systemKeys] = KeyLine(other) + "\n" + line + "\n" + KeyLine(Blob(3)) + "\n";
        AuthorizedKeysManager.RemoveAuthorizedKey(session, key);
        Check(session.Files[systemKeys] == KeyLine(other) + "\n" + KeyLine(Blob(3)) + "\n", "custom remove: only the key lines go from the configured file");
        Check(session.Files[home] == KeyLine(other) + "\n", "custom remove: the default home file is left alone");
        Check(!AuthorizedKeysManager.IsKeyAuthorized(session, key), "custom remove: the key is no longer authorized");

        session = new SshSession { Home = "/home/alice", UserName = "alice" };
        session.Files[sshdConfig] = "AuthorizedKeysFile %h/.ssh/keys_%u_%U\n";
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.Files["/home/alice/.ssh/keys_alice_1000"] == line + "\n"
            && !session.Files.ContainsKey("/home/alice/.ssh/authorized_keys"), "custom tokens: %h, %u and %U are expanded");
        Check(AuthorizedKeysManager.IsKeyAuthorized(session, key), "custom tokens: the expanded file is checked");

        session = new SshSession { Home = "/home/bob", UserName = "bob" };
        session.Files[sshdConfig] = "AuthorizedKeysFile .ssh/custom_keys\n";
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.Files["/home/bob/.ssh/custom_keys"] == line + "\n", "custom relative: the path is in the user's home directory");

        session = new SshSession();
        session.Files[sshdConfig] = "AuthorizedKeysFile .ssh/authorized_keys /etc/ssh/authorized_keys_root\n";
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.Files[home].Contains(line) && session.Files["/etc/ssh/authorized_keys_root"].Contains(line), "custom multiple: the key is installed in every configured file");
        session.Files.Remove(home);
        session.Files["/etc/ssh/authorized_keys_root"] = KeyLine(other) + "\n" + line + "\n";
        Check(AuthorizedKeysManager.IsKeyAuthorized(session, key), "custom multiple: a key in any configured file is authorized");
        AuthorizedKeysManager.RemoveAuthorizedKey(session, key);
        Check(session.Files["/etc/ssh/authorized_keys_root"] == KeyLine(other) + "\n" && !session.Files.ContainsKey(home), "custom multiple: removal cleans the configured files only");

        session = new SshSession();
        session.Files[sshdConfig] = "Include sshd_config.d/*.conf\n";
        session.Files["/etc/ssh/sshd_config.d/10-keys.conf"] = "AuthorizedKeysFile " + systemKeys + "\n";
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.Files[systemKeys] == line + "\n" && !session.Files.ContainsKey(home), "include: AuthorizedKeysFile from an included drop-in is used");

        session = new SshSession();
        session.Files[sshdConfig] = "AuthorizedKeysFile " + systemKeys + "\n";
        session.Unreadable.Add(sshdConfig);
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.Files[home] == line + "\n", "custom: an unreadable sshd_config falls back to ~/.ssh/authorized_keys");

        session = new SshSession();
        session.Files[sshdConfig] = "Match User root\n    AuthorizedKeysFile " + systemKeys + "\n";
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.Files[home] == line + "\n" && !session.Files.ContainsKey(systemKeys), "match: a conditional AuthorizedKeysFile does not replace the default file");

        session = new SshSession();
        session.Files[sshdConfig] = "AuthorizedKeysFile none\n";
        session.Files[home] = line + "\n";
        Check(!AuthorizedKeysManager.IsKeyAuthorized(session, key), "none: AuthorizedKeysFile none authorizes no key file");
        Exception error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line));
        Check(error is RemoteOperationException && error.Message.Contains("none"), "none: installation explains that public key authentication is disabled");
        AuthorizedKeysManager.RemoveAuthorizedKey(session, key);
        Check(session.Files[home] == line + "\n", "none: removal leaves the default home file alone");

        session = new SshSession();
        session.Files[sshdConfig] = "AuthorizedKeysFile " + systemKeys + "\n";
        session.Files[home] = KeyLine(other) + "\n";
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () => "the server rejected the key"));
        Check(error is RemoteOperationException && error.Message.Contains("removed from the server again") && error.Message.Contains(systemKeys), "custom verify: a rejected key is reported, names the configured file and is taken out of it");
        Check(!session.Files[systemKeys].Contains(line) && session.Files[home] == KeyLine(other) + "\n", "custom verify: the configured file is cleaned, the home file is not touched");

        // Full flash (the overlay of OpenWrt): the error is reported, with the reason from the server.
        session = new SshSession { AppendOutcome = AppendOutcome.DiskFull };
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line));
        Check(error != null && error.Message.Contains("No space left on device"), "full disk: installation fails with the message of the server");
        Check(!AuthorizedKeysManager.IsKeyAuthorized(session, key), "full disk: the key is not reported as authorized");

        // The server closes the channel without an exit status and without storing the key: only the read-back sees it.
        session = new SshSession { AppendOutcome = AppendOutcome.ClosedSilently };
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line));
        Check(error is RemoteOperationException && error.Message.Contains("not found"), "closed channel: the missing key is found by the read-back");

        // No exit status reported, but the key is there: the read-back accepts it.
        session = new SshSession { AppendOutcome = AppendOutcome.StoredWithoutStatus };
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(AuthorizedKeysManager.IsKeyAuthorized(session, key), "no exit status: a stored key is accepted after the read-back");

        // The connection goes away during the script: a connection error, not a configuration error.
        session = new SshSession { AppendOutcome = AppendOutcome.ConnectionLost };
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line));
        Check(error is IOException && session.IsConnectionClosed, "lost connection: reported as a lost connection");

        // The script never ends: the wait is bounded and the error says so.
        session = new SshSession { AppendOutcome = AppendOutcome.Hangs };
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line));
        Check(error is RemoteOperationException && error.Message.Contains("Timed out"), "hanging script: timeout is reported");

        // A lost connection is not "no home directory" / "no .ssh directory" (the old messages).
        session = new SshSession { IsConnectionClosed = true };
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line));
        Check(error is IOException && error.Message.Contains("lost"), "install: lost connection before pwd is reported as such");
        error = Catch(() => AuthorizedKeysManager.RemoveAuthorizedKey(session, key));
        Check(error is IOException && error.Message.Contains("lost"), "remove: lost connection before pwd is reported as such");
        error = Catch(() => AuthorizedKeysManager.IsKeyAuthorized(session, key));
        Check(error is IOException, "check: a lost connection is thrown, not answered with 'not authorized'");
        session = new SshSession { FailMkdir = true };
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line));
        Check(error != null && error.Message.Contains(".ssh directory"), "install: a refused .ssh directory is reported");

        // A missing file is simply "not authorized", with a working connection.
        session = new SshSession();
        Check(!AuthorizedKeysManager.IsKeyAuthorized(session, key), "check: no authorized_keys file means not authorized");

        // chmod may fail (no modes on the file system): the key is there, so the installation stands.
        session = new SshSession { FailChmod = true };
        AuthorizedKeysManager.AppendAuthorizedKey(session, line);
        Check(session.Files[home].Contains(line), "install: a failing chmod does not undo a stored key");

        // Not a key at all: nothing is written.
        session = new SshSession();
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, "not a key"));
        Check(error is ArgumentException && session.Files.Count == 0, "install: a line that is not a key is refused");

        // Out of space in the middle of the line: the user is asked, and the incomplete line goes only if they agree.
        const string shortLine = "ssh-ed25519 AAAA other@host";
        string frag = line.Substring(0, 25);
        foreach (string[] shell in new[] { new[] { "sh" }, new[] { "/usr/bin/busybox", "sh" } })
        {
            if (shell[0] != "sh" && !File.Exists(shell[0]))
            {
                Console.WriteLine("SKIP: busybox is not installed");
                continue;
            }
            string label = string.Join(" ", shell);
            session = new SshSession { AppendOutcome = AppendOutcome.DiskFullPartial, Shell = shell };
            session.Files[home] = shortLine + "\n";
            string question = null;
            error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line, message => { question = message; return true; }));
            Check(question != null && question.Contains(home) && question.Contains(frag.Substring(0, 20)), "partial line (" + label + "): the user is asked, with the file and the line");
            Check(session.Files[home] == shortLine + "\n", "partial line (" + label + "): removed after the user agreed, the other key is intact");
            Check(error.Message.Contains("No space left on device") && error.Message.Contains("was removed"), "partial line (" + label + "): the error keeps the cause and says what was removed");
        }

        session = new SshSession { AppendOutcome = AppendOutcome.DiskFullPartial };
        session.Files[home] = shortLine + "\n";
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line, message => false));
        Check(session.Files[home] == shortLine + "\n" + frag && !error.Message.Contains("removed"), "partial line: nothing is removed when the user says no");

        session = new SshSession { AppendOutcome = AppendOutcome.DiskFullPartial };
        session.Files[home] = shortLine + "\n";
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line));
        Check(session.Files[home] == shortLine + "\n" + frag, "partial line: without a question handler nothing is removed");

        session = new SshSession { AppendOutcome = AppendOutcome.DiskFull };
        session.Files[home] = shortLine + "\n";
        bool asked = false;
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line, message => { asked = true; return true; }));
        Check(!asked && error != null, "no partial line: the user is not asked");

        session = new SshSession { AppendOutcome = AppendOutcome.ConnectionLost };
        asked = false;
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line, message => { asked = true; return true; }));
        Check(!asked && error is IOException, "lost connection: the user is not asked, the loss is reported");

        // The file changed after the question: it is left alone and the message says so.
        session = new SshSession { AppendOutcome = AppendOutcome.DiskFullPartial };
        session.Files[home] = shortLine + "\n";
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line, message => { session.Files[home] += "\n"; return true; }));
        Check(session.Files[home] == shortLine + "\n" + frag + "\n" && error.Message.Contains("could not be removed"), "partial line: a file that changed meanwhile is not touched");

        // Dropbear root: the home file got the key, the space ran out in the Dropbear file: only that line is offered.
        session = new SshSession { IsDropbearRoot = true, AppendOutcome = AppendOutcome.DiskFullPartial, OutcomeOnlyFor = "/etc/dropbear" };
        session.Files[dropbear] = shortLine + "\n";
        int questions = 0;
        error = Catch(() => AuthorizedKeysManager.AppendAuthorizedKey(session, line, message => { questions++; return true; }));
        Check(questions == 1 && session.Files[dropbear] == shortLine + "\n" && session.Files[home].Contains(line), "dropbear: only the incomplete line of /etc/dropbear is removed, the home file keeps the key");

        // Removal of the key. No scp program (OpenWrt): the file is read with cat and written back by a remote script.
        string third = KeyLine(Blob(3));
        string both = KeyLine(other) + "\n" + line + "\n" + third + "\n";
        session = new SshSession();
        session.Files[home] = both;
        AuthorizedKeysManager.RemoveAuthorizedKey(session, key);
        Check(session.Files[home] == KeyLine(other) + "\n" + third + "\n", "remove without scp: only the lines of the key go, the others stay");
        Check(session.ReplacedPaths.SequenceEqual(new[] { home }) && session.ScpUploads.Count == 0, "remove without scp: the file is replaced by the remote script, not by scp");
        Check(!session.Files.Keys.Any(path => path.EndsWith(".smartty")), "remove without scp: no temporary file is left");
        Check(!AuthorizedKeysManager.IsKeyAuthorized(session, key), "remove without scp: the key is no longer authorized");

        session = new SshSession();
        session.Files[home] = line + "\n";
        AuthorizedKeysManager.RemoveAuthorizedKey(session, key);
        Check(session.Files[home] == "", "remove without scp: the only key leaves an empty file");

        session = new SshSession();
        session.Files[home] = KeyLine(other) + "\n";
        AuthorizedKeysManager.RemoveAuthorizedKey(session, key);
        Check(session.Files[home] == KeyLine(other) + "\n" && session.ReplacedPaths.Count == 0, "remove without scp: a file without the key is not rewritten");

        session = new SshSession();
        AuthorizedKeysManager.RemoveAuthorizedKey(session, key);
        Check(session.Files.Count == 0, "remove: no .ssh directory, nothing to do");
        session = new SshSession();
        session.Files["/root/.ssh/known_hosts"] = "host key\n";
        AuthorizedKeysManager.RemoveAuthorizedKey(session, key);
        Check(session.Files.Count == 1 && session.ReplacedPaths.Count == 0, "remove: no authorized_keys file, nothing to do");

        // With scp the file still goes through scp.
        session = new SshSession { NoScp = false };
        session.Files[home] = both;
        AuthorizedKeysManager.RemoveAuthorizedKey(session, key);
        Check(session.Files[home] == KeyLine(other) + "\n" + third + "\n" && session.ScpUploads.SequenceEqual(new[] { home + ".smartty" }) && session.ReplacedPaths.Count == 0, "remove with scp: the file goes through scp");

        // Dropbear root without scp: the file of root is the one the server reads.
        session = new SshSession { IsDropbearRoot = true };
        session.Files[home] = both;
        session.Files[dropbear] = both;
        AuthorizedKeysManager.RemoveAuthorizedKey(session, key);
        Check(!session.Files[home].Contains(line) && !session.Files[dropbear].Contains(line) && session.Files[dropbear].Contains(third), "dropbear remove without scp: the key goes from both files, the others stay");

        // A failure in the Dropbear file is reported (the key is still accepted there), after the home file was cleaned too.
        session = new SshSession { IsDropbearRoot = true, AppendOutcome = AppendOutcome.DiskFull, OutcomeOnlyFor = "/etc/dropbear" };
        session.Files[home] = both;
        session.Files[dropbear] = both;
        error = Catch(() => AuthorizedKeysManager.RemoveAuthorizedKey(session, key));
        Check(error != null && error.Message.Contains(dropbear) && error.Message.Contains("No space left on device"), "dropbear remove: a failure in /etc/dropbear is reported with its reason");
        Check(session.Files[dropbear] == both && !session.Files[home].Contains(line), "dropbear remove: the failed file is intact, the home file is cleaned");

        // Full flash: the original file stays as it was and the error says why.
        session = new SshSession { AppendOutcome = AppendOutcome.DiskFull };
        session.Files[home] = both;
        error = Catch(() => AuthorizedKeysManager.RemoveAuthorizedKey(session, key));
        Check(error != null && error.Message.Contains("No space left on device") && session.Files[home] == both, "remove: full disk is reported and the file is intact");

        // A file that cannot be read is an error, not "nothing to remove".
        session = new SshSession();
        session.Files[home] = both;
        session.Unreadable.Add(home);
        error = Catch(() => AuthorizedKeysManager.RemoveAuthorizedKey(session, key));
        Check(error != null && error.Message.Contains("Cannot read") && session.Files[home] == both, "remove: an unreadable file is reported");

        // The channel closes without an exit status: only the read-back tells.
        session = new SshSession { AppendOutcome = AppendOutcome.ClosedSilently };
        session.Files[home] = both;
        error = Catch(() => AuthorizedKeysManager.RemoveAuthorizedKey(session, key));
        Check(error is RemoteOperationException && error.Message.Contains("still"), "remove: a key that is still there after a silent close is an error");
        session = new SshSession { AppendOutcome = AppendOutcome.StoredWithoutStatus };
        session.Files[home] = both;
        AuthorizedKeysManager.RemoveAuthorizedKey(session, key);
        Check(!session.Files[home].Contains(line), "remove: a removal without exit status is accepted after the read-back");

        session = new SshSession { AppendOutcome = AppendOutcome.ConnectionLost };
        session.Files[home] = both;
        error = Catch(() => AuthorizedKeysManager.RemoveAuthorizedKey(session, key));
        Check(error is IOException && session.IsConnectionClosed && session.Files[home] == both, "remove: a lost connection is reported as such");

        session = new SshSession { AppendOutcome = AppendOutcome.Hangs };
        session.Files[home] = both;
        error = Catch(() => AuthorizedKeysManager.RemoveAuthorizedKey(session, key));
        Check(error is RemoteOperationException && error.Message.Contains("Timed out") && session.Files[home] == both, "remove: a hanging script is reported");

        // Login verification after the installation: the key must work on a fresh connection, or it does not stay.
        session = new SshSession();
        session.Files[home] = KeyLine(other) + "\n";
        int logins = 0;
        bool keyThereDuringCheck = false;
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () =>
        {
            logins++;
            keyThereDuringCheck = AuthorizedKeysManager.IsKeyAuthorized(session, key);
            return null;
        }));
        Check(error == null && logins == 1 && keyThereDuringCheck, "verify: the login is tried once, with the key already installed");
        Check(session.Files[home] == KeyLine(other) + "\n" + line + "\n", "verify: a key that works stays next to the others");

        session = new SshSession();
        session.Files[home] = KeyLine(other) + "\n";
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () => "the server rejected the key"));
        Check(error is RemoteOperationException && error.Message.Contains("does not accept the key") && error.Message.Contains("rejected the key"), "verify: a rejected login is an error with the reason");
        Check(error.Message.Contains("removed from the server again"), "verify: the error says the key was taken out again");
        Check(session.Files[home] == KeyLine(other) + "\n", "verify: the key that did not work is removed, the others stay");

        session = new SshSession();
        session.Files[home] = line + "\n";
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () => "the server rejected the key"));
        Check(error is RemoteOperationException && session.Files[home] == line + "\n", "verify: a key that was there before is not removed when the login fails");
        Check(session.AppendedPaths.Count == 0 && !error.Message.Contains("removed"), "verify: a key that was there before is not appended again");

        // Dropbear root: the key was in the home file already (put there by hand or an earlier version), only /etc/dropbear lacked it.
        // A failed login takes out what this call added, not the key that was there.
        session = new SshSession { IsDropbearRoot = true };
        session.Files[home] = line + "\n";
        session.Files[dropbear] = KeyLine(other) + "\n";
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () => "the server rejected the key"));
        Check(error is RemoteOperationException && error.Message.Contains("removed from the server again"), "verify, dropbear: a failed login is reported, the key it added is taken out");
        Check(session.Files[home] == line + "\n" && session.Files[dropbear] == KeyLine(other) + "\n", "verify, dropbear: the key that was in the home file before stays there");

        session = new SshSession();
        session.Files[home] = KeyLine(other) + "\n";
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () =>
        {
            session.AppendOutcome = AppendOutcome.DiskFull;
            return "the server rejected the key";
        }));
        Check(error is RemoteOperationException && error.Message.Contains("could not be removed") && error.Message.Contains("No space left on device"), "verify: a key that cannot be taken out again is reported");

        session = new SshSession();
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () =>
        {
            session.IsConnectionClosed = true;
            return "the connection was closed";
        }));
        Check(error is IOException && error.Message.Contains("lost"), "verify: a lost connection is reported as such, not as a rejected key");

        session = new SshSession { AppendOutcome = AppendOutcome.DiskFull };
        logins = 0;
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () => { logins++; return null; }));
        Check(error != null && error.Message.Contains("No space left on device") && logins == 0, "verify: no login is tried when the installation failed");

        session = new SshSession();
        logins = 0;
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, "not a key", () => { logins++; return null; }));
        Check(error is ArgumentException && logins == 0 && session.Files.Count == 0, "verify: a line that is not a key is refused before anything happens");

        // OpenSSH StrictModes rejects a key when the home directory (for example /root with mode 1777 on an embedded
        // system) is writable by group or others. The installation removes those write bits and verifies the login again.
        session = new SshSession();
        session.Files[home] = KeyLine(other) + "\n";
        session.Modes["/root"] = "1777";
        logins = 0;
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () =>
        {
            logins++;
            return session.StrictModesRejects(home) ? "the server rejected the key" : null;
        }));
        Check(error == null && logins == 2, "strict modes: the login is tried again after the permissions are repaired");
        Check(session.Modes["/root"] == "1755" && session.Commands.Contains("chmod go-w '/root'"), "strict modes: group/other write is removed from /root");
        Check(session.Files[home] == KeyLine(other) + "\n" + line + "\n", "strict modes: the key stays once the repaired login works");

        session = new SshSession();
        session.Files[home] = line + "\n";
        session.Modes["/root"] = "1777";
        logins = 0;
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () =>
        {
            logins++;
            return session.StrictModesRejects(home) ? "the server rejected the key" : null;
        }));
        Check(error == null && logins == 2 && session.Files[home] == line + "\n" && session.AppendedPaths.Count == 0,
            "strict modes: a key that was already there is repaired and stays");
        Check(session.Modes["/root"] == "1755", "strict modes: the existing key's directory is repaired too");

        session = new SshSession();
        session.Files[sshdConfig] = "StrictModes no\n";
        session.Files[home] = KeyLine(other) + "\n";
        session.Modes["/root"] = "1777";
        logins = 0;
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () =>
        {
            logins++;
            return "the server rejected the key";
        }));
        Check(logins == 1 && session.Modes["/root"] == "1777" && !session.Commands.Contains("chmod go-w '/root'"),
            "strict modes: StrictModes no leaves the permissions alone");
        Check(error is RemoteOperationException && error.Message.Contains("removed from the server again") && session.Files[home] == KeyLine(other) + "\n",
            "strict modes: a rejected key is still removed when StrictModes is off");

        session = new SshSession { FailChmod = true };
        session.Files[home] = KeyLine(other) + "\n";
        session.Modes["/root"] = "1777";
        logins = 0;
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () =>
        {
            logins++;
            return "the server rejected the key";
        }));
        Check(logins == 1 && error is RemoteOperationException, "strict modes: no retry when the permission could not be repaired");
        Check(error.Message.Contains("/root") && error.Message.Contains("1777") && error.Message.Contains("StrictModes"),
            "strict modes: the error names the directory and its mode");
        Check(session.Files[home] == KeyLine(other) + "\n", "strict modes: the rejected key is still taken out when the repair fails");

        session = new SshSession();
        session.Files[home] = KeyLine(other) + "\n";
        session.Modes["/root"] = "1777";
        logins = 0;
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () =>
        {
            logins++;
            return "the server rejected the key";
        }));
        Check(logins == 2 && error is RemoteOperationException && error.Message.Contains("removed group/other write permission from: /root (1777)"),
            "strict modes: when the retry still fails the error says what was repaired");
        Check(session.Files[home] == KeyLine(other) + "\n", "strict modes: the key is removed when the retry still fails");

        session = new SshSession();
        session.Files[home] = KeyLine(other) + "\n";
        session.Owners["/root"] = 1234;
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () => "the server rejected the key"));
        Check(error is RemoteOperationException && error.Message.Contains("/root") && error.Message.Contains("owned by uid 1234"),
            "strict modes: a directory owned by another user is reported");

        session = new SshSession();
        session.Files[sshdConfig] = "AuthorizedKeysFile " + systemKeys + "\n";
        session.Modes["/etc"] = "1777";
        logins = 0;
        error = Catch(() => AuthorizedKeysManager.InstallKeyAndVerifyLogin(session, line, () =>
        {
            logins++;
            return session.StrictModesRejects(systemKeys) ? "the server rejected the key" : null;
        }));
        Check(error == null && logins == 2 && session.Modes["/etc"] == "1755" && session.Files[systemKeys] == line + "\n",
            "strict modes: a custom AuthorizedKeysFile path is repaired along its directories too");

        Console.WriteLine();
        Console.WriteLine(_passed + " checks passed");
        return 0;
    }
}
