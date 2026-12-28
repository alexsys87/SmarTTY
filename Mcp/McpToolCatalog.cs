using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace SmarTTY.Mcp;

/// <summary>The MCP tools SmarTTY offers and their JSON schemas.</summary>
public static class McpToolCatalog
{
    public const string ListTerminals = "list_terminals";

    public const string GetTerminalSnapshot = "get_terminal_snapshot";

    public const string GetScrollback = "get_scrollback";

    public const string WaitForOutput = "wait_for_output";

    public const string WaitForIdle = "wait_for_idle";

    public const string SendText = "send_text";

    public const string SendKey = "send_key";

    public const string RunCommand = "run_command";

    private static readonly string[] _names =
    {
        ListTerminals, GetTerminalSnapshot, GetScrollback, WaitForOutput, WaitForIdle, SendText, SendKey, RunCommand
    };

    public static IReadOnlyList<string> Names => _names;

    public static bool IsKnownTool(string name)
    {
        return !string.IsNullOrEmpty(name) && Array.IndexOf(_names, name) >= 0;
    }

    public static JsonArray CreateTools()
    {
        JsonArray tools = new JsonArray();
        tools.Add(Tool(ListTerminals, "Lists the open terminal tabs of all sessions in SmarTTY, with stable terminal ids, kinds, titles, sizes and active flags.", Object(new JsonObject())));
        tools.Add(Tool(GetTerminalSnapshot,
            "Gets the visible screen of a terminal: text rows, cursor, size, title, current directory, prompt state and (for a device in HEX view) the HEX dump. Without terminal_id the active terminal tab is used.",
            Object(new JsonObject
            {
                ["terminal_id"] = StringProperty("Id from list_terminals; omitted: the active terminal tab.")
            })));
        tools.Add(Tool(GetScrollback,
            "Gets recent lines from the scrollback of a terminal (the text above the visible screen, or the end of the whole document with include_screen).",
            Object(new JsonObject
            {
                ["terminal_id"] = StringProperty("Id from list_terminals; omitted: the active terminal tab."),
                ["lines"] = IntProperty("How many lines to return from the end (1-5000, default 200).", 1, 5000),
                ["include_screen"] = BoolProperty("Include the visible screen rows as well (default false).")
            })));
        tools.Add(Tool(WaitForOutput,
            "Waits until a terminal changes or until the given text appears in its document. Returns timed_out: true without an error when the timeout is reached.",
            Object(new JsonObject
            {
                ["terminal_id"] = StringProperty("Id from list_terminals; omitted: the active terminal tab."),
                ["contains"] = StringProperty("Wait until this exact text is present in the terminal document; omitted: wait for any change."),
                ["timeout_ms"] = IntProperty("Maximum time to wait in milliseconds (100-300000, default 30000).", 100, 300000)
            })));
        tools.Add(Tool(WaitForIdle,
            "Waits until the output of a terminal has not changed for idle_ms. Returns timed_out: true if it never became idle within timeout_ms.",
            Object(new JsonObject
            {
                ["terminal_id"] = StringProperty("Id from list_terminals; omitted: the active terminal tab."),
                ["idle_ms"] = IntProperty("How long the output must stay unchanged (50-10000, default 500).", 50, 10000),
                ["timeout_ms"] = IntProperty("Maximum time to wait in milliseconds (100-300000, default 30000).", 100, 300000)
            })));
        tools.Add(Tool(SendText,
            "Types text visibly into a terminal through the normal input path. At a Smart Terminal or device prompt the text goes into the command line (line breaks press Enter there); in a normal terminal or a running program it is sent as typed input. Use send_key to send Enter, arrows and control keys separately.",
            Object(new JsonObject
            {
                ["terminal_id"] = StringProperty("Id from list_terminals; omitted: the active terminal tab."),
                ["text"] = RequiredStringProperty("The text to type or send (at most 65536 characters).", 65536)
            }, "text")));
        tools.Add(Tool(SendKey,
            "Sends one key or key combination visibly to a terminal: named keys such as Enter, Escape, Tab, Backspace, Delete, Up, Down, Left, Right, Home, End, PageUp, PageDown, F1-F12, or a single printable character; modifiers may be given in the key name (Ctrl+C, Shift+Tab) or in modifiers.",
            Object(new JsonObject
            {
                ["terminal_id"] = StringProperty("Id from list_terminals; omitted: the active terminal tab."),
                ["key"] = RequiredStringProperty("Key name or chord such as Enter, Escape, Ctrl+C, Shift+Tab, F5, or one character.", 64),
                ["modifiers"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "Additional modifiers: ctrl, shift and/or alt.",
                    ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("ctrl", "shift", "alt") }
                },
                ["count"] = IntProperty("How many times to press the key (1-100, default 1).", 1, 100)
            }, "key")));
        tools.Add(Tool(RunCommand,
            "Guarded command execution in an SSH terminal tab (classic terminal or Smart Terminal at its prompt): types the single-line command visibly, presses Enter, waits for output to settle (or until the Smart Terminal prompt returns) and returns the output produced. Not available for device terminals, running full-screen programs or while another run_command is active in the same terminal.",
            Object(new JsonObject
            {
                ["terminal_id"] = StringProperty("Id from list_terminals; omitted: the active terminal tab."),
                ["command"] = RequiredStringProperty("Single-line shell command (no CR, LF or NUL; at most 32768 characters).", 32768),
                ["timeout_ms"] = IntProperty("Maximum time to wait for completion in milliseconds (100-300000, default 30000).", 100, 300000),
                ["idle_ms"] = IntProperty("Output quiet time used to detect completion (50-10000, default 800 for a classic terminal, 300 for a Smart Terminal).", 50, 10000)
            }, "command")));
        return tools;
    }

    private static JsonObject Tool(string name, string description, JsonObject inputSchema)
    {
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = inputSchema
        };
    }

    private static JsonObject Object(JsonObject properties, params string[] required)
    {
        JsonObject schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false
        };
        if (required != null && required.Length > 0)
        {
            JsonArray array = new JsonArray();
            foreach (string name in required)
            {
                array.Add(name);
            }
            schema["required"] = array;
        }
        return schema;
    }

    private static JsonObject StringProperty(string description)
    {
        return new JsonObject { ["type"] = "string", ["description"] = description };
    }

    private static JsonObject RequiredStringProperty(string description, int maxLength)
    {
        return new JsonObject { ["type"] = "string", ["description"] = description, ["minLength"] = 1, ["maxLength"] = maxLength };
    }

    private static JsonObject IntProperty(string description, int minimum, int maximum)
    {
        return new JsonObject { ["type"] = "integer", ["description"] = description, ["minimum"] = minimum, ["maximum"] = maximum };
    }

    private static JsonObject BoolProperty(string description)
    {
        return new JsonObject { ["type"] = "boolean", ["description"] = description };
    }
}
