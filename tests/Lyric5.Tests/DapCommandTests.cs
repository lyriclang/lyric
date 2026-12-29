using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lyric.Lsp.Dap;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>lyric dap</c>: the debug adapter as the binary an editor starts, lldb-dap behind it. A
/// launch builds the package; the panic filter stops the program where it panics, and the frames
/// are shown by their Lyric names at their Lyric lines. Where no lldb-dap is installed the test
/// says so — on CI's Linux and macOS one is; Windows' is measured on its own.
/// </summary>
public class DapCommandTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);
    // 'initialized' comes after the launched program's native build. With a cold C cache that build
    // took over 90 s on the Windows runner and 260 s on a developer's machine (227 s of it the link);
    // warm it takes 5 s. It gets the time the other C builds in this file get.
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(10);

    private sealed class Session : IDisposable
    {
        private readonly Process _process;
        private int _seq;
        private readonly BlockingQueue _inbox = new();
        private readonly string _log = Path.Combine(Path.GetTempPath(), $"lyric-dap-{Guid.NewGuid():N}.log");

        public Session(params (string Name, string Value)[] environment)
        {
            var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            var start = new ProcessStartInfo(host)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "lyric.dll"));
            start.ArgumentList.Add("dap");
            // lldb-dap's own account of the session, for a wait that fails
            start.Environment["LLDBDAP_LOG"] = _log;
            foreach (var (name, value) in environment) start.Environment[name] = value;
            _process = Process.Start(start)!;
            // a thread of its own: the loop blocks, and on a loaded runner a pool thread may come late
            new Thread(Read) { IsBackground = true }.Start();
        }

        public int Send(string command, JsonObject? arguments = null)
        {
            var seq = Interlocked.Increment(ref _seq);
            var message = new JsonObject { ["seq"] = seq, ["type"] = "request", ["command"] = command };
            if (arguments is not null) message["arguments"] = arguments;
            var body = Encoding.UTF8.GetBytes(message.ToJsonString());
            var input = _process.StandardInput.BaseStream;
            input.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            input.Write(body);
            input.Flush();
            return seq;
        }

        private void Read()
        {
            var output = _process.StandardOutput.BaseStream;
            while (true)
            {
                var header = new StringBuilder();
                while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    var b = output.ReadByte();
                    if (b < 0) { _inbox.Add(null); return; }
                    header.Append((char)b);
                }
                var length = int.Parse(header.ToString().Split("\r\n")
                    .First(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))["Content-Length:".Length..].Trim());
                var body = new byte[length];
                for (var read = 0; read < length;) read += output.Read(body, read, length - read);
                _inbox.Add(JsonNode.Parse(body)!.AsObject());
            }
        }

        /// <summary>What arrived and no wait has taken yet, oldest first. lldb-dap's versions
        /// order a launch's answer differently — 21 before the 'initialized' event, 23 after the
        /// 'configurationDone' —, so a wait looks here before it reads on.</summary>
        private readonly List<JsonObject> _passed = [];

        public JsonObject Until(Func<JsonObject, bool> wanted, string what, TimeSpan? within = null)
        {
            var earlier = _passed.FindIndex(m => wanted(m));
            if (earlier >= 0)
            {
                var found = _passed[earlier];
                _passed.RemoveAt(earlier);
                return found;
            }
            var deadline = DateTime.UtcNow + (within ?? Timeout);
            while (true)
            {
                JsonObject? message;
                try { message = _inbox.Take(deadline - DateTime.UtcNow); }
                catch (TimeoutException) { throw new TimeoutException($"no {what}; passed over:\n{Passed()}{LldbLog()}"); }
                if (message is null) throw new InvalidOperationException($"the adapter ended before {what}; passed over:\n{Passed()}{LldbLog()}");
                if (wanted(message)) return message;
                _passed.Add(message);
            }
        }

        private string Passed() =>
            string.Join('\n', _passed.TakeLast(30).Select(m => m.ToJsonString()).Select(s => s.Length > 300 ? s[..300] : s));

        private string LldbLog()
        {
            try { return "\nlldb-dap said:\n" + string.Join('\n', Sent().Split('\n').TakeLast(80).Select(l => l.Length > 400 ? l[..400] : l)); }
            catch (IOException) { return ""; }
        }

        public JsonObject Response(int seq) =>
            Until(m => (string?)m["type"] == "response" && (int?)m["request_seq"] == seq, $"the answer to {seq}");

        public JsonObject Event(string name) =>
            Until(m => (string?)m["event"] == name, $"the event '{name}'", name == "initialized" ? BuildTimeout : null);

        /// <summary>What lldb-dap was sent, as its own log has it.</summary>
        public string Sent()
        {
            if (!File.Exists(_log)) return "";
            // lldb-dap still holds its log open, and on Windows a plain read is refused
            using var stream = new FileStream(_log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new StreamReader(stream).ReadToEnd();
        }

        public void Dispose()
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            _process.Dispose();
            try { File.Delete(_log); } catch (IOException) { }
        }
    }

    /// <summary>A queue a reader thread fills and the test takes from, under a deadline.</summary>
    private sealed class BlockingQueue
    {
        private readonly System.Collections.Concurrent.BlockingCollection<JsonObject?> _items = new();
        public void Add(JsonObject? item) => _items.Add(item);
        public JsonObject? Take(TimeSpan within) =>
            _items.TryTake(out var item, within > TimeSpan.Zero ? within : TimeSpan.Zero) ? item : throw new TimeoutException("the adapter did not answer");
    }

    /// <summary>
    /// Whether there is no lldb-dap to test against: a machine without one, and Windows unless
    /// <c>LYRIC_LLDB_DAP</c> names one — Windows is measured by a job of its own, not gated. CI's
    /// Linux and macOS have one, and fail where they do not.
    /// </summary>
    private static bool Unavailable()
    {
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("LYRIC_LLDB_DAP") is not { Length: > 0 }) return true;
        if (DapAdapter.FindLldbDap() is not null) return false;
        Assert.True(Environment.GetEnvironmentVariable("CI") is null, "CI's Linux and macOS have lldb-dap; this one does not");
        return true;
    }

    private const string Values = "struct Point {\n    x: int,\n    y: int,\n}\n\nclass Box {\n    var count: int = 0,\n}\n\n"
        + "enum Shape {\n    Circle(int),\n    Rect { w: int, h: int },\n    Empty,\n}\n\n"
        + "fn main(): int {\n    let p = Point { x = 1, y = 2 };\n    let b = Box { count = 3 };\n    let s = Shape.Rect { w = 4, h = 5 };\n"
        + "    let o: ?int = 7;\n    let xs = [p, p];\n    let t = \"hello\";\n"
        + "    let total = p.x + b.count + xs.length() + t.length() + (o ?? 0) + (match (s) { .Empty => 1, _ => 0 });\n"
        + "    return total;\n}\n";

    [Fact]
    public void A_line_breakpoint_shows_the_locals_by_their_Lyric_names_and_values()
    {
        if (Unavailable()) return;
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", Values));
        using var dap = new Session();

        dap.Response(dap.Send("initialize", new JsonObject { ["adapterID"] = "lyric", ["linesStartAt1"] = true }));
        dap.Send("launch", new JsonObject { ["program"] = root });
        dap.Event("initialized");
        // 'return total;', the line after every value is made: the prologue does not answer for it
        dap.Response(dap.Send("setBreakpoints", new JsonObject
        {
            ["source"] = new JsonObject { ["path"] = Path.Combine(root, "src", "main.lyr") },
            ["breakpoints"] = new JsonArray(new JsonObject { ["line"] = 24 }),
        }));
        dap.Response(dap.Send("setExceptionBreakpoints", new JsonObject { ["filters"] = new JsonArray() }));
        dap.Send("configurationDone");

        var stopped = dap.Event("stopped");
        var frame = dap.Response(dap.Send("stackTrace", new JsonObject { ["threadId"] = (int)stopped["body"]!["threadId"]!, ["levels"] = 1 }))
            ["body"]!["stackFrames"]![0]!;
        Assert.Equal(24, (int?)frame["line"]);
        var scopes = dap.Response(dap.Send("scopes", new JsonObject { ["frameId"] = (int)frame["id"]! }))["body"]!["scopes"]!.AsArray();
        var locals = scopes.First(s => (string?)s!["name"] == "Locals")!;

        JsonObject[] Variables(int reference) =>
            [.. dap.Response(dap.Send("variables", new JsonObject { ["variablesReference"] = reference }))["body"]!["variables"]!
                .AsArray().Select(v => v!.AsObject())];
        string Shown(JsonObject[] variables) =>
            string.Join(", ", variables.Select(v => $"{(string?)v["name"]} = {(string?)v["value"]}"));

        var variables = Variables((int)locals["variablesReference"]!);
        Assert.Equal(["p", "b", "s", "o", "xs", "t", "total"], variables.Select(v => (string?)v["name"]));
        var byName = variables.ToDictionary(v => (string)v["name"]!);
        Assert.Equal("\"hello\"", (string?)byName["t"]["value"]);
        Assert.Equal("7", (string?)byName["o"]["value"]);
        Assert.Equal("18", (string?)byName["total"]["value"]);
        Assert.Equal("Rect", (string?)byName["s"]["value"]);
        Assert.Equal("[2]", (string?)byName["xs"]["value"]);
        Assert.Equal("x = 1, y = 2", Shown(Variables((int)byName["p"]["variablesReference"]!)));
        Assert.Equal("count = 3", Shown(Variables((int)byName["b"]["variablesReference"]!)));
        Assert.Equal("w = 4, h = 5", Shown(Variables((int)byName["s"]["variablesReference"]!)));
        Assert.Equal(2, Variables((int)byName["xs"]["variablesReference"]!).Length);

        dap.Response(dap.Send("disconnect", new JsonObject { ["terminateDebuggee"] = true }));
    }

    [Fact]
    public void A_launch_with_a_test_debugs_that_test()
    {
        if (Unavailable()) return;
        var tests = "import std.test { assertEq };\n\n@Test\nfn adds(): void {\n    let sum = 2 + 3;\n    assertEq(sum, 5);\n}\n\n"
            + "@Test\nfn other(): void {\n    assertEq(1, 1);\n}\n";
        var root = Package(("lyric.toml", AppManifest), ("src/lib.lyr", "pub fn one(): int {\n    return 1;\n}\n"), ("tests/sums.lyr", tests));
        using var dap = new Session();

        dap.Response(dap.Send("initialize", new JsonObject { ["adapterID"] = "lyric", ["linesStartAt1"] = true }));
        dap.Send("launch", new JsonObject { ["program"] = root, ["test"] = "adds" });
        dap.Event("initialized");
        dap.Response(dap.Send("setBreakpoints", new JsonObject
        {
            ["source"] = new JsonObject { ["path"] = Path.Combine(root, "tests", "sums.lyr") },
            ["breakpoints"] = new JsonArray(new JsonObject { ["line"] = 6 }),
        }));
        dap.Response(dap.Send("setExceptionBreakpoints", new JsonObject { ["filters"] = new JsonArray() }));
        dap.Send("configurationDone");

        var stopped = dap.Event("stopped");
        var frame = dap.Response(dap.Send("stackTrace", new JsonObject { ["threadId"] = (int)stopped["body"]!["threadId"]!, ["levels"] = 1 }))
            ["body"]!["stackFrames"]![0]!;
        Assert.Equal("app.tests.sums.adds", (string?)frame["name"]);
        Assert.Equal(6, (int?)frame["line"]);

        dap.Response(dap.Send("disconnect", new JsonObject { ["terminateDebuggee"] = true }));
    }

    private const string Panics = "fn deep(xs: int[], i: int): int {\n    return xs[i];\n}\n\nfn main(): int {\n    let xs = [1, 2, 3];\n    return deep(xs, 5);\n}\n";

    [Fact]
    public void A_panic_stops_the_program_and_its_frames_are_lyrics()
    {
        if (Unavailable()) return;
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", Panics));
        using var dap = new Session();

        var initialized = dap.Response(dap.Send("initialize", new JsonObject { ["adapterID"] = "lyric", ["linesStartAt1"] = true }));
        Assert.Equal(["lyric-panic"], initialized["body"]!["exceptionBreakpointFilters"]!.AsArray().Select(f => (string?)f!["filter"]));

        var launch = dap.Send("launch", new JsonObject { ["program"] = root });
        dap.Event("initialized");
        dap.Response(dap.Send("setExceptionBreakpoints", new JsonObject { ["filters"] = new JsonArray(JsonValue.Create("lyric-panic")) }));
        dap.Send("configurationDone");
        Assert.True((bool?)dap.Response(launch)["success"]);

        var stopped = dap.Event("stopped");
        var trace = dap.Response(dap.Send("stackTrace", new JsonObject { ["threadId"] = (int)stopped["body"]!["threadId"]!, ["levels"] = 8 }));
        var frames = trace["body"]!["stackFrames"]!.AsArray().Select(f => f!.AsObject()).ToList();
        var deep = Assert.Single(frames, f => (string?)f["name"] == "app.main.deep");
        Assert.Equal("main.lyr", (string?)deep["source"]?["name"]);
        Assert.Equal(2, (int?)deep["line"]);
        Assert.Contains(frames, f => (string?)f["name"] == "app.main.main");
        // the runtime's frame is shown, set back
        Assert.Equal("subtle", (string?)frames[0]["presentationHint"]);

        dap.Response(dap.Send("disconnect", new JsonObject { ["terminateDebuggee"] = true }));
    }

    [Fact]
    public void Without_the_filter_the_panic_ends_the_program()
    {
        // The counter-check: the stop above is the filter's.
        if (Unavailable()) return;
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", Panics));
        using var dap = new Session();

        dap.Response(dap.Send("initialize", new JsonObject { ["adapterID"] = "lyric" }));
        dap.Send("launch", new JsonObject { ["program"] = root });
        dap.Event("initialized");
        dap.Response(dap.Send("setExceptionBreakpoints", new JsonObject { ["filters"] = new JsonArray() }));
        dap.Send("configurationDone");

        var ended = dap.Until(m => (string?)m["event"] is "stopped" or "exited", "the end");
        Assert.Equal("exited", (string?)ended["event"]);
        Assert.Equal(101, (int?)ended["body"]!["exitCode"]);
    }

    [Fact]
    public void An_initialize_reaches_lldb_dap_with_the_protocols_defaults()
    {
        // what lldb-dap 21 refuses without, where an editor leaves it out
        if (Unavailable()) return;
        using var dap = new Session();
        var initialized = dap.Response(dap.Send("initialize", new JsonObject { ["adapterID"] = "lyric" }));
        Assert.True((bool?)initialized["success"], initialized.ToJsonString());
        // as the log writes it: in one line or indented, after the version
        var sent = dap.Sent();
        Assert.Matches("\"pathFormat\":\\s*\"path\"", sent);
        Assert.Matches("\"linesStartAt1\":\\s*true", sent);
    }

    [Fact]
    public void A_program_that_does_not_build_is_refused_with_what_the_build_said()
    {
        if (Unavailable()) return;
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): int {\n    return \"no\";\n}\n"));
        using var dap = new Session();

        dap.Response(dap.Send("initialize", new JsonObject { ["adapterID"] = "lyric" }));
        var launch = dap.Send("launch", new JsonObject { ["program"] = root });
        var said = dap.Until(m => (string?)m["event"] == "output" && ((string?)m["body"]!["output"])!.Contains("LYR-SEM0001"), "the build's finding");
        Assert.NotNull(said);
        var answer = dap.Response(launch);
        Assert.False((bool?)answer["success"]);
        Assert.Contains("did not build", (string?)answer["message"]);
        dap.Send("disconnect");
    }

    /// <summary>
    /// An lldb-dap that ends as it starts — on Windows LLVM's, when the Python its lldb links is not
    /// there (exit <c>0xC0000135</c>) — is said to the editor with its exit, instead
    /// of leaving it waiting for an answer. Needs no lldb-dap: a stand-in that exits with 3.
    /// </summary>
    [Fact]
    public void An_lldb_dap_that_ends_as_it_starts_is_said_with_its_exit()
    {
        var dir = TestDirectories.Fresh("lyric5-dap-stand-in-");
        var source = Path.Combine(dir, "ends.c");
        File.WriteAllText(source, "int main(void) {\n    return 3;\n}\n");
        var compiler = Lyric5.Toolchain.CCompiler.Locate() ?? throw new InvalidOperationException("no C compiler");
        var standIn = Path.Combine(dir, "lldb-dap" + Lyric5.Toolchain.Target.Host.ExecutableSuffix);
        string[] compile = [source, "-o", standIn];
        var built = Lyric5.Toolchain.ProcessRunner.Run(compiler.Path, compiler.Kind == Lyric5.Toolchain.CCompilerKind.Zig ? ["cc", .. compile] : compile, TimeSpan.FromMinutes(10));
        Assert.True(built.ExitCode == 0, built.Stderr);

        using var dap = new Session(("LYRIC_LLDB_DAP", standIn));
        var answer = dap.Response(dap.Send("initialize", new JsonObject { ["adapterID"] = "lyric" }));
        Assert.False((bool?)answer["success"]);
        Assert.Equal($"lldb-dap at '{standIn}' ended as it started (exit 3)", (string?)answer["message"]);

        Assert.Equal(
            "lldb-dap at 'lldb-dap.exe' ended as it started (exit -1073741515, 0xC0000135): a DLL it links is not found — LLVM's lldb links Python (python310.dll for LLVM 20); on Windows 'lyric toolchain install lldb' installs an lldb that works — LLVM's own needs a Python it does not bring",
            DapAdapter.EndedMessage("lldb-dap.exe", unchecked((int)0xC0000135)));
        Assert.EndsWith("(exit -1073740791, 0xC0000409); on Windows 'lyric toolchain install lldb' installs an lldb that works — LLVM's own needs a Python it does not bring",
            DapAdapter.EndedMessage("lldb-dap.exe", unchecked((int)0xC0000409)));
    }

    /// <summary>
    /// An lldb-dap that ends LATER — after the first moments in which a missing DLL shows, as the one
    /// that dies on the script it is asked to import does (measured with LLVM 22 on Windows: 180 s of
    /// waiting) — answers the request the editor waits for with why, and ends the session, instead of
    /// leaving the editor to time out. A stand-in that sleeps 0.8 s and exits with 3.
    /// </summary>
    [Fact]
    public void An_lldb_dap_that_ends_while_a_request_is_open_is_said_with_its_exit()
    {
        var dir = TestDirectories.Fresh("lyric5-dap-late-");
        var source = Path.Combine(dir, "late.c");
        File.WriteAllText(source, "#ifdef _WIN32\n#include <windows.h>\n#else\n#include <unistd.h>\n#endif\n"
            + "int main(void) {\n#ifdef _WIN32\n    Sleep(800);\n#else\n    usleep(800000);\n#endif\n    return 3;\n}\n");
        var compiler = Lyric5.Toolchain.CCompiler.Locate() ?? throw new InvalidOperationException("no C compiler");
        var standIn = Path.Combine(dir, "lldb-dap" + Lyric5.Toolchain.Target.Host.ExecutableSuffix);
        string[] compile = [source, "-o", standIn];
        var built = Lyric5.Toolchain.ProcessRunner.Run(compiler.Path, compiler.Kind == Lyric5.Toolchain.CCompilerKind.Zig ? ["cc", .. compile] : compile, TimeSpan.FromMinutes(10));
        Assert.True(built.ExitCode == 0, built.Stderr);

        using var dap = new Session(("LYRIC_LLDB_DAP", standIn));
        var answer = dap.Response(dap.Send("initialize", new JsonObject { ["adapterID"] = "lyric" }));
        Assert.False((bool?)answer["success"]);
        // it never spoke: it ended as it started, only later than the first moments watched
        Assert.Equal($"lldb-dap at '{standIn}' ended as it started (exit 3)", (string?)answer["message"]);
        Assert.NotNull(dap.Until(m => (string?)m["event"] == "terminated", "the end of the session"));
    }

    /// <summary>An lldb-dap that sent a message before it ended did start: it "ended", not "ended as it started". A stand-in that
    /// sleeps 0.8 s, writes an event and exits with 3.</summary>
    [Fact]
    public void An_lldb_dap_that_spoke_before_it_ended_is_not_said_to_have_ended_as_it_started()
    {
        var dir = TestDirectories.Fresh("lyric5-dap-spoke-");
        var source = Path.Combine(dir, "spoke.c");
        File.WriteAllText(source, "#include <stdio.h>\n#ifdef _WIN32\n#include <windows.h>\n#include <io.h>\n#include <fcntl.h>\n#else\n#include <unistd.h>\n#endif\n"
            + "int main(void) {\n#ifdef _WIN32\n    _setmode(_fileno(stdout), _O_BINARY);\n    Sleep(800);\n#else\n    usleep(800000);\n#endif\n"
            + "    fputs(\"Content-Length: 46\\r\\n\\r\\n{\\\"type\\\":\\\"event\\\",\\\"seq\\\":1,\\\"event\\\":\\\"initialized\\\"}\", stdout);\n"
            + "    fflush(stdout);\n#ifdef _WIN32\n    Sleep(300);\n#else\n    usleep(300000);\n#endif\n    return 3;\n}\n");
        var compiler = Lyric5.Toolchain.CCompiler.Locate() ?? throw new InvalidOperationException("no C compiler");
        var standIn = Path.Combine(dir, "lldb-dap" + Lyric5.Toolchain.Target.Host.ExecutableSuffix);
        string[] compile = [source, "-o", standIn];
        var built = Lyric5.Toolchain.ProcessRunner.Run(compiler.Path, compiler.Kind == Lyric5.Toolchain.CCompilerKind.Zig ? ["cc", .. compile] : compile, TimeSpan.FromMinutes(10));
        Assert.True(built.ExitCode == 0, built.Stderr);

        using var dap = new Session(("LYRIC_LLDB_DAP", standIn));
        var answer = dap.Response(dap.Send("initialize", new JsonObject { ["adapterID"] = "lyric" }));
        Assert.False((bool?)answer["success"]);
        Assert.Equal($"lldb-dap at '{standIn}' ended (exit 3)", (string?)answer["message"]);
    }

    /// <summary>
    /// A read of lldb-dap's output that THROWS — a header that is none, or a message cut off —
    /// ends the session like the end of the output does: the open request is answered with why and
    /// the editor is told the session is over. A stand-in that writes either after 0.8 s: the first
    /// stays running and is stopped, the second exits with 3.
    /// </summary>
    [Theory]
    [InlineData("nonsense\\n", 60000)]
    [InlineData("Content-Length: 100\\n\\nabc", 0)]
    public void An_lldb_dap_whose_output_cannot_be_read_is_said_and_the_session_ended(string written, int stays)
    {
        var dir = TestDirectories.Fresh("lyric5-dap-unread-");
        var source = Path.Combine(dir, "unread.c");
        File.WriteAllText(source, "#include <stdio.h>\n#ifdef _WIN32\n#include <windows.h>\n#define lyr_sleep(ms) Sleep(ms)\n"
            + "#else\n#include <unistd.h>\n#define lyr_sleep(ms) usleep((ms) * 1000)\n#endif\n"
            + "int main(void) {\n    lyr_sleep(800);\n    fputs(\"" + written + "\", stdout);\n    fflush(stdout);\n"
            + "    lyr_sleep(" + stays + ");\n    return 3;\n}\n");
        var compiler = Lyric5.Toolchain.CCompiler.Locate() ?? throw new InvalidOperationException("no C compiler");
        var standIn = Path.Combine(dir, "lldb-dap" + Lyric5.Toolchain.Target.Host.ExecutableSuffix);
        string[] compile = [source, "-o", standIn];
        var built = Lyric5.Toolchain.ProcessRunner.Run(compiler.Path, compiler.Kind == Lyric5.Toolchain.CCompilerKind.Zig ? ["cc", .. compile] : compile, TimeSpan.FromMinutes(10));
        Assert.True(built.ExitCode == 0, built.Stderr);

        using var dap = new Session(("LYRIC_LLDB_DAP", standIn));
        var answer = dap.Response(dap.Send("initialize", new JsonObject { ["adapterID"] = "lyric" }));
        Assert.False((bool?)answer["success"]);
        var why = (string)answer["message"]!;
        if (stays == 0) Assert.Equal($"lldb-dap at '{standIn}' ended (exit 3)", why);
        else Assert.StartsWith($"lldb-dap at '{standIn}' could not be read and was stopped: ", why);
        Assert.NotNull(dap.Until(m => (string?)m["event"] == "terminated", "the end of the session"));
    }
}
