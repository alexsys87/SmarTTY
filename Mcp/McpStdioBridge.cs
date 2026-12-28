using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace SmarTTY.Mcp;

/// <summary>
/// The stdio side of the MCP bridge (<c>SmarTTY.exe --mcp-bridge</c>): reads newline-delimited JSON-RPC from stdin, forwards each
/// message as a length-prefixed frame over the current-user named pipe of the running GUI and writes responses back line by line.
/// When the GUI is not running or AI access is disabled, requests receive a clear JSON-RPC error instead of hanging.
/// </summary>
public static class McpStdioBridge
{
    public static Task<int> RunAsync(Stream input, Stream output, string pipeName = null, CancellationToken cancellationToken = default)
    {
        string name = string.IsNullOrEmpty(pipeName) ? McpProtocol.PipeName : pipeName;
        return RunAsync(input, output, token => ConnectAsync(name, token), cancellationToken);
    }

    public static async Task<int> RunAsync(Stream input, Stream output, Func<CancellationToken, Task<Stream>> connect, CancellationToken cancellationToken = default)
    {
        if (input == null)
        {
            throw new ArgumentNullException(nameof(input));
        }
        if (output == null)
        {
            throw new ArgumentNullException(nameof(output));
        }
        if (connect == null)
        {
            throw new ArgumentNullException(nameof(connect));
        }
        StreamReader reader = new StreamReader(input, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        StreamWriter writer = new StreamWriter(output, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };
        using BridgeState state = new BridgeState(connect, writer, cancellationToken);
        try
        {
            while (!state.IsClosing)
            {
                string line = await reader.ReadLineAsync(state.Token).ConfigureAwait(false);
                if (line == null)
                {
                    break;
                }
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                await state.ForwardAsync(line).ConfigureAwait(false);
            }
            if (!cancellationToken.IsCancellationRequested)
            {
                // Let requests that were already sent finish and reach stdout before the bridge closes the pipe.
                await state.WaitForPendingAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            await state.CloseAsync().ConfigureAwait(false);
        }
        return 0;
    }

    private static async Task<Stream> ConnectAsync(string pipeName, CancellationToken cancellationToken)
    {
        NamedPipeClientStream client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await client.ConnectAsync(700, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private sealed class BridgeState : IDisposable
    {
        private readonly Func<CancellationToken, Task<Stream>> _connect;

        private readonly StreamWriter _writer;

        private readonly CancellationTokenSource _cts;

        private readonly SemaphoreSlim _stdoutLock = new SemaphoreSlim(1, 1);

        private readonly SemaphoreSlim _pipeWriteLock = new SemaphoreSlim(1, 1);

        private readonly object _gate = new object();

        private readonly Dictionary<string, JsonNode> _pending = new Dictionary<string, JsonNode>();

        private Stream _pipe;

        private CancellationTokenSource _pipeReadCts;

        private Task _readerTask;

        private long _lastConnectFailure;

        private volatile bool _closing;

        public BridgeState(Func<CancellationToken, Task<Stream>> connect, StreamWriter writer, CancellationToken cancellationToken)
        {
            _connect = connect;
            _writer = writer;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        public bool IsClosing => _closing;

        public CancellationToken Token => _cts.Token;

        public async Task ForwardAsync(string line)
        {
            bool parseOk = true;
            JsonObject request = null;
            try
            {
                request = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                parseOk = false;
            }
            catch (ArgumentException)
            {
                parseOk = false;
            }
            bool hasId = request != null && request.ContainsKey("id");
            JsonNode id = hasId ? request["id"] : null;

            Stream pipe = await EnsurePipeAsync(force: false).ConfigureAwait(false);
            if (pipe == null)
            {
                if (!parseOk)
                {
                    await WriteLineAsync(McpProtocol.Serialize(McpProtocol.ErrorResponse(null, McpProtocol.ErrorParse, "Parse error: invalid JSON")), CancellationToken.None).ConfigureAwait(false);
                }
                else if (hasId)
                {
                    await WriteErrorAsync(id, McpProtocol.ErrorUnavailable, McpProtocol.UnavailableMessage).ConfigureAwait(false);
                }
                return;
            }

            string pendingKey = hasId ? McpProtocol.IdKey(id) : null;
            if (hasId)
            {
                AddPending(pendingKey, id);
            }
            bool sent = await TryWriteFrameAsync(pipe, line, pendingKey).ConfigureAwait(false);
            if (!sent)
            {
                if (hasId)
                {
                    RemovePending(pendingKey);
                }
                pipe = await EnsurePipeAsync(force: true).ConfigureAwait(false);
                if (pipe != null)
                {
                    if (hasId)
                    {
                        AddPending(pendingKey, id);
                    }
                    sent = await TryWriteFrameAsync(pipe, line, pendingKey).ConfigureAwait(false);
                    if (!sent && hasId)
                    {
                        RemovePending(pendingKey);
                    }
                }
            }
            if (!sent)
            {
                if (hasId)
                {
                    await WriteErrorAsync(id, McpProtocol.ErrorUnavailable, McpProtocol.UnavailableMessage).ConfigureAwait(false);
                }
                else if (!parseOk)
                {
                    await WriteLineAsync(McpProtocol.Serialize(McpProtocol.ErrorResponse(null, McpProtocol.ErrorParse, "Parse error: invalid JSON")), CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        public async Task WaitForPendingAsync(TimeSpan timeout)
        {
            long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            while (Environment.TickCount64 < deadline)
            {
                bool hasPending;
                lock (_gate)
                {
                    hasPending = _pending.Count > 0;
                }
                if (!hasPending)
                {
                    return;
                }
                await Task.Delay(20).ConfigureAwait(false);
            }
        }

        public async Task CloseAsync()
        {
            _closing = true;
            Stream pipe;
            CancellationTokenSource readCts;
            Task reader;
            lock (_gate)
            {
                pipe = _pipe;
                _pipe = null;
                readCts = _pipeReadCts;
                _pipeReadCts = null;
                reader = _readerTask;
                _readerTask = null;
                _pending.Clear();
            }
            try
            {
                _cts.Cancel();
            }
            catch
            {
            }
            try
            {
                readCts?.Cancel();
            }
            catch
            {
            }
            try
            {
                pipe?.Dispose();
            }
            catch
            {
            }
            if (reader != null)
            {
                try
                {
                    await Task.WhenAny(reader, Task.Delay(500)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            _cts.Dispose();
        }

        private async Task<Stream> EnsurePipeAsync(bool force)
        {
            lock (_gate)
            {
                if (_pipe != null)
                {
                    return _pipe;
                }
                if (!force && Environment.TickCount64 - _lastConnectFailure < 200)
                {
                    return null;
                }
            }
            try
            {
                Stream stream = await _connect(_cts.Token).ConfigureAwait(false);
                if (stream == null)
                {
                    throw new IOException("No connection stream.");
                }
                CancellationTokenSource readCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                lock (_gate)
                {
                    if (_closing)
                    {
                        stream.Dispose();
                        readCts.Dispose();
                        return null;
                    }
                    if (_pipe != null)
                    {
                        stream.Dispose();
                        readCts.Dispose();
                        return _pipe;
                    }
                    _pipe = stream;
                    _pipeReadCts = readCts;
                    _lastConnectFailure = 0;
                    _readerTask = Task.Run(() => ReadPipeLoopAsync(stream, readCts.Token));
                    return stream;
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch
            {
                lock (_gate)
                {
                    _lastConnectFailure = Environment.TickCount64;
                }
                return null;
            }
        }

        private async Task<bool> TryWriteFrameAsync(Stream pipe, string line, string pendingKey)
        {
            try
            {
                await _pipeWriteLock.WaitAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    lock (_gate)
                    {
                        if (!ReferenceEquals(_pipe, pipe))
                        {
                            return false;
                        }
                    }
                    await McpFraming.WriteFrameAsync(pipe, line, _cts.Token).ConfigureAwait(false);
                    return true;
                }
                finally
                {
                    _pipeWriteLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch
            {
                if (pendingKey != null)
                {
                    RemovePending(pendingKey);
                }
                await FailConnectionAsync(pipe, "The connection to SmarTTY was lost.").ConfigureAwait(false);
                return false;
            }
        }

        private async Task ReadPipeLoopAsync(Stream pipe, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested && !_closing)
                {
                    byte[] frame = await McpFraming.ReadFrameAsync(pipe, McpProtocol.MaxFrameLength, token).ConfigureAwait(false);
                    if (frame == null)
                    {
                        break;
                    }
                    string json = Encoding.UTF8.GetString(frame);
                    await WriteLineAsync(json, CancellationToken.None).ConfigureAwait(false);
                    RemovePendingForResponse(json);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (EndOfStreamException)
            {
            }
            catch (IOException)
            {
            }
            catch
            {
            }
            finally
            {
                if (!_closing)
                {
                    await FailConnectionAsync(pipe, "The connection to SmarTTY was closed.").ConfigureAwait(false);
                }
            }
        }

        private async Task FailConnectionAsync(Stream pipe, string message)
        {
            CancellationTokenSource readCts;
            List<JsonNode> pending = null;
            lock (_gate)
            {
                if (!ReferenceEquals(_pipe, pipe))
                {
                    return;
                }
                _pipe = null;
                readCts = _pipeReadCts;
                _pipeReadCts = null;
                _readerTask = null;
                if (!_closing && _pending.Count > 0)
                {
                    pending = new List<JsonNode>(_pending.Values);
                }
                _pending.Clear();
            }
            try
            {
                readCts?.Cancel();
            }
            catch
            {
            }
            try
            {
                readCts?.Dispose();
            }
            catch
            {
            }
            try
            {
                pipe.Dispose();
            }
            catch
            {
            }
            if (pending != null)
            {
                foreach (JsonNode id in pending)
                {
                    await WriteErrorAsync(id, McpProtocol.ErrorUnavailable, message).ConfigureAwait(false);
                }
            }
        }

        private void AddPending(string key, JsonNode id)
        {
            lock (_gate)
            {
                _pending[key] = id?.DeepClone();
            }
        }

        private void RemovePending(string key)
        {
            lock (_gate)
            {
                _pending.Remove(key);
            }
        }

        private void RemovePendingForResponse(string json)
        {
            try
            {
                if (JsonNode.Parse(json) is JsonObject response && response.TryGetPropertyValue("id", out JsonNode id))
                {
                    RemovePending(McpProtocol.IdKey(id));
                }
            }
            catch
            {
            }
        }

        private async Task WriteErrorAsync(JsonNode id, int code, string message)
        {
            try
            {
                JsonObject error = McpProtocol.ErrorResponse(id?.DeepClone(), code, message);
                await WriteLineAsync(McpProtocol.Serialize(error), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private async Task WriteLineAsync(string line, CancellationToken cancellationToken)
        {
            try
            {
                await _stdoutLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await _writer.WriteLineAsync(line).ConfigureAwait(false);
                    await _writer.FlushAsync().ConfigureAwait(false);
                }
                finally
                {
                    _stdoutLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (IOException)
            {
            }
        }
    }
}
