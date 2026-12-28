using Lyric5.Build;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// What the front end took is given back before the C compiler runs and before the program a
/// <c>run</c> or a <c>test</c> starts: the program as it was checked and lowered is not reachable
/// any more. Whether it is reachable does not depend on the machine, as a size would.
/// </summary>
[Collection("console")]
public class FrontEndMemoryTests
{
    private const string Main =
        "import std.io { println };\n\nfn main(): void {\n    println(\"held\");\n}\n";

    /// <summary>What the front end held, and which of it was still reachable at each release.</summary>
    private static (int Held, List<int> Alive) Watched(Func<(int Exit, string Out, string Err)> command)
    {
        var held = new List<WeakReference>();
        var alive = new List<int>();
        FrontEndMemory.Watch.Value = new(0, thing => held.Add(new WeakReference(thing)),
            () => alive.Add(held.Count(reference => reference.IsAlive)));
        try
        {
            var (exit, _, error) = command();
            Assert.True(exit == 0, error);
        }
        finally { FrontEndMemory.Watch.Value = null; }
        return (held.Count, alive);
    }

    [Fact]
    public void A_build_lets_the_program_go_before_the_C_compiler()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main));

        var (held, alive) = Watched(() => Run("build", "-C", dir));

        Assert.Equal(3, held);
        Assert.Equal([0], alive);
    }

    [Fact]
    public void A_build_that_is_up_to_date_ran_no_front_end_and_releases_nothing()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main));
        Assert.Equal(0, Run("build", "-C", dir).Exit);

        var (held, alive) = Watched(() => Run("build", "-C", dir));

        Assert.Equal(0, held);
        Assert.Empty(alive);
    }

    [Fact]
    public void A_run_releases_again_before_the_program_starts()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Main));

        var (_, alive) = Watched(() => Run("run", "-C", dir));

        Assert.Equal([0, 0], alive);
    }
}
