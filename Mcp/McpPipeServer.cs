using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace SmarTTY.Mcp;

/// <summary>
/// The GUI side of the local MCP transport: a Windows named pipe restricted to the current user (<see cref="PipeOptions.CurrentUserOnly"/>).
/// Each client connection (the stdio bridge) speaks length-prefixed JSON frames and gets its own <see cref="McpSession"/>.
/// Stopping the server disconnects every client and cancels every active request.
/// </summary>
public sealed class McpPipeServer : IDisposable
{
    private sealed class Connection
    {
        public NamedPipeServerStream Stream;
        public CancellationTokenSource Cts;
        public McpSession Session;
        public volatile bool Closed;
    }

    private readonly string _pipeName;

    private readonly object _gate = new object();

    private readonly List<Connection> _connections = new List<Connection>();

    private CancellationTokenSource _cts;

    private NamedPipeServerStream _listening;

    private volatile bool _running;

    private volatile string _faultMessage;

    private int _connectionCount;

    public McpPipeServer(string pipeName = McpProtocol.PipeName)
    {
        if (string.IsNullOrEmpty(pipeName))
        {
            throw new ArgumentException("The pipe name must not be empty.", nameof(pipeName));
        }
        _pipeName = pipeName;
    }

    public string PipeName => _pipeName;

    public bool IsRunning => _running;

    public string FaultMessage => _faultMessage;

    public int ConnectionCount => Volatile.Read(ref _connectionCount);

    /// <summary>The server started, stopped, failed to start or a bridge connected or disconnected.</summary>
    public event Action StatusChanged;

    public void Start(IMcpToolHost host)
    {
        if (host == null)
        {
            throw new ArgumentNullException(nameof(host));
        }
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_running)
            {
                return;
            }
            _faultMessage = null;
            _running = true;
            cts = new CancellationTokenSource();
            _cts = cts;
        }
        RaiseStatusChanged();
        _ = Task.Run(() => AcceptLoopAsync(host, cts.Token));
    }

    /// <summary>Stops accepting bridges, cancels every active request and closes the open connections.</summary>
    public void Stop()
    {
        CancellationTokenSource cts;
        NamedPipeServerStream listening;
        Connection[] connections;
        bool wasRunning;
        lock (_gate)
        {
            wasRunning = _running || _connections.Count > 0 || _listening != null || _cts != null;
            _running = false;
            cts = _cts;
            _cts = null;
            listening = _listening;
            _listening = null;
            connections = _connections.ToArray();
            _connections.Clear();
        }
        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        if (listening != null)
        {
            try
            {
                listening.Dispose();
            }
            catch
            {
            }
        }
        foreach (Connection connection in connections)
        {
            connection.Closed = true;
            try
            {
                connection.Session?.CancelAll();
            }
            catch
            {
            }
            try
            {
                connection.Cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            try
            {
                connection.Stream?.Dispose();
            }
            catch
            {
            }
        }
        if (wasRunning)
        {
            RaiseStatusChanged();
        }
    }

    public void Dispose()
    {
        Stop();
    }

    private NamedPipeServerStream CreateServerStream()
    {
        return new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    private async Task AcceptLoopAsync(IMcpToolHost host, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream server = null;
            try
            {
                server = CreateServerStream();
                lock (_gate)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        server.Dispose();
                        break;
                    }
                    _listening = server;
                }
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                server?.Dispose();
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                SetFault("The MCP named pipe was closed unexpectedly.");
                break;
            }
            catch (Exception exception)
            {
                server?.Dispose();
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                SetFault("The MCP named pipe could not be started (" + exception.Message + "). Is another SmarTTY window already serving AI agents?");
                break;
            }

            Connection connection = new Connection
            {
                Stream = server
            };
            lock (_gate)
            {
                if (ReferenceEquals(_listening, server))
                {
                    _listening = null;
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    server.Dispose();
                    break;
                }
                _connections.Add(connection);
            }
            Interlocked.Increment(ref _connectionCount);
            RaiseStatusChanged();
            _ = Task.Run(() => HandleConnectionAsync(connection, host, cancellationToken));
        }
    }

    private async Task HandleConnectionAsync(Connection connection, IMcpToolHost host, CancellationToken serverToken)
    {
        McpSession session = new McpSession(host);
        CancellationTokenSource connectionCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        connection.Cts = connectionCts;
        connection.Session = session;
        SemaphoreSlim writeLock = new SemaphoreSlim(1, 1);
        CancellationToken cancellationToken = connectionCts.Token;

        async Task SendAsync(JsonObject response)
        {
            if (connection.Closed)
            {
                return;
            }
            string json = McpProtocol.Serialize(response);
            try
            {
                await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await McpFraming.WriteFrameAsync(connection.Stream, json, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    writeLock.Release();
                }
            }
            catch
            {
                // The bridge went away; the read loop cleans the connection up.
            }
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                byte[] frame;
                try
                {
                    frame = await McpFraming.ReadFrameAsync(connection.Stream, McpProtocol.MaxFrameLength, cancellationToken).ConfigureAwait(false);
                }
                catch (EndOfStreamException)
                {
                    break;
                }
                catch (InvalidDataException)
                {
                    await SendAsync(McpProtocol.ErrorResponse(null, McpProtocol.ErrorParse, "Parse error: invalid frame length")).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (IOException)
                {
                    break;
                }
                if (frame == null)
                {
                    break;
                }
                string text = Encoding.UTF8.GetString(frame);
                // The request runs in its own task while the read loop keeps listening for notifications/cancelled.
                _ = session.HandleTextAsync(text, SendAsync, cancellationToken);
            }
        }
        finally
        {
            connection.Closed = true;
            try
            {
                session.CancelAll();
            }
            catch
            {
            }
            session.Dispose();
            try
            {
                connectionCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            lock (_gate)
            {
                _connections.Remove(connection);
            }
            Interlocked.Decrement(ref _connectionCount);
            try
            {
                connection.Stream.Dispose();
            }
            catch
            {
            }
            RaiseStatusChanged();
        }
    }

    private void SetFault(string message)
    {
        lock (_gate)
        {
            _faultMessage = message;
            _running = false;
            _listening = null;
        }
        RaiseStatusChanged();
    }

    private void RaiseStatusChanged()
    {
        try
        {
            StatusChanged?.Invoke();
        }
        catch
        {
        }
    }
}
