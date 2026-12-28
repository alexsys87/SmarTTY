using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SmarTTY.Ssh;

/// <summary>
/// Text-level operations on the lines of an OpenSSH authorized_keys file. A line is "[options] keytype base64 [comment]":
/// the comment is optional and the options (which may contain quoted blanks) may precede the key type.
/// </summary>
internal static class AuthorizedKeysFile
{
    /// <summary>True when the line carries the public key with the given blob, whatever its options and comment are.</summary>
    public static bool LineHoldsKey(string line, byte[] keyBlob)
    {
        if (string.IsNullOrWhiteSpace(line) || keyBlob == null || keyBlob.Length == 0)
        {
            return false;
        }
        string trimmed = line.Trim();
        if (trimmed[0] == '#')
        {
            return false;
        }
        foreach (string token in trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            // The key type and the options are never valid base64 of the whole blob, so any token that decodes
            // to the blob is the key itself.
            if (token.Length < 16)
            {
                continue;
            }
            try
            {
                if (Convert.FromBase64String(token).SequenceEqual(keyBlob))
                {
                    return true;
                }
            }
            catch (FormatException)
            {
            }
        }
        return false;
    }

    /// <summary>The key blob of an authorized_keys line ("[options] keytype base64 [comment]"), or null if it has none.</summary>
    public static byte[] ParseKeyBlob(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }
        foreach (string token in line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length < 16)
            {
                continue;
            }
            try
            {
                return Convert.FromBase64String(token);
            }
            catch (FormatException)
            {
            }
        }
        return null;
    }

    public static bool ContainsKey(IEnumerable<string> lines, byte[] keyBlob)
    {
        return lines.Any(line => LineHoldsKey(line, keyBlob));
    }

    /// <summary>
    /// Returns the lines without the ones that hold the key. Everything else is kept untouched: other keys with or
    /// without comments or options, comment lines and blank lines.
    /// </summary>
    public static List<string> RemoveKey(IEnumerable<string> lines, byte[] keyBlob, out bool removed)
    {
        List<string> result = new List<string>();
        removed = false;
        foreach (string line in lines)
        {
            if (LineHoldsKey(line, keyBlob))
            {
                removed = true;
            }
            else
            {
                result.Add(line);
            }
        }
        return result;
    }

    /// <summary>The first line that looks like an absolute path: the output of "pwd" may be preceded by banner text.</summary>
    public static string PickHomeDirectory(IEnumerable<string> pwdLines)
    {
        return pwdLines?.Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("/", StringComparison.Ordinal));
    }

    /// <summary>
    /// Splits a line of sshd_config into its keyword and arguments. A line without a keyword (blank or a comment)
    /// gives false. Quotes group an argument and # outside quotes starts a comment. The keyword may be followed by
    /// whitespace or "=", as sshd_config allows both.
    /// </summary>
    public static bool TryParseDirective(string line, out string keyword, out List<string> arguments)
    {
        keyword = null;
        arguments = new List<string>();
        if (line == null)
        {
            return false;
        }
        List<string> tokens = new List<string>();
        StringBuilder token = new StringBuilder();
        bool inToken = false;
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else if (c == '\\' && quote == '"' && i + 1 < line.Length)
                {
                    i++;
                    token.Append(line[i]);
                }
                else
                {
                    token.Append(c);
                }
                inToken = true;
                continue;
            }
            if (c == '#')
            {
                break;
            }
            if (char.IsWhiteSpace(c))
            {
                if (inToken)
                {
                    tokens.Add(token.ToString());
                    token.Clear();
                    inToken = false;
                }
                continue;
            }
            if (c == '"' || c == '\'')
            {
                quote = c;
                inToken = true;
                continue;
            }
            if (c == '\\' && i + 1 < line.Length)
            {
                i++;
                token.Append(line[i]);
                inToken = true;
                continue;
            }
            token.Append(c);
            inToken = true;
        }
        if (inToken)
        {
            tokens.Add(token.ToString());
        }
        if (tokens.Count == 0)
        {
            return false;
        }
        string first = tokens[0];
        int equals = first.IndexOf('=');
        if (equals >= 0)
        {
            keyword = first.Substring(0, equals);
            string rest = first.Substring(equals + 1);
            if (rest.Length > 0)
            {
                arguments.Add(rest);
            }
            for (int i = 1; i < tokens.Count; i++)
            {
                arguments.Add(tokens[i]);
            }
        }
        else
        {
            keyword = first;
            for (int i = 1; i < tokens.Count; i++)
            {
                arguments.Add(tokens[i]);
            }
            if (arguments.Count > 0 && arguments[0] == "=")
            {
                arguments.RemoveAt(0);
            }
            else if (arguments.Count > 0 && arguments[0].StartsWith("=", StringComparison.Ordinal))
            {
                string rest = arguments[0].Substring(1);
                arguments.RemoveAt(0);
                if (rest.Length > 0)
                {
                    arguments.Insert(0, rest);
                }
            }
        }
        return keyword.Length > 0;
    }

    /// <summary>
    /// The files named by the first active AuthorizedKeysFile directive of sshd_config (after Include files were
    /// substituted at their places), or null when there is no such directive. "none" gives an empty list. Directives
    /// inside a Match block that applies only to some connections are skipped: sshd will not use them for this one
    /// unless the block is "Match All".
    /// </summary>
    public static List<string> ParseAuthorizedKeysFiles(IEnumerable<string> sshdConfigLines, out bool found)
    {
        found = false;
        bool inMatchBlock = false;
        bool matchAll = false;
        foreach (string rawLine in sshdConfigLines ?? Enumerable.Empty<string>())
        {
            if (!TryParseDirective(rawLine, out string keyword, out List<string> arguments))
            {
                continue;
            }
            if (keyword.Equals("Match", StringComparison.OrdinalIgnoreCase))
            {
                inMatchBlock = true;
                matchAll = arguments.Count == 1 && arguments[0].Equals("All", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (inMatchBlock && !matchAll)
            {
                continue;
            }
            if (!keyword.Equals("AuthorizedKeysFile", StringComparison.OrdinalIgnoreCase) || arguments.Count == 0)
            {
                continue;
            }
            found = true;
            if (arguments.Count == 1 && arguments[0].Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                return new List<string>();
            }
            return arguments;
        }
        return null;
    }

    /// <summary>
    /// The effective StrictModes setting of sshd_config (after Include files were substituted at their places).
    /// OpenSSH defaults to yes when the directive is absent; directives inside a Match block that applies only to
    /// some connections are skipped, like AuthorizedKeysFile.
    /// </summary>
    public static bool ParseStrictModes(IEnumerable<string> sshdConfigLines)
    {
        bool inMatchBlock = false;
        bool matchAll = false;
        foreach (string rawLine in sshdConfigLines ?? Enumerable.Empty<string>())
        {
            if (!TryParseDirective(rawLine, out string keyword, out List<string> arguments))
            {
                continue;
            }
            if (keyword.Equals("Match", StringComparison.OrdinalIgnoreCase))
            {
                inMatchBlock = true;
                matchAll = arguments.Count == 1 && arguments[0].Equals("All", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (inMatchBlock && !matchAll)
            {
                continue;
            }
            if (!keyword.Equals("StrictModes", StringComparison.OrdinalIgnoreCase) || arguments.Count == 0)
            {
                continue;
            }
            return !arguments[0].Equals("no", StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    /// <summary>
    /// Expands the tokens of AuthorizedKeysFile (%h, %u, %U, %%) and makes relative paths relative to the home
    /// directory, as sshd does. Duplicate paths are kept once.
    /// </summary>
    public static List<string> ExpandAuthorizedKeysPaths(IEnumerable<string> configuredFiles, string homeDirectory, string userName, string numericUserId)
    {
        List<string> result = new List<string>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string configured in configuredFiles ?? Enumerable.Empty<string>())
        {
            if (string.IsNullOrEmpty(configured))
            {
                continue;
            }
            string path = ExpandAuthorizedKeysTokens(configured, homeDirectory, userName, numericUserId);
            if (path.Length == 0)
            {
                continue;
            }
            if (!path.StartsWith("/", StringComparison.Ordinal))
            {
                path = JoinUnixPath(homeDirectory, path);
            }
            if (seen.Add(path))
            {
                result.Add(path);
            }
        }
        return result;
    }

    private static string ExpandAuthorizedKeysTokens(string path, string homeDirectory, string userName, string numericUserId)
    {
        StringBuilder result = new StringBuilder(path.Length);
        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            if (c != '%' || i + 1 >= path.Length)
            {
                result.Append(c);
                continue;
            }
            char next = path[i + 1];
            switch (next)
            {
                case '%':
                    result.Append('%');
                    i++;
                    break;
                case 'h':
                    result.Append(homeDirectory ?? "%h");
                    i++;
                    break;
                case 'u':
                    result.Append(userName ?? "%u");
                    i++;
                    break;
                case 'U':
                    result.Append(numericUserId ?? "%U");
                    i++;
                    break;
                default:
                    result.Append(c);
                    break;
            }
        }
        return result.ToString();
    }

    private static string JoinUnixPath(string directory, string relativePath)
    {
        if (string.IsNullOrEmpty(directory))
        {
            return relativePath;
        }
        if (directory == "/")
        {
            return "/" + relativePath.TrimStart('/');
        }
        return directory.TrimEnd('/') + "/" + relativePath.TrimStart('/');
    }

    /// <summary>
    /// Quotes a shell glob pattern so that its literal parts are safe while *, ? and a final [...] class still
    /// expand. Used for the Include patterns of sshd_config (paths are root-controlled, but should still not become
    /// shell syntax).
    /// </summary>
    public static string QuoteGlobPattern(string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return "''";
        }
        StringBuilder result = new StringBuilder();
        StringBuilder literal = new StringBuilder();
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            bool glob = c == '*' || c == '?';
            if (!glob && c == '[')
            {
                int close = pattern.IndexOf(']', i + 1);
                if (close > i + 1 && !pattern.Substring(i + 1, close - i - 1).Any(char.IsWhiteSpace))
                {
                    AppendQuotedLiteral(result, literal);
                    result.Append(pattern, i, close - i + 1);
                    i = close;
                    continue;
                }
            }
            if (glob)
            {
                AppendQuotedLiteral(result, literal);
                result.Append(c);
            }
            else
            {
                literal.Append(c);
            }
        }
        AppendQuotedLiteral(result, literal);
        return result.Length == 0 ? "''" : result.ToString();
    }

    private static void AppendQuotedLiteral(StringBuilder result, StringBuilder literal)
    {
        if (literal.Length == 0)
        {
            return;
        }
        result.Append('\'').Append(literal.ToString().Replace("'", "'\\''")).Append('\'');
        literal.Clear();
    }

    /// <summary>
    /// True when the line is the beginning of the key line but not all of it: what an append that ran out of space
    /// leaves at the end of the file. A line that is a complete key never matches.
    /// </summary>
    public static bool IsIncompleteCopy(string line, string keyLine)
    {
        return !string.IsNullOrEmpty(line) && !string.IsNullOrEmpty(keyLine)
            && line.Length < keyLine.Length && keyLine.StartsWith(line, StringComparison.Ordinal);
    }

    /// <summary>
    /// Shell script that cuts the last bytes off a file in place, without a temporary copy (the disk is full when this
    /// is needed). Arguments: file, number of bytes, the text those bytes must be. The file is left untouched (exit
    /// status 2 or 3) unless its end is exactly that text, so a file that changed meanwhile is never damaged.
    /// </summary>
    public const string RemoveTailScript = "f=\"$1\"; n=\"$2\"; frag=\"$3\"; s=$(wc -c < \"$f\") || exit 1; [ \"$s\" -ge \"$n\" ] || exit 2; [ \"$(tail -c \"$n\" \"$f\")\" = \"$frag\" ] || exit 3; k=$((s-n)); truncate -s \"$k\" \"$f\" 2>/dev/null || dd if=/dev/null of=\"$f\" bs=1 seek=\"$k\" count=0 2>/dev/null";

    /// <summary>
    /// Shell script that appends standard input to the file given as its first argument. If the file does not end with a
    /// line break one is added first, otherwise the new key would be glued to the last line.
    /// </summary>
    public const string AppendScript = "f=\"$1\"; if [ -s \"$f\" ] && [ -n \"$(tail -c1 \"$f\")\" ]; then echo >> \"$f\"; fi; cat >> \"$f\"";

    /// <summary>
    /// Shell script that replaces the file given as its first argument with standard input, for servers without an scp
    /// program. The input goes to a temporary file next to the original, which is moved over it only when all of the
    /// bytes (their number is the second argument) were written, so a full disk or a dropped connection leaves the
    /// original file as it was. The mode of the new file is 600, as with the scp upload.
    /// </summary>
    public const string ReplaceScript = "f=\"$1\"; t=\"$f.smartty\"; umask 077; if cat > \"$t\" && [ \"$(wc -c < \"$t\")\" -eq \"$2\" ] && mv \"$t\" \"$f\"; then exit 0; fi; rm -f \"$t\"; exit 1";
}
