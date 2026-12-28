namespace VisualTTY;

/// <summary>
/// Settings of the local MCP server that lets an AI agent on this computer inspect and control the terminals of SmarTTY.
/// It is off unless the user turns it on in the settings window; an older settings file without this element keeps it off.
/// </summary>
public class McpServerSettings
{
    /// <summary>Whether AI agents may connect to this SmarTTY window through the current-user-only named pipe.</summary>
    public bool Enabled { get; set; }
}
