using System;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace SmarTTY.Mcp;

/// <summary>Constants, JSON helpers and result types shared by the MCP bridge, the named-pipe server and the tool host.</summary>
public static class McpProtocol
{
    /// <summary>The name of the current-user-only Windows named pipe between the GUI and <c>SmarTTY.exe --mcp-bridge</c>.</summary>
    public const string PipeName = "SmarTTY.Mcp.v1";

    public const int MaxFrameLength = 16 * 1024 * 1024;

    public const string ServerName = "SmarTTY";

    public const string ServerVersion = "1.0.0";

    public const string DefaultProtocolVersion = "2024-11-05";

    public const int ErrorParse = -32700;

    public const int ErrorInvalidRequest = -32600;

    public const int ErrorMethodNotFound = -32601;

    public const int ErrorInvalidParams = -32602;

    public const int ErrorInternal = -32603;

    public const int ErrorCancelled = -32800;

    /// <summary>The GUI is not running, the feature is turned off, or the user stopped AI access.</summary>
    public const int ErrorUnavailable = -32001;

    public const string UnavailableMessage = "SmarTTY is not running, or AI agent access (MCP) is turned off or was stopped. Start SmarTTY, enable AI agent access in Settings, and try again.";

    /// <summary>Serializer options for wire messages (readable UTF-8, no HTML escaping).</summary>
    public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public static string IdKey(JsonNode id)
    {
        return id == null ? "null" : id.ToJsonString();
    }

    public static JsonObject ResultResponse(JsonNode id, JsonObject result)
    {
        JsonObject response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id == null ? null : id.DeepClone(),
            ["result"] = result ?? new JsonObject()
        };
        return response;
    }

    public static JsonObject ErrorResponse(JsonNode id, int code, string message)
    {
        JsonObject response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id == null ? null : id.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message ?? ""
            }
        };
        return response;
    }

    public static string Serialize(JsonNode node)
    {
        return node == null ? "null" : node.ToJsonString(JsonOptions);
    }
}

/// <summary>A JSON-RPC error that the request handler knows how to report as a protocol error.</summary>
public sealed class McpRequestException : Exception
{
    public int Code { get; }

    public McpRequestException(int code, string message)
        : base(message)
    {
        Code = code;
    }
}

/// <summary>What a tool call gives back: an optional text body and an optional structured JSON value.</summary>
public sealed class McpToolResult
{
    public bool IsError { get; set; }

    public string Text { get; set; }

    public JsonObject StructuredContent { get; set; }

    public static McpToolResult Ok(JsonObject structuredContent, string text = null)
    {
        return new McpToolResult
        {
            IsError = false,
            Text = text,
            StructuredContent = structuredContent ?? new JsonObject()
        };
    }

    public static McpToolResult Error(string message, JsonObject structuredContent = null)
    {
        if (structuredContent == null)
        {
            structuredContent = new JsonObject { ["error"] = message ?? "" };
        }
        return new McpToolResult
        {
            IsError = true,
            Text = message ?? "Error",
            StructuredContent = structuredContent
        };
    }

    public JsonObject ToProtocolResult()
    {
        string text = Text;
        if (text == null)
        {
            text = StructuredContent == null ? "" : McpProtocol.Serialize(StructuredContent);
        }
        JsonArray content = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            }
        };
        JsonObject result = new JsonObject
        {
            ["content"] = content,
            ["isError"] = IsError
        };
        if (StructuredContent != null)
        {
            result["structuredContent"] = StructuredContent.DeepClone();
        }
        return result;
    }
}

/// <summary>The terminal automation behind the MCP tools (implemented by the GUI and faked by tests).</summary>
public interface IMcpToolHost
{
    Task<McpToolResult> CallAsync(string name, JsonObject arguments, CancellationToken cancellationToken);
}
