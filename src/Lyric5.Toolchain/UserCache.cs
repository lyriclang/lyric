using System.Security.Cryptography;
using System.Text;

namespace Lyric5.Toolchain;

/// <summary>
/// The user's cache for what every project shares: the runtime
/// archives per toolchain version, and small memos such as a C compiler's version, so a warm
/// build spends no process start on questions whose answers do not change.
/// <c>~/.cache/lyric</c> (XDG on Linux, local application data on Windows), <c>LYRIC_CACHE</c>
/// overrides.
/// </summary>
public static class UserCache
{
    public static string Root
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("LYRIC_CACHE");
            if (!string.IsNullOrWhiteSpace(configured)) return configured;
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "lyric", "cache");
            var xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            var cache = !string.IsNullOrWhiteSpace(xdg) ? xdg : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
            return Path.Combine(cache, "lyric");
        }
    }

    /// <summary>
    /// A memo under a key: the text kept, or computed once and kept. The key names what the
    /// answer depends on (a file's path, size and time, say); a different key is a different memo.
    /// </summary>
    public static string Memo(string kind, string key, Func<string> compute)
    {
        var dir = Path.Combine(Root, "memo", kind);
        var file = Path.Combine(dir, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24]);
        try
        {
            if (File.Exists(file)) return File.ReadAllText(file);
        }
        catch (IOException) { }
        var value = compute();
        try
        {
            Directory.CreateDirectory(dir);
            var partial = $"{file}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(partial, value);
            try { File.Move(partial, file, overwrite: false); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { File.Delete(partial); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return value;
    }

    /// <summary>Whether <paramref name="path"/> is a UNC network path (<c>\\server\share\…</c>,
    /// <c>//server/share/…</c>, or <c>\\?\UNC\…</c>).</summary>
    public static bool IsUncPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return false;
        return (path.Length >= 3 && path[0] == '\\' && path[1] == '\\' && path[2] != '\\')
            || (path.Length >= 3 && path[0] == '/' && path[1] == '/' && path[2] != '/');
    }

    /// <summary>A local directory under <paramref name="cacheRoot"/> (default <see cref="Root"/>) for
    /// build caches and C units when <paramref name="cacheDir"/> lies on a UNC share that breaks
    /// native toolchains; otherwise <paramref name="cacheDir"/> unchanged.</summary>
    public static string StageDir(string cacheDir, string? cacheRoot = null) =>
        IsUncPath(cacheDir)
            ? Path.Combine(cacheRoot ?? Root, "stage", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cacheDir.Replace('\\', '/'))))[..16])
            : cacheDir;

    /// <summary>A file's identity for a memo key: path, size and last write.</summary>
    public static string FileStamp(string path)
    {
        var info = new FileInfo(path);
        return $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }
}
