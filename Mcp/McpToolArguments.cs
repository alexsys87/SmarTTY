using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmarTTY.Mcp;

/// <summary>A tool argument is missing, has the wrong type or is outside its allowed range.</summary>
public sealed class McpToolArgumentException : Exception
{
    public McpToolArgumentException(string message)
        : base(message)
    {
    }
}

/// <summary>Typed readers for the JSON arguments of a tool call.</summary>
public static class McpToolArguments
{
    public static string OptionalString(JsonObject arguments, string name, int maxLength = 256)
    {
        if (arguments == null || !arguments.TryGetPropertyValue(name, out JsonNode node) || node == null)
        {
            return null;
        }
        return ReadString(node, name, maxLength);
    }

    public static string RequiredString(JsonObject arguments, string name, int maxLength)
    {
        string value = OptionalString(arguments, name, maxLength);
        if (value == null)
        {
            throw new McpToolArgumentException("Missing required argument '" + name + "'.");
        }
        return value;
    }

    public static int OptionalInt(JsonObject arguments, string name, int defaultValue, int minimum, int maximum)
    {
        if (arguments == null || !arguments.TryGetPropertyValue(name, out JsonNode node) || node == null)
        {
            return defaultValue;
        }
        if (node is not JsonValue value)
        {
            throw new McpToolArgumentException("Argument '" + name + "' must be an integer.");
        }
        int number;
        if (!value.TryGetValue(out number))
        {
            if (value.TryGetValue<long>(out long longValue) && longValue >= int.MinValue && longValue <= int.MaxValue)
            {
                number = (int)longValue;
            }
            else if (value.TryGetValue<double>(out double doubleValue) && doubleValue >= int.MinValue && doubleValue <= int.MaxValue && Math.Floor(doubleValue) == doubleValue)
            {
                number = (int)doubleValue;
            }
            else
            {
                throw new McpToolArgumentException("Argument '" + name + "' must be an integer.");
            }
        }
        if (number < minimum || number > maximum)
        {
            throw new McpToolArgumentException("Argument '" + name + "' must be between " + minimum + " and " + maximum + " (got " + number + ").");
        }
        return number;
    }

    public static bool OptionalBool(JsonObject arguments, string name, bool defaultValue)
    {
        if (arguments == null || !arguments.TryGetPropertyValue(name, out JsonNode node) || node == null)
        {
            return defaultValue;
        }
        if (node is JsonValue value && value.TryGetValue(out bool result))
        {
            return result;
        }
        throw new McpToolArgumentException("Argument '" + name + "' must be a boolean.");
    }

    public static string[] OptionalStringArray(JsonObject arguments, string name, int maxItems = 8)
    {
        if (arguments == null || !arguments.TryGetPropertyValue(name, out JsonNode node) || node == null)
        {
            return Array.Empty<string>();
        }
        if (node is not JsonArray array)
        {
            throw new McpToolArgumentException("Argument '" + name + "' must be an array of strings.");
        }
        if (array.Count > maxItems)
        {
            throw new McpToolArgumentException("Argument '" + name + "' may have at most " + maxItems + " items.");
        }
        List<string> result = new List<string>(array.Count);
        foreach (JsonNode item in array)
        {
            if (item == null)
            {
                throw new McpToolArgumentException("Argument '" + name + "' must contain strings only.");
            }
            result.Add(ReadString(item, name, 32));
        }
        return result.ToArray();
    }

    private static string ReadString(JsonNode node, string name, int maxLength)
    {
        if (node is not JsonValue value || !value.TryGetValue(out string text))
        {
            throw new McpToolArgumentException("Argument '" + name + "' must be a string.");
        }
        if (text.Length > maxLength)
        {
            throw new McpToolArgumentException("Argument '" + name + "' is too long (" + text.Length + " characters; maximum " + maxLength + ").");
        }
        return text;
    }
}

/// <summary>Rules that keep run_command away from places where typing a shell command is not meaningful or safe.</summary>
public static class McpCommandPolicy
{
    public const int MaxCommandLength = 32768;

    public static bool TryValidate(string terminalKind, string command, out string error)
    {
        if (!string.Equals(terminalKind, "classic_terminal", StringComparison.Ordinal) && !string.Equals(terminalKind, "smart_terminal", StringComparison.Ordinal))
        {
            error = "run_command is only available on SSH terminal tabs (a classic terminal or the Smart Terminal). Use send_text and send_key for device terminals.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(command))
        {
            error = "The command must not be empty or blank.";
            return false;
        }
        if (command.Length > MaxCommandLength)
        {
            error = "The command is too long (" + command.Length + " characters; maximum " + MaxCommandLength + ").";
            return false;
        }
        if (command.IndexOf('\r') >= 0 || command.IndexOf('\n') >= 0)
        {
            error = "run_command accepts one line without CR or LF characters. Use send_text for raw text or separate run_command calls.";
            return false;
        }
        if (command.IndexOf('\0') >= 0)
        {
            error = "The command must not contain a NUL character.";
            return false;
        }
        error = null;
        return true;
    }

    public static bool TryValidateState(string terminalKind, bool atPrompt, bool alternateScreen, bool mouseReporting, out string error)
    {
        if (string.Equals(terminalKind, "smart_terminal", StringComparison.Ordinal) && !atPrompt)
        {
            error = "The Smart Terminal is busy (a command is running); wait for its prompt or use wait_for_idle before run_command.";
            return false;
        }
        if (string.Equals(terminalKind, "classic_terminal", StringComparison.Ordinal) && (alternateScreen || mouseReporting))
        {
            error = "The classic terminal is showing a full-screen program or an application that uses the mouse; run_command is not allowed there. Use send_text and send_key instead.";
            return false;
        }
        error = null;
        return true;
    }
}
