namespace Lyric5.Toolchain;

/// <summary>
/// The user's Lyric home — <c>~/.lyric</c>, or the directory <c>LYRIC_HOME</c> names — as far as
/// the C side needs it: where <c>lyric toolchain install zig</c> puts the zig this toolchain is
/// built and tested with, <c>zig/&lt;version&gt;/</c>, which the search for a C compiler takes
/// before the PATH.
/// </summary>
public static class LyricHome
{
    /// <summary>The home <c>LYRIC_HOME</c> names, else <c>.lyric</c> in the user's home directory.</summary>
    public static string Root
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("LYRIC_HOME");
            return Path.GetFullPath(!string.IsNullOrWhiteSpace(configured)
                ? configured
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lyric"));
        }
    }

    /// <summary>The zig version of <c>tooling/zig-version</c>, carried in the binary.</summary>
    public static string ZigVersion { get; } = ReadZigVersion();

    /// <summary>Where the zig <paramref name="version"/> is installed under <paramref name="root"/>.</summary>
    public static string ZigDirectory(string root, string version) => Path.Combine(root, "zig", version);

    /// <summary>The binary of the zig <paramref name="version"/> under <paramref name="root"/>.</summary>
    public static string ZigBinary(string root, string version) =>
        Path.Combine(ZigDirectory(root, version), "zig" + (OperatingSystem.IsWindows() ? ".exe" : ""));

    /// <summary>Where the lldb <paramref name="version"/> is installed: <c>lldb/&lt;version&gt;/</c>, beside
    /// <c>zig/</c> and <c>toolchains/</c> — shared by every toolchain that pins it.</summary>
    public static string LldbDirectory(string root, string version) => Path.Combine(root, "lldb", version);

    /// <summary>The lldb-dap of the lldb <paramref name="version"/> under <paramref name="root"/>.</summary>
    public static string LldbDapBinary(string root, string version) => Path.Combine(LldbDirectory(root, version), "bin", "lldb-dap.exe");

    /// <summary>The lldb-dap of the pinned lldb under <paramref name="root"/>; <c>null</c> where it is not installed.
    /// No other version is taken: the display script hangs on lldb's Python API.</summary>
    public static string? InstalledLldbDap(string root)
    {
        var binary = LldbDapBinary(root, LldbPin.Current.Version);
        return File.Exists(binary) ? binary : null;
    }

    /// <summary>The pinned zig under <paramref name="root"/>, or any compatible installed zig (>= 0.14).</summary>
    public static string? InstalledZig(string root)
    {
        var pinned = ZigBinary(root, ZigVersion);
        if (File.Exists(pinned)) return pinned;
        var zigRoot = Path.Combine(root, "zig");
        if (!Directory.Exists(zigRoot)) return null;
        string? bestPath = null;
        Version? bestVersion = null;
        foreach (var dir in Directory.EnumerateDirectories(zigRoot))
        {
            var name = Path.GetFileName(dir);
            if (!TryParseZigVersion(name, out var version)) continue;
            if (version.Major == 0 && version.Minor < 14) continue;
            var candidate = ZigBinary(root, name);
            if (!File.Exists(candidate)) continue;
            if (bestVersion is null || version > bestVersion)
            {
                bestVersion = version;
                bestPath = candidate;
            }
        }
        return bestPath;
    }

    private static bool TryParseZigVersion(string text, out Version version)
    {
        var cut = text.IndexOfAny(['-', '+']);
        var core = cut >= 0 ? text[..cut] : text;
        if (Version.TryParse(core, out var parsed) && parsed.Build >= 0)
        {
            version = parsed;
            return true;
        }
        version = null!;
        return false;
    }

    private static string ReadZigVersion()
    {
        using var stream = typeof(LyricHome).Assembly.GetManifestResourceStream("zig-version")
                           ?? throw new InvalidOperationException("the binary carries no zig-version");
        return new StreamReader(stream).ReadToEnd().Trim();
    }
}
