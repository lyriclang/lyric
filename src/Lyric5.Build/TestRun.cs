using System.Text;
using Lyric.AST;
using Lyric.Compiler;
using Lyric.Ir;
using Lyric5.Doc;
using Lyric5.Toolchain;

namespace Lyric5.Build;

/// <summary>One test <c>lyric test</c> runs: the function, by its module's path and its name,
/// whether it says it throws, why it is skipped, if it is, how many seconds it may take, and
/// whether it runs beside the others that say so (<c>@Test { skip = "…", timeout = 10, parallel =
/// true }</c>; 60 unless it says, not parallel).</summary>
public sealed record TestCase(string Module, string Function, bool Throws, string Skip, long Timeout = 60, bool Parallel = false)
{
    /// <summary>How the run names it: <c>app.tests.math.adds</c>.</summary>
    public string Name => $"{Module}.{Function}";
}

/// <summary>
/// <c>lyric test</c>: every function the package marks
/// <c>@Test</c> — in its modules under <c>src/</c>, and under <c>tests/</c> — built into one
/// program and run. The program is ordinary Lyric: a module the toolchain writes, which hands the
/// tests to <c>std.test.run</c>; that runs each in a task of its own and answers the exit.
/// </summary>
public static partial class TestRun
{
    /// <summary>The module the toolchain writes the program into, in the package's namespace: the
    /// tests it imports need not be <c>pub</c>, only not <c>private</c>.</summary>
    public const string DriverModule = "__tests__";

    /// <summary>The exit of a test program that wants to be started again: a test outlived its time,
    /// which only the end of the process stops, and tests are still to run. std.test writes how far
    /// it came into the file <c>LYRIC_TEST_STATE</c> names and reads it at its start.</summary>
    private const int RestartExit = 75;

    /// <summary>Whether <paramref name="name"/> is among those <paramref name="filters"/> choose: it
    /// holds one of them, or there are none.</summary>
    internal static bool Chosen(string name, IReadOnlyList<string> filters) =>
        filters.Count == 0 || filters.Any(f => name.Contains(f, StringComparison.Ordinal));

    /// <summary>The filters as a finding names them: <c>'a'</c>, <c>'a' or 'b'</c>.</summary>
    internal static string Either(IReadOnlyList<string> filters) =>
        filters.Count == 1 ? $"'{filters[0]}'"
            : string.Join(", ", filters.Take(filters.Count - 1).Select(f => $"'{f}'")) + $" or '{filters[^1]}'";

