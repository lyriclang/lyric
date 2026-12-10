using System.Diagnostics;
using System.Text;
using System.Text.Json;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>lyric lsp</c>: the language server as the binary an editor starts — a process speaking LSP on
/// its standard input and output, with the standard library beside it. The server's answers are
/// tested in <c>Lyric.Tests.Lsp</c>; these test that the verb is that server.
/// </summary>
public class LspCommandTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>The binary under test, through the host that runs this test: <c>lyric.dll</c>
    /// beside it, started as an editor starts it.</summary>
    private static Process Start()
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var start = new ProcessStartInfo(host)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "lyric.dll"));
        start.ArgumentList.Add("lsp");
        start.ArgumentList.Add("--stdio");
        return Process.Start(start)!;
    }

    private static void Send(Process server, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var input = server.StandardInput.BaseStream;
        input.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
        input.Write(body);
        input.Flush();
    }

    /// <summary>The next message, read by its <c>Content-Length</c>.</summary>
    private static JsonElement Receive(Process server)
    {
        var output = server.StandardOutput.BaseStream;
        var header = new StringBuilder();
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            var b = output.ReadByte();
            Assert.True(b >= 0, "the server closed its output");
            header.Append((char)b);
        }
        var length = int.Parse(header.ToString().Split("\r\n")
            .First(l => l.StartsWith("Content-Length:", StringComparison.Ordinal))["Content-Length:".Length..].Trim());
        var body = new byte[length];
        for (var read = 0; read < length;) read += output.Read(body, read, length - read);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>The next message that carries <paramref name="method"/>, or answers the request with
    /// <paramref name="id"/>.</summary>
    private static JsonElement ReceiveUntil(Process server, Func<JsonElement, bool> wanted)
    {
        var task = Task.Run(() =>
        {
            while (true)
            {
                var message = Receive(server);
                if (wanted(message)) return message;
            }
        });
        Assert.True(task.Wait(Timeout), "the server did not answer");
        return task.Result;
    }

    private static bool Answers(JsonElement message, int id) =>
        message.TryGetProperty("id", out var got) && got.ValueKind == JsonValueKind.Number && got.GetInt32() == id;

    private static int End(Process server)
    {
        Assert.True(server.WaitForExit(Timeout), "the server did not end");
        return server.ExitCode;
    }

    [Fact]
    public void The_server_answers_the_editor_and_ends_with_zero_after_shutdown()
    {
        using var server = Start();
        Send(server, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"capabilities":{}}}""");
        var initialized = ReceiveUntil(server, m => Answers(m, 1));
        Assert.True(initialized.GetProperty("result").GetProperty("capabilities").TryGetProperty("hoverProvider", out _));

        Send(server, """{"jsonrpc":"2.0","method":"initialized","params":{}}""");
        Send(server, """{"jsonrpc":"2.0","id":2,"method":"shutdown"}""");
        ReceiveUntil(server, m => Answers(m, 2));
        Send(server, """{"jsonrpc":"2.0","method":"exit"}""");
        Assert.Equal(0, End(server));
    }

    [Fact]
    public void Without_a_shutdown_the_exit_is_one()
    {
        using var server = Start();
        Send(server, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"capabilities":{}}}""");
        ReceiveUntil(server, m => Answers(m, 1));
        Send(server, """{"jsonrpc":"2.0","method":"exit"}""");
        Assert.Equal(1, End(server));
    }

    [Fact]
    public void A_module_of_a_package_gets_the_findings_of_its_package()
    {
        // The type error stands in a module the open file imports: only a server that analyses the
        // package — with the standard library beside the binary — says it, under the other file.
        var root = Package(("lyric.toml", AppManifest),
            ("src/util.lyr", "pub fn value(): int {\n    return \"one\";\n}\n"),
            ("src/main.lyr", "import app.util { value };\n\nfn main(): int {\n    return value();\n}\n"));
        var main = Path.Combine(root, "src", "main.lyr");

        using var server = Start();
        Send(server, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"capabilities":{}}}""");
        ReceiveUntil(server, m => Answers(m, 1));
        Send(server, """{"jsonrpc":"2.0","method":"initialized","params":{}}""");
        Send(server, JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", method = "textDocument/didOpen",
            @params = new { textDocument = new { uri = new Uri(main).AbsoluteUri, languageId = "lyric", version = 1, text = File.ReadAllText(main) } },
        }));

        var published = ReceiveUntil(server, m =>
            m.TryGetProperty("method", out var method) && method.GetString() == "textDocument/publishDiagnostics"
            // the server writes the URI of a path in its own form; the file's name is enough here
            && m.GetProperty("params").GetProperty("uri").GetString()!.EndsWith("/src/util.lyr", StringComparison.Ordinal));
        var finding = Assert.Single(published.GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        Assert.StartsWith("LYR-SEM", finding.GetProperty("code").GetString());

        Send(server, """{"jsonrpc":"2.0","id":2,"method":"shutdown"}""");
        ReceiveUntil(server, m => Answers(m, 2));
        Send(server, """{"jsonrpc":"2.0","method":"exit"}""");
        Assert.Equal(0, End(server));
    }

    /// <summary>A fact that needs git, as a package read from a repository does: skipped, and said so,
    /// where there is none.</summary>
    public sealed class GitFactAttribute : FactAttribute
    {
        public GitFactAttribute()
        {
            if (!HasGit()) Skip = "git is not installed";
        }

        private static bool HasGit()
        {
            var found = Lyric5.Toolchain.ProcessRunner.TryRun("git", ["--version"], TimeSpan.FromSeconds(30));
            return found is { ExitCode: 0 };
        }
    }

    /// <summary>
    /// The editor's pipe carries a read that stays pending, and a child that inherits it waits on it:
    /// git, asked about the revision of a dependency, stalled until the client wrote a byte — or was
    /// killed after a minute, which left the package unloaded and every file of it analysed alone.
    /// Here the client writes nothing after <c>didOpen</c>.
    /// </summary>
    [GitFact]
    public void A_package_with_a_git_dependency_is_analysed_as_a_package_while_the_client_is_silent()
    {
        using var repo = new TestRepo();
        repo.Commit(("lyric.toml", "[package]\nname = \"geo\"\nversion = \"1.0.0\"\n"),
            ("src/shapes.lyr", "pub fn area(w: int, h: int): int {\n    return w * h;\n}\n"));
        repo.Tag("v1.0.0");

        const string main = "import geo.shapes { area };\n\nfn main(): int {\n    return area(3, 4);\n}\n";
        var root = Package(
            ("lyric.toml", AppManifest + $"\n[dependencies]\ngeo = {{ git = \"{repo.Url}\", tag = \"v1.0.0\" }}\n"),
            ("src/main.lyr", main),
            ("src/util.lyr", "pub fn value(): int {\n    return 1;\n}\n"));

        // The server reads packages from the user's cache alone: a check puts this one there.
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var warmed = Lyric5.Toolchain.ProcessRunner.Run(host,
            [Path.Combine(AppContext.BaseDirectory, "lyric.dll"), "check", "-C", root], TimeSpan.FromMinutes(5));
        Assert.True(warmed.ExitCode == 0, warmed.Stdout + warmed.Stderr);

        // A type error in a module the open file does not name: only an analysis of the package
        // says it, and it is said under that module.
        File.WriteAllText(Path.Combine(root, "src", "util.lyr"), "pub fn value(): int {\n    return \"one\";\n}\n");
        var entry = Path.Combine(root, "src", "main.lyr");

        using var server = Start();
        Send(server, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"capabilities":{}}}""");
        ReceiveUntil(server, m => Answers(m, 1));
        Send(server, """{"jsonrpc":"2.0","method":"initialized","params":{}}""");
        Send(server, JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", method = "textDocument/didOpen",
            @params = new { textDocument = new { uri = new Uri(entry).AbsoluteUri, languageId = "lyric", version = 1, text = main } },
        }));

        // Nothing more is sent. A stalled git is killed after a minute, and the package is then said
        // to be unreadable on its manifest: that publish ends the wait as well, and fails below. The
        // limit is for a loaded machine, on which the first analysis alone takes its time.
        var seen = new List<(string Uri, JsonElement Diagnostics)>();
        var task = Task.Run(() =>
        {
            while (true)
            {
                var message = Receive(server);
                if (!message.TryGetProperty("method", out var method) || method.GetString() != "textDocument/publishDiagnostics") continue;
                var parameters = message.GetProperty("params");
                lock (seen) seen.Add((parameters.GetProperty("uri").GetString()!, parameters.GetProperty("diagnostics").Clone()));
                if (seen[^1].Uri.EndsWith("/src/util.lyr", StringComparison.Ordinal)
                    || seen[^1].Uri.EndsWith("/lyric.toml", StringComparison.Ordinal)) return;
            }
        });
        var answered = task.Wait(TimeSpan.FromMinutes(3));
        if (!answered) server.Kill(entireProcessTree: true);
        string[] uris;
        lock (seen) uris = seen.Select(p => p.Uri).ToArray();
        Assert.True(answered, "no analysis of the package within 3 minutes; published so far: " + string.Join(", ", uris));

        Assert.DoesNotContain(seen, p => p.Uri.EndsWith("/lyric.toml", StringComparison.Ordinal));
        var finding = Assert.Single(seen[^1].Diagnostics.EnumerateArray());
        Assert.StartsWith("LYR-SEM", finding.GetProperty("code").GetString());
        foreach (var published in seen.Where(p => p.Uri.EndsWith("/src/main.lyr", StringComparison.Ordinal)))
            Assert.Empty(published.Diagnostics.EnumerateArray());

        Send(server, """{"jsonrpc":"2.0","id":2,"method":"shutdown"}""");
        ReceiveUntil(server, m => Answers(m, 2));
        Send(server, """{"jsonrpc":"2.0","method":"exit"}""");
        Assert.Equal(0, End(server));
    }
}
