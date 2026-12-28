using System;
using System.Collections.Generic;
using System.Text;
using SmarTTY.TextEditing;

namespace SmarTTY.Mcp;

/// <summary>A key press decoded from the MCP send_key arguments.</summary>
public readonly struct McpKeyStroke
{
    public VirtualKey Key { get; init; }

    public bool Shift { get; init; }

    public bool Control { get; init; }

    public bool Alt { get; init; }

    /// <summary>Set when the key is a literal character (a single printable character or Space) instead of a named key.</summary>
    public string Text { get; init; }

    public bool IsText => Text != null;
}

/// <summary>Turns the key names and modifier lists of send_key into a key stroke.</summary>
public static class McpKeyParser
{
    private static readonly Dictionary<string, VirtualKey> _aliases = CreateAliases();

    private static Dictionary<string, VirtualKey> CreateAliases()
    {
        Dictionary<string, VirtualKey> aliases = new Dictionary<string, VirtualKey>(StringComparer.OrdinalIgnoreCase)
        {
            ["enter"] = VirtualKey.Return,
            ["return"] = VirtualKey.Return,
            ["esc"] = VirtualKey.Escape,
            ["escape"] = VirtualKey.Escape,
            ["backspace"] = VirtualKey.Back,
            ["back"] = VirtualKey.Back,
            ["del"] = VirtualKey.Delete,
            ["delete"] = VirtualKey.Delete,
            ["ins"] = VirtualKey.Insert,
            ["insert"] = VirtualKey.Insert,
            ["pgup"] = VirtualKey.PageUp,
            ["pageup"] = VirtualKey.PageUp,
            ["prior"] = VirtualKey.PageUp,
            ["pgdn"] = VirtualKey.PageDown,
            ["pagedown"] = VirtualKey.PageDown,
            ["next"] = VirtualKey.PageDown,
            ["space"] = VirtualKey.Space,
            ["spacebar"] = VirtualKey.Space,
            ["tab"] = VirtualKey.Tab,
            ["left"] = VirtualKey.Left,
            ["right"] = VirtualKey.Right,
            ["up"] = VirtualKey.Up,
            ["down"] = VirtualKey.Down,
            ["home"] = VirtualKey.Home,
            ["end"] = VirtualKey.End,
            ["plus"] = VirtualKey.Oemplus,
            ["equal"] = VirtualKey.Oemplus,
            ["equals"] = VirtualKey.Oemplus,
            ["minus"] = VirtualKey.OemMinus,
            ["comma"] = VirtualKey.Oemcomma,
            ["period"] = VirtualKey.OemPeriod,
            ["dot"] = VirtualKey.OemPeriod,
            ["slash"] = VirtualKey.OemQuestion,
            ["backslash"] = VirtualKey.OemBackslash,
            ["semicolon"] = VirtualKey.OemSemicolon,
            ["quote"] = VirtualKey.OemQuotes,
            ["apostrophe"] = VirtualKey.OemQuotes,
            ["grave"] = VirtualKey.Oemtilde,
            ["backtick"] = VirtualKey.Oemtilde,
            ["leftbracket"] = VirtualKey.OemOpenBrackets,
            ["rightbracket"] = VirtualKey.OemCloseBrackets
        };
        for (int number = 1; number <= 24; number++)
        {
            VirtualKey key = VirtualKey.F1 + (number - 1);
            aliases["f" + number] = key;
        }
        return aliases;
    }

    public static bool TryParse(string key, IEnumerable<string> modifiers, out McpKeyStroke stroke, out string error)
    {
        stroke = default;
        error = null;
        if (string.IsNullOrEmpty(key))
        {
            error = "The key must not be empty.";
            return false;
        }
        bool shift = false;
        bool control = false;
        bool alt = false;
        if (modifiers != null)
        {
            foreach (string modifier in modifiers)
            {
                if (!ApplyModifier(modifier, ref shift, ref control, ref alt, out error))
                {
                    return false;
                }
            }
        }

        // One character by itself is text (including a space, '+', '/', a digit or a letter).
        if (key.Length == 1)
        {
            return BuildSingleCharacter(key[0], shift, control, alt, out stroke, out error);
        }

        string trimmed = key.Trim();
        if (trimmed.Length == 0)
        {
            error = "The key must not be blank; use a single space or the name Space for the space key.";
            return false;
        }

        string keyToken;
        string chordPrefix = null;
        if (trimmed.EndsWith("++", StringComparison.Ordinal))
        {
            chordPrefix = trimmed.Substring(0, trimmed.Length - 2);
            keyToken = "+";
        }
        else
        {
            int lastPlus = trimmed.LastIndexOf('+');
            if (lastPlus >= 0)
            {
                chordPrefix = trimmed.Substring(0, lastPlus);
                keyToken = trimmed.Substring(lastPlus + 1);
            }
            else
            {
                keyToken = trimmed;
            }
        }

        if (!string.IsNullOrEmpty(chordPrefix))
        {
            foreach (string part in chordPrefix.Split('+'))
            {
                if (part.Length == 0)
                {
                    continue;
                }
                if (!ApplyModifier(part, ref shift, ref control, ref alt, out error))
                {
                    return false;
                }
            }
        }

        if (keyToken.Length == 0)
        {
            error = "The key name after the last '+' is missing.";
            return false;
        }
        if (keyToken.Length == 1)
        {
            return BuildSingleCharacter(keyToken[0], shift, control, alt, out stroke, out error);
        }

        string normalized = Normalize(keyToken);
        VirtualKey virtualKey;
        if (!_aliases.TryGetValue(normalized, out virtualKey))
        {
            if (!Enum.TryParse<VirtualKey>(keyToken, ignoreCase: true, out virtualKey) && !Enum.TryParse<VirtualKey>(normalized, ignoreCase: true, out virtualKey))
            {
                error = "Unknown key '" + key + "'.";
                return false;
            }
        }
        if (!IsAllowedKey(virtualKey))
        {
            error = "Key '" + keyToken + "' is not a sendable key.";
            return false;
        }
        if (virtualKey == VirtualKey.Space && !control && !alt)
        {
            stroke = new McpKeyStroke { Shift = shift, Text = " " };
            return true;
        }
        stroke = new McpKeyStroke
        {
            Key = virtualKey,
            Shift = shift,
            Control = control,
            Alt = alt
        };
        return true;
    }

