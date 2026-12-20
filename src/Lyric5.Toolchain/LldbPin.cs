namespace Lyric5.Toolchain;

/// <summary>
/// The lldb this toolchain pins for Windows (<c>tooling/lldb-pin</c>, carried in the binary): its
/// version, and the archive it is taken from — the name, size and SHA-256 that archive must have, and
/// the address of the directory it is served from. A toolchain takes exactly this version, never a
/// near one: the display script lldb imports hangs on lldb's Python API.
/// </summary>
public sealed record LldbPin(string Version, string Package, string File, long Size, string Sha256, string Url)
{
    /// <summary>The files of the archive's <c>bin</c> that lldb-dap needs, and nothing else.</summary>
    public static readonly string[] Members =
    [
        "lldb-dap.exe", "liblldb.dll", "libLLVM-23.dll", "libclang-cpp.dll", "libpython3.14.dll",
        "libc++.dll", "libunwind.dll", "libwinpthread-1.dll",
    ];

    /// <summary>Where the Python library lldb's interpreter loads lies, in the archive and in the installed folder.</summary>
    public const string PythonLibrary = "python/lib/python3.14";

    /// <summary>The pin this binary carries.</summary>
    public static LldbPin Current { get; } = Read();

    /// <summary>The pin <paramref name="text"/> says: lines of a key and its value, <c>#</c> for a comment.</summary>
    public static LldbPin Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var space = line.IndexOf(' ');
            if (space > 0) values[line[..space]] = line[(space + 1)..].Trim();
        }
        string Need(string key) => values.TryGetValue(key, out var value) ? value : throw new InvalidDataException($"the lldb pin has no '{key}'");
        return new LldbPin(Need("version"), Need("package"), Need("file"),
            long.Parse(Need("size"), System.Globalization.CultureInfo.InvariantCulture), Need("sha256").ToLowerInvariant(), Need("url").TrimEnd('/'));
    }

    private static LldbPin Read()
    {
        using var stream = typeof(LldbPin).Assembly.GetManifestResourceStream("lldb-pin")
                           ?? throw new InvalidOperationException("the binary carries no lldb-pin");
        return Parse(new StreamReader(stream).ReadToEnd());
    }
}
