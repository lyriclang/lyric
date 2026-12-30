using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Lyric5.Toolchain;

public enum CCompilerKind { Zig, Clang, Gcc }

/// <summary>
/// A C compiler the toolchain can drive. <see cref="Locate()"/> takes
/// <c>LYRIC_CC</c> when set, otherwise the zig <c>lyric toolchain install zig</c>
/// put under the home, otherwise the first of <c>zig</c>, <c>clang</c> and
/// <c>gcc</c> on the PATH that answers for its version.
/// </summary>
public sealed record CCompiler(CCompilerKind Kind, string Path, string Version)
{
    public string Name => Kind switch
    {
        CCompilerKind.Zig => "zig",
        CCompilerKind.Clang => "clang",
        _ => "gcc",
    };

    /// <summary>Only zig cc cross-compiles without a sysroot; clang and gcc build for the host.</summary>
    public bool CanCrossCompile => Kind == CCompilerKind.Zig;

    /// <summary>What goes into every cache key: a different compiler binary is a different build.</summary>
    public string Identity => $"{Kind}|{Path}|{Version}";

    /// <summary>The architecture the compiler's binary is built for, as a triple names it —
    /// <c>x86_64</c>, <c>aarch64</c> —; <c>null</c> where its header says neither, for a script, or
    /// for a binary that carries both. zig cc without <c>-target</c> builds for its own
    /// architecture, which is not this process's under Rosetta or Windows' emulation.</summary>
    public string? Architecture => ExecutableArchitecture(Path);

    public static CCompiler? Locate() => Locate(Environment.GetEnvironmentVariable("LYRIC_CC"));

    /// <summary>As <see cref="Locate()"/>, and <paramref name="unstarted"/> is the first candidate
    /// that could not be started — what a caller that needs a compiler and got none says.</summary>
    public static CCompiler? Locate(out ProcessStartException? unstarted) =>
        Locate(Environment.GetEnvironmentVariable("LYRIC_CC"), LyricHome.Root, out unstarted);

