using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>console = false</c> in <c>[[bin]]</c>: on Windows the program opens no console window.
/// What it writes still arrives where its streams lead; with none it is lost, and the program
/// ends as every program does.
/// </summary>
[Collection("console")]
public class ConsoleSwitchTests
{
    private const string Manifest = AppManifest + "\n[[bin]]\nname = \"editor\"\nentry = \"src/editor.lyr\"\nconsole = false\n";
    private const string Says = "import std.io { println };\n\nfn main(): void {\n    println(\"said\");\n}\n";
    private const string Panics = "import std.io { println };\n\nfn main(): void {\n    println(\"before\");\n    panic(\"the editor gave up\");\n}\n";

    private const string Overflows = "import std.io { println };\n\nfn down(n: int): int {\n    return down(n + 1) + 1;\n}\n\nfn main(): void {\n    println(down(0));\n}\n";

    private static string AppPackage(string manifest = Manifest, string editor = Says) =>
        Package(("lyric.toml", manifest), ("src/main.lyr", Says), ("src/editor.lyr", editor));

    private static string Binary(string dir, string name, Target? target = null)
    {
        var built = target ?? Target.Host;
        return Path.Combine(dir, "out", "debug", built.Triple, name + built.ExecutableSuffix);
    }

    /// <summary>The subsystem a PE header asks for: 2 a window program, 3 a console program.</summary>
    private static int Subsystem(string file)
    {
        var bytes = File.ReadAllBytes(file);
        var header = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0x3c));
        return BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(header + 24 + 68));
    }

    private static bool WindowsWithZig => OperatingSystem.IsWindows() && CCompiler.Locate() is { Kind: CCompilerKind.Zig };

    [Fact]
    public void The_program_is_linked_for_windows_and_the_others_stay_console_programs()
    {
        if (CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var windows = Target.Parse("x86_64-windows-gnu");
        var dir = AppPackage();
        var (exit, _, error) = Run("build", "-C", dir, "--target", windows.Triple);
        Assert.True(exit == 0, error);
        Assert.Equal(2, Subsystem(Binary(dir, "editor", windows)));
        Assert.Equal(3, Subsystem(Binary(dir, "app", windows)));

        // taken back, the binary is linked again
        File.WriteAllText(Path.Combine(dir, "lyric.toml"), Manifest.Replace("console = false", "console = true"));
        (exit, _, error) = Run("build", "-C", dir, "--target", windows.Triple);
        Assert.True(exit == 0, error);
        Assert.Equal(3, Subsystem(Binary(dir, "editor", windows)));
    }

    /// <summary>Built by its file, the program is the one the manifest names.</summary>
    [Fact]
    public void The_file_of_the_program_builds_it_alike()
    {
        if (!WindowsWithZig) return;
        var dir = AppPackage();
        var (exit, _, error) = Run("build", Path.Combine(dir, "src", "editor.lyr"));
        Assert.True(exit == 0, error);
        Assert.Equal(2, Subsystem(Binary(dir, "editor")));
    }

    /// <summary>A package with its <c>src/main.lyr</c> alone writes that program out as a
    /// <c>[[bin]]</c> to say it of it.</summary>
    [Fact]
    public void The_packages_own_program_takes_it_written_out()
    {
        if (!WindowsWithZig) return;
        var dir = Package(("lyric.toml", AppManifest + "\n[[bin]]\nname = \"app\"\nentry = \"src/main.lyr\"\nconsole = false\n"),
            ("src/main.lyr", Says));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        Assert.Equal(2, Subsystem(Binary(dir, "app")));
    }

    [Fact]
    public void Another_target_takes_the_manifest_and_changes_nothing()
    {
        if (CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var (exit, _, error) = Run("build", "-C", AppPackage(), "--target", "x86_64-linux-gnu", "-v", "--color", "never");
        Assert.True(exit == 0, error);
        Assert.DoesNotContain("--subsystem", error);
    }

    [Theory]
    [InlineData("console = \"no\"", "LYR-PKG0002", "true or false")]
    [InlineData("window = true", "LYR-PKG0003", "window")]
    public void The_key_is_a_boolean(string line, string code, string says)
    {
        var (exit, _, error) = Run("build", "-C", AppPackage(Manifest.Replace("console = false", line)), "--color", "never");
        Assert.NotEqual(0, exit);
        Assert.Contains(code, error);
        Assert.Contains(says, error);
    }

    [Fact]
    public void What_it_writes_arrives_where_its_streams_lead()
    {
        if (!WindowsWithZig) return;
        var dir = AppPackage(editor: Panics);
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        var ran = ProcessRunner.Run(Binary(dir, "editor"), [], TimeSpan.FromMinutes(1));
        Assert.Equal(101, ran.ExitCode);
        Assert.Contains("before", ran.Stdout);
        Assert.Contains("the editor gave up", ran.Stderr);
    }

    /// <summary><c>lyric run</c> shows what a window program writes, as for any other.</summary>
    [Fact]
    public void Lyric_run_shows_what_it_writes()
    {
        if (!WindowsWithZig) return;
        var dir = AppPackage(editor: Panics);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var argument in new[] { Path.Combine(AppContext.BaseDirectory, "lyric.dll"), "run", "-C", dir, "--bin", "editor", "-q" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(TimeSpan.FromMinutes(5)), "lyric run did not end");
        Assert.Equal(101, process.ExitCode);
        Assert.Contains("before", output.Result);
        Assert.Contains("the editor gave up", error.Result);
    }

    /// <summary>What <c>lyric run</c> does where its own streams are a console's, which the
    /// program cannot write to: each is passed through, a line's beginning too.</summary>
    [Fact]
    public void Streams_of_a_console_are_passed_through()
    {
        if (!WindowsWithZig) return;
        const string asks = "import std.io { print, println, eprint, stdin };\n\n"
            + "fn main(): void {\n    print(\"name? \");\n    var input = stdin();\n"
            + "    let name = try! input.readLine();\n    println(\"hello \" + (name ?? \"nobody\"));\n"
            + "    eprint(\"done\");\n}\n";
        var dir = AppPackage(editor: asks);
        var (exit, _, said) = Run("build", "-C", dir);
        Assert.True(exit == 0, said);

        var output = new StringWriter();
        var error = new StringWriter();
        var ended = ProcessRunner.RunRelayed(Binary(dir, "editor"), [], null, output, error, new StringReader("Zoë\n"));
        Assert.Equal(0, ended);
        Assert.Equal("name? hello Zoë\n", output.ToString());
        Assert.Equal("done", error.ToString());
    }

    /// <summary>Started with no standard streams — from the desktop, as a service —, the report has
    /// nowhere to go: the program ends with its code and waits for nobody.</summary>
    [Theory]
    [InlineData(Panics)]
    [InlineData(Overflows)]
    public void Without_streams_a_panic_ends_the_program(string editor)
    {
        if (!WindowsWithZig) return;
        var dir = AppPackage(editor: editor);
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);

        using var program = NoStreams.Start(Binary(dir, "editor"), dir);
        Assert.Equal(101, program.ExitCode(TimeSpan.FromSeconds(30)));
    }

    /// <summary>The Book's way to keep that report: a hook the package's own C sets.</summary>
    [Fact]
    public void A_hook_of_the_packages_C_keeps_the_report()
    {
        if (!WindowsWithZig) return;
        const string hook = "#include <lyr/panic.h>\n#include <stdio.h>\n\n"
            + "static void write_report(const LyrPanicInfo *info, void *context) {\n    (void)context;\n"
            + "    FILE *log = fopen(\"panic.log\", \"a\");\n    if (log == NULL) return;\n"
            + "    fprintf(log, \"panic [%s]: %s\\n%s\", info->code, info->message, info->backtrace);\n"
            + "    fclose(log);\n}\n\n"
            + "void keep_panic_reports(void) { lyr_set_panic_hook(write_report, NULL); }\n";
        const string editor = "extern \"C\" {\n    fn keep_panic_reports(): void;\n}\n\n"
            + "fn main(): void {\n    keep_panic_reports();\n    panic(\"the editor gave up\");\n}\n";
        var dir = Package(("lyric.toml", Manifest + "\n[native]\nsources = [\"native/*.c\"]\n"),
            ("src/main.lyr", Says), ("src/editor.lyr", editor), ("native/log.c", hook));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);

        using var program = NoStreams.Start(Binary(dir, "editor"), dir);
        Assert.Equal(101, program.ExitCode(TimeSpan.FromSeconds(30)));
        var kept = File.ReadAllText(Path.Combine(dir, "panic.log"));
        Assert.Contains("panic [LYR-RT0008]: the editor gave up", kept);
        Assert.Contains("    at ", kept);
    }

    /// <summary>A program started with no standard streams, as one started from the desktop is.</summary>
    private sealed class NoStreams : IDisposable
    {
        private readonly Process _process;
        private NoStreams(Process process) => _process = process;

        public static NoStreams Start(string file, string directory)
        {
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Flags = 0x100 /* STARTF_USESTDHANDLES, all none */ };
            var command = new StringBuilder($"\"{file}\"");
            // DETACHED_PROCESS: a console program gets no console of the test's to write to
            if (!CreateProcessW(null, command, 0, 0, false, 0x8, 0, directory, ref startup, out var made))
                throw new InvalidOperationException($"could not start {file}: {Marshal.GetLastWin32Error()}");
            var process = Process.GetProcessById(made.ProcessId);
            _ = process.SafeHandle; // held, so that the exit code can be asked for after the end
            CloseHandle(made.Thread);
            CloseHandle(made.Process);
            return new NoStreams(process);
        }

        public int ExitCode(TimeSpan limit)
        {
            Assert.True(_process.WaitForExit(limit), "the program did not end");
            return _process.ExitCode;
        }

        public void Dispose()
        {
            if (!_process.HasExited) _process.Kill();
            _process.Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int Size;
            public nint Reserved, Desktop, Title;
            public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public short ShowWindow, Reserved2Size;
            public nint Reserved2, StandardInput, StandardOutput, StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public nint Process, Thread;
            public int ProcessId, ThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessW(string? application, StringBuilder command, nint processAttributes,
            nint threadAttributes, bool inherit, uint flags, nint environment, string? directory, ref StartupInfo startup,
            out ProcessInformation made);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    }
}
