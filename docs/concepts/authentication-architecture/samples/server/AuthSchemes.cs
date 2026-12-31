namespace AuthArchitecture;

public static class AuthSchemes
{
    /// <summary>JWT bearer scheme for the existing REST API.</summary>
    public const string Api = "Api";

    /// <summary>JWT bearer scheme for tokens issued to MCP clients.</summary>
    public const string Mcp = "McpBearer";
}

public static class AuthPolicies
{
    public const string Mcp = "Mcp";
}