    /// <summary>The architecture in an executable's header: ELF's machine, Mach-O's CPU type, or
    /// PE's machine.</summary>
    public static string? ExecutableArchitecture(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            Span<byte> head = stackalloc byte[64];
            if (file.ReadAtLeast(head, 64, throwOnEndOfStream: false) < 64) return null;
            var magic = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head);
            if (magic == 0x464c457f)
                return System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(head[18..]) switch { 0x3e => "x86_64", 0xb7 => "aarch64", _ => null };
            if (magic == 0xfeedfacf)
                return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) switch { 0x01000007 => "x86_64", 0x0100000c => "aarch64", _ => null };
            if (head[0] == 'M' && head[1] == 'Z')
            {
                file.Position = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head[60..]);
                Span<byte> pe = stackalloc byte[6];
                if (file.ReadAtLeast(pe, 6, throwOnEndOfStream: false) < 6 || pe[0] != 'P' || pe[1] != 'E') return null;
                return System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(pe[4..]) switch { 0x8664 => "x86_64", 0xaa64 => "aarch64", _ => null };
            }
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static CCompiler? Locate(string? chosen) => Locate(chosen, LyricHome.Root);

    /// <summary>The compiler <paramref name="chosen"/> names; else the zig installed under the home
    /// <paramref name="home"/> in the version this toolchain pins; else the first of <c>zig</c>,
    /// <c>clang</c> and <c>gcc</c> on the PATH.</summary>
    public static CCompiler? Locate(string? chosen, string home) => Locate(chosen, home, out _);

    /// <summary>A candidate that cannot be started is passed over like one that is not there, and
    /// the first such is <paramref name="unstarted"/>.</summary>
    public static CCompiler? Locate(string? chosen, string home, out ProcessStartException? unstarted)
    {
        unstarted = null;
        if (!string.IsNullOrWhiteSpace(chosen)) return Probe(chosen, KindOf(chosen), ref unstarted);
        return InstalledZig(home, ref unstarted) ?? Probe("zig", CCompilerKind.Zig, ref unstarted)
            ?? Probe("clang", CCompilerKind.Clang, ref unstarted) ?? Probe("gcc", CCompilerKind.Gcc, ref unstarted);
    }

    /// <summary>A specific kind, for profiles that require one (the sanitizer profiles need clang).</summary>
    public static CCompiler? Locate(CCompilerKind kind) => Locate(kind, out _);

    public static CCompiler? Locate(CCompilerKind kind, out ProcessStartException? unstarted)
    {
        unstarted = null;
        return kind switch
        {
            CCompilerKind.Zig => InstalledZig(LyricHome.Root, ref unstarted) ?? Probe("zig", kind, ref unstarted),
            CCompilerKind.Clang => Probe("clang", kind, ref unstarted),
            _ => Probe("gcc", kind, ref unstarted),
        };
    }

    /// <summary>The pinned zig under the home <paramref name="home"/>, where it is installed and answers.</summary>
    public static CCompiler? InstalledZig(string home)
    {
        ProcessStartException? unstarted = null;
        return InstalledZig(home, ref unstarted);
    }

    private static CCompiler? InstalledZig(string home, ref ProcessStartException? unstarted) =>
        LyricHome.InstalledZig(home) is { } binary ? Probe(binary, CCompilerKind.Zig, ref unstarted) : null;

    private static CCompilerKind KindOf(string command)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(command);
        if (name.StartsWith("zig", StringComparison.Ordinal)) return CCompilerKind.Zig;
        if (name.StartsWith("clang", StringComparison.Ordinal)) return CCompilerKind.Clang;
        return CCompilerKind.Gcc;
    }

    /// <summary>The compiler's own version line, asked once per installed binary: the answer is
    /// memoized under the binary's path, size and time, because starting `zig version` costs
    /// 25 ms — half of what a warm build may cost in all.</summary>
    private static CCompiler? Probe(string command, CCompilerKind kind, ref ProcessStartException? unstarted)
    {
        var path = FindOnPath(command);
        if (path is null) return null;
        var version = kind == CCompilerKind.Zig ? "version" : "--version";
        string first;
        try
        {
            // a run that did not happen throws out of Memo, and so is not remembered
            first = UserCache.Memo("compiler-version", UserCache.FileStamp(path), () =>
            {
                var result = ProcessRunner.Run(path, [version], TimeSpan.FromSeconds(10));
                return result.ExitCode != 0 ? "" : result.Stdout.Split('\n', 2)[0].Trim();
            });
        }
        catch (TimeoutException) { return null; }
        catch (ProcessStartException failure)
        {
            unstarted ??= failure;
            return null;
        }
        return first.Length == 0 ? null : new CCompiler(kind, path, first);
    }

    /// <summary>Resolves a command against PATH, the way a shell would.</summary>
    public static string? FindOnPath(string command)
    {
        if (System.IO.Path.IsPathRooted(command)) return File.Exists(command) ? command : null;

        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ""] : [""];
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var directory in directories)
        {
            foreach (var extension in extensions)
            {
                var candidate = System.IO.Path.Combine(directory, command + extension);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    public override string ToString() => $"{Name} {Version} ({Path})";
}

/// <summary>A child process that did not start — no memory, no right to run it, no such file.
/// The system's answer, not a fault of the toolchain, so it is said as one.</summary>
public sealed class ProcessStartException(string file, Win32Exception cause)
    : Win32Exception(cause.NativeErrorCode, $"'{file}' could not be started: {Reason(cause)}")
{
    /// <summary>The system's own words. .NET wraps them in a sentence that names the file and the
    /// directory again.</summary>
    private static string Reason(Win32Exception cause) =>
        new Win32Exception(cause.NativeErrorCode).Message.TrimEnd('.', ' ');
}

/// <summary>Runs a process to completion and captures both streams.</summary>
public static class ProcessRunner
{
    public sealed record Result(int ExitCode, string Stdout, string Stderr);

    /// <summary>What a captured stream is read as: UTF-8, what a Lyric program writes and
    /// the C toolchain too. Left to the default, Windows read it in the console's code page, and
    /// a program's 'é' came back as two characters of CP437.</summary>
    private static readonly System.Text.Encoding Utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Runs <paramref name="file"/> with an empty standard input — what it reads ends at
    /// once, so nothing waits on the caller's — and answers its exit code and both streams. A
    /// process that outlives <paramref name="timeout"/> is killed, and the exception carries what
    /// it looked like before that — see <see cref="State"/> — and the end of what it wrote.</summary>
    public static Result Run(string file, IEnumerable<string> arguments, TimeSpan timeout, string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        if (environment is not null)
        {
            foreach (var (key, value) in environment) info.Environment[key] = value;
        }

        using var process = Start(info);
        process.StandardInput.Close();
        var stdout = new Reading(process.StandardOutput, "stdout");
        var stderr = new Reading(process.StandardError, "stderr");
        if (!process.WaitForExit(timeout))
        {
            var state = State(process, stdout, stderr);
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            process.WaitForExit(TimeSpan.FromSeconds(15));
            throw new TimeoutException($"{file} did not finish within {timeout.TotalSeconds:0} s"
                + state + Tail(stdout) + Tail(stderr));
        }
        process.WaitForExit();
        stdout.Join();
        stderr.Join();
        return new Result(process.ExitCode, stdout.Text, stderr.Text);
    }

    /// <summary>One redirected stream of a child, read on a thread of its own. Not with the
    /// stream's asynchronous reads: those need a thread of the pool, and in a process whose pool is
    /// busy — a test suite, a parallel build — nobody then read, so a child that had filled its
    /// pipe (4 KiB on Windows) waited in its write until it was killed.</summary>
    private sealed class Reading
    {
        private readonly StringBuilder _text = new();
        private readonly Thread _thread;

        public Reading(StreamReader stream, string name)
        {
            Name = name;
            _thread = OwnThread(name, () =>
            {
                var chunk = new char[4096];
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    lock (_text) _text.Append(chunk, 0, read);
                }
            });
        }

        public string Name { get; }

        /// <summary>What has been read so far.</summary>
        public string Text
        {
            get { lock (_text) return _text.ToString(); }
        }

        public void Join() => _thread.Join();

        public void Join(TimeSpan limit) => _thread.Join(limit);
    }

    /// <summary>A thread of its own that reads a child's stream to its end; a stream closed
    /// under it, when the process is given up, ends it too.</summary>
    private static Thread OwnThread(string stream, Action read)
    {
        var thread = new Thread(() =>
        {
            try { read(); }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        }) { IsBackground = true, Name = "a child's " + stream };
        thread.Start();
        return thread;
    }

    /// <summary>What a process that did not end looks like, taken before it is killed: the
    /// description of <see cref="Describe"/> and how much of its output was read.</summary>
    private static string State(Process process, Reading stdout, Reading stderr) =>
        "\n--- before it was killed:" + Describe(process)
        + $"\nread so far: stdout {Utf8.GetByteCount(stdout.Text)} bytes, stderr {Utf8.GetByteCount(stderr.Text)} bytes";

    /// <summary>What a running process looks like, one line each: its age and CPU time, each
    /// thread's state, and the thread pool of this process. A value the system does not give is
    /// named as such; none of them waits.</summary>
    public static string Describe(Process process)
    {
        var report = new StringBuilder();
        void Line(Func<string> text)
        {
            try { report.Append('\n').Append(text()); }
            catch (Exception exception) { report.Append("\nnot known: ").Append(exception.Message); }
        }

        Line(() => $"process {process.Id}, age {(DateTime.Now - process.StartTime).TotalSeconds:0.0} s");
        Line(() => $"CPU time {process.TotalProcessorTime.TotalSeconds:0.00} s");
        Line(() =>
        {
            process.Refresh();
            var threads = process.Threads.Cast<ProcessThread>().ToList();
            // a running process has one at least: a system that gives none does not let them be read
            if (threads.Count == 0) return UnlistedThreads;
            var lines = new StringBuilder($"{threads.Count} threads");
            foreach (var thread in threads.Take(32))
            {
                // unsigned: where a thread is named by an address, the low half may have the sign bit
                lines.Append($"\n  thread {unchecked((uint)thread.Id)}: {Known(() => thread.ThreadState.ToString())}");
                if (Known(() => thread.ThreadState.ToString()) == nameof(System.Diagnostics.ThreadState.Wait))
                    lines.Append($" ({Known(() => thread.WaitReason.ToString())})");
                lines.Append($", CPU {Known(() => $"{thread.TotalProcessorTime.TotalSeconds:0.00} s")}");
            }
            return lines.ToString();
        });
        Line(() =>
        {
            ThreadPool.GetAvailableThreads(out var free, out _);
            ThreadPool.GetMaxThreads(out var most, out _);
            return $"this process's thread pool: {ThreadPool.ThreadCount} threads, {free} of {most} free, {ThreadPool.PendingWorkItemCount} work items queued";
        });
        return report.ToString();
    }

    private const string UnlistedThreads = "threads not known: this system does not list another process's threads";

    private static string Known(Func<string> value)
    {
        try { return value(); }
        catch (Exception) { return "not known"; }
    }

    /// <summary>The last lines a killed process wrote to one stream. A stream that does not close —
    /// another process holds it — is given up after a while, and what was read is shown.</summary>
    private static string Tail(Reading stream)
    {
        stream.Join(TimeSpan.FromSeconds(15));
        var text = stream.Text;
        if (text.Length == 0) return "";
        var lines = text.TrimEnd().Split('\n');
        return $"\n--- {stream.Name}, its last lines:\n" + string.Join('\n', lines[Math.Max(0, lines.Length - 20)..]);
    }

    /// <summary>Runs a program on the caller's own console — its output is the user's, not the
    /// toolchain's — and answers its exit code. <c>lyric run</c>.</summary>
    public static int RunInherited(string file, IEnumerable<string> arguments, string? workingDirectory = null)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Start(info);
        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary>Runs a program linked without a console (<c>console = false</c>). Windows hands it
    /// no handle of a console's, so what stands on the caller's console is passed through here; a
    /// file or a pipe the program gets itself, as any program does. <c>lyric run</c>.</summary>
    public static int RunWindow(string file, IEnumerable<string> arguments, string? workingDirectory = null)
    {
        bool output = !Console.IsOutputRedirected, error = !Console.IsErrorRedirected, input = !Console.IsInputRedirected;
        // a console is spoken to in UTF-16, which every code page leaves whole and none is set for
        if (OperatingSystem.IsWindows())
        {
            if (output || error) Console.OutputEncoding = System.Text.Encoding.Unicode;
            if (input) Console.InputEncoding = System.Text.Encoding.Unicode;
        }
        return RunRelayed(file, arguments, workingDirectory,
            output ? Console.Out : null, error ? Console.Error : null, input ? Console.In : null);
    }

    /// <summary>Runs a program with streams of the caller's, each passed through as it comes and not
    /// by lines; <c>null</c> for a stream the program is to get itself.</summary>
    public static int RunRelayed(string file, IEnumerable<string> arguments, string? workingDirectory,
        TextWriter? output, TextWriter? error, TextReader? input)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
            RedirectStandardInput = input is not null,
            RedirectStandardOutput = output is not null,
            RedirectStandardError = error is not null,
        };
        if (input is not null) info.StandardInputEncoding = Utf8;
        if (output is not null) info.StandardOutputEncoding = Utf8;
        if (error is not null) info.StandardErrorEncoding = Utf8;
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Start(info);
        // Ctrl+C at a console reaches no program without one: it is ended from here
        ConsoleCancelEventHandler end = (_, _) =>
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
        };
        Console.CancelKeyPress += end;
        var passing = new List<Task>();
        if (output is not null) passing.Add(Task.Run(() => Pass(process.StandardOutput, output)));
        if (error is not null) passing.Add(Task.Run(() => Pass(process.StandardError, error)));
        if (input is not null)
        {
            var to = process.StandardInput;
            // a background thread: it may still wait for a line when the program has ended
            new Thread(() =>
            {
                try
                {
                    Pass(input, to);
                    to.Close();
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }) { IsBackground = true }.Start();
        }
        process.WaitForExit();
        // a program of its own that holds the pipe open does not hold the caller
        Task.WaitAll([.. passing], TimeSpan.FromSeconds(2));
        Console.CancelKeyPress -= end;
        return process.ExitCode;
    }

    private static void Pass(TextReader from, TextWriter to)
    {
        var chunk = new char[4096];
        int read;
        while ((read = from.Read(chunk, 0, chunk.Length)) > 0)
        {
            to.Write(chunk, 0, read);
            to.Flush();
        }
    }

    /// <summary>Runs a program and passes on what it writes as it writes it, line by line —
    /// to writers rather than to the console, so a caller that redirects the console gets it —;
    /// answers its exit code. <c>lyric test</c>'s program.</summary>
    public static int Stream(string file, IEnumerable<string> arguments, TextWriter output, TextWriter error,
        string? workingDirectory = null) =>
        Stream(file, arguments, output.WriteLine, error.WriteLine, workingDirectory);

    /// <summary>As the other, each line to a callback of its own — one at a time, never two at once —
    /// and with variables added to the program's environment (what <c>lyric test --json</c> passes).
    /// A callback that throws is not called again; the program is still read to its end, and the
    /// exception is the caller's once it ended.</summary>
    public static int Stream(string file, IEnumerable<string> arguments, Action<string> output, Action<string> error,
        string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
            UseShellExecute = false,
        };
        if (workingDirectory is not null) info.WorkingDirectory = workingDirectory;
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) info.Environment[name] = value;
        using var process = Start(info);
        var gate = new object();
        process.StandardInput.Close();
        ExceptionDispatchInfo? thrown = null;
        Thread Lines(StreamReader stream, string name, Action<string> each) => OwnThread(name, () =>
        {
            while (stream.ReadLine() is { } line)
            {
                lock (gate)
                {
                    // after a callback threw, the stream is still read: a child whose pipe nobody
                    // empties waits in its write for ever
                    if (thrown is not null) continue;
                    try { each(line); }
                    catch (Exception exception) { thrown = ExceptionDispatchInfo.Capture(exception); }
                }
            }
        });
        var outputs = Lines(process.StandardOutput, "stdout", output);
        var errors = Lines(process.StandardError, "stderr", error);
        process.WaitForExit();
        outputs.Join();
        errors.Join();
        thrown?.Throw();
        return process.ExitCode;
    }

    private static Process Start(ProcessStartInfo info)
    {
        try { return Process.Start(info) ?? throw new InvalidOperationException($"could not start {info.FileName}"); }
        catch (Win32Exception cause) { throw new ProcessStartException(info.FileName, cause); }
    }

    /// <summary>Starts a program with this process's standard streams and does not wait for it: <c>run --watch</c> ends it and
    /// starts another. The caller disposes the process.</summary>
    public static Process StartInherited(string file, IEnumerable<string> arguments, string? workingDirectory = null)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Start(info);
    }

    public static Result? TryRun(string file, IEnumerable<string> arguments, TimeSpan timeout)
    {
        try { return Run(file, arguments, timeout); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }
}