    /// <summary>Builds the package's tests — those whose name holds one of
    /// <paramref name="filters"/>, all where none is given — and runs them, what they print passed
    /// on as it comes; a test without a timeout of its own gets <paramref name="timeout"/> seconds,
    /// 60 where the command line names none. The answer is the
    /// program's exit: 0 when every test held, 1 when one failed; a refused program is 1
    /// as well, a build that could not run 2. Without <paramref name="run"/> the program is built and
    /// its path printed, and no doc-test is built: each is a program of its own.</summary>
    public static int Run(Project project, BuildProfile profile, Target target, CCompiler compiler, string version,
        IReadOnlyList<string> filters, TextWriter output, TextWriter error, bool run = true, System.Diagnostics.Stopwatch? clock = null,
        int? timeout = null)
    {
        var limit = timeout ?? 60;
        // the scripts first, so that a test may import what they generate
        var (ran, _) = BuildScripts.Run(project, Target.Host, profile, compiler, version, error);
        if (ran != 0) return ran;
        // the tests as the source says them, where it can: then the package is compiled once, with the tests. A whole run
        // checks every module, so where the tests leave one out it is compiled to find them, which checks it (-f leaves
        // those out and says so)
        var scan = TestScan.Read(project, limit);
        if (scan is not null && filters.Count == 0 && scan.Unreached(scan.Tests).Count > 0) scan = null;
        var tests = scan?.Tests ?? Discover(project, error, limit);
        if (tests is null) return 1;
        var (docs, unread) = DocTestsOf(project);
        var chosen = tests.Where(t => Chosen(t.Name, filters)).ToList();
        var chosenDocs = run ? docs.Where(d => Chosen(d.Name, filters)).ToList() : [];
        var chosenUnread = unread.Where(u => Chosen(u.Name, filters)).ToList();
        // a doc-test is built here for this machine only, and what it imports is checked with it
        if (scan is not null && filters.Count > 0) SayUnchecked(scan.Unreached(chosen, target.IsHost ? chosenDocs : []), error);
        if (chosen.Count == 0 && chosenDocs.Count == 0 && chosenUnread.Count == 0)
        {
            // the JSON form's count says it, with nothing run
            if (Lyric.Core.Rendering.RenderStyle.Current.Events is { } none)
                none.Raw("{\"type\":\"tests\",\"version\":1,\"passed\":0,\"failed\":0,\"skipped\":0}");
            // a filter that chooses nothing is a wrong use of the command (14 §1.3), where no filter and no tests is no fault
            if (filters.Count > 0)
            {
                Say.Error(error, "LYR-CLI0003", $"no test's name holds {Either(filters)}");
                return 2;
            }
            if (Lyric.Core.Rendering.RenderStyle.Current.Events is null) output.WriteLine("no tests");
            return 0;
        }
        // the filters that choose nothing where others do: the run goes on with those, and says which
        var known = tests.Select(t => t.Name).Concat(run ? docs.Select(d => d.Name) : []).Concat(unread.Select(u => u.Name)).ToList();
        var empty = filters.Where(f => !known.Any(n => n.Contains(f, StringComparison.Ordinal))).ToList();
        if (empty.Count > 0) Say.Warning(error, "LYR-CLI0003", $"no test's name holds {Either(empty)}");
        // a doc-test is a program of its own, built and run here; its outcome joins the others in
        // the one run, so it is counted, named and filtered as they are
        var outcomes = new List<(string, string?)>(chosenUnread.Select(u => (u.Name, (string?)u.Failure)));
        if (target.IsHost)
            outcomes.AddRange(chosenDocs.Select(d => (d.Name, RunDocTest(project, d, profile, target, compiler, version, limit))));
        var program = project with { EntryText = Driver(chosen, outcomes) };
        if (!run)
        {
            var (exit, built) = Pipeline.Build(new BuildRequest(program, profile, target, compiler, version), error);
            if (exit == 0 && built is not null)
            {
                if (clock is not null)
                {
                    BuildStatus.Say("Produced", $"{Pipeline.Shown(built)} ({BuildStatus.Size(new FileInfo(built).Length)})");
                    BuildStatus.Finished(profile, clock.Elapsed);
                    BuildStatus.Summary();
                }
                output.WriteLine(built);
            }
            return exit;
        }
        return BuildAndRun(program, profile, target, compiler, version, output, error, clock, restarts: true);
    }

    /// <summary>What a run of chosen tests did not check: how many modules, their names with
    /// <c>--verbose</c>, and in the JSON form an <c>unchecked</c> event.</summary>
    private static void SayUnchecked(IReadOnlyList<string> modules, TextWriter error)
    {
        if (modules.Count == 0) return;
        if (Lyric.Core.Rendering.RenderStyle.Current.Events is { } events)
        {
            events.Unchecked(modules);
            return;
        }
        error.WriteLine(modules.Count == 1 ? "1 module no chosen test reaches is not checked"
            : $"{modules.Count} modules no chosen test reaches are not checked");
        if (BuildStatus.Verbose)
            foreach (var module in modules) error.WriteLine($"  {module}");
    }

