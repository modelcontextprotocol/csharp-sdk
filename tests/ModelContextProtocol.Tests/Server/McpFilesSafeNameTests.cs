using ModelContextProtocol.Extensions.Files;

#pragma warning disable MCPEXP006

namespace ModelContextProtocol.Tests.Server;

/// <summary><see cref="McpToolFiles.GetSafeName"/> reduces a client-asserted file name to a safe base name.</summary>
public sealed class McpFilesSafeNameTests
{
    [Theory]
    [InlineData(null, "file")]
    [InlineData("", "file")]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\a\\secret.txt", "secret.txt")]
    [InlineData("..", "file")]
    [InlineData(" .hidden. ", "hidden")]
    [InlineData("a\u0000b\r\nc.txt", "abc.txt")]
    [InlineData("in\u202Egnp.exe", "ingnp.exe")]
    [InlineData("what?<x>.txt", "whatx.txt")]
    [InlineData("CON", "_CON")]
    [InlineData("com1.txt", "_com1.txt")]
    public void GetSafeName_ReducesTheNameToASafeBaseName(string? name, string expected)
    {
        Assert.Equal(expected, McpToolFiles.GetSafeName(new FileInput { Id = "f", Name = name, MimeType = "text/plain", Size = 0 }));
    }

    [Fact]
    public void GetSafeName_LimitsTheLength_KeepingTheExtension()
    {
        var name = McpToolFiles.GetSafeName(new FileInput { Id = "f", Name = new string('a', 400) + ".pdf", MimeType = "application/pdf", Size = 0 });

        Assert.Equal(255, name.Length);
        Assert.EndsWith(".pdf", name);
    }
}
