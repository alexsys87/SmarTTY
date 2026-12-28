using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace SmarTTY.Mcp;

/// <summary>
/// One MCP JSON-RPC session (one connection of the bridge): initialize, tools/list, tools/call, ping, and cancellation of
/// active requests through notifications/cancelled. The host executes the tools; this class only speaks the protocol.
/// </summary>
public sealed class McpSession : IDisposable
{
    private static readonly string[] _supportedProtocolVersions = { "2024-11-05", "2025-03-26", "2025-06-18" };

    private readonly IMcpToolHost _host;

    private readonly object _lock = new object();

    private readonly Dictionary<string, CancellationTokenSource> _active = new Dictionary<string, CancellationTokenSource>();

    public McpSession(IMcpToolHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public int ActiveRequestCount
    {
        get
        {
            lock (_lock)
            {
                return _active.Count;
            }
        }
    }

    /// <summary>Handles one newline-delimited JSON message of the bridge.</summary>
    public async Task HandleTextAsync(string text, Func<JsonObject, Task> respond, CancellationToken connectionToken)
    {
        JsonNode message;
        try
        {
            message = JsonNode.Parse(text ?? "", null, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            await SafeRespondAsync(respond, McpProtocol.ErrorResponse(null, McpProtocol.ErrorParse, "Parse error: invalid JSON")).ConfigureAwait(false);
            return;
        }
        catch (ArgumentException)
        {
            await SafeRespondAsync(respond, McpProtocol.ErrorResponse(null, McpProtocol.ErrorParse, "Parse error: invalid JSON")).ConfigureAwait(false);
            return;
        }
        if (message is not JsonObject request)
        {
            await SafeRespondAsync(respond, McpProtocol.ErrorResponse(null, McpProtocol.ErrorInvalidRequest, "Invalid Request: a single JSON object is expected")).ConfigureAwait(false);
            return;
        }
        await HandleMessageAsync(request, respond, connectionToken).ConfigureAwait(false);
    }

    public async Task HandleMessageAsync(JsonObject message, Func<JsonObject, Task> respond, CancellationToken connectionToken)
    {
        if (message == null)
        {
            await SafeRespondAsync(respond, McpProtocol.ErrorResponse(null, McpProtocol.ErrorInvalidRequest, "Invalid Request")).ConfigureAwait(false);
            return;
        }
        bool hasId = message.ContainsKey("id");
        JsonNode id = null;
        if (hasId)
        {
            id = message["id"];
            if (id != null && id.GetValueKind() != JsonValueKind.String && id.GetValueKind() != JsonValueKind.Number)
            {
                await SafeRespondAsync(respond, McpProtocol.ErrorResponse(null, McpProtocol.ErrorInvalidRequest, "Invalid Request: id must be a string, a number or null")).ConfigureAwait(false);
                return;
            }
        }
        string version = ReadString(message, "jsonrpc");
        string method = ReadString(message, "method");
        if (version != "2.0" || string.IsNullOrEmpty(method))
        {
            await SafeRespondAsync(respond, McpProtocol.ErrorResponse(hasId ? id : null, McpProtocol.ErrorInvalidRequest, "Invalid Request")).ConfigureAwait(false);
            return;
        }
        if (!hasId)
        {
            HandleNotification(method, message);
            return;
        }

        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
        string key = McpProtocol.IdKey(id);
        lock (_lock)
        {
            if (_active.TryGetValue(key, out CancellationTokenSource previous))
            {
                try
                {
                    previous.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            _active[key] = cts;
        }
        try
        {
            JsonObject response;
            try
            {
                JsonObject result = await ProcessRequestAsync(method, message, cts.Token).ConfigureAwait(false);
                response = McpProtocol.ResultResponse(id, result);
            }
            catch (OperationCanceledException)
            {
                response = McpProtocol.ErrorResponse(id, McpProtocol.ErrorCancelled, "Request cancelled");
            }
            catch (McpRequestException exception)
            {
                response = McpProtocol.ErrorResponse(id, exception.Code, exception.Message);
            }
            catch (Exception exception)
            {
                response = McpProtocol.ErrorResponse(id, McpProtocol.ErrorInternal, "Internal error: " + exception.Message);
            }
            await SafeRespondAsync(respond, response).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                if (_active.TryGetValue(key, out CancellationTokenSource current) && ReferenceEquals(current, cts))
                {
                    _active.Remove(key);
                }
            }
            cts.Dispose();
        }
    }

    /// <summary>Cancels the request with this id if it is still active.</summary>
    public void CancelRequest(JsonNode requestId)
    {
        string key = McpProtocol.IdKey(requestId);
        CancellationTokenSource cts = null;
        lock (_lock)
        {
            _active.TryGetValue(key, out cts);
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
    }

    /// <summary>Cancels every request of this session (revoked access, stopped server or closed connection).</summary>
    public void CancelAll()
    {
        List<CancellationTokenSource> sources = new List<CancellationTokenSource>();
        lock (_lock)
        {
            sources.AddRange(_active.Values);
        }
        foreach (CancellationTokenSource cts in sources)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void Dispose()
    {
        CancelAll();
    }

    private void HandleNotification(string method, JsonObject message)
    {
        if (method != "notifications/cancelled")
        {
            return;
        }
        if (message["params"] is JsonObject parameters && parameters.TryGetPropertyValue("requestId", out JsonNode requestId))
        {
            CancelRequest(requestId);
        }
    }

    private async Task<JsonObject> ProcessRequestAsync(string method, JsonObject message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (method)
        {
            case "initialize":
                return Initialize(message);
            case "ping":
                return new JsonObject();
            case "tools/list":
                return new JsonObject { ["tools"] = McpToolCatalog.CreateTools() };
            case "tools/call":
                return await CallToolAsync(message, cancellationToken).ConfigureAwait(false);
            default:
                throw new McpRequestException(McpProtocol.ErrorMethodNotFound, "Method not found: " + method);
        }
    }

    private static JsonObject Initialize(JsonObject message)
    {
        string requestedVersion = null;
        if (message["params"] is JsonObject parameters)
        {
            requestedVersion = ReadString(parameters, "protocolVersion");
        }
        string chosenVersion = McpProtocol.DefaultProtocolVersion;
        if (!string.IsNullOrEmpty(requestedVersion))
        {
            foreach (string supported in _supportedProtocolVersions)
            {
                if (string.Equals(supported, requestedVersion, StringComparison.Ordinal))
                {
                    chosenVersion = supported;
                    break;
                }
            }
        }
        return new JsonObject
        {
            ["protocolVersion"] = chosenVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject
                {
                    ["listChanged"] = false
                }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = McpProtocol.ServerName,
                ["version"] = McpProtocol.ServerVersion
            },
            ["instructions"] = "SmarTTY terminal automation. Use list_terminals to find terminal_id values, get_terminal_snapshot or get_scrollback to read them, send_text/send_key to type visibly into a terminal, wait_for_output/wait_for_idle to follow output, and run_command for a guarded single-line command in an SSH terminal tab."
        };
    }

    private async Task<JsonObject> CallToolAsync(JsonObject message, CancellationToken cancellationToken)
    {
        JsonObject parameters = message["params"] as JsonObject;
        if (parameters == null)
        {
            throw new McpRequestException(McpProtocol.ErrorInvalidParams, "Invalid params: tools/call expects a params object");
        }
        string name = ReadString(parameters, "name");
        if (string.IsNullOrEmpty(name))
        {
            throw new McpRequestException(McpProtocol.ErrorInvalidParams, "Invalid params: tools/call requires a tool name");
        }
        if (!McpToolCatalog.IsKnownTool(name))
        {
            throw new McpRequestException(McpProtocol.ErrorInvalidParams, "Unknown tool: " + name);
        }
        JsonNode argumentsNode = null;
        if (parameters.TryGetPropertyValue("arguments", out JsonNode node) && node != null)
        {
            argumentsNode = node;
        }
        JsonObject arguments;
        if (argumentsNode == null)
        {
            arguments = new JsonObject();
        }
        else if (argumentsNode is JsonObject argumentsObject)
        {
            arguments = argumentsObject;
        }
        else
        {
            throw new McpRequestException(McpProtocol.ErrorInvalidParams, "Invalid params: arguments must be an object");
        }
        McpToolResult result;
        try
        {
            result = await _host.CallAsync(name, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (McpToolArgumentException exception)
        {
            result = McpToolResult.Error(exception.Message);
        }
        if (result == null)
        {
            result = McpToolResult.Error("The tool returned no result.");
        }
        return result.ToProtocolResult();
    }

    private static string ReadString(JsonObject node, string name)
    {
        if (node.TryGetPropertyValue(name, out JsonNode value) && value is JsonValue jsonValue && jsonValue.TryGetValue(out string text))
        {
            return text;
        }
        return null;
    }

    private static async Task SafeRespondAsync(Func<JsonObject, Task> respond, JsonObject response)
    {
        if (respond == null)
        {
            return;
        }
        try
        {
            await respond(response).ConfigureAwait(false);
        }
        catch
        {
            // The connection may have gone away while the request was running.
        }
    }
}
