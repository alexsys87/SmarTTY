using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using SmarTTY.Mcp;
using SmarTTY.TextEditing;
using VisualTTY;

[XmlRoot("TestSettings")]
public class TestSettingsHost
{
    public bool Other { get; set; } = true;

    public McpServerSettings McpServer { get; set; } = new McpServerSettings();
}

internal static class Program
{
    private static int _passed;

    private static readonly object _outputLock = new object();

    private static void Check(bool condition, string name)
    {
        if (!condition)
        {
            throw new Exception("FAIL: " + name);
        }
        _passed++;
        Console.WriteLine("PASS: " + name);
    }

    private static void Equal<T>(T actual, T expected, string name)
    {
        Check(EqualityComparer<T>.Default.Equals(actual, expected), name + " (expected '" + expected + "', got '" + actual + "')");
    }

    private static string FindRepositoryRoot()
    {
        string root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "SmarTTY.csproj")))
        {
            root = Path.GetDirectoryName(root);
        }
        return root;
    }

    private static async Task<int> Main()
    {
        try
        {
            SettingsXml();
            SourceWiring();
            Framing();
            await ProtocolAndSession();
            await Cancellation();
            KeyParser();
            ArgumentAndCommandPolicy();
            await BridgeErrors();
            await BridgeRelay();
            await PipeServer();
        }
        catch (Exception exception)
        {
            Console.WriteLine(exception.Message);
            Console.WriteLine(exception.StackTrace);
            return 1;
        }
        Console.WriteLine($"All {_passed} MCP server checks passed.");
        return 0;
    }

    private static void SettingsXml()
    {
        TestSettingsHost enabled = new TestSettingsHost();
        enabled.McpServer.Enabled = true;
        XmlSerializer serializer = new XmlSerializer(typeof(TestSettingsHost));
        string xml;
        using (StringWriter writer = new StringWriter())
        {
            serializer.Serialize(writer, enabled);
            xml = writer.ToString();
        }
        Check(xml.Contains("<McpServer>", StringComparison.Ordinal) && xml.Contains("<Enabled>true</Enabled>", StringComparison.Ordinal),
            "McpServer.Enabled is serialized in the settings XML");
        TestSettingsHost readBack;
        using (StringReader reader = new StringReader(xml))
        {
            readBack = (TestSettingsHost)serializer.Deserialize(reader);
        }
        Check(readBack.McpServer != null && readBack.McpServer.Enabled, "McpServer.Enabled is read back from the settings XML");
        TestSettingsHost old;
        using (StringReader reader = new StringReader("<TestSettings><Other>false</Other></TestSettings>"))
        {
            old = (TestSettingsHost)serializer.Deserialize(reader);
        }
        Check(old.McpServer != null && !old.McpServer.Enabled, "an older settings file without the element keeps AI access off");
        Check(!new McpServerSettings().Enabled, "new MCP settings are off by default");
    }

    private static void SourceWiring()
    {
        string root = FindRepositoryRoot();
        Check(root != null, "repository root is found");
        string settings = File.ReadAllText(Path.Combine(root, "VisualTTY", "GlobalSettings.cs"));
        Check(settings.Contains("public McpServerSettings McpServer", StringComparison.Ordinal), "GlobalSettings has the McpServer XML member");
        string settingsXaml = File.ReadAllText(Path.Combine(root, "GUI", "GlobalSettingsWindow.xaml"));
        Check(settingsXaml.Contains("IsChecked=\"{Binding McpServer.Enabled}\"", StringComparison.Ordinal), "the settings window binds the AI access toggle");
        string app = File.ReadAllText(Path.Combine(root, "App.xaml.cs"));
        int bridgeArg = app.IndexOf("--mcp-bridge", StringComparison.Ordinal);
        int launcher = app.IndexOf("ShowLauncher(e.Args.FirstOrDefault())", StringComparison.Ordinal);
        int theme = app.IndexOf("WindowAppearance.Install()", StringComparison.Ordinal);
        Check(bridgeArg >= 0 && launcher > bridgeArg, "App handles --mcp-bridge before showing the launcher");
        Check(theme > bridgeArg, "App handles --mcp-bridge before WPF window setup");
        string mainXaml = File.ReadAllText(Path.Combine(root, "GUI", "MainWindow.xaml"));
        Check(mainXaml.Contains("AiStatusText", StringComparison.Ordinal) && mainXaml.Contains("Click=\"StopAi_Click\"", StringComparison.Ordinal),
            "the main window shows AI activity with a Stop AI control");
        string mainCode = File.ReadAllText(Path.Combine(root, "GUI", "MainWindow.xaml.cs"));
        Check(mainCode.Contains("Controller.StopAiAccess()", StringComparison.Ordinal), "Stop AI uses the controller revocation path");
        string controller = File.ReadAllText(Path.Combine(root, "GUI", "Backend", "MainWindowController.cs"));
        Check(controller.Contains("ApplyMcpSettings()", StringComparison.Ordinal) && controller.Contains("StopMcpServer(interruptCommands: true)", StringComparison.Ordinal),
            "the controller applies the setting live and stops active AI access");
        string adapter = File.ReadAllText(Path.Combine(root, "GUI", "Mcp", "McpTerminalHost.cs"));
        Check(adapter.Contains("McpCommandPolicy.TryValidate", StringComparison.Ordinal) && adapter.Contains("RevokeAll", StringComparison.Ordinal)
            && adapter.Contains("InterruptCommandOnUi", StringComparison.Ordinal), "the GUI adapter gates run_command and can revoke active operations");
        string pipeServer = File.ReadAllText(Path.Combine(root, "Mcp", "McpPipeServer.cs"));
        Check(pipeServer.Contains("PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly", StringComparison.Ordinal),
            "the GUI named-pipe server is asynchronous and restricted to the current user");
        Check(pipeServer.Contains("NamedPipeServerStream.MaxAllowedServerInstances", StringComparison.Ordinal),
            "the named-pipe server allows multiple bridge clients");
        string bridge = File.ReadAllText(Path.Combine(root, "Mcp", "McpStdioBridge.cs"));
        Check(bridge.Contains("NamedPipeClientStream(\".\", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous)", StringComparison.Ordinal),
            "the bridge connects to the local current-user pipe");
    }

    private static async Task Framing()
    {
        using MemoryStream stream = new MemoryStream();
        string first = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}";
        string second = "{\"text\":\"привет 😀\"}";
        await McpFraming.WriteFrameAsync(stream, first);
        await McpFraming.WriteFrameAsync(stream, second);
        stream.Position = 0;
        Equal(Encoding.UTF8.GetString(await McpFraming.ReadFrameAsync(stream)), first, "the first framed message is read back");
        Equal(Encoding.UTF8.GetString(await McpFraming.ReadFrameAsync(stream)), second, "UTF-8 and emoji survive framing");
        Check(await McpFraming.ReadFrameAsync(stream) == null, "a clean end of stream after the last frame is null");

        byte[] payload = Encoding.UTF8.GetBytes(first);
        byte[] bytes = new byte[4 + payload.Length];
        bytes[0] = (byte)payload.Length;
        bytes[1] = (byte)(payload.Length >> 8);
        bytes[2] = (byte)(payload.Length >> 16);
        bytes[3] = (byte)(payload.Length >> 24);
        Array.Copy(payload, 0, bytes, 4, payload.Length);
        using ChunkedStream chunked = new ChunkedStream(bytes, 1);
        Equal(Encoding.UTF8.GetString(await McpFraming.ReadFrameAsync(chunked)), first, "a frame arriving byte by byte is read whole");

        using MemoryStream truncated = new MemoryStream(new byte[] { 1, 2 });
        bool threw = false;
        try
        {
            await McpFraming.ReadFrameAsync(truncated);
        }
        catch (EndOfStreamException)
        {
            threw = true;
        }
        Check(threw, "a truncated frame header throws EndOfStreamException");

        using MemoryStream badLength = new MemoryStream(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
        threw = false;
        try
        {
            await McpFraming.ReadFrameAsync(badLength);
        }
        catch (InvalidDataException)
        {
            threw = true;
        }
        Check(threw, "a negative frame length is rejected");

        string serialized = McpProtocol.Serialize(new JsonObject { ["text"] = "привет 😀" });
        Check(serialized.Contains("привет", StringComparison.Ordinal) && serialized.Contains("😀", StringComparison.Ordinal),
            "protocol JSON serialization keeps UTF-8 readable and works with the shared options");
    }

    private sealed class ChunkedStream : Stream
    {
        private readonly byte[] _bytes;
        private readonly int _chunk;
        private int _position;

        public ChunkedStream(byte[] bytes, int chunk)
        {
            _bytes = bytes;
            _chunk = chunk;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _bytes.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            int count = Math.Min(Math.Min(buffer.Length, _chunk), _bytes.Length - _position);
            if (count <= 0)
            {
                return 0;
            }
            _bytes.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Read(buffer.Span));
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FakeHost : IMcpToolHost
    {
        public Func<string, JsonObject, CancellationToken, Task<McpToolResult>> Handler;

        public string LastName;

        public JsonObject LastArguments;

        public Task<McpToolResult> CallAsync(string name, JsonObject arguments, CancellationToken cancellationToken)
        {
            LastName = name;
            LastArguments = arguments;
            if (Handler != null)
            {
                return Handler(name, arguments, cancellationToken);
            }
            return Task.FromResult(McpToolResult.Ok(new JsonObject { ["echo"] = arguments["x"]?.DeepClone() }));
        }
    }

    private static async Task<List<JsonObject>> SendAsync(McpSession session, string json)
    {
        List<JsonObject> responses = new List<JsonObject>();
        await session.HandleTextAsync(json, response =>
        {
            lock (responses)
            {
                responses.Add(response);
            }
            return Task.CompletedTask;
        }, CancellationToken.None);
        return responses;
    }

    private static async Task ProtocolAndSession()
    {
        FakeHost host = new FakeHost();
        using McpSession session = new McpSession(host);

        List<JsonObject> responses = await SendAsync(session,
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"test\",\"version\":\"1\"}}}");
        Equal(responses.Count, 1, "initialize gets one response");
        Equal(responses[0]["id"].GetValue<int>(), 1, "the initialize response has the request id");
        JsonObject result = responses[0]["result"].AsObject();
        Equal(result["protocolVersion"].GetValue<string>(), "2025-03-26", "a supported protocol version is echoed");
        Check(result["capabilities"]?["tools"]?["listChanged"]?.GetValue<bool>() == false, "tools capability is advertised");
        Equal(result["serverInfo"]["name"].GetValue<string>(), "SmarTTY", "serverInfo names SmarTTY");
        Check(result["instructions"].GetValue<string>().Contains("list_terminals", StringComparison.Ordinal), "initialize includes instructions");

        responses = await SendAsync(session, "{\"jsonrpc\":\"2.0\",\"id\":\"v\",\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"1999-01-01\"}}");
        Equal(responses[0]["result"]["protocolVersion"].GetValue<string>(), McpProtocol.DefaultProtocolVersion, "an unknown protocol version gets the default");

        responses = await SendAsync(session, "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        Equal(responses.Count, 0, "notifications/initialized has no response");

        responses = await SendAsync(session, "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}");
        JsonArray tools = responses[0]["result"]["tools"].AsArray();
        Equal(tools.Count, 8, "tools/list returns the 8 MCP tools");
        string[] names = tools.Select(tool => tool["name"].GetValue<string>()).ToArray();
        foreach (string expected in new[] { "list_terminals", "get_terminal_snapshot", "get_scrollback", "wait_for_output", "wait_for_idle", "send_text", "send_key", "run_command" })
        {
            Check(names.Contains(expected), "tools/list contains " + expected);
        }
        foreach (JsonNode tool in tools)
        {
            Check(tool["description"].GetValue<string>().Length > 10, "tool " + tool["name"] + " has a description");
            Check(tool["inputSchema"]?["type"]?.GetValue<string>() == "object", "tool " + tool["name"] + " has an object input schema");
        }
        Check(tools.First(t => t["name"].GetValue<string>() == "send_text")["inputSchema"]["required"].AsArray().Any(item => item.GetValue<string>() == "text"),
            "send_text requires text");
        Check(tools.First(t => t["name"].GetValue<string>() == "run_command")["inputSchema"]["required"].AsArray().Any(item => item.GetValue<string>() == "command"),
            "run_command requires command");

        responses = await SendAsync(session,
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"send_text\",\"arguments\":{\"x\":\"hello\",\"text\":\"ls\"}}}");
        Equal(host.LastName, "send_text", "tools/call reaches the host with the tool name");
        Equal(host.LastArguments["x"].GetValue<string>(), "hello", "tools/call passes the arguments");
        JsonObject callResult = responses[0]["result"].AsObject();
        Check(callResult["isError"].GetValue<bool>() == false, "a successful tool call is not an error");
        Equal(callResult["content"].AsArray()[0]["type"].GetValue<string>(), "text", "the tool result has text content");
        Equal(callResult["structuredContent"]["echo"].GetValue<string>(), "hello", "the tool result has structuredContent");

        host.Handler = (name, arguments, token) => throw new McpToolArgumentException("bad argument");
        responses = await SendAsync(session, "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"send_key\",\"arguments\":{}}}");
        Check(responses[0]["result"]["isError"].GetValue<bool>(), "a tool argument error is returned as an error result");
        Check(responses[0]["result"]["content"].AsArray()[0]["text"].GetValue<string>() == "bad argument", "the tool argument error text is kept");

        responses = await SendAsync(session, "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"does/not/exist\"}");
        Equal(responses[0]["error"]["code"].GetValue<int>(), McpProtocol.ErrorMethodNotFound, "unknown method is JSON-RPC method not found");
        Equal(responses[0]["id"].GetValue<int>(), 5, "method-not-found keeps the request id");

        responses = await SendAsync(session, "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{\"name\":\"nope\",\"arguments\":{}}}");
        Equal(responses[0]["error"]["code"].GetValue<int>(), McpProtocol.ErrorInvalidParams, "unknown tool is invalid params");

        responses = await SendAsync(session, "{not json");
        Equal(responses[0]["error"]["code"].GetValue<int>(), McpProtocol.ErrorParse, "invalid JSON is a parse error");
        Check(responses[0]["id"] == null, "a parse error has a null id");

        responses = await SendAsync(session, "{\"jsonrpc\":\"2.0\",\"id\":8}");
        Equal(responses[0]["error"]["code"].GetValue<int>(), McpProtocol.ErrorInvalidRequest, "a request without method is invalid");

        responses = await SendAsync(session, "{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"ping\"}");
        Check(responses[0]["result"] is JsonObject ping && ping.Count == 0, "ping returns an empty result");

        responses = await SendAsync(session, "{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"tools/call\",\"params\":{\"name\":\"list_terminals\"}}");
        Check(responses[0]["result"]?["isError"] != null, "tools/call without arguments supplies an empty object");
    }

    private static async Task Cancellation()
    {
        TaskCompletionSource<bool> started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeHost host = new FakeHost();
        host.Handler = async (name, arguments, token) =>
        {
            started.TrySetResult(true);
            using (token.Register(() => cancelled.TrySetResult(true)))
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            return McpToolResult.Ok(new JsonObject());
        };
        using McpSession session = new McpSession(host);
        List<JsonObject> responses = new List<JsonObject>();
        Func<JsonObject, Task> respond = response =>
        {
            lock (responses)
            {
                responses.Add(response);
            }
            return Task.CompletedTask;
        };
        Task requestTask = session.HandleTextAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":\"slow-1\",\"method\":\"tools/call\",\"params\":{\"name\":\"wait_for_idle\",\"arguments\":{\"idle_ms\":5000}}}",
            respond, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!requestTask.IsCompleted, "a long tool call keeps the request running");
        Equal(session.ActiveRequestCount, 1, "the active request is tracked");
        await session.HandleTextAsync(
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":\"slow-1\",\"reason\":\"test\"}}",
            respond, CancellationToken.None);
        await requestTask.WaitAsync(TimeSpan.FromSeconds(5));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(cancelled.Task.Result, "notifications/cancelled cancels the host token");
        Equal(responses.Count, 1, "the cancelled request gets one response");
        Equal(responses[0]["id"].GetValue<string>(), "slow-1", "the cancellation response keeps the request id");
        Equal(responses[0]["error"]["code"].GetValue<int>(), McpProtocol.ErrorCancelled, "a cancelled request returns the cancellation error");
        Equal(session.ActiveRequestCount, 0, "the cancelled request is removed from the active list");

        // CancelAll cancels every request of a connection (revoked access or stopped server).
        TaskCompletionSource<bool> secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> secondCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Handler = async (name, arguments, token) =>
        {
            secondStarted.TrySetResult(true);
            using (token.Register(() => secondCancelled.TrySetResult(true)))
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            return McpToolResult.Ok(new JsonObject());
        };
        Task secondTask = session.HandleTextAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"wait_for_output\",\"arguments\":{}}}",
            respond, CancellationToken.None);
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.CancelAll();
        await secondTask.WaitAsync(TimeSpan.FromSeconds(5));
        await secondCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(secondCancelled.Task.Result, "CancelAll cancels active requests");
    }

    private static void KeyParser()
    {
        Check(McpKeyParser.TryParse("Enter", null, out McpKeyStroke stroke, out _) && stroke.Key == VirtualKey.Return && !stroke.IsText, "Enter is Return");
        Check(McpKeyParser.TryParse("esc", null, out stroke, out _) && stroke.Key == VirtualKey.Escape, "esc is Escape");
        Check(McpKeyParser.TryParse("PgUp", null, out stroke, out _) && stroke.Key == VirtualKey.PageUp, "PgUp is PageUp");
        Check(McpKeyParser.TryParse("Ctrl+C", null, out stroke, out _) && stroke.Key == VirtualKey.C && stroke.Control && !stroke.Shift, "Ctrl+C parses the chord");
        Check(McpKeyParser.TryParse("Tab", new[] { "ctrl", "shift" }, out stroke, out _) && stroke.Key == VirtualKey.Tab && stroke.Control && stroke.Shift, "modifiers combine with the key name");
        Check(McpKeyParser.TryParse("Ctrl+Shift+7", null, out stroke, out _) && stroke.Key == VirtualKey.D7 && stroke.Control && stroke.Shift, "Ctrl+Shift+7 maps to the digit key");
        Check(McpKeyParser.TryParse("a", null, out stroke, out _) && stroke.IsText && stroke.Text == "a", "a single letter is text");
        Check(McpKeyParser.TryParse(" ", null, out stroke, out _) && stroke.IsText && stroke.Text == " ", "a single space is text");
        Check(McpKeyParser.TryParse("+", null, out stroke, out _) && stroke.IsText && stroke.Text == "+", "a single plus is text");
        Check(McpKeyParser.TryParse("Shift+a", null, out stroke, out _) && stroke.IsText && stroke.Text == "A", "Shift with a letter types the capital letter");
        Check(McpKeyParser.TryParse("Space", null, out stroke, out _) && stroke.IsText && stroke.Text == " ", "Space without modifiers is a space character");
        Check(McpKeyParser.TryParse("Ctrl+Space", null, out stroke, out _) && !stroke.IsText && stroke.Key == VirtualKey.Space && stroke.Control, "Ctrl+Space stays a key");
        Check(McpKeyParser.TryParse("F12", null, out stroke, out _) && stroke.Key == VirtualKey.F12, "F12 parses");
        Check(!McpKeyParser.TryParse("NoSuchKey", null, out _, out _), "an unknown key name is rejected");
        Check(!McpKeyParser.TryParse("Tab", new[] { "hyper" }, out _, out _), "an unknown modifier is rejected");
        Check(!McpKeyParser.TryParse("ControlKey", null, out _, out _), "a modifier key cannot be sent as a key");
        Check(!McpKeyParser.TryParse("", null, out _, out _), "an empty key is rejected");
    }

    private static void ArgumentAndCommandPolicy()
    {
        JsonObject arguments = JsonNode.Parse("{\"text\":\"hello\",\"n\":3,\"b\":true,\"list\":[\"ctrl\",\"alt\"]}").AsObject();
        Equal(McpToolArguments.RequiredString(arguments, "text", 10), "hello", "required string is read");
        Equal(McpToolArguments.OptionalInt(arguments, "n", 7, 1, 5), 3, "optional int is read");
        Check(McpToolArguments.OptionalBool(arguments, "b", false), "optional bool is read");
        Equal(string.Join(",", McpToolArguments.OptionalStringArray(arguments, "list")), "ctrl,alt", "optional string array is read");
        Check(ThrowsArgument(() => McpToolArguments.RequiredString(arguments, "missing", 10)), "missing required string throws");
        Check(ThrowsArgument(() => McpToolArguments.OptionalInt(arguments, "n", 0, 5, 10)), "an out-of-range int throws");
        Check(ThrowsArgument(() => McpToolArguments.OptionalBool(arguments, "text", false)), "a wrong type for bool throws");
        Check(ThrowsArgument(() => McpToolArguments.OptionalString(arguments, "text", 2)), "a too long string throws");

        Check(McpCommandPolicy.TryValidate("classic_terminal", "ls -la", out _), "run_command accepts a classic terminal");
        Check(McpCommandPolicy.TryValidate("smart_terminal", "pwd", out _), "run_command accepts the Smart Terminal");
        Check(!McpCommandPolicy.TryValidate("device_terminal", "ls", out string error) && error.Contains("only available on SSH", StringComparison.Ordinal),
            "run_command rejects a device terminal");
        Check(!McpCommandPolicy.TryValidate("classic_terminal", "ls\necho hi", out error) && error.Contains("one line", StringComparison.Ordinal),
            "run_command rejects a multi-line command");
        Check(!McpCommandPolicy.TryValidate("classic_terminal", "", out _), "run_command rejects an empty command");
        Check(!McpCommandPolicy.TryValidate("classic_terminal", new string('a', McpCommandPolicy.MaxCommandLength + 1), out _), "run_command rejects a too long command");
        Check(!McpCommandPolicy.TryValidate("classic_terminal", "a\0b", out _), "run_command rejects a NUL character");
        Check(!McpCommandPolicy.TryValidateState("smart_terminal", atPrompt: false, alternateScreen: false, mouseReporting: false, out error)
            && error.Contains("busy", StringComparison.Ordinal), "run_command waits for the Smart Terminal prompt");
        Check(!McpCommandPolicy.TryValidateState("classic_terminal", atPrompt: false, alternateScreen: true, mouseReporting: false, out _),
            "run_command rejects a classic terminal in the alternate screen");
        Check(!McpCommandPolicy.TryValidateState("classic_terminal", atPrompt: false, alternateScreen: false, mouseReporting: true, out _),
            "run_command rejects a classic terminal running a mouse application");
        Check(McpCommandPolicy.TryValidateState("classic_terminal", atPrompt: false, alternateScreen: false, mouseReporting: false, out _),
            "run_command accepts a classic shell screen");
    }

    private static bool ThrowsArgument(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (McpToolArgumentException)
        {
            return true;
        }
    }

    private static async Task BridgeErrors()
    {
        string inputText =
            "{\"jsonrpc\":\"2.0\",\"id\":\"abc\",\"method\":\"initialize\",\"params\":{}}\n" +
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n" +
            "{broken json\n";
        using MemoryStream input = new MemoryStream(Encoding.UTF8.GetBytes(inputText));
        using MemoryStream output = new MemoryStream();
        int code = await McpStdioBridge.RunAsync(input, output,
            token => Task.FromException<Stream>(new IOException("no pipe")), CancellationToken.None);
        Equal(code, 0, "the bridge exits cleanly when stdin ends");
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Equal(lines.Length, 2, "the unavailable bridge answers requests and parse errors but not notifications");
        JsonObject first = JsonNode.Parse(lines[0]).AsObject();
        Equal(first["id"].GetValue<string>(), "abc", "the unavailable bridge keeps the request id");
        Equal(first["error"]["code"].GetValue<int>(), McpProtocol.ErrorUnavailable, "the unavailable bridge returns the unavailable code");
        Check(first["error"]["message"].GetValue<string>().Contains("AI agent access", StringComparison.Ordinal), "the unavailable bridge says how to enable access");
        JsonObject second = JsonNode.Parse(lines[1]).AsObject();
        Equal(second["error"]["code"].GetValue<int>(), McpProtocol.ErrorParse, "invalid JSON is a parse error even without a GUI");
        Check(second["id"] == null, "the parse error has a null id");
    }

    private static async Task BridgeRelay()
    {
        string pipeName = "SmarTTY.McpTests." + Guid.NewGuid().ToString("N");
        using NamedPipeServerStream server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        string received = null;
        Task serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            byte[] frame = await McpFraming.ReadFrameAsync(server);
            received = Encoding.UTF8.GetString(frame);
            // Answer after a pause: the stdin of the bridge has already reached EOF (a batch piped to it), and the bridge must wait for the response.
            await Task.Delay(150);
            await McpFraming.WriteFrameAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"ok\":true}}");
            await server.FlushAsync();
            await Task.Delay(50);
        });
        string request = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}";
        using MemoryStream input = new MemoryStream(Encoding.UTF8.GetBytes(request + "\n"));
        using MemoryStream output = new MemoryStream();
        await McpStdioBridge.RunAsync(input, output, pipeName, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Equal(received, request, "the bridge forwards a stdio line as a length-prefixed pipe frame");
        string responseLine = Encoding.UTF8.GetString(output.ToArray()).Trim();
        Equal(responseLine, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"ok\":true}}", "the bridge writes a pipe response as a stdio line after stdin ended");
    }

    private static async Task PipeServer()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP: named pipe server runtime check is Windows-only (source checks above cover the options)");
            return;
        }
        string pipeName = "SmarTTY.McpTests." + Guid.NewGuid().ToString("N");
        FakeHost host = new FakeHost();
        using McpPipeServer server = new McpPipeServer(pipeName);
        server.Start(host);
        await WaitUntil(() => server.IsRunning, "the MCP named-pipe server starts");
        using NamedPipeClientStream client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(2000);
        await McpFraming.WriteFrameAsync(client, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}");
        byte[] responseBytes = await McpFraming.ReadFrameAsync(client).WaitAsync(TimeSpan.FromSeconds(5));
        JsonObject response = JsonNode.Parse(Encoding.UTF8.GetString(responseBytes)).AsObject();
        Equal(response["id"].GetValue<int>(), 1, "the named-pipe server returns the request id");
        Equal(response["result"]["tools"].AsArray().Count, 8, "the named-pipe server lists the tools");
        Check(server.ConnectionCount >= 1, "the server counts the bridge connection");

        TaskCompletionSource<bool> started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Handler = async (name, arguments, token) =>
        {
            started.TrySetResult(true);
            using (token.Register(() => cancelled.TrySetResult(true)))
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            return McpToolResult.Ok(new JsonObject());
        };
        await McpFraming.WriteFrameAsync(client, "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"wait_for_idle\",\"arguments\":{}}}");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        server.Stop();
        Check(!server.IsRunning, "stopping the named-pipe server clears its running state");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(cancelled.Task.Result, "stopping the named-pipe server cancels active requests");
    }

    private static async Task WaitUntil(Func<bool> condition, string name)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (condition())
            {
                Check(true, name);
                return;
            }
            await Task.Delay(20);
        }
        Check(false, name);
    }
}