    /// <summary>The doc-tests of the package's modules under <c>src/</c>, module by module in the
    /// order of their paths; and, for a module whose comments hold a snippet the Book's form
    /// refuses, a test of its own that fails with what is wrong.</summary>
    internal static (List<DocTest> Docs, List<(string Name, string Failure)> Unread) DocTestsOf(Project project)
    {
        var manifest = project.Manifest!;
        var docs = new List<DocTest>();
        var unread = new List<(string, string)>();
        foreach (var file in Files(manifest.SourceRoot))
        {
            var relative = Path.GetRelativePath(manifest.Root, file).Replace('\\', '/');
            var module = Project.ModulePathOf(manifest, file)!;
            try { docs.AddRange(DocTests.Extract(relative, module, File.ReadAllText(file))); }
            catch (InvalidDataException e) { unread.Add(($"doc: {module} ({relative})", e.Message)); }
        }
        return (docs, unread);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^error\[(?<code>LYR-[A-Z]+\d+)\]", System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex ErrorCode();

    [System.Text.RegularExpressions.GeneratedRegex(@"--> \S+?:(?<at>\d+:\d+)")]
    private static partial System.Text.RegularExpressions.Regex Place();

    [System.Text.RegularExpressions.GeneratedRegex(@"\n\s*::: [^\n]*stdlib5[\\/][^\n]*(?:\n(?![ \t]*=[ \t]).*)*")]
    private static partial System.Text.RegularExpressions.Regex StdlibSecondaryLabel();

    public static string StripStdlibSecondary(string text)
    {
        var stripped = StdlibSecondaryLabel().Replace(text, "");
        if (stripped == text) return text;
        var lines = stripped.Split('\n');
        var arrow = Array.FindIndex(lines, l => l.TrimStart().StartsWith("--> ", StringComparison.Ordinal));
        if (arrow < 0) return stripped;
        var spaces = lines[arrow].Length - lines[arrow].TrimStart().Length;
        var colon = lines[arrow].LastIndexOf(':', lines[arrow].LastIndexOf(':') - 1);
        var lineDigits = colon > 0 ? lines[arrow][(colon + 1)..].TakeWhile(char.IsAsciiDigit).Count() : 1;
        var extra = spaces - Math.Max(1, lineDigits);
        if (extra <= 0) return stripped;
        var prefix = new string(' ', extra);
        for (var i = arrow; i < lines.Length; i++)
            if (lines[i].StartsWith(prefix, StringComparison.Ordinal))
                lines[i] = lines[i][extra..];
        return string.Join('\n', lines).TrimEnd('\n') + "\n";
    }

    /// <summary>A doc-test built — and run, where its snippet runs, for at most
    /// <paramref name="timeout"/> seconds, 0 for no limit — beside the package: what is
    /// wrong with it, or <c>null</c> where it does what its fence says.</summary>
    public static string? RunDocTest(Project project, DocTest test, BuildProfile profile, Target target, CCompiler compiler,
        string version, int timeout = 60)
    {
        (int Exit, string? Built, string Said) Build(Project program)
        {
            var said = new StringWriter();
            // the build's findings are the doc-test's to read, as plain text — not the run's to
            // report, nor events of the JSON form
            var style = Lyric.Core.Rendering.RenderStyle.Current;
            Lyric.Core.Rendering.RenderStyle.Current = style with { Events = null, Color = false };
            try
            {
                var (exit, built) = Pipeline.Build(new BuildRequest(program, profile, target, compiler, version) { Prune = false }, said);
                return (exit, built, said.ToString());
            }
            finally { Lyric.Core.Rendering.RenderStyle.Current = style; }
        }
        var (exit, built, said) = Build(project with { EntryText = test.Program });
        // what a failure shows of the build names the source file: the same program laid out in
        // it, built again for its findings alone
        string Placed()
        {
            var source = Path.GetFullPath(Path.Combine(project.Manifest?.Root ?? project.Root, test.File));
            var again = Build(project with { EntryText = test.InPlace, EntryPath = source });
            return again.Exit != 0 ? again.Said : said;
        }
        var snippet = test.Snippet;
        if (snippet.Kind == SnippetKind.Ignore) return null;
        if (snippet.Kind == SnippetKind.CompileFail)
        {
            var codes = ErrorCode().Matches(said).Select(m => m.Groups["code"].Value).Distinct().ToList();
            if (exit == 0) return $"it builds; it should fail with {snippet.Error}";
            if (!codes.SequenceEqual([snippet.Error!])) return $"it should fail with {snippet.Error} alone; the build said:\n{Placed()}";
            if (snippet.Output is { } expected)
            {
                // the place as the Book writes it, whatever file the program was built from
                var text = Place().Replace(said.Replace("\r\n", "\n"), "--> src/main.lyr:${at}").TrimEnd('\n') + "\n";
                if (!expected.Contains(":::", StringComparison.Ordinal))
                    text = StripStdlibSecondary(text);
                if (expected != text) return $"the diagnostic block says\n{expected}the build said\n{text}";
            }
            return null;
        }
        if (exit != 0 || built is null) return $"it does not build:\n{Placed()}";
        if (snippet.Kind == SnippetKind.NoRun) return null;
        ProcessRunner.Result ran;
        try
        {
            ran = ProcessRunner.Run(built, [], timeout > 0 ? TimeSpan.FromSeconds(timeout) : Timeout.InfiniteTimeSpan,
                project.Manifest?.Root ?? project.Root);
        }
        catch (TimeoutException) { return $"timed out after {timeout} s"; }
        if (snippet.Kind == SnippetKind.ShouldPanic)
        {
            if (ran.ExitCode != 101) return $"it exited with {ran.ExitCode}; expected panic exit code 101:\n{ran.Stderr}";
            if (!ran.Stderr.Contains(snippet.Error!, StringComparison.Ordinal))
                return $"expected panic code {snippet.Error} on stderr:\n{ran.Stderr}";
            return null;
        }
        if (ran.ExitCode != 0) return $"it exits with {ran.ExitCode}:\n{ran.Stderr}";
        var printed = ran.Stdout.Replace("\r\n", "\n");
        if (snippet.Output is { } output && output != printed)
            return $"the output block says\n{output}the program printed\n{printed}";
        return null;
    }

    /// <summary>The program built for <paramref name="target"/> and run — on this machine only; for
    /// another, the binary is built and named, as <c>run</c> does (14 §1.1), exit 2. It runs in the
    /// package's directory, wherever <c>lyric</c> was called:
    /// a test reads its package's files by their paths in it, as cargo's do. A test program that
    /// <paramref name="restarts"/> is started again as long as it asks for it.</summary>
    internal static int BuildAndRun(Project program, BuildProfile profile, Target target, CCompiler compiler, string version,
        TextWriter output, TextWriter error, System.Diagnostics.Stopwatch? clock = null, bool restarts = false)
    {
        var (exit, built) = Pipeline.Build(new BuildRequest(program, profile, target, compiler, version), error);
        if (exit != 0 || built is null) return exit;
        if (clock is not null)
        {
            BuildStatus.Finished(profile, clock.Elapsed);
            BuildStatus.Summary();
        }
        if (!target.IsHost)
        {
            Say.Error(error, "LYR-CLI0003", $"'{target.Triple}' is not this machine; the binary is at {built}");
            return 2;
        }
        if (clock is not null) BuildStatus.Say("Running", Pipeline.Shown(built));
        var at = program.Manifest?.Root ?? program.Root;
        Action<string> said = output.WriteLine, complained = error.WriteLine;
        var environment = new Dictionary<string, string>();
        // --json (16 §4): the runner writes a line of the form for each test (std.test, asked by the
        // variable), passed on as it is; what else the program writes becomes an 'output' event
        if (Lyric.Core.Rendering.RenderStyle.Current.Events is { } events)
        {
            said = line =>
            {
                if (line.StartsWith("{\"type\":\"test", StringComparison.Ordinal)) events.Raw(line);
                else events.Output("stdout", line);
            };
            complained = line => events.Output("stderr", line);
            environment["LYRIC_TEST_FORMAT"] = "json";
        }
        // the discovery's heap, where this build was up to date and gave nothing back itself
        FrontEndMemory.Release();
        if (!restarts) return ProcessRunner.Stream(built, [], said, complained, at, environment);

        var state = Path.Combine(Path.GetTempPath(), $"lyric-test-{Guid.NewGuid():n}.state");
        environment["LYRIC_TEST_STATE"] = state;
        var closed = false;
        var passedOn = said;
        said = line =>
        {
            if (IsCount(line)) closed = true;
            passedOn(line);
        };
        try
        {
            return Supervise(state, environment, () =>
            {
                closed = false;
                var code = ProcessRunner.Stream(built, [], said, complained, at, environment);
                return (code, closed);
            }, complained);
        }
        finally
        {
            try { File.Delete(state); }
            catch (IOException) { }
        }
    }

    /// <summary>The variable that tells a test program started again that the one before it ended in a test: its exit code.</summary>
    public const string EndedVariable = "LYRIC_TEST_ENDED";

    /// <summary>Whether a line of the test program is the count that ends its run: the text form's or the JSON form's.</summary>
    internal static bool IsCount(string line) =>
        line.StartsWith("{\"type\":\"tests\"", StringComparison.Ordinal)
        || System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d+ tests?: \d+ passed, \d+ failed, \d+ skipped$");

    /// <summary>
    /// Runs the test program, and again while it ends without its count: <paramref name="start"/> runs it and says
    /// its exit code and whether the count came. A program that asked for it (a test outlived its time) goes on after the test.
    /// One that ended in a test — the state file it keeps names the test — goes on after that, which the next process reports
    /// as failed, with the exit code the one before it ended with. A program an interrupt ended (exit 130, 143, or Windows's Ctrl+C status) ends the run. A program that ends where no test is running, or that
    /// comes no further than the one before it did, ends the run: failed, with exit 1, whatever its own exit code was.
    /// </summary>
    public static int Supervise(string state, Dictionary<string, string> environment, Func<(int Exit, bool Closed)> start, Action<string> complained)
    {
        var reached = "";
        while (true)
        {
            var (ran, closed) = start();
            if (closed) return ran;
            // an interrupt (Ctrl+C, a stop from an editor) ends the program, and the run with it: no test failed by it
            if (ran is 130 or 143 or -1073741510) return ran;
            var now = File.Exists(state) ? File.ReadAllText(state) : "";
            var inTest = now.Contains("\nrunning ", StringComparison.Ordinal);
            if (ran == RestartExit && !inTest && now != "") environment.Remove(EndedVariable);
            else if (inTest) environment[EndedVariable] = ran.ToString(System.Globalization.CultureInfo.InvariantCulture);
            else
            {
                complained($"the test program ended with exit code {ran} before it reported its count");
                return 1;
            }
            // again only for a program that came further than the one before
            if (now == reached)
            {
                complained($"the test program ended with exit code {ran} again, no further than before");
                return 1;
            }
            reached = now;
        }
    }

    /// <summary>
    /// The package's tests in the order they run — module by module in the order of their paths,
    /// each module's in the order they are written —, after one compilation of every module under
    /// <c>src/</c> and <c>tests/</c>. <c>null</c> after reporting a program the compiler refuses.
    /// </summary>
    public static IReadOnlyList<TestCase>? Discover(Project project, TextWriter error, long timeoutDefault = 60) =>
        Marked(project, "Test", error)?.Select(m =>
        {
            // the attribute's value, evaluated while the package compiled: written or defaulted. A
            // timeout the test does not write is the run's
            var skip = m.Fields.GetValueOrDefault("skip") is StringConst { Value: var why } ? why : "";
            var timeout = m.Attribute.Fields.Any(f => f.Name == "timeout")
                          && m.Fields.GetValueOrDefault("timeout") is IntConst { Value: var seconds } ? (long)seconds : timeoutDefault;
            var parallel = m.Fields.GetValueOrDefault("parallel") is BoolConst { Value: true };
            return new TestCase(m.Module, m.Function.Name, m.Function.Throws is not null, skip, timeout, parallel);
        }).ToList();

    /// <summary>
    /// The package's functions marked with std.core's <paramref name="attribute"/> — <c>Test</c>,
    /// <c>Bench</c> — module by module in the order of their paths, each module's in the order they
    /// are written, with the module's path, the mark and the mark's fields by name as the compilation
    /// evaluated them. One compilation of every module under <c>src/</c> and <c>tests/</c>;
    /// <c>null</c> after reporting a program the compiler refuses.
    /// </summary>
    internal static IReadOnlyList<(string Module, FunctionDecl Function, AttributeNode Attribute, IReadOnlyDictionary<string, IrConstValue> Fields)>? Marked(
        Project project, string attribute, TextWriter error)
    {
        var manifest = project.Manifest!;
        var testRoot = project.TestRoot!;
        foreach (var file in Files(testRoot))
        {
            // 'app.tests.x' is one module: src/tests/x.lyr or tests/x.lyr, not both.
            if (File.Exists(Path.Combine(manifest.SourceRoot, "tests", Path.GetRelativePath(testRoot, file))))
            {
                Say.Error(error, "LYR-RES0015", $"the module '{TestModuleOf(manifest, testRoot, file)}' lies under src/tests/ and under tests/",
                    "rename one of the two files");
                return null;
            }
        }
        var (files, options) = PackageUnit(project);
        var result = SourceCompiler.CheckProject(files.Select(f => ScriptSource.FromDisk(f.File, f.Module)).ToList(), options);
        // The warnings are the build's to report, which compiles the program again: once is enough.
        if (!result.Ok || result.Model is not { } model)
        {
            result.Render(error);
            return null;
        }

        var mark = model.Compilation.FindModule(["std", "core"])?.Members.LookupLocal(attribute);
        var found = new List<(string, FunctionDecl, AttributeNode, IReadOnlyDictionary<string, IrConstValue>)>();
        // the struct's fields in their order, which is the order of the value's (its layout)
        var fieldNames = ((mark as Lyric.Resolver.TypeSymbol)?.Declaration as StructDecl)?.Members.OfType<FieldDecl>()
            .Select(f => f.Name).ToArray() ?? [];
        foreach (var module in model.Compilation.Modules
                     .Where(m => m.Path.Length > 1 && m.Path[0] == manifest.Name)
                     .OrderBy(m => string.Join('.', m.Path), StringComparer.Ordinal))
        {
            foreach (var fn in model.Compilation.AstOf(module).Declarations.OfType<FunctionDecl>())
            {
                if (fn.Attributes.FirstOrDefault(a => ReferenceEquals(model.Types.RefOf(a), mark)) is not { } marked) continue;
                // one '@When' leaves out is no test of this target
                if (result.Inactive?.IsInactive(fn) == true) continue;
                var fields = new Dictionary<string, IrConstValue>(StringComparer.Ordinal);
                if (model.Types.AttributeValueOf(marked) is { } site
                    && result.ComptimeValues?.GetValueOrDefault(model.Types.ComptimeSites.IndexOf(site)) is StructConst value)
                    for (var i = 0; i < Math.Min(fieldNames.Length, value.Fields.Length); i++) fields[fieldNames[i]] = value.Fields[i];
                found.Add((string.Join('.', module.Path), fn, marked, fields));
            }
        }
        return found;
    }

    /// <summary>
    /// The package as one compilation sees it — every module under <c>src/</c> and <c>tests/</c>,
    /// by file and module path, with the options they are checked under. What <c>lyric test</c>
    /// reads for its marks and the editor analyses; <paramref name="project"/> is
    /// <see cref="Project.TestsOf"/>'s.
    /// </summary>
    public static (IReadOnlyList<(string File, string Module)> Files, CompilerOptions Options) PackageUnit(Project project)
    {
        var manifest = project.Manifest!;
        var testRoot = project.TestRoot!;
        var files = new List<(string, string)>();
        foreach (var file in Files(manifest.SourceRoot)) files.Add((file, Project.ModulePathOf(manifest, file)!));
        foreach (var file in Files(testRoot)) files.Add((file, TestModuleOf(manifest, testRoot, file)));
        var options = new CompilerOptions
        {
            StdlibRoot = Pipeline.StdlibRoot, PackageRoots = project.PackageRoots,
            PackageDependencies = project.DeclaredDependencies, PackageEditions = project.PackageEditions,
            PackageTestRoots = new Dictionary<string, string> { [manifest.Name] = testRoot },
            PackageGenRoots = Pipeline.GenRoots(project),
            PackageBindingRoots = Bindings.Roots(project, null),
            PlaceNames = Pipeline.Places(project),
            ToolchainVersion = Pipeline.ClaimedVersion,
            LintLevels = project.LintLevels, RootPackage = project.Name, WarnDeps = project.LintArgs.WarnDeps,
        };
        return (files, options);
    }

    /// <summary>The front end on <see cref="PackageUnit"/>, nothing rendered: what <c>lyric fix</c>
    /// reads where the package has tests, or moves to an edition. Every module under <c>src/</c>
    /// and <c>tests/</c>, read once.</summary>
    public static CompileResult Check(Project project)
    {
        var (files, options) = PackageUnit(project);
        return SourceCompiler.CheckProject(files.Select(f => ScriptSource.FromDisk(f.File, f.Module)).ToList(),
            options with { Lower = false, FollowKeeps = project.AsEdition is not null });
    }

    /// <summary>The module path of a file under a package's <c>tests/</c>: <c>app.tests.x</c>.</summary>
    public static string TestModuleOf(Manifest manifest, string testRoot, string file) =>
        $"{manifest.Name}.tests.{ScriptSource.ModuleNameUnder(testRoot, file)}";

    /// <summary>The program: each test imported under a name of its own and called from a lambda —
    /// with <c>try</c> where it throws —, the list handed to <c>std.test.run</c>, whose answer is
    /// the exit. A lambda rather than the function itself: an imported function is no value the
    /// lowering takes yet. The doc-tests, already run, follow as tests that hold or throw what was
    /// wrong.</summary>
    public static string Driver(IReadOnlyList<TestCase> tests, IReadOnlyList<(string Name, string? Failure)>? docs = null)
    {
        var text = new StringBuilder();
        text.Append("// The test program lyric test writes.\n");
        text.Append("import std.test { TestCase, run };\n");
        var named = new List<(TestCase Test, string Alias)>();
        foreach (var module in tests.GroupBy(t => t.Module))
        {
            var imports = new List<string>();
            foreach (var test in module)
            {
                var alias = $"test{named.Count}";
                named.Add((test, alias));
                imports.Add($"{test.Function} as {alias}");
            }
            text.Append($"import {module.Key} {{ {string.Join(", ", imports)} }};\n");
        }
        if (docs is { Count: > 0 })
        {
            text.Append("\n/// What a doc-test the toolchain ran found wrong.\n");
            text.Append("struct DocTestFailed :: [Error] {\n    text: string,\n\n");
            text.Append("    fn message(): string {\n        return this.text;\n    }\n}\n");
        }
        text.Append("\nfn main(): int {\n    return run([\n");
        foreach (var (test, alias) in named)
        {
            var skip = test.Skip.Length > 0 ? $", skip = {Quote(test.Skip)}" : "";
            if (test.Timeout != 60) skip += $", timeout = {test.Timeout}";
            if (test.Parallel) skip += ", parallel = true";
            var call = test.Throws ? $"try {alias}()" : $"{alias}()";
            text.Append($"        TestCase {{ name = {Quote(test.Name)}, body = () => {call}{skip} }},\n");
        }
        foreach (var (docName, failure) in docs ?? [])
        {
            var body = failure is null
                ? "() => {}"
                : $"() => {{ throw DocTestFailed {{ text = {Quote(failure.TrimEnd('\n'))} }}; }}";
            text.Append($"        TestCase {{ name = {Quote(docName)}, body = {body} }},\n");
        }
        text.Append("    ]);\n}\n");
        return text.ToString();
    }

    /// <summary>A Lyric string literal holding <paramref name="text"/>.</summary>
    internal static string Quote(string text) =>
        "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"";

    private static IEnumerable<string> Files(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*.lyr", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            : [];
}
