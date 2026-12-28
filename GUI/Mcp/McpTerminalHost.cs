using SmarTTY.GUI.Backend;
using SmarTTY.GUI.DevicePanel;
using SmarTTY.GUI.TerminalView;
using SmarTTY.Mcp;
using SmarTTY.Terminal.Emulation;
using SmarTTY.Terminal.Rendering;
using SmarTTY.TextEditing;
using SmarTTY.Transport;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using VisualTTY.DeviceTerminal;

namespace SmarTTY.GUI.Mcp;

/// <summary>
/// The GUI side of the MCP tools: resolves terminal tabs, reads their screens and scrollback, types text and keys through the
/// real terminal input paths on the WPF UI thread, waits for output or idle time, and runs guarded commands in SSH terminal tabs.
/// It also tracks active AI operations so the window can show them and stop/revoke access.
/// </summary>
internal sealed class McpTerminalHost : IMcpToolHost, IDisposable
{
    private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();

        public bool Equals(T x, T y)
        {
            return ReferenceEquals(x, y);
        }

        public int GetHashCode(T obj)
        {
            return RuntimeHelpers.GetHashCode(obj);
        }
    }

    private sealed class TerminalRef
    {
        public ITabContext Tab;

        public string Id;

        public string Kind;

        public SessionWrapper Session;

        public WpfTerminal Terminal;

        public WpfDeviceTerminal Device;
    }

    private sealed class ActiveOperation
    {
        public long Id;

        public string Tool;

        public CancellationTokenSource Cts;

        public ITabContext Tab;

        public volatile bool RunningCommand;

        public int InterruptSent;
    }

    private sealed class RunCommandStart
    {
        public string TerminalId;

        public string Command;

        public string Kind;

        public ITabContext Tab;

        public int OutputStartLine;

        public string BeforeText;

        public long BaselineSignal;

        public int IdleMs;

        public int TimeoutMs;
    }

    private sealed class RunCommandPoll
    {
        public bool Exists;

        public long Signal;

        public bool AtPrompt;
    }

    private sealed class WaitBaseline
    {
        public string TerminalId;

        public ITabContext Tab;

        public long Signal;

        public string Text;
    }

    private sealed class WaitPoll
    {
        public long Signal;

        public string Text;
    }

    private readonly MainWindowController _controller;

    private readonly Dispatcher _dispatcher;

    private readonly object _gate = new object();

    private readonly Dictionary<ITabContext, string> _ids = new Dictionary<ITabContext, string>(ReferenceComparer<ITabContext>.Instance);

    private readonly Dictionary<string, ITabContext> _byId = new Dictionary<string, ITabContext>(StringComparer.Ordinal);

    private readonly HashSet<ITabContext> _busyCommands = new HashSet<ITabContext>(ReferenceComparer<ITabContext>.Instance);

    private readonly Dictionary<long, ActiveOperation> _operations = new Dictionary<long, ActiveOperation>();

    private long _nextOperationId;

    private int _nextTerminalId = 1;

    public event Action ActivityChanged;

    public McpTerminalHost(MainWindowController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = controller.Dispatcher;
    }

    public int ActiveOperationCount
    {
        get
        {
            lock (_gate)
            {
                return _operations.Count;
            }
        }
    }

    public string ActiveToolSummary
    {
        get
        {
            lock (_gate)
            {
                return string.Join(", ", _operations.Values.Select((ActiveOperation operation) => operation.Tool).Distinct(StringComparer.Ordinal));
            }
        }
    }

    public async Task<McpToolResult> CallAsync(string name, JsonObject arguments, CancellationToken cancellationToken)
    {
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ActiveOperation operation;
        lock (_gate)
        {
            operation = new ActiveOperation
            {
                Id = ++_nextOperationId,
                Tool = name,
                Cts = cts
            };
            _operations[operation.Id] = operation;
        }
        NotifyActivityChanged();
        try
        {
            cts.Token.ThrowIfCancellationRequested();
            McpToolResult result = await DispatchAsync(operation, name, arguments ?? new JsonObject(), cts.Token).ConfigureAwait(false);
            cts.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (McpToolArgumentException exception)
        {
            return McpToolResult.Error(exception.Message);
        }
        finally
        {
            lock (_gate)
            {
                _operations.Remove(operation.Id);
            }
            try
            {
                cts.Dispose();
            }
            catch
            {
            }
            NotifyActivityChanged();
        }
    }

    /// <summary>
    /// Cancels every active AI operation (Stop AI or turning the feature off). When <paramref name="interruptCommands"/> is true,
    /// a command that run_command started and is still waiting on gets Ctrl+C, so a long command does not keep running unseen.
    /// </summary>
    public void RevokeAll(bool interruptCommands)
    {
        List<ActiveOperation> operations;
        lock (_gate)
        {
            _busyCommands.Clear();
            operations = new List<ActiveOperation>(_operations.Values);
        }
        foreach (ActiveOperation operation in operations)
        {
            try
            {
                operation.Cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            if (interruptCommands && operation.RunningCommand && operation.Tab != null && Interlocked.Exchange(ref operation.InterruptSent, 1) == 0)
            {
                ITabContext tab = operation.Tab;
                PostToUi(() => InterruptCommandOnUi(tab));
            }
        }
        NotifyActivityChanged();
    }

    public void Dispose()
    {
        RevokeAll(interruptCommands: false);
    }

    private async Task<McpToolResult> DispatchAsync(ActiveOperation operation, string name, JsonObject arguments, CancellationToken cancellationToken)
    {
        switch (name)
        {
            case McpToolCatalog.ListTerminals:
                return await OnUiAsync(() => ListTerminalsOnUi()).ConfigureAwait(false);
            case McpToolCatalog.GetTerminalSnapshot:
                return await OnUiAsync(() => SnapshotOnUi(arguments)).ConfigureAwait(false);
            case McpToolCatalog.GetScrollback:
                return await OnUiAsync(() => ScrollbackOnUi(arguments)).ConfigureAwait(false);
            case McpToolCatalog.WaitForOutput:
                return await WaitForOutputAsync(arguments, cancellationToken).ConfigureAwait(false);
            case McpToolCatalog.WaitForIdle:
                return await WaitForIdleAsync(arguments, cancellationToken).ConfigureAwait(false);
            case McpToolCatalog.SendText:
                return await OnUiAsync(() => SendTextOnUi(arguments)).ConfigureAwait(false);
            case McpToolCatalog.SendKey:
                return await OnUiAsync(() => SendKeyOnUi(arguments)).ConfigureAwait(false);
            case McpToolCatalog.RunCommand:
                return await RunCommandAsync(operation, arguments, cancellationToken).ConfigureAwait(false);
            default:
                return McpToolResult.Error("Unknown tool: " + name);
        }
    }

    // UI thread helpers and terminal lookup.

    private Task<T> OnUiAsync<T>(Func<T> action)
    {
        if (_dispatcher.CheckAccess())
        {
            return Task.FromResult(action());
        }
        return _dispatcher.InvokeAsync(action, DispatcherPriority.Normal).Task;
    }

    private void PostToUi(Action action)
    {
        if (_dispatcher.CheckAccess())
        {
            action();
            return;
        }
        try
        {
            _dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void NotifyActivityChanged()
    {
        try
        {
            ActivityChanged?.Invoke();
        }
        catch
        {
        }
    }

    private List<TerminalRef> EnumerateOnUi()
    {
        List<TerminalRef> result = new List<TerminalRef>();
        HashSet<ITabContext> present = new HashSet<ITabContext>(ReferenceComparer<ITabContext>.Instance);
        foreach (SessionWrapper session in _controller.AllSessions)
        {
            if (session == null || session.IsPlaceholder)
            {
                continue;
            }
            foreach (ITabContext tab in session.Tabs)
            {
                if (tab is NormalTabContext normal)
                {
                    if (!(normal.Terminal is WpfTerminal terminal) || terminal.IsDisposed)
                    {
                        continue;
                    }
                    string kind = terminal is WpfSmartTerminal ? "smart_terminal" : "classic_terminal";
                    result.Add(MakeTerminalRef(session, tab, kind, terminal, null));
                    present.Add(tab);
                }
                else if (tab is DeviceTabContext deviceTab)
                {
                    WpfDeviceTerminal device = deviceTab.Terminal;
                    if (device == null || device.TextTerminal == null || device.TextTerminal.IsDisposed)
                    {
                        continue;
                    }
                    result.Add(MakeTerminalRef(session, tab, "device_terminal", device.TextTerminal, device));
                    present.Add(tab);
                }
            }
        }
        List<ITabContext> stale = _ids.Keys.Where((ITabContext tab) => !present.Contains(tab)).ToList();
        foreach (ITabContext tab in stale)
        {
            if (_ids.TryGetValue(tab, out string id))
            {
                _ids.Remove(tab);
                _byId.Remove(id);
            }
        }
        return result;
    }

    private TerminalRef MakeTerminalRef(SessionWrapper session, ITabContext tab, string kind, WpfTerminal terminal, WpfDeviceTerminal device)
    {
        if (!_ids.TryGetValue(tab, out string id))
        {
            id = "terminal-" + (_nextTerminalId++);
            _ids[tab] = id;
            _byId[id] = tab;
        }
        return new TerminalRef
        {
            Tab = tab,
            Id = id,
            Kind = kind,
            Session = session,
            Terminal = terminal,
            Device = device
        };
    }

    private TerminalRef ResolveTerminalOnUi(JsonObject arguments)
    {
        return ResolveTerminalOnUi(McpToolArguments.OptionalString(arguments, "terminal_id", 128));
    }

    private TerminalRef ResolveTerminalOnUi(string terminalId)
    {
        List<TerminalRef> entries = EnumerateOnUi();
        if (!string.IsNullOrEmpty(terminalId))
        {
            TerminalRef found = entries.FirstOrDefault((TerminalRef entry) => string.Equals(entry.Id, terminalId, StringComparison.Ordinal));
            if (found == null)
            {
                throw new McpToolArgumentException("Unknown terminal_id '" + terminalId + "'. Use list_terminals to see the open terminal tabs.");
            }
            return found;
        }
        if (entries.Count == 0)
        {
            throw new McpToolArgumentException("No terminal tabs are open.");
        }
        SessionWrapper activeSession = _controller.ActiveSession;
        ITabContext activeTab = activeSession?.ActiveTab;
        TerminalRef active = entries.FirstOrDefault((TerminalRef entry) => ReferenceEquals(entry.Session, activeSession) && ReferenceEquals(entry.Tab, activeTab));
        if (active != null)
        {
            return active;
        }
        TerminalRef inActiveSession = entries.FirstOrDefault((TerminalRef entry) => ReferenceEquals(entry.Session, activeSession));
        return inActiveSession ?? entries[0];
    }

    private TerminalRef FindTerminalOnUi(string terminalId, ITabContext expectedTab)
    {
        if (string.IsNullOrEmpty(terminalId))
        {
            return null;
        }
        TerminalRef entry = EnumerateOnUi().FirstOrDefault((TerminalRef candidate) => string.Equals(candidate.Id, terminalId, StringComparison.Ordinal));
        if (entry == null || (expectedTab != null && !ReferenceEquals(entry.Tab, expectedTab)))
        {
            return null;
        }
        return entry;
    }

    // Tool implementations (UI thread unless noted).

    private McpToolResult ListTerminalsOnUi()
    {
        JsonArray terminals = new JsonArray();
        foreach (TerminalRef entry in EnumerateOnUi())
        {
            terminals.Add(BuildTerminalInfoOnUi(entry));
        }
        return McpToolResult.Ok(new JsonObject { ["terminals"] = terminals });
    }

    private McpToolResult SnapshotOnUi(JsonObject arguments)
    {
        TerminalRef entry = ResolveTerminalOnUi(arguments);
        return McpToolResult.Ok(BuildSnapshotOnUi(entry));
    }

    private McpToolResult ScrollbackOnUi(JsonObject arguments)
    {
        TerminalRef entry = ResolveTerminalOnUi(arguments);
        int lineCount = McpToolArguments.OptionalInt(arguments, "lines", 200, 1, 5000);
        bool includeScreen = McpToolArguments.OptionalBool(arguments, "include_screen", false);
        JsonObject result = new JsonObject
        {
            ["terminal_id"] = entry.Id,
            ["kind"] = entry.Kind
        };
        JsonArray lines = new JsonArray();
        if (entry.Device != null && entry.Device.HexMode)
        {
            string[] hexLines = SplitLines(entry.Device.HexViewText);
            int rows = Math.Max(1, entry.Terminal.GridSize.Y);
            int screenTop = Math.Max(0, hexLines.Length - rows);
            int limit = includeScreen ? hexLines.Length : screenTop;
            int start = Math.Max(0, limit - lineCount);
            for (int index = start; index < limit; index++)
            {
                lines.Add(hexLines[index]);
            }
            result["mode"] = "hex";
            result["total_lines"] = hexLines.Length;
            result["screen_top_line"] = screenTop;
            result["start_line"] = start;
            result["end_line"] = limit;
            result["has_more"] = start > 0;
            result["lines"] = lines;
            result["text"] = string.Join("\n", hexLines.Skip(start).Take(Math.Max(0, limit - start)));
            return McpToolResult.Ok(result);
        }
        entry.Terminal.View.FlushOutput();
        TerminalDisplayModel model = entry.Terminal.Model;
        int totalLines = model.Document.LineCount;
        int screenTopLine = Math.Max(0, Math.Min(model.ScreenTopLine, totalLines));
        int end = includeScreen ? totalLines : screenTopLine;
        int startLine = Math.Max(0, end - lineCount);
        List<string> selected = new List<string>();
        for (int line = startLine; line < end; line++)
        {
            string text = GetDocumentLineText(model, line);
            selected.Add(text);
            lines.Add(text);
        }
        result["mode"] = "text";
        result["total_lines"] = totalLines;
        result["screen_top_line"] = screenTopLine;
        result["start_line"] = startLine;
        result["end_line"] = end;
        result["has_more"] = startLine > 0;
        result["lines"] = lines;
        result["text"] = string.Join("\n", selected);
        return McpToolResult.Ok(result);
    }

    private McpToolResult SendTextOnUi(JsonObject arguments)
    {
        TerminalRef entry = ResolveTerminalOnUi(arguments);
        string text = McpToolArguments.RequiredString(arguments, "text", 65536);
        if (text.Length == 0)
        {
            throw new McpToolArgumentException("Argument 'text' must not be empty.");
        }
        SendTextCoreOnUi(entry, text);
        return McpToolResult.Ok(new JsonObject
        {
            ["terminal_id"] = entry.Id,
            ["sent_characters"] = text.Length
        });
    }

    private void SendTextCoreOnUi(TerminalRef entry, string text)
    {
        if (entry.Terminal == null || entry.Terminal.IsDisposed)
        {
            throw new McpToolArgumentException("The terminal is closed.");
        }
        if (entry.Device != null && entry.Device.ConnectionState != ConnectionStateEnum.Connected)
        {
            throw new McpToolArgumentException("The device connection is not open.");
        }
        if (entry.Device != null)
        {
            if (entry.Device.HexMode)
            {
                if (!entry.Device.AutomationSendText(text, out string error))
                {
                    throw new McpToolArgumentException(error);
                }
                return;
            }
            if (entry.Device.TextTerminal.HasInputLine)
            {
                SendTextToLocalEditing(entry.Device.TextTerminal, text);
                return;
            }
            if (!entry.Device.AutomationSendText(text, out string textError))
            {
                throw new McpToolArgumentException(textError);
            }
            return;
        }
        if (entry.Terminal is WpfSmartTerminal smart && smart.IsAtPrompt)
        {
            SendTextToLocalEditing(smart, text);
            return;
        }
        if (entry.Terminal is WpfSerialTerminal serial && serial.HasInputLine)
        {
            SendTextToLocalEditing(serial, text);
            return;
        }
        entry.Terminal.TypeText(text);
    }

    private static void SendTextToLocalEditing(WpfTerminal terminal, string text)
    {
        int segmentStart = 0;
        for (int index = 0; index < text.Length; index++)
        {
            char ch = text[index];
            if (ch != '\r' && ch != '\n')
            {
                continue;
            }
            if (index > segmentStart)
            {
                terminal.InsertCommand(text.Substring(segmentStart, index - segmentStart));
            }
            if (ch == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
            {
                index++;
            }
            SendLocalKey(terminal, VirtualKey.Return, false, false, false);
            segmentStart = index + 1;
        }
        if (segmentStart < text.Length)
        {
            terminal.InsertCommand(text.Substring(segmentStart));
        }
    }

    private static bool SendLocalKey(WpfTerminal terminal, VirtualKey key, bool shift, bool control, bool alt)
    {
        if (terminal is WpfSmartTerminal smart)
        {
            return smart.SendAutomationKey(key, shift, control, alt);
        }
        if (terminal is WpfSerialTerminal serial)
        {
            return serial.SendAutomationKey(key, shift, control, alt);
        }
        return false;
    }

    private McpToolResult SendKeyOnUi(JsonObject arguments)
    {
        TerminalRef entry = ResolveTerminalOnUi(arguments);
        string keyName = McpToolArguments.RequiredString(arguments, "key", 64);
        string[] modifiers = McpToolArguments.OptionalStringArray(arguments, "modifiers", 8);
        if (!McpKeyParser.TryParse(keyName, modifiers, out McpKeyStroke stroke, out string error))
        {
            throw new McpToolArgumentException(error);
        }
        int count = McpToolArguments.OptionalInt(arguments, "count", 1, 1, 100);
        if (entry.Terminal == null || entry.Terminal.IsDisposed)
        {
            throw new McpToolArgumentException("The terminal is closed.");
        }
        if (entry.Device != null && entry.Device.ConnectionState != ConnectionStateEnum.Connected)
        {
            throw new McpToolArgumentException("The device connection is not open.");
        }
        if (entry.Device != null && entry.Device.HexMode)
        {
            throw new McpToolArgumentException("send_key is not available in the HEX view of a device. Use send_text to send bytes, or switch the device to text view.");
        }
        for (int press = 0; press < count; press++)
        {
            if (stroke.IsText)
            {
                SendTextCoreOnUi(entry, stroke.Text);
                continue;
            }
            bool handled = false;
            if (entry.Device != null)
            {
                WpfSerialTerminal serial = entry.Device.TextTerminal;
                if (serial.HasInputLine)
                {
                    handled = serial.SendAutomationKey(stroke.Key, stroke.Shift, stroke.Control, stroke.Alt);
                }
                if (!handled)
                {
                    handled = serial.SendAutomationKeyToProgram(stroke.Key, stroke.Shift, stroke.Control, stroke.Alt);
                }
            }
            else if (entry.Terminal is WpfSmartTerminal smart)
            {
                handled = smart.SendAutomationKey(stroke.Key, stroke.Shift, stroke.Control, stroke.Alt);
                if (!handled)
                {
                    handled = smart.SendAutomationKeyToProgram(stroke.Key, stroke.Shift, stroke.Control, stroke.Alt);
                }
            }
            else
            {
                handled = entry.Terminal.SendAutomationKeyToProgram(stroke.Key, stroke.Shift, stroke.Control, stroke.Alt);
            }
            if (!handled)
            {
                throw new McpToolArgumentException("The terminal did not handle key '" + keyName + "' (it produces no sequence there).");
            }
        }
        return McpToolResult.Ok(new JsonObject
        {
            ["terminal_id"] = entry.Id,
            ["key"] = keyName,
            ["count"] = count
        });
    }

    // Waiting.

    private async Task<McpToolResult> WaitForOutputAsync(JsonObject arguments, CancellationToken cancellationToken)
    {
        string requestedId = McpToolArguments.OptionalString(arguments, "terminal_id", 128);
        string contains = McpToolArguments.OptionalString(arguments, "contains", 4096);
        int timeoutMs = McpToolArguments.OptionalInt(arguments, "timeout_ms", 30000, 100, 300000);
        WaitBaseline baseline = await OnUiAsync(() =>
        {
            TerminalRef entry = ResolveTerminalOnUi(requestedId);
            entry.Terminal.View.FlushOutput();
            return new WaitBaseline
            {
                TerminalId = entry.Id,
                Tab = entry.Tab,
                Signal = GetSignalOnUi(entry),
                Text = contains != null ? GetFullTextOnUi(entry) : null
            };
        }).ConfigureAwait(false);
        Stopwatch stopwatch = Stopwatch.StartNew();
        bool matched = contains != null && baseline.Text != null && baseline.Text.Contains(contains, StringComparison.Ordinal);
        bool timedOut = false;
        while (!matched)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            WaitPoll poll = await OnUiAsync(() =>
            {
                TerminalRef entry = FindTerminalOnUi(baseline.TerminalId, baseline.Tab);
                if (entry == null)
                {
                    throw new McpToolArgumentException("The terminal tab was closed while wait_for_output was waiting.");
                }
                entry.Terminal.View.FlushOutput();
                return new WaitPoll
                {
                    Signal = GetSignalOnUi(entry),
                    Text = contains != null ? GetFullTextOnUi(entry) : null
                };
            }).ConfigureAwait(false);
            matched = contains != null
                ? poll.Text != null && poll.Text.Contains(contains, StringComparison.Ordinal)
                : poll.Signal != baseline.Signal;
            if (!matched && stopwatch.ElapsedMilliseconds >= timeoutMs)
            {
                timedOut = true;
                break;
            }
        }
        long waited = stopwatch.ElapsedMilliseconds;
        return await OnUiAsync(() =>
        {
            TerminalRef entry = FindTerminalOnUi(baseline.TerminalId, baseline.Tab);
            if (entry == null)
            {
                throw new McpToolArgumentException("The terminal tab was closed while wait_for_output was waiting.");
            }
            JsonObject snapshot = BuildSnapshotOnUi(entry);
            snapshot["matched"] = matched;
            snapshot["timed_out"] = timedOut;
            snapshot["waited_ms"] = waited;
            return McpToolResult.Ok(snapshot);
        }).ConfigureAwait(false);
    }

    private async Task<McpToolResult> WaitForIdleAsync(JsonObject arguments, CancellationToken cancellationToken)
    {
        string requestedId = McpToolArguments.OptionalString(arguments, "terminal_id", 128);
        int idleMs = McpToolArguments.OptionalInt(arguments, "idle_ms", 500, 50, 10000);
        int timeoutMs = McpToolArguments.OptionalInt(arguments, "timeout_ms", 30000, 100, 300000);
        WaitBaseline baseline = await OnUiAsync(() =>
        {
            TerminalRef entry = ResolveTerminalOnUi(requestedId);
            entry.Terminal.View.FlushOutput();
            return new WaitBaseline
            {
                TerminalId = entry.Id,
                Tab = entry.Tab,
                Signal = GetSignalOnUi(entry)
            };
        }).ConfigureAwait(false);
        Stopwatch stopwatch = Stopwatch.StartNew();
        long lastSignal = baseline.Signal;
        long lastChangeAt = 0;
        bool idle = false;
        bool timedOut = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            long signal = await OnUiAsync(() =>
            {
                TerminalRef entry = FindTerminalOnUi(baseline.TerminalId, baseline.Tab);
                if (entry == null)
                {
                    throw new McpToolArgumentException("The terminal tab was closed while wait_for_idle was waiting.");
                }
                return GetSignalOnUi(entry);
            }).ConfigureAwait(false);
            long now = stopwatch.ElapsedMilliseconds;
            if (signal != lastSignal)
            {
                lastSignal = signal;
                lastChangeAt = now;
            }
            if (now - lastChangeAt >= idleMs)
            {
                idle = true;
                break;
            }
            if (now >= timeoutMs)
            {
                timedOut = true;
                break;
            }
        }
        long waited = stopwatch.ElapsedMilliseconds;
        return await OnUiAsync(() =>
        {
            TerminalRef entry = FindTerminalOnUi(baseline.TerminalId, baseline.Tab);
            if (entry == null)
            {
                throw new McpToolArgumentException("The terminal tab was closed while wait_for_idle was waiting.");
            }
            JsonObject snapshot = BuildSnapshotOnUi(entry);
            snapshot["idle"] = idle;
            snapshot["timed_out"] = timedOut;
            snapshot["waited_ms"] = waited;
            return McpToolResult.Ok(snapshot);
        }).ConfigureAwait(false);
    }

    // Guarded command execution.

    private async Task<McpToolResult> RunCommandAsync(ActiveOperation operation, JsonObject arguments, CancellationToken cancellationToken)
    {
        string requestedId = McpToolArguments.OptionalString(arguments, "terminal_id", 128);
        string command = McpToolArguments.RequiredString(arguments, "command", McpCommandPolicy.MaxCommandLength);
        int timeoutMs = McpToolArguments.OptionalInt(arguments, "timeout_ms", 30000, 100, 300000);
        int idleMs = McpToolArguments.OptionalInt(arguments, "idle_ms", 0, 50, 10000);
        RunCommandStart start = await OnUiAsync(() => BeginRunCommandOnUi(operation, requestedId, command, idleMs, timeoutMs)).ConfigureAwait(false);
        Stopwatch stopwatch = Stopwatch.StartNew();
        long lastSignal = start.BaselineSignal;
        long lastChangeAt = 0;
        bool changed = false;
        bool timedOut = false;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(80, cancellationToken).ConfigureAwait(false);
                RunCommandPoll poll = await OnUiAsync(() => PollRunCommandOnUi(start)).ConfigureAwait(false);
                if (!poll.Exists)
                {
                    throw new McpToolArgumentException("The terminal tab was closed while run_command was running.");
                }
                long now = stopwatch.ElapsedMilliseconds;
                if (poll.Signal != lastSignal)
                {
                    lastSignal = poll.Signal;
                    changed = true;
                    lastChangeAt = now;
                }
                bool quiet = changed && now - lastChangeAt >= start.IdleMs;
                bool done = string.Equals(start.Kind, "smart_terminal", StringComparison.Ordinal)
                    ? poll.AtPrompt && quiet
                    : quiet;
                if (done)
                {
                    break;
                }
                if (now >= start.TimeoutMs)
                {
                    timedOut = true;
                    break;
                }
            }
            long waited = stopwatch.ElapsedMilliseconds;
            return await OnUiAsync(() => FinishRunCommandOnUi(start, timedOut, waited)).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await OnUiAsync(() =>
                {
                    ReleaseRunCommandOnUi(operation, start.Tab);
                    return true;
                }).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private RunCommandStart BeginRunCommandOnUi(ActiveOperation operation, string requestedId, string command, int idleMs, int timeoutMs)
    {
        TerminalRef entry = ResolveTerminalOnUi(requestedId);
        if (!McpCommandPolicy.TryValidate(entry.Kind, command, out string error))
        {
            throw new McpToolArgumentException(error);
        }
        if (entry.Session == null || entry.Session.IsInactive || entry.Session.Session == null)
        {
            throw new McpToolArgumentException("The SSH connection of this terminal is not active.");
        }
        bool atPrompt = false;
        bool alternateScreen = false;
        bool mouseReporting = false;
        if (entry.Terminal is WpfSmartTerminal smart)
        {
            atPrompt = smart.IsAtPrompt;
        }
        else
        {
            alternateScreen = entry.Terminal.Model.ActiveBufferIndex != 0;
            mouseReporting = entry.Terminal.Model.MouseMode != MouseReportingMode.Off;
        }
        if (!McpCommandPolicy.TryValidateState(entry.Kind, atPrompt, alternateScreen, mouseReporting, out error))
        {
            throw new McpToolArgumentException(error);
        }
        lock (_gate)
        {
            if (_busyCommands.Contains(entry.Tab))
            {
                throw new McpToolArgumentException("Another run_command is already active on this terminal.");
            }
            _busyCommands.Add(entry.Tab);
        }
        entry.Terminal.View.FlushOutput();
        RunCommandStart start = new RunCommandStart
        {
            TerminalId = entry.Id,
            Command = command,
            Kind = entry.Kind,
            Tab = entry.Tab,
            TimeoutMs = timeoutMs,
            IdleMs = idleMs > 0 ? idleMs : (entry.Kind == "smart_terminal" ? 300 : 800)
        };
        operation.Tab = entry.Tab;
        operation.RunningCommand = true;
        try
        {
            if (entry.Terminal is WpfSmartTerminal smartTerminal)
            {
                start.OutputStartLine = smartTerminal.Model.Document.LineCount;
                start.BaselineSignal = smartTerminal.Model.Version;
                if (!smartTerminal.Submit(command))
                {
                    throw new McpToolArgumentException("The Smart Terminal is busy and did not accept the command.");
                }
            }
            else
            {
                start.BeforeText = entry.Terminal.DocumentText;
                start.BaselineSignal = entry.Terminal.Model.Version;
                entry.Terminal.TypeText(command);
                if (!entry.Terminal.SendAutomationKeyToProgram(VirtualKey.Return, false, false, false))
                {
                    throw new McpToolArgumentException("The terminal could not send Enter for the command.");
                }
            }
        }
        catch
        {
            ReleaseRunCommandOnUi(operation, entry.Tab);
            throw;
        }
        return start;
    }

    private RunCommandPoll PollRunCommandOnUi(RunCommandStart start)
    {
        TerminalRef entry = FindTerminalOnUi(start.TerminalId, start.Tab);
        if (entry == null)
        {
            return new RunCommandPoll { Exists = false };
        }
        entry.Terminal.View.FlushOutput();
        return new RunCommandPoll
        {
            Exists = true,
            Signal = GetSignalOnUi(entry),
            AtPrompt = entry.Terminal is WpfSmartTerminal smart && smart.IsAtPrompt
        };
    }

    private McpToolResult FinishRunCommandOnUi(RunCommandStart start, bool timedOut, long waited)
    {
        TerminalRef entry = FindTerminalOnUi(start.TerminalId, start.Tab);
        if (entry == null)
        {
            throw new McpToolArgumentException("The terminal tab was closed while run_command was running.");
        }
        entry.Terminal.View.FlushOutput();
        JsonObject result = new JsonObject
        {
            ["terminal_id"] = start.TerminalId,
            ["kind"] = start.Kind,
            ["command"] = start.Command,
            ["timed_out"] = timedOut,
            ["waited_ms"] = waited
        };
        if (entry.Terminal is WpfSmartTerminal smart)
        {
            bool atPrompt = smart.IsAtPrompt;
            int endLine = atPrompt && smart.PromptStartLine >= 0 ? smart.PromptStartLine : smart.Model.Document.LineCount;
            int startLine = Math.Min(start.OutputStartLine, endLine);
            result["output"] = CollectLines(smart.Model, startLine, endLine);
            result["at_prompt"] = atPrompt;
            if (atPrompt)
            {
                result["failed"] = smart.LastCommandFailed;
            }
        }
        else
        {
            string after = entry.Terminal.DocumentText ?? "";
            result["output"] = AppendedText(start.BeforeText, after);
        }
        return McpToolResult.Ok(result);
    }

    private void ReleaseRunCommandOnUi(ActiveOperation operation, ITabContext tab)
    {
        operation.RunningCommand = false;
        lock (_gate)
        {
            _busyCommands.Remove(tab);
        }
    }

    private void InterruptCommandOnUi(ITabContext tab)
    {
        TerminalRef entry = EnumerateOnUi().FirstOrDefault((TerminalRef candidate) => ReferenceEquals(candidate.Tab, tab));
        if (entry == null)
        {
            return;
        }
        if (entry.Terminal is WpfSmartTerminal smart)
        {
            if (!smart.IsAtPrompt)
            {
                smart.SendAutomationKeyToProgram(VirtualKey.C, false, true, false);
            }
        }
        else
        {
            entry.Terminal.SendAutomationKeyToProgram(VirtualKey.C, false, true, false);
        }
    }

    // Snapshot, text and signal helpers.

    private JsonObject BuildTerminalInfoOnUi(TerminalRef entry)
    {
        JsonObject info = new JsonObject
        {
            ["terminal_id"] = entry.Id,
            ["kind"] = entry.Kind,
            ["title"] = entry.Tab.Title ?? "",
            ["tab_title"] = entry.Tab.Title ?? "",
            ["session_title"] = entry.Session.Title ?? "",
            ["program_title"] = entry.Terminal.Title ?? "",
            ["active"] = ReferenceEquals(entry.Session, _controller.ActiveSession) && ReferenceEquals(entry.Tab, _controller.ActiveSession?.ActiveTab),
            ["session_active"] = ReferenceEquals(entry.Session, _controller.ActiveSession),
            ["inactive"] = entry.Session.IsInactive,
            ["columns"] = entry.Terminal.GridSize.X,
            ["rows"] = entry.Terminal.GridSize.Y,
            ["cursor"] = new JsonObject
            {
                ["column"] = entry.Terminal.CursorCell.X,
                ["row"] = entry.Terminal.CursorCell.Y,
                ["document_line"] = entry.Terminal.Model.CursorDocumentLine
            }
        };
        if (entry.Device != null)
        {
            info["connection_type"] = GetConnectionType(entry.Device.Settings);
            info["connection_state"] = entry.Device.ConnectionState.ToString();
            info["status_text"] = entry.Device.StatusText ?? "";
            info["mode"] = entry.Device.HexMode ? "hex" : "text";
            info["has_input_line"] = entry.Device.TextTerminal.HasInputLine;
            info["input_line"] = entry.Device.TextTerminal.CurrentInputText ?? "";
            info["prompt"] = entry.Device.TextTerminal.CurrentPrompt ?? "";
        }
        else if (entry.Terminal is WpfSmartTerminal smart)
        {
            info["at_prompt"] = smart.IsAtPrompt;
            info["directory"] = smart.CurrentDirectory ?? "";
            info["input_line"] = smart.CurrentInputText ?? "";
        }
        else
        {
            info["directory"] = entry.Terminal.ReportedDirectory ?? "";
        }
        return info;
    }

    private JsonObject BuildSnapshotOnUi(TerminalRef entry)
    {
        if (entry.Device != null && entry.Device.HexMode)
        {
            JsonObject hexResult = BuildTerminalInfoOnUi(entry);
            string[] hexLines = SplitLines(entry.Device.HexViewText);
            int rows = Math.Max(1, entry.Terminal.GridSize.Y);
            int start = Math.Max(0, hexLines.Length - rows);
            JsonArray hex = new JsonArray();
            for (int index = start; index < hexLines.Length; index++)
            {
                hex.Add(hexLines[index]);
            }
            hexResult["hex_total_lines"] = hexLines.Length;
            hexResult["hex_lines"] = hex;
            return hexResult;
        }
        entry.Terminal.View.FlushOutput();
        JsonObject snapshot = BuildTerminalInfoOnUi(entry);
        snapshot["screen_lines"] = ScreenLinesOnUi(entry.Terminal);
        return snapshot;
    }

    private static JsonArray ScreenLinesOnUi(WpfTerminal terminal)
    {
        TerminalDisplayModel model = terminal.Model;
        JsonArray lines = new JsonArray();
        int top = model.ScreenTopLine;
        for (int row = 0; row < model.Rows; row++)
        {
            lines.Add(GetDocumentLineText(model, top + row));
        }
        return lines;
    }

    private static string GetDocumentLineText(TerminalDisplayModel model, int line)
    {
        if (line < 0 || line >= model.Document.LineCount)
        {
            return "";
        }
        string raw = model.Document.GetLineText(line) ?? "";
        if (raw.Length == 0)
        {
            return "";
        }
        string text = model.GetText(new TextDocument.TextPosition(0, line), new TextDocument.TextPosition(raw.Length, line), _ => "");
        return text.TrimEnd();
    }

    private static string CollectLines(TerminalDisplayModel model, int startLine, int endLine)
    {
        List<string> lines = new List<string>();
        int from = Math.Max(0, startLine);
        int to = Math.Min(endLine, model.Document.LineCount);
        for (int line = from; line < to; line++)
        {
            lines.Add(GetDocumentLineText(model, line));
        }
        while (lines.Count > 0 && lines[lines.Count - 1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }
        return string.Join("\n", lines);
    }

    private static string AppendedText(string beforeText, string afterText)
    {
        beforeText = beforeText ?? "";
        afterText = afterText ?? "";
        int common = 0;
        int max = Math.Min(beforeText.Length, afterText.Length);
        while (common < max && beforeText[common] == afterText[common])
        {
            common++;
        }
        string added = afterText.Substring(common);
        return added.Replace("\r\n", "\n").TrimEnd();
    }

    private static string GetFullTextOnUi(TerminalRef entry)
    {
        if (entry.Device != null && entry.Device.HexMode)
        {
            return entry.Device.HexViewText ?? "";
        }
        entry.Terminal.View.FlushOutput();
        return entry.Terminal.DocumentText ?? "";
    }

    private static long GetSignalOnUi(TerminalRef entry)
    {
        if (entry.Device != null && entry.Device.HexMode)
        {
            return (long)(entry.Device.HexViewText?.Length ?? 0);
        }
        entry.Terminal.View.FlushOutput();
        return entry.Terminal.Model.Version;
    }

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<string>();
        }
        return text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    }

    private static string GetConnectionType(DeviceTerminalSettings settings)
    {
        DeviceTerminalSettings.ConnectionSettings connection = settings?.Connection;
        switch (connection)
        {
            case DeviceTerminalSettings.ConnectionSettings.Serial:
                return "serial";
            case DeviceTerminalSettings.ConnectionSettings.Telnet:
                return "telnet";
            case DeviceTerminalSettings.ConnectionSettings.Tcp:
                return "tcp";
            case DeviceTerminalSettings.ConnectionSettings.Netconsole:
                return "netconsole";
            case DeviceTerminalSettings.ConnectionSettings.LocalConsole:
                return "local_console";
            default:
                return "device";
        }
    }
}