    private static bool BuildSingleCharacter(char ch, bool shift, bool control, bool alt, out McpKeyStroke stroke, out string error)
    {
        stroke = default;
        error = null;
        if (!control && !alt && !shift)
        {
            stroke = new McpKeyStroke { Text = ch.ToString() };
            return true;
        }
        if (!control && !alt && shift && char.IsLetter(ch))
        {
            stroke = new McpKeyStroke { Text = char.ToUpperInvariant(ch).ToString() };
            return true;
        }
        if (!control && !alt && shift && ch == ' ')
        {
            stroke = new McpKeyStroke { Text = " " };
            return true;
        }
        if (ch == ' ')
        {
            stroke = new McpKeyStroke { Key = VirtualKey.Space, Shift = shift, Control = control, Alt = alt };
            return true;
        }
        VirtualKey? mapped = MapCharacterKey(ch);
        if (!mapped.HasValue)
        {
            error = "Character '" + ch + "' cannot be combined with those modifiers; use a key name such as Ctrl+C.";
            return false;
        }
        stroke = new McpKeyStroke
        {
            Key = mapped.Value,
            Shift = shift,
            Control = control,
            Alt = alt
        };
        return true;
    }

    private static VirtualKey? MapCharacterKey(char ch)
    {
        if (char.IsLetter(ch))
        {
            return VirtualKey.A + (char.ToUpperInvariant(ch) - 'A');
        }
        if (ch >= '0' && ch <= '9')
        {
            return VirtualKey.D0 + (ch - '0');
        }
        switch (ch)
        {
            case ';': return VirtualKey.OemSemicolon;
            case '=': return VirtualKey.Oemplus;
            case ',': return VirtualKey.Oemcomma;
            case '-': return VirtualKey.OemMinus;
            case '.': return VirtualKey.OemPeriod;
            case '/': return VirtualKey.OemQuestion;
            case '`': return VirtualKey.Oemtilde;
            case '[': return VirtualKey.OemOpenBrackets;
            case '\\': return VirtualKey.OemPipe;
            case ']': return VirtualKey.OemCloseBrackets;
            case '\'': return VirtualKey.OemQuotes;
        }
        return null;
    }

    private static bool ApplyModifier(string modifier, ref bool shift, ref bool control, ref bool alt, out string error)
    {
        error = null;
        switch (Normalize(modifier))
        {
            case "ctrl":
            case "control":
                control = true;
                return true;
            case "shift":
                shift = true;
                return true;
            case "alt":
                alt = true;
                return true;
            default:
                error = "Unknown modifier '" + modifier + "'; use ctrl, shift or alt.";
                return false;
        }
    }

    private static string Normalize(string text)
    {
        StringBuilder builder = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            if (ch != '-' && ch != '_' && ch != ' ' && ch != '\t')
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
        }
        return builder.ToString();
    }

    private static bool IsAllowedKey(VirtualKey key)
    {
        int value = (int)key;
        if (value <= 0 || value > 0xFE)
        {
            return false;
        }
        switch (key)
        {
            case VirtualKey.ShiftKey:
            case VirtualKey.LShiftKey:
            case VirtualKey.RShiftKey:
            case VirtualKey.ControlKey:
            case VirtualKey.LControlKey:
            case VirtualKey.RControlKey:
            case VirtualKey.Menu:
            case VirtualKey.LMenu:
            case VirtualKey.RMenu:
            case VirtualKey.LWin:
            case VirtualKey.RWin:
            case VirtualKey.Apps:
            case VirtualKey.Capital:
            case VirtualKey.Scroll:
            case VirtualKey.ProcessKey:
            case VirtualKey.Packet:
            case VirtualKey.None:
                return false;
            default:
                return true;
        }
    }
}
