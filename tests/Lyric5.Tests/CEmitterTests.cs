using Lyric.Compiler;
using Lyric5.Compiler;
using Lyric5.Toolchain;
using Profile = Lyric5.Toolchain.Profile;

namespace Lyric5.Tests;

/// <summary>
/// The C emitter on the programs under <c>programs/</c>: the C is
/// compared byte for byte against <c>golden/*.c</c> (a change in emission is a deliberate one —
/// <c>LYRIC_UPDATE_SNAPSHOTS=1</c> rewrites the files), then built with the runtime and run in
/// both profiles, where the exit code and the panic line are the program's own statement of what
/// it does. Programs are read through a display name, so the <c>#line</c> paths are the same on
/// every machine.
/// </summary>
public class CEmitterTests
{
    private static readonly string Root = RuntimeLayout.FindRoot(AppContext.BaseDirectory);
    internal static readonly string Programs = Path.Combine(Root, "tests", "Lyric5.Tests", "programs");
    private static readonly string Golden = Path.Combine(Root, "tests", "Lyric5.Tests", "golden");

    internal static IReadOnlyList<CEmitter.Unit> EmitC(string name, string directory = "programs")
    {
        var text = File.ReadAllText(Path.Combine(Programs, name + ".lyr"));
        var result = TestCompiler.Lower($"{directory}/{name}.lyr", text);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ok && result.Ir is not null, rendered.ToString());
        Assert.True(SubsetGate.Check(result.Ir!, result.Diagnostics), rendered.ToString());
        return CEmitter.Emit(result.Ir!, result.Sources, TestCompiler.Stdlib)
            .Select(u => u with { Text = u.Text.Replace("\r\n", "\n") }).ToList();
    }

    /// <summary>Windows x64 passes a slice as a pointer, and the C compiler loads through it again at
    /// every pass of a loop: an optimized function copies such a parameter into a local.</summary>
    [Fact]
    public void A_slice_parameter_a_loop_reads_is_copied_in_an_optimized_function()
    {
        const string source = """
            fn sum(looped: Slice<int>, once: Slice<int>, assigned: Slice<int>): int {
                var view = assigned;
                var total = once.length();
                var i = 0;
                while (i < looped.length()) {
                    total += looped[i] + view[0];
                    i += 1;
                }
                return total;
            }

            fn rest(cut: Slice<int>): int {
                var n = 0;
                while (cut.length() > 0) {
                    cut = cut[1..cut.length()];
                    n += 1;
                }
                return n;
            }

            fn main(): int {
                let xs = [1, 2, 3];
                return sum(xs[..], xs[..], xs[..]) + rest(xs[..]);
            }
            """;
        var result = TestCompiler.Lower("programs/copied.lyr", source);
        Assert.True(result.Ok && result.Ir is not null);
        string Text(bool optimized) => string.Concat(
            CEmitter.Emit(result.Ir!, result.Sources, TestCompiler.Stdlib, optimized: optimized).Select(u => u.Text));

        var optimized = Text(optimized: true);
        Assert.Matches(@"looped = \w*looped_in;", optimized);
        Assert.DoesNotContain("once_in", optimized);
        Assert.DoesNotContain("assigned_in", optimized);
        Assert.DoesNotContain("cut_in", optimized);
        Assert.DoesNotContain("looped_in", Text(optimized: false));
    }

    [Theory]
    [InlineData("fib")]
    [InlineData("count")]
    [InlineData("checks")]
    [InlineData("hello")]
    [InlineData("structs")]
    [InlineData("arith")]
    [InlineData("objects")]
    [InlineData("optionals")]
    [InlineData("enums")]
    [InlineData("patterns")]
    [InlineData("arrays")]
    [InlineData("slices")]
    [InlineData("inline")]
    [InlineData("tuples")]
    [InlineData("ranges")]
    [InlineData("with")]
    [InlineData("globals")]
    [InlineData("closures")]
    [InlineData("generics")]
    [InlineData("interfaces")]
    [InlineData("calls")]
    [InlineData("dispatch")]
    [InlineData("selfish")]
    [InlineData("assoc")]
    [InlineData("anything")]
    [InlineData("shapes")]
    [InlineData("vectors")]
    [InlineData("extends")]
    [InlineData("shapes_ext")]
    [InlineData("synth")]
    [InlineData("lambdas")]
    [InlineData("cloning")]
    [InlineData("errors")]
    [InlineData("error_paths")]
    [InlineData("uncaught")]
    [InlineData("try_forms")]
    [InlineData("catch_sets")]
    [InlineData("defer_errors")]
    [InlineData("resources")]
    [InlineData("fn_throws")]
    [InlineData("loops")]
    [InlineData("bank")]
    [InlineData("generators")]
    [InlineData("generators_close")]
    [InlineData("generator_lambdas")]
    [InlineData("dynamic_yields")]
    [InlineData("tasks")]
    [InlineData("paths")]
    [InlineData("valueblocks")]
    public void The_emission_matches_its_golden(string name)
    {
        var actual = WithoutStdLines(CEmitter.Join(EmitC(name)));
        var path = Path.Combine(Golden, name + ".c");
        if (Environment.GetEnvironmentVariable("LYRIC_UPDATE_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(Golden);
            File.WriteAllText(path, actual);
        }
        Assert.True(File.Exists(path), $"no golden at {path}; set LYRIC_UPDATE_SNAPSHOTS=1 to write it");
        Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), actual);
    }

    /// <summary>
    /// The emission with the line numbers of <c>#line</c> directives into the standard library
    /// replaced by <c>_</c>: a declaration added to std.core would move every such line in every
    /// golden, and the goldens would say nothing about the program.
    /// The lines into the program's own files stay, and so does the file each directive names.
    /// </summary>
    internal static string WithoutStdLines(string c)
    {
        var lines = c.Split('\n');
        var inStd = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("#line ", StringComparison.Ordinal)) continue;
            var rest = line.AsSpan(6);
            var space = rest.IndexOf(' ');
            var number = space < 0 ? rest : rest[..space];
            if (number.Length == 0 || !int.TryParse(number, out _)) continue;
            if (space >= 0) inStd = rest[(space + 1)..].StartsWith("\"stdlib5/", StringComparison.Ordinal);
            if (inStd) lines[i] = "#line _" + (space < 0 ? "" : rest[space..].ToString());
        }
        return string.Join('\n', lines);
    }

    private const string TUPLES_EXPECTED =
        "pair 1 two\nlabels 3 4 3\nswap 2 9\nnested 5 hi\nfield 5,12 169\narray 3 2 5\nmatch two-first 3hi\noptional 2\n";

    private const string RANGES_EXPECTED = "value 1 4 3\ninclusive 5 9\nheld 2 8 6\nloop 16\n";

    private const string GLOBALS_EXPECTED = "start 3 6 hello!\ncounter 0 3 4\nstatic 0,0 100\nobject 2 bob 9 1\n";

    // Conformance synthesis: the family, generic types conditionally, enums, the implicit Debug.
    private const string SYNTH_EXPECTED =
        "eq true false lt true false hash true\nclone 1 default 0 0 show P { x = 1, y = 2 }\n"
        + "pair true Pair { a = \"a\", b = \"b\" }\nenum true false true E.B(3) E.R { w = 4 }\n"
        + "class 2 C { items = [1, 2], o = null, t = (7, \"x\") }\nw true\n"
        + "color false true false true false Color.Green\n"
        + "outer true Outer { i = Inner { v = 1 }, s = \"s\", c = 'c', b = true, f = 1.5 }\n"
        + "opt true false true Opt.Some(1)\ndefault D { n = 0, label = \"lbl\" } Box { v = 0 }\n"
        + "total Ordering.Greater true false false\nshape true true false true true true true\n"
        + "inline Mat { m = [1, 2, 3, 4] } true 2 Buf { b = [0, 0] }\nheld 5\n";

    private const string CLOSURES_EXPECTED =
        "forms 2 6 6 14 3 5\ncapture 3 30 92\ncounter 1 2 3 2\nloop 0 1 2\nthis 15 4\nopt 4 none\nmade 0 10 20\n"
        + "trailing 6 14 6\nbound 2 2 0 20 10\n";

    private const string GENERICS_EXPECTED =
        "value 4 5 hi\npair 3 x x 3\ncollect n7 9 11\nstatic 2 1 true\n";

    private const string INTERFACES_EXPECTED =
        "hit 60 80\nalive alive alive down\nbox 3 10 3\nenum 1 0\narray 4 143 60 60\nchain 882\n";

    private const string CALLS_EXPECTED =
        "arity 7 12 60\nnamed 1 2 3\ndefault 10 2 3\nvariadic 6 3\nfactory 3 4\n";

    private const string DISPATCH_EXPECTED =
        "paths 7 7 7\nblocks hello hi\nby 4 4 walk run\nouter run4\n";

    private const string SELFISH_EXPECTED =
        "self true false 2\nconstraint true 7\ndefault 3 6 4\n";

    private const string ASSOC_EXPECTED =
        "first 41 x\nfixed 42 7\nnested 3 5\n";

    private const string SHAPES_EXT_EXPECTED =
        "sum 6 first 1 last 3\nopt 5 0 some true false\npair 3\nview 2 slice 20\n";

    private const string EXTENDS_EXPECTED =
        "first 1 a\nshow [1, 2] <a, b>\npair 3 x\nconcrete 7\n";

    private const string VECTORS_EXPECTED =
        "add 4 6 sub 2 2 mul 3 6 scaled 4.5 2.5\nneg -1 -2 eq true false lt true false le true\n"
        + "sum 10 13 compound 7 (4, 6)\nrem 1 bits 1 7 6 -3 8 2\nfloat false false partial\n";

    private const string SHAPES_EXPECTED =
        "areas 12 12 6\nnames circle rect tri\ndisplay circle rect\nkinds 2 7 4\n";

    private const string ANYTHING_EXPECTED =
        "is circle r=2 rect 3x4 shape\nmatch 2 7 0\nany true false 5 3\nnamed true false circle\n";

    private const string WITH_EXPECTED =
        "moved 3,4 1,2\nswapped 4,3\nnested 9 1 2\nchained 5 7\nheld 20 10\ngeneric 8 hi\n";

    private const string INLINE_EXPECTED =
        "copy 10 1 3 3\nrepeat 0 7 7\nheap 2 60 80\nstruct 100 1 40\ngrid 3 2 2\narray 8 7 7 7\nmatch 15\n";

    public static TheoryData<string, Profile, int, string> Programs_()
    {
        var data = new TheoryData<string, Profile, int, string>();
        foreach (var profile in new[] { Profile.Debug, Profile.Release })
        {
            data.Add("fib", profile, 55, "");
            data.Add("count", profile, 13, "");
            data.Add("checks", profile, 42, "");
            data.Add("structs", profile, 18, "");
            data.Add("consts", profile, 0,
                "41 40 82 87 a z\n3 hi 100 100 4\n14 14 2\n123\n4 origin count other 11\n3\n");
            data.Add("hello", profile, 0, "Hello, Lyric!\n");
            data.Add("fizzbuzz", profile, 0,
                "1\n2\nFizz\n4\nBuzz\nFizz\n7\n8\nFizz\nBuzz\n11\nFizz\n13\n14\nFizzBuzz\n");
            data.Add("strings", profile, 0, "Grüße, Lyric!\nn=42 u=7 b=true\na-b-c\ntab\there\n");
            data.Add("arith", profile, 0,
                "alias 42\nwiden 300\nwrap -128 255 0\nsat 127 -128 0 255\ntrunc -3 3\nchar 65 A ok\n"
                + "shl 8 -1 255\nwrapop 0 255 1\nswrap -128 127\nfloat 1.5 2.0 0.09999999999999998 0.5\n"
                + "fdiv inf -inf nan\nf32 0.10000000149011612 0.30000001192092896\ncmp true false\n"
                + "big 9007199254740993 1e+21\n");
            data.Add("objects", profile, 0,
                "alice 150\nshared 175\nidentity true false\nteam alice+bob\nswapped alice\n"
                + "origin 3,4 moved 13,4\ncounter 3\ncopy 3 then 4\nreset 0 kept 3\nmade carol 0\n");
            data.Add("optionals", profile, 0,
                "find 8 -1\nzero 8 0\nlength 3 0\nchain 3 -1\nforce 2\nnested absent null 7\n"
                + "place 9,5 copy 9,2\nname anon\nbox 0 5 b\niflet 42\n");
            data.Add("enums", profile, 0,
                "signals red yellow green\nareas 0 12 6 7\n"
                + "describe round round flat square rect origin far@3,4\ngrade zero digit neg many\n"
                + "maybe none green\nmethod true false 2\nscene 6 green\ntree 7\n");
            data.Add("arrays", profile, 0,
                "literal 3 10 20 30\nstore 99 20\nrepeat 5 7 7\nconcat 5 1 5\nfromend 30 99 50\nstruct 3,4 9 5 2\nnested 2 3 6\n"
                + "refs alice bob 41 2\nsum 55\nopt 1 none\n");
            data.Add("slices", profile, 0,
                "view 3 20 40 90\nopen 2 40 5 30\nthrough 21 31 51 31\nnested 2 31 41\nwhole 154\nfield 2 99 51\n"
                + "strings bob cy 2\nstructs 30 6 0\nmatch empty one 10 first 10 rest 4\nempty 0 0\n");
            data.Add("inline", profile, 0, INLINE_EXPECTED);
            data.Add("tuples", profile, 0, TUPLES_EXPECTED);
            data.Add("ranges", profile, 0, RANGES_EXPECTED);
            data.Add("with", profile, 0, WITH_EXPECTED);
            data.Add("globals", profile, 0, GLOBALS_EXPECTED);
            data.Add("closures", profile, 0, CLOSURES_EXPECTED);
            data.Add("generics", profile, 0, GENERICS_EXPECTED);
            data.Add("interfaces", profile, 0, INTERFACES_EXPECTED);
            data.Add("calls", profile, 0, CALLS_EXPECTED);
            data.Add("dispatch", profile, 0, DISPATCH_EXPECTED);
            data.Add("selfish", profile, 0, SELFISH_EXPECTED);
            data.Add("assoc", profile, 0, ASSOC_EXPECTED);
            data.Add("anything", profile, 0, ANYTHING_EXPECTED);
            data.Add("shapes", profile, 0, SHAPES_EXPECTED);
            data.Add("vectors", profile, 0, VECTORS_EXPECTED);
            data.Add("extends", profile, 0, EXTENDS_EXPECTED);
            data.Add("shapes_ext", profile, 0, SHAPES_EXT_EXPECTED);
            data.Add("synth", profile, 0, SYNTH_EXPECTED);
            data.Add("lambdas", profile, 0, "forms 12 6 500 7\nfold 10 24\neach 10\npairs 14 10\nbound 21 7\n");
            data.Add("cloning", profile, 0,
                "opt true false true false true false\nmixed true false true\nstruct true false\n"
                + "repeat 3 1 0 0 true\nnested 2 5 0\n");
            data.Add("errors", profile, 0, ERRORS_EXPECTED);
            data.Add("error_paths", profile, 0, ERROR_PATHS_EXPECTED);
            data.Add("try_forms", profile, 0, TRY_FORMS_EXPECTED);
            data.Add("catch_sets", profile, 0, CATCH_SETS_EXPECTED);
            data.Add("defer_errors", profile, 0, DEFER_ERRORS_EXPECTED);
            data.Add("resources", profile, 0, RESOURCES_EXPECTED);
            data.Add("fn_throws", profile, 0, FN_THROWS_EXPECTED);
            data.Add("loops", profile, 0, "8\n-1\n39\n3\n2\n1\n");
            // Value blocks and the tail rule.
            data.Add("valueblocks", profile, 0,
                "negative zero small big\nin then\nleft then\nafter 5\nafter 6\n5 6\n3\n0 5 7 1\n"
                + "zero | small, flagged | small | big\n3 -1 0 1\ntoo big\ntoo big\n1 -1 99\nseven\n36\n7 8 10\n"
                + "big 2\nbig 3\none\ntwo\nm one\nm two\n");
            // An operand that gives no value ends the path it stands on, and no other (06 §9).
            data.Add("paths", profile, 0,
                "if 5 match 5 guard 5\ncoalesce 5 and 5 or 5 chain 5\nassign 5 5 5\nnested 5 5\n"
                + "held 5 5 5 5\nbound 5 5 5\ntry 5 5\nno\nother\n");
            data.Add("bank", profile, 0, BANK_EXPECTED);
            data.Add("generators", profile, 0, GENERATORS_EXPECTED);
            data.Add("generators_close", profile, 0, GENERATORS_CLOSE_EXPECTED);
            data.Add("generator_lambdas", profile, 0, GENERATOR_LAMBDAS_EXPECTED);
            data.Add("dynamic_yields", profile, 0, DYNAMIC_YIELDS_EXPECTED);
            data.Add("same_names", profile, 0, "free\n1\nmethod\n2\nfree\n3\n");
            data.Add("channels", profile, 0,
                "pong 10\npong 20\npong 30\nclosed true\ngot a\nc went in\ngot b c\nempty true\nsend on closed\n"
                + "waiter cancelled true\n");
            data.Add("pool", profile, 0,
                "sum 500500\ndoubled 42\nfailed: oops\nclose waited true\nspawn after close: panicked\n");
            data.Add("files", profile, 0, "written 4\nread 4000 4000 4000 4000\n");
            data.Add("file_alone", profile, 0, "kept alone 10\n");
            data.Add("locks", profile, 0,
                "counted 4000\nin turn a1 a2 b1 b2\nreaders at once 2\nwritten 9\n"
                + "once ran 1\nattempts 2\n");
            data.Add("thread_channels", profile, 0,
                "pong 10\npong 20\npong 30\nclosed true\nsum 20100\ncount 200\nseen 5\nfirst 1\ntimed out\n"
                + "closed elsewhere true\n");
            data.Add("threads", profile, 0,
                "21\nworker ran 3 tasks\nfailed: oops\ncancelled\natomic 4000\nchained 6\n");
            // A thread cancels what still lives on it and waits for it.
            data.Add("thread_end", profile, 0,
                "parked: the defer ran\nparked: cancelled\nfresh: the defer ran\nfresh: cancelled\n"
                + "detached ended true\npool: the defer ran\npool: cancelled\n");
            data.Add("atomics", profile, 0,
                "0\n5\n5 7\ntrue 9\nfalse 9\n9 12\n15\ntrue\n-9223372036854775808\n");
            data.Add("select", profile, 0,
                "a got 1\nd got 42\ntimed out\nnothing at once\ntimer fired true\ne closed true\nk gave 3\nk gave -1\n"
                + "cancelled\nx got 1\ny still had 2\nbody threw\ng got 5\nh got 7\n");
            data.Add("timeout", profile, 0,
                "slow 10 ends\nfast 10\nslow 30000 ends\ntimed out\nbody failed: oops\nquiet 7\n"
                + "slow 20000 ends\ncaller cancelled\n");
            data.Add("scopes", profile, 0,
                "spawned\na\nb\nafter waits\nslow cleans up\nscope failed: oops\nc1 stops\nc2 stops\n"
                + "after cancels\nu\nafter one cancelled\ngrandchild stops\nowner cancelled\n");
            data.Add("cancel", profile, 0,
                "sleeper cleans up\nsleeper cancelled true\nbusy 42\nstubborn caught\nstubborn cancelled again\n"
                + "waiter true long 5\nended 3 3\ntick 1\nticks ends\npulled to the end true\ngenerator task cancelled\n"
                + "woke 20 40 1 41 2 22 23 43 4 44 5 25 26 46 7 47 8 28 29 49 10 50 11 31 32 52 13 53 14 34 35 55 16 56 17 37 38 58 19 59\n");
            data.Add("spawn", profile, 0,
                "started false\nvoid body\ngot 5 7 true 1 2 true\nwaiters first second\ntyped 7 3\n");
            data.Add("spawn_never", profile, 0, "cancelled after a turn or more\n");
            data.Add("void_values", profile, 0,
                "side\nagain\nagain\nbound\npassed\nwrapped\ntuple\n5 true true 1 true 2 1\n");
            data.Add("safe_call_void", profile, 0,
                "statement 1 0\narguments 2 1\nchain 2\nvalue false true\nplaces false true 1 1\nbranches 3\n"
                + "interface 4 generic 5\nthrows caught boom 6\ndefer 7\nnever gone\n");
            data.Add("size_of_types", profile, 0,
                "16 2 24\n24 4 8 8\n16 16 16\n24 3 8\n16 16\n12 16\n16 24\n16 24\n");
            data.Add("module_fixed_arrays", profile, 0, "5 4 2 3 7\n");
            data.Add("durations", profile, 0,
                "nanos 2000000000 1500000 -5000 60000000000 3600000000000 7\nread 1500 1 -1 0 3600000\n");
            data.Add("patterns", profile, 0,
                "lights red green green yellow\nshapes 3 6 0\nmatch num-3 flat 5 wide 4 rect 2x3 empty\n"
                + "either stop stop go\nnested 7 none 0 6\niflet 7 else 1 num 3\noptional none green\n");
            // The examples: the prelude's collections, the iterators, the format language.
            // ExampleTests runs them through the driver as a user would; here they run in both
            // profiles on the emitter's path.
            data.Add("inventory", profile, 0,
                "Bread (0 gold)\nSword (15 gold)\nAmulet (80 gold)\nGesamtwert: 95 gold\n"
                + "Erstes im Budget (20): Bread\nBread gratis? true\n");
            data.Add("stats", profile, 0, "Summe:        24\nMaximum:      9\nDurchschnitt: 4.80\n");
            data.Add("stack", profile, 0, "Groesse: 3\nSpitze:  3\npop -> 3\npop -> 2\npop -> 1\n");
        }
        return data;
    }

    /// <summary>The cache unit a function belongs to, read off its IR name.</summary>
    [Theory]
    [InlineData("app.main.main", null)]
    [InlineData("app.main.main.<lambda1>", null)]
    [InlineData("<globals>", null)]
    [InlineData("app.main.main.<bound_add1>", null)]
    [InlineData("std.core.arrayOf<int>", "std.core.arrayOf<int>")]
    [InlineData("std.core.arrayOf<int>.<lambda0>", "std.core.arrayOf<int>")]
    [InlineData("std.core.Range<int>.next<>", "std.core.Range<int>")]
    [InlineData("app.main.Pair<Pair<int, string>>.swap<>", "app.main.Pair<Pair<int, string>>")]
    [InlineData("app.main.collect<int, fn(int) -> string>", "app.main.collect<int, fn(int) -> string>")]
    public void A_function_belongs_to_the_unit_of_its_instance(string irName, string? unit) =>
        Assert.Equal(unit, CEmitter.InstanceOf(irName));

    [Fact]
    public void The_generic_instances_are_units_of_their_own()
    {
        var units = EmitC("generics");
        Assert.Null(units[0].Instance);
        Assert.Equal(
            ["app.main.Counter.make<bool>", "app.main.collect<int, string>", "app.main.ident<int>", "app.main.ident<string>",
             "app.main.swap<int, string>", "app.main.twice<int>", "std.core.<extend>.Slice<uint8>", "std.io.println<string>"],
            units.Skip(1).Select(u => u.Instance).ToArray());

        // The module's unit defines the descriptors and the entry, and holds no instance body;
        // an instance's unit holds its function, declares what it calls, and defines no descriptor.
        Assert.Contains("int main(int argc, char **argv)", units[0].Text);
        Assert.DoesNotContain("lyr__app_main_ident_int__14edcf690(int64_t x) {", units[0].Text);
        // … and the same name IS a definition in its own unit: the line above cannot pass for a
        // name nothing carries.
        Assert.Contains("lyr__app_main_ident_int__14edcf690(int64_t x) {", units.Single(u => u.Instance == "app.main.ident<int>").Text);
        var twice = units.Single(u => u.Instance == "app.main.twice<int>").Text;
        Assert.Contains("int64_t lyr__app_main_twice_int__1d2afcb46(lyr_fn_i64_to_i64 f, int64_t x) {", twice);
        Assert.DoesNotContain("const LyrDesc lyr_desc", twice.Replace("extern const LyrDesc", ""));
        Assert.DoesNotContain("int main(", twice);
    }

    /// <summary>
    /// Asking whether a scheduler runs is no wait: a program whose only
    /// file calls ask it before they park on the I/O pool keeps main off the scheduler, and one
    /// whose tasks read files does not — the same std.fs, the walk telling the two apart.
    /// </summary>
    [Fact]
    public void A_program_that_only_touches_a_file_keeps_main_off_the_scheduler()
    {
        var alone = EmitC("file_alone")[0].Text;
        Assert.Contains("return lyr_run_main(argc, argv, lyr_entry);", alone);
        Assert.DoesNotContain("lyr_run_main_task(", alone);
        Assert.Contains("lyr_run_main_task(", EmitC("files")[0].Text);
    }

    /// <summary>
    /// A program that sets no scheduler answers no wherever it asks whether one runs
    /// (<c>SchedulerFree</c>): what only the yes runs — the I/O pool, std.thread's Pool, the
    /// scheduler — is not in it. The program whose tasks read files keeps all of it.
    /// </summary>
    [Fact]
    public void A_program_that_sets_no_scheduler_carries_no_pool()
    {
        var alone = CEmitter.Join(EmitC("file_alone"));
        // the question is still asked; only what its yes would run is gone
        Assert.Contains("LYR_TASK_SCHEDULER_RUNS()", alone);
        Assert.DoesNotContain("std_thread_Pool", alone);
        Assert.DoesNotContain("lyr_task_set_scheduler", alone);
        var tasks = CEmitter.Join(EmitC("files"));
        Assert.Contains("std_thread_Pool", tasks);
        Assert.Contains("lyr_task_set_scheduler", tasks);
    }

    /// <summary>
    /// A struct's synthesized conformances take an inline array field whole: a
    /// <c>uint8[4096]</c> field is one comparison and one hash call
    /// through its length's blocks. Unrolled, as before, the C held a branch per element — some
    /// 200 000 lines for this program; whole it is about 5 000.
    /// </summary>
    [Fact]
    public void A_large_inline_array_field_is_compared_and_hashed_whole()
    {
        var units = EmitC("inline_fields");
        var lines = CEmitter.Join(units).Count(c => c == '\n');
        Assert.True(lines < 20_000, $"{lines} lines of C");
        var result = RuntimeBuildTests.RunEmitted(units, "inline_fields", Profile.Debug);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
    }

    [Theory]
    [MemberData(nameof(Programs_))]
    public void A_program_runs_natively(string name, Profile profile, int exit, string stdout)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC(name), name, profile);
        Assert.True(result.ExitCode == exit, $"exit {result.ExitCode}, expected {exit}\nstderr:\n{result.Stderr}");
        Assert.Equal("", result.Stderr);
        Assert.Equal(stdout, result.Stdout.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// A class graph survives collections: the program churns through far more memory
    /// than the 16 MiB the harness allows, so it ends only because its garbage is collected, and
    /// it prints the right line only because what the holder references is not — the emitter's
    /// descriptors say which objects hold references, and an object wrongly marked as holding
    /// none would lose what it points at. The harness reports the collections that ran: the
    /// claim needs at least a handful.
    ///
    /// <para>What this does NOT test: the bits of the reference bitmap. Boehm scans an object
    /// that holds references as a whole and reads only the flag; the bitmap is tested under the
    /// own collector below.</para>
    /// </summary>
    [Theory]
    [InlineData("objects_gc", Profile.Debug, "kept 499500 held-999999 held-0 alice")]
    [InlineData("objects_gc", Profile.Release, "kept 499500 held-999999 held-0 alice")]
    [InlineData("optionals_gc", Profile.Debug, "list 1000 499500 node-999 tag-999")]
    [InlineData("optionals_gc", Profile.Release, "list 1000 499500 node-999 tag-999")]
    [InlineData("enums_gc", Profile.Debug, "kept label-999999 tree 499500")]
    [InlineData("enums_gc", Profile.Release, "kept label-999999 tree 499500")]
    [InlineData("enum_overlay_gc", Profile.Debug, "chains 40 bad 0 seen 399960")]
    [InlineData("enum_overlay_gc", Profile.Release, "chains 40 bad 0 seen 399960")]
    [InlineData("interfaces_gc", Profile.Debug, "kept 1000 junk-999999 500499000")]
    [InlineData("interfaces_gc", Profile.Release, "kept 1000 junk-999999 500499000")]
    [InlineData("arrays_gc", Profile.Debug, "kept 499500 item-999999 tag-999999 500")]
    [InlineData("arrays_gc", Profile.Release, "kept 499500 item-999999 tag-999999 500")]
    [InlineData("globals_gc", Profile.Debug, "kept 499500 item-999999 anchor")]
    [InlineData("globals_gc", Profile.Release, "kept 499500 item-999999 anchor")]
    [InlineData("generators_gc", Profile.Debug, "kept item-7:0 item-7:1 item-7:2 true 7 item-199999:1 200000")]
    [InlineData("generators_gc", Profile.Release, "kept item-7:0 item-7:1 item-7:2 true 7 item-199999:1 200000")]
    [InlineData("maps_gc", Profile.Debug, "kept 1500 2000 value-999999 1500")]
    [InlineData("maps_gc", Profile.Release, "kept 1500 2000 value-999999 1500")]
    [InlineData("atomics_gc", Profile.Debug, "stack 1000 499500 node-999")]
    [InlineData("atomics_gc", Profile.Release, "stack 1000 499500 node-999")]
    public void A_class_graph_survives_collections(string name, Profile profile, string line)
    {
        // Boehm, kept to compare against; the own collector runs the same graphs below
        var result = RuntimeBuildTests.RunEmittedUnder("limited_main", EmitC(name), name, BuildProfile.Of(profile) with { Gc = Collector.Boehm });
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        var lines = result.Stdout.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(line, lines[0]);
        var (collections, _) = Collections(lines[1]);
        Assert.True(collections >= 5, $"only {collections} collections ran: the graph was not tested against the collector");
    }

    /// <summary>
    /// The same class graphs under the own collector, which reads the maps Boehm never
    /// reads: each program ends under the 16 MiB only because its garbage is
    /// collected, and right only because what it keeps is marked through the maps. The runtime is
    /// built with its check of the maps (<c>LYR_GC_VERIFY</c>): a word of a marked object that the
    /// map does not name and that points at an unmarked object ends the program — so here the bits
    /// of the bitmaps are tested, which the test above leaves to the layout asserts. And its check
    /// of the barrier: a reference of an old object that changed since the last collection to
    /// a young object, on a line whose card is clean, ends it too — so every store the emitter
    /// writes is tested against the young collections, of which each graph needs one at least.
    /// </summary>
    [Theory]
    [InlineData("objects_gc", Profile.Debug, "kept 499500 held-999999 held-0 alice")]
    [InlineData("objects_gc", Profile.Release, "kept 499500 held-999999 held-0 alice")]
    [InlineData("optionals_gc", Profile.Debug, "list 1000 499500 node-999 tag-999")]
    [InlineData("optionals_gc", Profile.Release, "list 1000 499500 node-999 tag-999")]
    [InlineData("enums_gc", Profile.Debug, "kept label-999999 tree 499500")]
    [InlineData("enums_gc", Profile.Release, "kept label-999999 tree 499500")]
    [InlineData("enum_overlay_gc", Profile.Debug, "chains 40 bad 0 seen 399960")]
    [InlineData("enum_overlay_gc", Profile.Release, "chains 40 bad 0 seen 399960")]
    [InlineData("interfaces_gc", Profile.Debug, "kept 1000 junk-999999 500499000")]
    [InlineData("interfaces_gc", Profile.Release, "kept 1000 junk-999999 500499000")]
    [InlineData("arrays_gc", Profile.Debug, "kept 499500 item-999999 tag-999999 500")]
    [InlineData("arrays_gc", Profile.Release, "kept 499500 item-999999 tag-999999 500")]
    [InlineData("globals_gc", Profile.Debug, "kept 499500 item-999999 anchor")]
    [InlineData("globals_gc", Profile.Release, "kept 499500 item-999999 anchor")]
    [InlineData("generators_gc", Profile.Debug, "kept item-7:0 item-7:1 item-7:2 true 7 item-199999:1 200000")]
    [InlineData("generators_gc", Profile.Release, "kept item-7:0 item-7:1 item-7:2 true 7 item-199999:1 200000")]
    [InlineData("maps_gc", Profile.Debug, "kept 1500 2000 value-999999 1500")]
    [InlineData("maps_gc", Profile.Release, "kept 1500 2000 value-999999 1500")]
    [InlineData("atomics_gc", Profile.Debug, "stack 1000 499500 node-999")]
    [InlineData("atomics_gc", Profile.Release, "stack 1000 499500 node-999")]
    public void A_class_graph_survives_the_own_collector(string name, Profile profile, string line)
    {
        var build = BuildProfile.Of(profile) with { Gc = Collector.Immix, GcVerify = true };
        var result = RuntimeBuildTests.RunEmittedUnder("limited_main", EmitC(name), name, build);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        var lines = result.Stdout.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(line, lines[0]);
        var (collections, young) = Collections(lines[1]);
        Assert.True(collections >= 5, $"only {collections} collections ran: the graph was not tested against the collector");
        Assert.True(young >= 1, $"none of the {collections} collections was young: the barrier was not tested");
    }

    /// <summary>The harness's last line, "collections N young M".</summary>
    private static (int Collections, int Young) Collections(string line)
    {
        var words = line.Split(' ');
        Assert.True(words.Length == 4 && words[0] == "collections" && words[2] == "young", $"not the harness's line: {line}");
        return (int.Parse(words[1]), int.Parse(words[3]));
    }

    /// <summary>
    /// The own collector stops the world at safepoints: a thread spinning on an atomic
    /// (each turn's call checks the stack at its entry), one blocked in its poller waiting for the
    /// spinner, and as the third either one spinning on a field — a loop without a call, which
    /// only its head's poll stops; debug only, where the C compiler reads the field every turn —
    /// or, in the release profile, where the C compiler makes a loop of a tail call, one recursing
    /// in tail position, which only its entry's check stops. Without one of them a collection would
    /// wait for its thread for ever; the run has two minutes.
    /// </summary>
    [Theory]
    [InlineData(Profile.Debug, new string[0], "stopped 2")]
    [InlineData(Profile.Debug, new[] { "plain" }, "stopped 3")]
    [InlineData(Profile.Release, new[] { "recurse" }, "stopped 3")]
    public void The_world_stops_at_every_kind_of_safepoint(Profile profile, string[] args, string line)
    {
        var build = BuildProfile.Of(profile) with { Gc = Collector.Immix };
        var result = RuntimeBuildTests.RunEmitted(EmitC("stop_the_world"), "stop_the_world", build, args);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.Equal(line, result.Stdout.Replace("\r\n", "\n").Trim());
    }

    /// <summary>
    /// Coroutines dropped while suspended, without close(): nothing of them
    /// runs, and the debug profile reports each one with cleanup when the collector takes it —
    /// the ones without cleanup go in silence, so at most the hundred guarded ones are reported, and
    /// a stale stack word may keep a few. The release profile reports nothing.
    /// </summary>
    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void A_coroutine_dropped_with_cleanup_is_reported_in_debug(Profile profile)
    {
        var result = RuntimeBuildTests.RunEmittedUnder("limited_main", EmitC("generators_dropped"), "generators_dropped", profile);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        var lines = result.Stdout.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("sum 654450", lines[0]);
        Assert.DoesNotContain("never printed", result.Stdout);
        var warnings = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line == "warning: a coroutine was dropped while suspended without close(); its defers do not run");
        if (profile == Profile.Release) Assert.Equal(0, warnings);
        else Assert.InRange(warnings, 1, 100);
    }

    /// <summary>
    /// What close() finds misused: a yield while the coroutine is unwound,
    /// a coroutine that closes itself — RT0014, with a trace that starts in the coroutine's body at
    /// the line that did it and ends there: the runtime's primitives above it and the emitted runner
    /// below it are not the program's frames.
    /// </summary>
    [Theory]
    [InlineData("close_yield", Profile.Debug, "panic [LYR-RT0014]: a coroutine yielded while it was being closed", 8)]
    [InlineData("close_yield", Profile.Release, "panic [LYR-RT0014]: a coroutine yielded while it was being closed", 8)]
    [InlineData("close_self", Profile.Debug, "panic [LYR-RT0014]: a coroutine closed while it runs — by itself, or while a coroutine it resumed runs", 5)]
    [InlineData("close_self", Profile.Release, "panic [LYR-RT0014]: a coroutine closed while it runs — by itself, or while a coroutine it resumed runs", 5)]
    public void A_misused_close_panics_in_the_coroutines_body(string name, Profile profile, string first, int line)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC(name), name, profile);
        Assert.True(result.ExitCode == 101, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        var lines = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(first, lines[0]);
        Assert.Matches($@"^    at lyr_app_main_\w+__body__\w+ \(.*programs[\\/]{name}\.lyr:{line}\)$", lines[1]);
        Assert.True(lines.Length == 2, $"stderr:\n{result.Stderr}");
    }

    /// <summary>
    /// A yield outside a coroutine's body that the running coroutine cannot take: a value of
    /// another type than the coroutine yields, or no coroutine at all — RT0014,
    /// with the trace starting at the yield in the helper, then its caller.
    /// </summary>
    [Theory]
    [InlineData("yield_mismatch", Profile.Debug, "panic [LYR-RT0014]: a yield of 'string' where the running coroutine yields 'int'", 6, "numbers__body__\\w+", 11)]
    [InlineData("yield_mismatch", Profile.Release, "panic [LYR-RT0014]: a yield of 'string' where the running coroutine yields 'int'", 6, "numbers__body__\\w+", 11)]
    [InlineData("yield_outside", Profile.Debug, "panic [LYR-RT0014]: a yield with no coroutine running — on the thread's own stack", 5, "main", 10)]
    [InlineData("yield_outside", Profile.Release, "panic [LYR-RT0014]: a yield with no coroutine running — on the thread's own stack", 5, "main", 10)]
    [InlineData("yield_in_task", Profile.Debug, "panic [LYR-RT0014]: a yield of 'int' in a task, where no generator runs", 8, "main", 13)]
    [InlineData("yield_in_task", Profile.Release, "panic [LYR-RT0014]: a yield of 'int' in a task, where no generator runs", 8, "main", 13)]
    public void A_yield_the_running_coroutine_cannot_take_panics_at_the_yield(string name, Profile profile, string first,
        int line, string caller, int callerLine)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC(name), name, profile);
        Assert.True(result.ExitCode == 101, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        var lines = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(first, lines[0]);
        Assert.Matches($@"^    at lyr_app_main_emit \(.*programs[\\/]{name}\.lyr:{line}\)$", lines[1]);
        Assert.Matches($@"^    at lyr_app_main_{caller} \(.*programs[\\/]{name}\.lyr:{callerLine}\)$", lines[2]);
    }

    private const string TASKS_EXPECTED =
        "ready a b c main\nturns a1 b1 a2 b2 a3 b3\nasleep 20 70 120\nzero z main\nchain 1 other 2 end\ndone\n";

    /// <summary>
    /// Tasks: the program's lines are the order — ready
    /// tasks in turn, sleepers by deadline, a zero sleep, a generator that sleeps inside main's
    /// task — and a second, timed run shows the waits are real: main sleeps 450 ms in all, and the
    /// program ends with main, long before its last detached task's 30 s.
    /// </summary>
    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void Tasks_take_turns_sleep_and_end_with_main(Profile profile)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC("tasks"), "tasks", profile);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.Equal("", result.Stderr);
        Assert.Equal(TASKS_EXPECTED, result.Stdout.Replace("\r\n", "\n"));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var again = ProcessRunner.Run(RuntimeBuildTests.EmittedBinary("tasks", profile), [], TimeSpan.FromMinutes(1));
        watch.Stop();
        Assert.Equal(TASKS_EXPECTED, again.Stdout.Replace("\r\n", "\n"));
        Assert.InRange(watch.ElapsedMilliseconds, 450, 25000);
    }

    /// <summary>
    /// A panic in a task that nobody takes: an await of the panicked task, the
    /// close of its scope, a detached task — the panic comes out again with the first report, the
    /// frames where it happened, and the program ends with 101. Until then it ended its task only.
    /// </summary>
    [Theory]
    [InlineData("task_status", Profile.Debug, "running\npanicked LYR-RT0008 boom\ndone 5\ncancelled\nawaiting the panicked one\n", "panic [LYR-RT0008]: boom")]
    [InlineData("task_status", Profile.Release, "running\npanicked LYR-RT0008 boom\ndone 5\ncancelled\nawaiting the panicked one\n", "panic [LYR-RT0008]: boom")]
    [InlineData("scope_panic", Profile.Debug, "start\nsibling stops\n", "panic [LYR-RT0008]: in scope")]
    [InlineData("scope_panic", Profile.Release, "start\nsibling stops\n", "panic [LYR-RT0008]: in scope")]
    [InlineData("detached_panic", Profile.Debug, "before\n", "panic [LYR-RT0008]: lost")]
    [InlineData("detached_panic", Profile.Release, "before\n", "panic [LYR-RT0008]: lost")]
    public void A_task_panic_comes_out_where_nobody_takes_it(string name, Profile profile, string stdout, string first)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC(name), name, profile);
        Assert.True(result.ExitCode == 101, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.Equal(stdout, result.Stdout.Replace("\r\n", "\n"));
        var lines = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(first, lines[0]);
        Assert.Matches($@"^    at lyr_app_main_\w+ \(.*programs[\\/]{name}\.lyr:\d+\)$", lines[1]);
        if (name == "task_status")
            Assert.Matches(@"^    at lyr_app_main_explode \(.*programs[\\/]task_status\.lyr:11\)$", lines[1]);
    }

    /// <summary>
    /// A panic in a detached task: the program ends with 101, and the trace
    /// runs from the panic through the task's body — the program's lambda, then std.task's wrapper
    /// around it — and stops there: the thunk that makes the lambda a value is glue, and the
    /// runtime's frame below the body is not the program's.
    /// </summary>
    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void A_panic_in_a_task_traces_through_its_body(Profile profile)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC("task_panic"), "task_panic", profile);
        Assert.True(result.ExitCode == 101, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        var lines = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("panic [LYR-RT0008]: boom", lines[0]);
        Assert.Matches(@"^    at lyr_app_main_boom \(.*programs[\\/]task_panic\.lyr:7\)$", lines[1]);
        Assert.Matches(@"^    at lyr_app_main_main__lambda\d+__\w+ \(.*programs[\\/]task_panic\.lyr:11\)$", lines[2]);
        Assert.Matches(@"^    at lyr_std_task_spawnDetached__lambda\d+__\w+ \(.*task\.lyr:\d+\)$", lines[3]);
        Assert.True(lines.Length == 4, $"stderr:\n{result.Stderr}");
    }

    private const string ERRORS_EXPECTED =
        "defer 3\ndefer 2\ndefer 1\ndeep caught 7 at 3\niface caught disk\ndefer 3\nall caught parse\n"
        + "data caught 1..9 got 12\ncause caught config / disk\norder: body\norder: inner defer\norder: clause\n"
        + "rethrow inner saw parse\nrethrow outer got parse\nsister outer got disk\nclean 5 no error\n"
        + "ret defer ran\nret 9\n";

    private const string ERROR_PATHS_EXPECTED =
        "slot: 7 then caught bad\nmethod: 3 then caught bad\ngeneric: 5 then caught Box\nchain: a b c caught\n"
        + "loop: 1 2 skip 4 done\nlambda: caught inside 9\nnested: inner clause caught\nclausereturn defer\n"
        + "clausereturn: 42\n";

    private const string TRY_FORMS_EXPECTED =
        "a 42 b -1\nc true -7\nd false\ne true 42\nf 42\ng -1\nh caught disk\nh fallback\ni data\nj 2\n"
        + "k none\nsaved\nsave failed: disk\nsum 84\ndefer in callee\nm 0\n";

    private const string FN_THROWS_EXPECTED = "1 2 4 4 3\n40\ncaught negative\n7\ntoo big\n";

    // The bank program: an account's errors, a transfer that puts the money back, 'try?'.
    private const string BANK_EXPECTED =
        "refused 200 of 120: not enough funds: 200 requested, 120 available\nmoved 50 70\n"
        + "transfer failed: the account of Ada is closed; back to 50\ntry? -1\nfinal 50 70\n";

    // Generators: the program's header says what each line shows.
    private const string GENERATORS_EXPECTED =
        "counter 5 6 7\nmade\nstarted\nlazy 1 false none\nthen 2 true true end\nagain true end\nticks 3 false\n"
        + "walk 6 12\nshapes 10\nmaybe 1 -1 3 true\nnames ada,bob,cy,\nstruct 2 3 4 0\nenum green again\n"
        + "extend 3 2 1\nrepeat hi hi -\nrepeat 7 false\n"
        + "doubled 30 3\ncaught x after 2\nafter true true none\nclean 2 all\ndrain fin\n";

    // close(): the program's header says what each line shows.
    private const string GENERATORS_CLOSE_EXPECTED =
        "w: cleaned\nwalk 0 1 done true next true\nfresh true\ncareful: caught cancelled\ncareful 1 stopped\n"
        + "using 0\nu: cleaned\nclose threw oops\nagain true\n";

    // Generator lambdas and 'sequence': the program's header says what each line shows.
    private const string GENERATOR_LAMBDAS_EXPECTED =
        "seq 1 2 3 end\ncaptured 10 11 12\ncounter 5 6 | 7 8\ncontext true 4\nresult sum 6\n"
        + "lazy made | made pulled 1\ncaught bad\npulled 1\nclosed cleaned\nhanded 1 2\n";

    // Yields outside a coroutine's body: the program's header says what each line shows.
    private const string DYNAMIC_YIELDS_EXPECTED =
        "pairs 0 1 10 2 20\nnested a b !\nouter 0 1\nclosed helper cleaned\nbody cleaned\ncaught in helper\n"
        + "patient 0 1 done true\n";

    private const string RESOURCES_EXPECTED =
        "body\nclose b\ndefer between\nclose a\nwork\nclose x\ncaught close x failed\nclose y\ncaught body failed\n"
        + "work\nclose x\ncaught wrapped because close x failed\n";

    private const string DEFER_ERRORS_EXPECTED =
        "earlier defer ran\nnormal: first\nin flight: first\ntwo: second\noutside: first\ninside caught second\n"
        + "break: first\ncontinue: first\ncaught in the defer\nown try: third\ninner defer\nnested: third\n";

    private const string CATCH_SETS_EXPECTED =
        "set took parse\ndisk took disk\nset took timeout\nvalue 4\nsingle disk\nother\n-1\nrethrown disk\n"
        + "parse\ndisk\ntimeout\nok 5\n";

    /// <summary>An error that escapes main: the output up to the throw,
    /// then on the error stream its message and each cause in the chain, and the exit code 1 — a
    /// panic's is 101. The debug profile goes on with where it was thrown: 'config' at its
    /// throw, then 'main' at its call; the release profile keeps no trace.</summary>
    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void An_error_escaping_main_reports_its_chain_and_exits_with_1(Profile profile)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC("uncaught"), "uncaught", profile);
        Assert.True(result.ExitCode == 1, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.Equal("before\n", result.Stdout.Replace("\r\n", "\n"));
        var lines = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["error: config", "  caused by: disk"], lines.Take(2));
        if (profile == Profile.Release)
        {
            Assert.Equal(2, lines.Length);
            return;
        }
        Assert.Matches(@"^    at lyr_app_main_config \(.*programs[\\/]uncaught\.lyr:14\)$", lines[2]);
        Assert.Matches(@"^    at lyr_app_main_main \(.*programs[\\/]uncaught\.lyr:19\)$", lines[3]);
    }

    /// <summary>A defer that fails while an error leaves main: the first
    /// error is reported, the defer's below it as suppressed, and the exit code is 1.</summary>
    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void A_suppressed_error_is_reported_below_the_one_that_won(Profile profile)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC("uncaught_suppressed"), "uncaught_suppressed", profile);
        Assert.True(result.ExitCode == 1, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.Equal("", result.Stdout);
        var lines = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["error: first", "  suppressed: second"], lines.Take(2));
        // The trace is the first error's, where it was thrown — not the defer's.
        if (profile == Profile.Debug)
            Assert.Matches(@"^    at lyr_app_main_main \(.*programs[\\/]uncaught_suppressed\.lyr:10\)$", lines[2]);
        else
            Assert.Equal(2, lines.Length);
    }

    /// <summary>What a clause's binding tells of the error it took: the errors two closes suppressed into it, the last-bound closed first, and where it
    /// was thrown — in the debug profile a panic's trace form, 'explode' at its throw and 'main' at
    /// its call; the release profile keeps none, so the binding has no backtrace.</summary>
    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void A_clause_binding_tells_what_was_suppressed_and_where_it_was_thrown(Profile profile)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC("caught_record"), "caught_record", profile);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        var lines = result.Stdout.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["caught boom", "suppressed close b", "suppressed close a"], lines.Take(3));
        if (profile == Profile.Release)
        {
            Assert.Equal(["no trace"], lines.Skip(3));
            return;
        }
        Assert.Matches(@"^    at lyr_app_main_explode \(.*programs[\\/]caught_record\.lyr:11\)$", lines[3]);
        Assert.Matches(@"^    at lyr_app_main_main \(.*programs[\\/]caught_record\.lyr:17\)$", lines[4]);
        Assert.Equal(5, lines.Length);
    }

    /// <summary>A bench measures its block, in both profiles: its
    /// runs and time, the bytes it said, what a round allocated on this thread. std.core's
    /// <c>blackBox</c> reaches the C as a store whose address an empty asm takes, with a memory
    /// clobber — a value the C compiler can neither drop nor know.</summary>
    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void A_bench_measures_its_block_and_blackBox_is_opaque_to_the_C_compiler(Profile profile)
    {
        var units = EmitC("bench_measure");
        Assert.Contains("__asm__ volatile(\"\" : : \"r\"(&", CEmitter.Join(units));
        var result = RuntimeBuildTests.RunEmitted(units, "bench_measure", profile);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.Equal("true true 0 64\ntrue true\n42\n", result.Stdout.Replace("\r\n", "\n"));
    }

    /// <summary>An error thrown deep in a recursion: the debug trace shows the
    /// recursion's frame once with a count, as a panic's does, and says the stack went deeper than
    /// it kept — the capture keeps as many frames as a panic's trace.</summary>
    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void A_deep_error_folds_its_recursion_and_says_the_trace_was_cut(Profile profile)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC("deep_error"), "deep_error", profile);
        Assert.True(result.ExitCode == 1, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        var lines = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("error: deep", lines[0]);
        if (profile == Profile.Release)
        {
            Assert.Single(lines);
            return;
        }
        AssertFoldedToTheCut(result.Stderr, "programs");
    }

    /// <summary>The names a trace keeps on Windows live in a pool that every frame draws its
    /// function and its file from: under a long path a deep recursion emptied it partway, and the
    /// frames beyond lost their file, then their name, which broke the fold. The file is named only
    /// in the debug information, so the path needs no directory on disk. Its length is a window:
    /// long enough to run a pool of the old size dry from CI's short checkout (32 KiB over 256
    /// frames), short enough to stay under MAX_PATH from a long one, past which DbgHelp names no
    /// line at all.</summary>
    [Fact]
    public void A_deep_trace_keeps_its_names_under_a_long_source_path()
    {
        var directory = new string('d', 60);
        var result = RuntimeBuildTests.RunEmitted(EmitC("deep_error", directory), "deep_error_long_path", Profile.Debug);
        Assert.True(result.ExitCode == 1, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        AssertFoldedToTheCut(result.Stderr, directory);
    }

    private static void AssertFoldedToTheCut(string stderr, string directory)
    {
        var lines = stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(lines.Length == 5, $"stderr:\n{stderr}");
        Assert.Equal("error: deep", lines[0]);
        Assert.Matches($@"^    at lyr_app_main_down \(.*{directory}[\\/]deep_error\.lyr:4\)$", lines[1]);
        Assert.Matches($@"^    at lyr_app_main_down \(.*{directory}[\\/]deep_error\.lyr:5\)$", lines[2]);
        Assert.Matches(@"^    \.\.\. the frame above repeats \d+ more times$", lines[3]);
        Assert.Equal("    ... deeper frames not shown", lines[4]);
    }

    /// <summary>A clause that throws its own binding again goes on with the same error:
    /// main's report still names what was suppressed into it after a
    /// clause without a type and a typed one each threw it again, and the debug trace is where it
    /// was first thrown, not where it was thrown again.</summary>
    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void A_rethrown_binding_is_the_error_it_caught(Profile profile)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC("rethrow"), "rethrow", profile);
        Assert.True(result.ExitCode == 1, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.Equal("middle saw first\nouter saw first\n", result.Stdout.Replace("\r\n", "\n"));
        var lines = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["error: first", "  suppressed: second"], lines.Take(2));
        if (profile == Profile.Release)
        {
            Assert.Equal(2, lines.Length);
            return;
        }
        (string Function, int Line)[] frames = [("fail", 10), ("inner", 16), ("middle", 20), ("outer", 27), ("main", 34)];
        Assert.True(lines.Length == 2 + frames.Length, $"stderr:\n{result.Stderr}");
        for (var i = 0; i < frames.Length; i++)
            Assert.Matches($@"^    at lyr_app_main_{frames[i].Function} \(.*programs[\\/]rethrow\.lyr:{frames[i].Line}\)$", lines[2 + i]);
    }

    /// <summary><c>try!</c> on an error: a panic, <c>LYR-RT0010</c>, with
    /// the error's message and the trace at the <c>try!</c>'s line — and no <c>defer</c> runs, main's
    /// included.</summary>
    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void Try_bang_on_an_error_panics_with_its_message(Profile profile)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC("forced"), "forced", profile);
        Assert.True(result.ExitCode == 101, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.Equal("before\n", result.Stdout.Replace("\r\n", "\n"));
        var lines = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("panic [LYR-RT0010]: 'try!' on an error: boom", lines[0]);
        Assert.Matches(@"^    at lyr_app_main_main \(.*programs[\\/]forced\.lyr:11\)$", lines[1]);
    }

    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void A_panic_call_ends_with_its_message(Profile profile)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC("panic"), "panic", profile);
        Assert.True(result.ExitCode == 101, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        var lines = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("panic [LYR-RT0008]: 3 is too many", lines[0]);
        Assert.Matches(@"^    at lyr_app_main_check \(.*programs[\\/]panic\.lyr:3\)$", lines[1]);
    }

    public static TheoryData<string, Profile, string> Panics() => new()
    {
        { "overflow", Profile.Debug, "panic [LYR-RT0002]: arithmetic overflow in '+'" },
        { "overflow", Profile.Release, "panic [LYR-RT0002]: arithmetic overflow in '+'" },
        { "div0", Profile.Debug, "panic [LYR-RT0001]: division by zero" },
        { "div0", Profile.Release, "panic [LYR-RT0001]: division by zero" },
        { "remmin", Profile.Debug, "panic [LYR-RT0002]: arithmetic overflow in '%'" },
        { "remmin", Profile.Release, "panic [LYR-RT0002]: arithmetic overflow in '%'" },
        { "negmin", Profile.Debug, "panic [LYR-RT0002]: arithmetic overflow in '-'" },
        { "negmin", Profile.Release, "panic [LYR-RT0002]: arithmetic overflow in '-'" },
        { "shift", Profile.Debug, "panic [LYR-RT0002]: shift by 64 exceeds the width of 64 bits" },
        { "shift", Profile.Release, "panic [LYR-RT0002]: shift by 64 exceeds the width of 64 bits" },
        { "badchar", Profile.Debug, "panic [LYR-RT0009]: 0xD800 is not a Unicode scalar value" },
        { "badchar", Profile.Release, "panic [LYR-RT0009]: 0xD800 is not a Unicode scalar value" },
        { "unwrap", Profile.Debug, "panic [LYR-RT0004]: unwrapped a null value" },
        { "unwrap", Profile.Release, "panic [LYR-RT0004]: unwrapped a null value" },
        { "unwrapref", Profile.Debug, "panic [LYR-RT0004]: unwrapped a null value" },
        { "unwrapref", Profile.Release, "panic [LYR-RT0004]: unwrapped a null value" },
        { "index", Profile.Debug, "panic [LYR-RT0003]: index 3 out of bounds for length 3" },
        { "index", Profile.Release, "panic [LYR-RT0003]: index 3 out of bounds for length 3" },
        { "negindex", Profile.Debug, "panic [LYR-RT0003]: index -1 out of bounds for length 3" },
        { "negindex", Profile.Release, "panic [LYR-RT0003]: index -1 out of bounds for length 3" },
        { "badslice", Profile.Debug, "panic [LYR-RT0003]: range 2..7 out of bounds for length 5" },
        { "badslice", Profile.Release, "panic [LYR-RT0003]: range 2..7 out of bounds for length 5" },
        { "inverted", Profile.Debug, "panic [LYR-RT0003]: range 3..1 out of bounds for length 5" },
        { "inverted", Profile.Release, "panic [LYR-RT0003]: range 3..1 out of bounds for length 5" },
        { "inlineindex", Profile.Debug, "panic [LYR-RT0003]: index 4 out of bounds for length 4" },
        { "inlineindex", Profile.Release, "panic [LYR-RT0003]: index 4 out of bounds for length 4" },
        // The catalogue of std.core: 'assert' checks at the call, so the trace starts in
        // the program as a check's does; 'unreachable()' takes its default message at the call.
        { "assertfail", Profile.Debug, "panic [LYR-RT0011]: assertion failed: n < 3: 3 is too many" },
        { "assertfail", Profile.Release, "panic [LYR-RT0011]: assertion failed: n < 3: 3 is too many" },
        { "unreachable", Profile.Debug, "panic [LYR-RT0012]: unreachable" },
        { "unreachable", Profile.Release, "panic [LYR-RT0012]: unreachable" },
        { "todo", Profile.Debug, "panic [LYR-RT0013]: not implemented: negative numbers" },
        { "todo", Profile.Release, "panic [LYR-RT0013]: not implemented: negative numbers" },
        // An operand that gives no value, on the path that is taken.
        { "path_taken", Profile.Debug, "panic [LYR-RT0008]: taken" },
        { "path_taken", Profile.Release, "panic [LYR-RT0008]: taken" },
    };

    /// <summary>The checks hold in the release profile too, as in every profile, and the
    /// trace names the program's function and its <c>.lyr</c> line, through <c>#line</c>.</summary>
    [Theory]
    [MemberData(nameof(Panics))]
    public void A_check_that_fails_panics_with_the_lyr_line(string name, Profile profile, string firstLine)
    {
        var result = RuntimeBuildTests.RunEmitted(EmitC(name), name, profile);
        Assert.True(result.ExitCode == 101, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        var lines = result.Stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(firstLine, lines[0]);
        // The path as the debug information resolved it: relative on Linux and macOS (DWARF keeps
        // what #line said), absolute on Windows (the PDB resolves it against the build directory).
        Assert.Matches(@"^    at lyr_app_main_\w+ \(.*programs[\\/]" + name + @"\.lyr:2\)$", lines[1]);
        Assert.Matches(@"^    at lyr_app_main_main \(.*programs[\\/]" + name + @"\.lyr:3\)$", lines[2]);
    }
}
