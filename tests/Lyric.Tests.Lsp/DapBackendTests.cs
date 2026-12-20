using System.Text;
using System.Text.Json.Nodes;
using Lyric.Lsp.Dap;

namespace Lyric.Tests.Lsp;

/// <summary>
/// Which DAP program the adapter runs, and what the editor is told where there is none: the program
/// <c>LYRIC_LLDB_DAP</c> names before the lldb the toolchain manages, that before any other; and an
/// answer in DAP's own error shape, with an id a client can recognise to offer the install — a
/// DAP session has no console to ask on.
/// </summary>
public class DapBackendTests
{
    [Fact]
    public void The_named_program_comes_before_the_managed_lldb()
    {
        var managed = Path.Combine(Path.GetTempPath(), $"lldb-dap-managed-{Guid.NewGuid():N}.exe");
        File.WriteAllText(managed, "");
        try
        {
            Assert.Equal("/mine/lldb-dap", new LldbBackend(managed, "/mine/lldb-dap").Locate());
            // not named: the managed one, without a look at the PATH
            Assert.Equal(managed, new LldbBackend(managed, "").Locate());
        }
        finally { File.Delete(managed); }
    }

    [Fact]
    public void A_managed_lldb_that_is_not_there_is_passed_over_for_the_system_search()
    {
        var gone = Path.Combine(Path.GetTempPath(), $"lldb-dap-gone-{Guid.NewGuid():N}.exe");
        Assert.NotEqual(gone, new LldbBackend(gone, "").Locate());
    }

    private sealed class NoBackend : IDebugBackend
    {
        public string? Locate() => null;
        public string NotFound => "no lldb is installed: say how";
        public int NotFoundId => 4101;
    }

    private static byte[] Framed(params JsonObject[] messages)
    {
        using var bytes = new MemoryStream();
        foreach (var message in messages)
        {
            var body = Encoding.UTF8.GetBytes(message.ToJsonString());
            bytes.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            bytes.Write(body);
        }
        return bytes.ToArray();
    }

    [Fact]
    public async Task Where_there_is_no_program_the_first_request_is_answered_with_a_recognisable_error()
    {
        var input = new MemoryStream(Framed(
            new JsonObject { ["seq"] = 1, ["type"] = "request", ["command"] = "initialize", ["arguments"] = new JsonObject() },
            new JsonObject { ["seq"] = 2, ["type"] = "request", ["command"] = "disconnect" }));
        var output = new MemoryStream();
        var adapter = new DapAdapter(input, output, new DapAdapterOptions((_, _) => throw new InvalidOperationException()) { Backend = new NoBackend() });

        Assert.Equal(1, await adapter.RunAsync());

        var text = Encoding.UTF8.GetString(output.ToArray());
        var first = JsonNode.Parse(text[(text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..].Split("Content-Length")[0])!.AsObject();
        Assert.False((bool)first["success"]!);
        Assert.Equal("initialize", (string?)first["command"]);
        Assert.Equal("no lldb is installed: say how", (string?)first["message"]);
        var error = first["body"]!["error"]!;
        Assert.Equal(4101, (int)error["id"]!);
        Assert.Equal("no lldb is installed: say how", (string?)error["format"]);
        Assert.True((bool)error["showUser"]!);
    }
}
