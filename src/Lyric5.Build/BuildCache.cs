using System.Globalization;

namespace Lyric5.Build;

/// <summary>
/// Keeps a package's <c>out/cache</c> from growing without limit. A file there is named by its
/// content, so every changed state of a program adds files and no build replaces one. An entry is
/// a file — <c>x.units</c> with the files named after it is one —, and all the prune knows of it is
/// when a build last used it and how large it is: what no build used for <see cref="MaxAge"/>
/// goes, and past <see cref="MaxBytes"/> the least recently used goes first, though nothing used
/// within <see cref="Working"/>: the profiles and tests a package is worked on with do not push each
/// other out. What the build that prunes used stays, whatever its size. Every reader takes a missing
/// file as one to make again.
///
/// <para>The use is written down in <c>out/cache/used</c>, not on the files: a link compares the
/// times of its inputs. It is written, and the cache read and pruned, only when a build used a
/// file whose last noted use is older than <see cref="Noted"/> or that has none — a new one —:
/// a build that changes nothing a day after the last one writes nothing and reads one file.
/// Callers hold the lock on <c>out/</c>.</para>
/// </summary>
public static class BuildCache
{
    /// <summary>How long an entry no build uses is kept.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);

    /// <summary>The size past which the entries used longest ago go.</summary>
    public const long MaxBytes = 4L << 30;

    /// <summary>How long after its last use an entry never goes for the size.</summary>
    public static readonly TimeSpan Working = TimeSpan.FromDays(2);

    /// <summary>How long a noted use stands before the next one is written down.</summary>
    public static readonly TimeSpan Noted = TimeSpan.FromDays(1);

    private const string Ledger = "used";

    /// <summary>What the front end writes and reads itself, by name: not the build's to remove.</summary>
    private const string Bindings = "bindings/";

    /// <summary>Writes down that <paramref name="files"/> of <paramref name="cacheDir"/> were used
    /// at <paramref name="now"/>; a path outside it is passed over.</summary>
    public static void Mark(string cacheDir, IEnumerable<string> files, DateTime now)
    {
        var lines = files.Select(file => Relative(cacheDir, file)).OfType<string>()
            .Select(path => $"{now.Ticks.ToString(CultureInfo.InvariantCulture)}\t{path}\n");
        try { File.AppendAllText(Path.Combine(cacheDir, Ledger), string.Concat(lines)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>What a build does with the cache once it holds: notes that it used
    /// <paramref name="used"/> and, with <paramref name="prune"/>, removes what is kept no
    /// longer — only where one of them is not noted within <see cref="Noted"/>.</summary>
    public static void Keep(string cacheDir, IReadOnlyCollection<string> used, bool prune) =>
        Keep(cacheDir, used, prune, DateTime.UtcNow);

    public static void Keep(string cacheDir, IReadOnlyCollection<string> used, bool prune, DateTime now)
    {
        var marks = Marks(cacheDir);
        var since = (now - Noted).Ticks;
        // only what is not noted is looked for on disk: a build that changes nothing reads the ledger
        var unnoted = used.Where(file => Relative(cacheDir, file) is { } path && marks.GetValueOrDefault(path) < since && File.Exists(file)).ToList();
        if (unnoted.Count == 0) return;
        if (prune) Prune(cacheDir, used.Where(File.Exists).ToList(), now, MaxAge, MaxBytes);
        else Mark(cacheDir, unnoted, now);
    }

    /// <summary>Marks <paramref name="used"/> and removes what <paramref name="maxAge"/> and
    /// <paramref name="maxBytes"/> no longer keep. A file that cannot be removed stays.</summary>
    public static void Prune(string cacheDir, IReadOnlyCollection<string> used, DateTime now, TimeSpan maxAge, long maxBytes)
    {
        if (!Directory.Exists(cacheDir)) return;
        Mark(cacheDir, used, now);
        var marks = Marks(cacheDir);
        var kept = used.Select(file => Relative(cacheDir, file)).OfType<string>().Select(EntryOf)
            .ToHashSet(StringComparer.Ordinal);

        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var file in new DirectoryInfo(cacheDir).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            var path = Relative(cacheDir, file.FullName);
            if (path is null || path == Ledger || path.StartsWith(Bindings, StringComparison.Ordinal)) continue;
            var name = EntryOf(path);
            if (!entries.TryGetValue(name, out var entry)) entries[name] = entry = new Entry(name);
            var last = marks.GetValueOrDefault(path, file.LastWriteTimeUtc.Ticks);
            if (last > entry.Used) entry.Used = last;
            entry.Size += file.Length;
            entry.Files.Add((path, file));
        }

        var total = entries.Values.Sum(e => e.Size);
        var oldest = (now - maxAge).Ticks;
        var working = (now - Working).Ticks;
        foreach (var entry in entries.Values.Where(e => !kept.Contains(e.Name))
                     .OrderBy(e => e.Used).ThenBy(e => e.Name, StringComparer.Ordinal))
        {
            if (entry.Used >= oldest && (total <= maxBytes || entry.Used >= working)) break;
            foreach (var (_, file) in entry.Files)
            {
                try
                {
                    var length = file.Length;
                    file.Delete();
                    total -= length;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            entry.Gone = entry.Files.All(f => !File.Exists(f.File.FullName));
        }

        RemoveEmpty(cacheDir);
        // one line for each file that is left
        var left = entries.Values.Where(e => !e.Gone).SelectMany(e => e.Files.Select(f => (f.Path, e.Used)))
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .Select(f => $"{f.Used.ToString(CultureInfo.InvariantCulture)}\t{f.Path}\n");
        try { File.WriteAllText(Path.Combine(cacheDir, Ledger), string.Concat(left)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private sealed class Entry(string name)
    {
        public readonly string Name = name;
        public long Used, Size;
        public bool Gone;
        public readonly List<(string Path, FileInfo File)> Files = [];
    }

    private static string EntryOf(string path)
    {
        var at = path.IndexOf(".units", StringComparison.Ordinal);
        return at < 0 ? path : path[..(at + ".units".Length)];
    }

    private static Dictionary<string, long> Marks(string cacheDir)
    {
        var marks = new Dictionary<string, long>(StringComparer.Ordinal);
        var ledger = Path.Combine(cacheDir, Ledger);
        if (!File.Exists(ledger)) return marks;
        foreach (var line in File.ReadAllLines(ledger))
        {
            var tab = line.IndexOf('\t');
            if (tab > 0 && long.TryParse(line.AsSpan(0, tab), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
                marks[line[(tab + 1)..]] = Math.Max(ticks, marks.GetValueOrDefault(line[(tab + 1)..]));
        }
        return marks;
    }

    /// <summary><paramref name="file"/> as the ledger names it, <c>null</c> where it lies outside
    /// the cache.</summary>
    private static string? Relative(string cacheDir, string file)
    {
        var path = Path.GetRelativePath(cacheDir, file);
        return path.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(path) ? null : path.Replace('\\', '/');
    }

    private static void RemoveEmpty(string directory)
    {
        foreach (var below in Directory.EnumerateDirectories(directory))
        {
            if (Path.GetFileName(below) == "bindings") continue;
            RemoveEmpty(below);
            try
            {
                if (!Directory.EnumerateFileSystemEntries(below).Any()) Directory.Delete(below);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
