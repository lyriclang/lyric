using System.Collections.Concurrent;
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

    /// <summary>How long a failure waits on, past its limit, to say whether the message was only
    /// late: it fails either way.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The binary under test, through the host that runs this test: <c>lyric.dll</c> beside it,
    /// started as an editor starts it. Both of its streams are read on threads of their own, as they
    /// come: the thread pool of a test run is busy, and a read that waits for a thread of it says
    /// "no answer" about an answer that is there. What a server that stays silent looked like is
    /// part of the failure.
    /// </summary>
    private sealed class Server : IDisposable
    {
        private readonly Process _process;
        private readonly BlockingCollection<JsonElement> _messages = new();
        private readonly List<string> _read = [];
        private readonly StringBuilder _errors = new();
        private readonly Thread _output;
        private readonly Thread _error;
        private Exception? _broken;

        public Server()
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
            _process = Process.Start(start)!;
            _output = Own("the server's output", () =>
            {
                try
                {
                    while (Receive(_process.StandardOutput.BaseStream) is { } message) _messages.Add(message);
                }
                // an exception that leaves a thread of its own ends the test host
                catch (Exception exception) { _broken = exception; }
                finally { _messages.CompleteAdding(); }
            });
            _error = Own("the server's errors", () =>
            {
                try
                {
                    var chunk = new char[4096];
                    int read;
                    while ((read = _process.StandardError.Read(chunk, 0, chunk.Length)) > 0)
                        lock (_errors) _errors.Append(chunk, 0, read);
                }
                catch (Exception exception) { lock (_errors) _errors.Append(exception.Message); }
            });
        }

        private static Thread Own(string name, ThreadStart read)
        {
            var thread = new Thread(read) { IsBackground = true, Name = name };
            thread.Start();
            return thread;
        }

        /// <summary>The next message, read by its <c>Content-Length</c>; <c>null</c> where the
        /// output ends between two.</summary>
        private static JsonElement? Receive(Stream output)
        {
            var header = new StringBuilder();
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                var b = output.ReadByte();
                if (b < 0) return header.Length == 0 ? null : throw new EndOfStreamException("the output ended in a header");
                header.Append((char)b);
            }
            var length = int.Parse(header.ToString().Split("\r\n")
                .First(l => l.StartsWith("Content-Length:", StringComparison.Ordinal))["Content-Length:".Length..].Trim());
            var body = new byte[length];
            output.ReadExactly(body);
            return JsonDocument.Parse(body).RootElement.Clone();
        }

        public void Send(string json)
        {
            var body = Encoding.UTF8.GetBytes(json);
            var input = _process.StandardInput.BaseStream;
            input.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            input.Write(body);
            input.Flush();
        }

        /// <summary>The next message <paramref name="wanted"/> takes, within
        /// <paramref name="limit"/> — a minute where none is given.</summary>
        public JsonElement ReceiveUntil(Func<JsonElement, bool> wanted, TimeSpan? limit = null)
        {
            var within = limit ?? Timeout;
            if (Next(wanted, within) is { } found) return found;
            var report = new StringBuilder($"the server did not answer within {within.TotalSeconds:0} s");
            report.Append(State());
            var late = Stopwatch.StartNew();
            report.Append(Next(wanted, Grace) is null
                ? $"\nand nothing {late.Elapsed.TotalSeconds:0} s later"
                : $"\nthe message came {late.Elapsed.TotalSeconds:0.0} s after the limit");
            report.Append(State());
            Assert.Fail(report.ToString());
            return default;
        }

        private JsonElement? Next(Func<JsonElement, bool> wanted, TimeSpan limit)
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                var left = limit - watch.Elapsed;
                if (!_messages.TryTake(out var message, left > TimeSpan.Zero ? left : TimeSpan.Zero)) return null;
                _read.Add(Named(message));
                if (wanted(message)) return message;
            }
        }

        private static string Named(JsonElement message)
        {
            if (!message.TryGetProperty("method", out var method))
                return message.TryGetProperty("id", out var id) ? $"the answer to {id}" : "a message without a method";
            return method.GetString() == "textDocument/publishDiagnostics"
                ? $"{method.GetString()} of {message.GetProperty("params").GetProperty("uri").GetString()}"
                : method.GetString()!;
        }

        /// <summary>The server and what it has said, as they are now.</summary>
        private string State()
        {
            var report = new StringBuilder();
            report.Append(_process.HasExited
                ? $"\n--- the server has ended with {_process.ExitCode}"
                : "\n--- the server is running:" + Lyric5.Toolchain.ProcessRunner.Describe(_process));
            report.Append($"\nread from it: {(_read.Count == 0 ? "nothing" : string.Join(", ", _read))}");
            if (_broken is not null) report.Append($"\nits output could not be read: {_broken.Message}");
            lock (_errors) report.Append($"\nits errors: {(_errors.Length == 0 ? "none" : "\n" + _errors)}");
            return report.ToString();
        }

        public int End()
        {
            if (!_process.WaitForExit(Timeout)) Assert.Fail("the server did not end" + State());
            return _process.ExitCode;
        }

        /// <summary>A server a test left running is ended: a failed test leaves none behind.</summary>
        public void Dispose()
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            _process.WaitForExit(TimeSpan.FromSeconds(15));
            _output.Join(TimeSpan.FromSeconds(15));
            _error.Join(TimeSpan.FromSeconds(15));
            _process.Dispose();
        }
    }

    private static bool Answers(JsonElement message, int id) =>
        message.TryGetProperty("id", out var got) && got.ValueKind == JsonValueKind.Number && got.GetInt32() == id;

    [Fact]
    public void The_server_answers_the_editor_and_ends_with_zero_after_shutdown()
    {
        using var server = new Server();
        server.Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"capabilities":{}}}""");
        var initialized = server.ReceiveUntil(m => Answers(m, 1));
        Assert.True(initialized.GetProperty("result").GetProperty("capabilities").TryGetProperty("hoverProvider", out _));

        server.Send("""{"jsonrpc":"2.0","method":"initialized","params":{}}""");
        server.Send("""{"jsonrpc":"2.0","id":2,"method":"shutdown"}""");
        server.ReceiveUntil(m => Answers(m, 2));
        server.Send("""{"jsonrpc":"2.0","method":"exit"}""");
        Assert.Equal(0, server.End());
    }

    [Fact]
    public void Without_a_shutdown_the_exit_is_one()
    {
        using var server = new Server();
        server.Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"capabilities":{}}}""");
        server.ReceiveUntil(m => Answers(m, 1));
        server.Send("""{"jsonrpc":"2.0","method":"exit"}""");
        Assert.Equal(1, server.End());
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

        using var server = new Server();
        server.Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"capabilities":{}}}""");
        server.ReceiveUntil(m => Answers(m, 1));
        server.Send("""{"jsonrpc":"2.0","method":"initialized","params":{}}""");
        server.Send(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", method = "textDocument/didOpen",
            @params = new { textDocument = new { uri = new Uri(main).AbsoluteUri, languageId = "lyric", version = 1, text = File.ReadAllText(main) } },
        }));

        var published = server.ReceiveUntil(m =>
            m.TryGetProperty("method", out var method) && method.GetString() == "textDocument/publishDiagnostics"
            // the server writes the URI of a path in its own form; the file's name is enough here
            && m.GetProperty("params").GetProperty("uri").GetString()!.EndsWith("/src/util.lyr", StringComparison.Ordinal));
        var finding = Assert.Single(published.GetProperty("params").GetProperty("diagnostics").EnumerateArray());
        Assert.StartsWith("LYR-SEM", finding.GetProperty("code").GetString());

        server.Send("""{"jsonrpc":"2.0","id":2,"method":"shutdown"}""");
        server.ReceiveUntil(m => Answers(m, 2));
        server.Send("""{"jsonrpc":"2.0","method":"exit"}""");
        Assert.Equal(0, server.End());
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

        using var server = new Server();
        server.Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"capabilities":{}}}""");
        server.ReceiveUntil(m => Answers(m, 1));
        server.Send("""{"jsonrpc":"2.0","method":"initialized","params":{}}""");
        server.Send(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", method = "textDocument/didOpen",
            @params = new { textDocument = new { uri = new Uri(entry).AbsoluteUri, languageId = "lyric", version = 1, text = main } },
        }));

        // Nothing more is sent. A stalled git is killed after a minute, and the package is then said
        // to be unreadable on its manifest: that publish ends the wait as well, and fails below. The
        // limit is for a loaded machine, on which the first analysis alone takes its time.
        var seen = new List<(string Uri, JsonElement Diagnostics)>();
        server.ReceiveUntil(message =>
        {
            if (!message.TryGetProperty("method", out var method) || method.GetString() != "textDocument/publishDiagnostics") return false;
            var parameters = message.GetProperty("params");
            seen.Add((parameters.GetProperty("uri").GetString()!, parameters.GetProperty("diagnostics").Clone()));
            return seen[^1].Uri.EndsWith("/src/util.lyr", StringComparison.Ordinal)
                || seen[^1].Uri.EndsWith("/lyric.toml", StringComparison.Ordinal);
        }, TimeSpan.FromMinutes(3));

        Assert.DoesNotContain(seen, p => p.Uri.EndsWith("/lyric.toml", StringComparison.Ordinal));
        var finding = Assert.Single(seen[^1].Diagnostics.EnumerateArray());
        Assert.StartsWith("LYR-SEM", finding.GetProperty("code").GetString());
        foreach (var published in seen.Where(p => p.Uri.EndsWith("/src/main.lyr", StringComparison.Ordinal)))
            Assert.Empty(published.Diagnostics.EnumerateArray());

        server.Send("""{"jsonrpc":"2.0","id":2,"method":"shutdown"}""");
        server.ReceiveUntil(m => Answers(m, 2));
        server.Send("""{"jsonrpc":"2.0","method":"exit"}""");
        Assert.Equal(0, server.End());
    }
}
