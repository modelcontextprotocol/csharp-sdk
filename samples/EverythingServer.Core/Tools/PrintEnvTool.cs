using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;

namespace EverythingServer.Core.Tools;

[McpServerToolType]
public class PrintEnvTool
{
    private static readonly JsonSerializerOptions options = new()
    {
        WriteIndented = true
    };

    // Only names are returned: values can hold secrets (tokens, connection strings, cloud credentials)
    // and any connected client can call this tool.
    [McpServerTool(Name = "printEnv"), Description("Lists the names of all environment variables (values are omitted), helpful for debugging MCP server configuration")]
    public static string PrintEnv() =>
        JsonSerializer.Serialize(Environment.GetEnvironmentVariables().Keys.Cast<string>().Order(), options);
}
