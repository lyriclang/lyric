using System.Collections;
using System.Diagnostics;
using System.Text;
using Lyric.Core;
using Lyric.Ir.Lowering;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Ir;

/// <summary>
/// How many <c>extend</c> blocks a question about a type visits. Every type writes blocks of its own
/// (its <c>Debug</c>), so a question that goes through all of them, asked for every type, takes the
/// square of the program. Counted, not timed.
/// </summary>
public class BlockVisitTests
{
    /// <summary>A list that says of each walk over it who walks, and counts what it is given.</summary>
    private sealed class Counted(IReadOnlyList<ExtensionBlock> list, Dictionary<string, long> visits) : IReadOnlyList<ExtensionBlock>
    {
        public int Count => list.Count;
        public ExtensionBlock this[int index] => list[index];

        public IEnumerator<ExtensionBlock> GetEnumerator()
        {
            var walker = Walker();
            return Walk();

            IEnumerator<ExtensionBlock> Walk()
            {
                foreach (var block in list)
                {
                    visits[walker] = visits.GetValueOrDefault(walker) + 1;
                    yield return block;
                }
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        // the compiler's method the walk is in, whatever of LINQ stands between
        private static string Walker() =>
            new StackTrace().GetFrames().Select(frame => frame.GetMethod())
                .First(method => method?.DeclaringType?.Assembly == typeof(Compilation).Assembly)!.Name;
    }

    // types with a conformance of their own, one by a block, a plain block, and the uses that ask for them
    private static string Program(int types)
    {
        var text = new StringBuilder("""
            import std.io { println };
            interface Named { fn name(): string; fn twice(): string { return this.name() + this.name(); } }
            interface Sized { fn size(): int; }
            fn nameOf<T :: [Named]>(x: T): string { return x.twice(); }
            fn sizeOf<T :: [Sized]>(x: T): int { return x.size(); }
            fn shown<T :: [Debug]>(x: T): string { return f"{x:?}"; }

            """);
        for (var i = 0; i < types; i++)
            text.Append($$"""
                struct S{{i}} :: [Named] { v: int, fn name(): string { return "s"; } }
                extend S{{i}} :: [Sized] { fn size(): int { return this.v; } }
                extend S{{i}} { fn more(): int { return this.v + 1; } }
                fn use{{i}}(): int {
                    let s = S{{i}} { v = {{i}} };
                    let n: Named = s;
                    let z: Sized = s;
                    let all = [s, s];
                    return sizeOf(s) + s.more() + nameOf(s).length() + n.name().length() + z.size() + shown(s).length() + shown(all).length();
                }

                """);
        text.Append("fn main(): void {\n    var sum = 0;\n");
        for (var i = 0; i < types; i++) text.Append($"    sum += use{i}();\n");
        return text.Append("    println(f\"{sum}\");\n}\n").ToString();
    }

    private static Dictionary<string, long> Visits(int types)
    {
        var visits = new Dictionary<string, long>(StringComparer.Ordinal);
        Lowered(types, registry => registry.Watch = list => new Counted(list, visits));
        return visits;
    }

    private static Compilation Lowered(int types, Action<ExtensionRegistry>? before = null)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de) };
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr", Program(types)), de).ParseModule());
        before?.Invoke(comp.Extensions);
        var binding = comp.Resolve();
        var checkedTypes = Semantics.Analyze(comp, binding, de);
        Clean(de);
        Assert.NotNull(ModuleLowerer.Lower(comp, binding, checkedTypes, de, verify: true, optimize: false));
        Clean(de);
        return comp;
    }

    private static void Clean(DiagnosticEngine de)
    {
        if (!de.HasErrors) return;
        var writer = new StringWriter();
        de.RenderText(writer);
        Assert.Fail(writer.ToString());
    }

    /// <summary>As many types more visit as many blocks more, however many there are already. The growth is compared and not the
    /// visits themselves: a few types stand beside the hundreds of blocks of the standard library, which would hide a square.</summary>
    [Fact]
    public void Each_type_more_visits_the_same_number_of_blocks_more()
    {
        var (few, some, more) = (Visits(10), Visits(30), Visits(50));

        // the walks that took half of a large program's check: here at all, so that the bound below is about them
        foreach (var walker in new[] { "ExtendBlocksFor", "ConformanceSites", "BlockConforms", "ImplementsWithExtensions" })
            Assert.True(few.GetValueOrDefault(walker) > 0, $"{walker} visited no block: {string.Join(", ", few.Keys.Order(StringComparer.Ordinal))}");

        var grown = more.Select(w => (w.Key, First: some.GetValueOrDefault(w.Key) - few.GetValueOrDefault(w.Key), Then: w.Value - some.GetValueOrDefault(w.Key)))
            .Where(w => w.Then > 1.05 * w.First + 20)
            .Select(w => $"{w.Key}: {w.First} blocks more for the first 20 types more, {w.Then} for the next 20").ToList();
        Assert.True(grown.Count == 0, "grows faster than the program:\n" + string.Join("\n", grown));
    }

    /// <summary>The first block that fits answers: what a question about one type goes through stands in the order of all blocks, also
    /// after a block was taken back.</summary>
    [Fact]
    public void The_blocks_of_a_type_stand_in_the_order_of_all_blocks()
    {
        var registry = Lowered(3).Extensions;
        InOrder(registry);
        // one of each kind out of the middle
        foreach (var gone in new[]
                 {
                     registry.Blocks.First(b => b.IsImplicit),
                     registry.Blocks.First(b => b is { IsImplicit: false, Target.Name: "S1" }),
                     registry.Blocks.First(b => b.IsBlanketTarget),
                     registry.Blocks.First(b => b.IsConstructorTarget),
                     registry.Blocks.First(b => b.Target is { Kind: TypeSymbolKind.Builtin }),
                 })
        {
            registry.Withdraw(gone);
            Assert.DoesNotContain(gone, registry.Blocks);
            Assert.Null(registry.Of(gone.Decl));
            InOrder(registry);
        }
        // and what was taken out one by one is what the index built anew holds
        registry.BuildIndex();
        InOrder(registry);
    }

    private static void InOrder(ExtensionRegistry registry)
    {
        var all = registry.Blocks;
        Assert.Equal(all.Where(b => b.IsBlanketTarget), registry.Blanket);
        Assert.Equal(all.Where(b => b.Target is null or { Kind: TypeSymbolKind.Builtin }), registry.OnNoDeclaredType);
        // a question about a shape asks the second list alone, and a blanket block may answer it
        Assert.All(registry.Blanket, b => Assert.Contains(b, registry.OnNoDeclaredType));
        foreach (var target in all.Select(b => b.Target).OfType<TypeSymbol>().Distinct())
        {
            var on = all.Where(b => ReferenceEquals(b.Target, target)).ToList();
            Assert.Equal(on, registry.On(target));
            Assert.Equal(on.SelectMany(b => b.Methods), registry.MethodsFor(target).Select(m => m.Symbol));
        }
        foreach (var block in all)
        {
            Assert.Same(block, registry.Of(block.Decl));
            foreach (var method in block.Methods) Assert.Same(block, registry.BlockOf(method));
        }
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));
}
