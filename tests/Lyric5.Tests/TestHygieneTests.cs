namespace Lyric5.Tests;

/// <summary>
/// What keeps a test machine's temporary directory from filling: the fixtures' directories go with
/// their process or, where it was killed, with a later one; the cache of built programs loses what
/// nobody used for a week.
/// </summary>
public class TestHygieneTests
{
    [Fact]
    public void The_cache_loses_what_went_unused_and_keeps_the_rest()
    {
        var cache = TestDirectories.Fresh("lyric5-prune-");
        var old = Path.Combine(cache, "emitted", "gone", "u0.c");
        var read = Path.Combine(cache, "emitted", "read", "u0.c");
        var fresh = Path.Combine(cache, "bin", "kept");
        foreach (var file in new[] { old, read, fresh })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "x");
        }
        var long_ago = DateTime.UtcNow - TimeSpan.FromDays(30);
        File.SetLastWriteTimeUtc(old, long_ago);
        File.SetLastAccessTimeUtc(old, long_ago);
        // Written long ago and read yesterday: in use.
        File.SetLastWriteTimeUtc(read, long_ago);
        File.SetLastAccessTimeUtc(read, DateTime.UtcNow - TimeSpan.FromDays(1));

        var removed = RuntimeBuildTests.PruneCache(cache, DateTime.UtcNow - TimeSpan.FromDays(7));

        Assert.Equal(1, removed);
        Assert.False(File.Exists(old));
        Assert.False(Directory.Exists(Path.GetDirectoryName(old)), "the directory that emptied stays");
        Assert.True(File.Exists(read));
        Assert.True(File.Exists(fresh));
    }

    /// <summary>The native test cache lies under the temp directory unless
    /// <c>LYRIC5_TEST_CACHE</c> moves it; a relative value is made absolute.</summary>
    [Fact]
    public void The_test_cache_is_in_the_temp_directory_unless_the_variable_moves_it()
    {
        var default_ = Path.Combine(Path.GetTempPath(), "lyric5-test-cache");
        Assert.Equal(default_, RuntimeBuildTests.CacheRoot(null));
        Assert.Equal(default_, RuntimeBuildTests.CacheRoot(""));

        var relative = Path.Combine("some", "cache");
        Assert.Equal(Path.GetFullPath(relative), RuntimeBuildTests.CacheRoot(relative));

        var absolute = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "lyric5-elsewhere"));
        Assert.Equal(absolute, RuntimeBuildTests.CacheRoot(absolute));
    }

    /// <summary>The user cache's runtime archives, one directory per toolchain version: what
    /// went unused for the age goes, by its stamp or by the directory's time; the version
    /// building keeps its own.</summary>
    [Fact]
    public void A_version_s_archives_go_when_unused_and_the_current_one_stays()
    {
        var runtime = TestDirectories.Fresh("lyric5-versions-");
        var long_ago = DateTime.UtcNow - TimeSpan.FromDays(30);
        string Version(string name, DateTime? stamped, DateTime written)
        {
            var dir = Directory.CreateDirectory(Path.Combine(runtime, name)).FullName;
            File.WriteAllText(Path.Combine(dir, "liblyr-x.a"), "x");
            if (stamped is { } at)
            {
                File.WriteAllText(Path.Combine(dir, ".used"), "");
                File.SetLastWriteTimeUtc(Path.Combine(dir, ".used"), at);
            }
            Directory.SetLastWriteTimeUtc(dir, written);
            return dir;
        }
        var stale = Version("5.0.0+aaaaaaa", long_ago, long_ago);
        var used = Version("5.0.0+bbbbbbb", DateTime.UtcNow - TimeSpan.FromDays(1), long_ago);
        var unstamped = Version("5.0.0+ccccccc", null, long_ago);
        var current = Version("5.0.0+ddddddd", long_ago, long_ago);

        var removed = Lyric5.Build.RuntimeArchive.PruneVersions(runtime, "5.0.0+ddddddd", DateTime.UtcNow - TimeSpan.FromDays(14));

        Assert.Equal(2, removed);
        Assert.False(Directory.Exists(stale));
        Assert.False(Directory.Exists(unstamped));
        Assert.True(Directory.Exists(used), "used yesterday");
        Assert.True(Directory.Exists(current), "the version building");
    }

    [Fact]
    public void A_dead_process_s_directories_go_and_a_living_one_s_stay()
    {
        var roots = TestDirectories.Fresh("lyric5-roots-");
        var dead = Directory.CreateDirectory(Path.Combine(roots, "dead")).FullName;
        var living = Directory.CreateDirectory(Path.Combine(roots, "living")).FullName;
        File.WriteAllText(Path.Combine(dead, "lyric.toml"), "x");
        Directory.SetLastWriteTimeUtc(dead, DateTime.UtcNow - TimeSpan.FromDays(3));

        var removed = TestDirectories.RemoveOlder(roots, DateTime.UtcNow - TimeSpan.FromDays(1));

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(dead));
        Assert.True(Directory.Exists(living));
    }

    private static readonly System.Text.RegularExpressions.Regex ClassHead =
        new(@"^public (?:sealed |partial |abstract )*class (\w+)", System.Text.RegularExpressions.RegexOptions.Multiline);

    /// <summary>The fixtures run the driver with the console redirected, and the console is the
    /// whole process's: a class that does so runs beside no other that does (the collection
    /// <c>console</c>), or beside none at all. One outside it took another's output away.</summary>
    [Fact]
    public void A_class_that_runs_the_driver_runs_beside_no_other_that_does()
    {
        var sources = Path.Combine(Lyric5.Toolchain.RuntimeLayout.FindRoot(AppContext.BaseDirectory), "tests", "Lyric5.Tests");
        var alone = typeof(TestHygieneTests).Assembly.GetTypes()
            .SelectMany(type => type.GetCustomAttributesData())
            .Where(a => a.AttributeType == typeof(CollectionDefinitionAttribute)
                && a.NamedArguments.Any(n => n.MemberName == "DisableParallelization" && n.TypedValue.Value is true))
            .Select(a => (string)a.ConstructorArguments[0].Value!)
            .Append("console")
            .ToHashSet();

        var outside = new List<string>();
        var classes = 0;
        foreach (var file in Directory.GetFiles(sources, "*.cs"))
        {
            var text = File.ReadAllText(file);
            var imported = System.Text.RegularExpressions.Regex.IsMatch(text, @"using static Lyric5\.Tests\.(Package|Toolchain)Fixture;");
            var heads = ClassHead.Matches(text);
            for (var i = 0; i < heads.Count; i++)
            {
                var end = i + 1 < heads.Count ? heads[i + 1].Index : text.Length;
                var body = text[heads[i].Index..end];
                if (!body.Contains("[Fact", StringComparison.Ordinal) && !body.Contains("[Theory", StringComparison.Ordinal)) continue;
                if (!Drives(body, imported)) continue;
                classes++;
                var name = heads[i].Groups[1].Value;
                var type = typeof(TestHygieneTests).Assembly.GetType("Lyric5.Tests." + name);
                var collection = type?.GetCustomAttributesData()
                    .FirstOrDefault(a => a.AttributeType == typeof(CollectionAttribute))?.ConstructorArguments[0].Value as string;
                if (collection is null || !alone.Contains(collection)) outside.Add(name);
            }
        }

        // the reading of the sources found them at all
        Assert.True(classes > 50, $"only {classes} classes that run the driver");
        Assert.Empty(outside);
    }

    /// <summary>Whether a class's text calls one of the fixtures' runs of the driver: by the
    /// fixture's name, or by the bare name the file imports and the class does not declare
    /// itself.</summary>
    private static bool Drives(string body, bool imported)
    {
        foreach (var run in new[] { "Run", "RunRaw", "BuildAndRun", "RunToolchain" })
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(body, $@"\b(Package|Toolchain)Fixture\.{run}\(")) return true;
            if (imported
                && System.Text.RegularExpressions.Regex.IsMatch(body, $@"(?<![\w.]){run}\(")
                && !System.Text.RegularExpressions.Regex.IsMatch(body, $@"static [^=;\n]+ {run}(<\w+>)?\("))
                return true;
        }
        return false;
    }
}
