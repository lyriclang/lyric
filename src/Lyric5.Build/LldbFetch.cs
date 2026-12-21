using System.IO.Compression;
using System.Text.Json;
using Lyric5.Toolchain;

namespace Lyric5.Build;

/// <summary>
/// <c>lyric toolchain install lldb</c> (Windows): the lldb this toolchain pins, taken from the
/// project's own archive — its name, size and SHA-256 are the pin's, so a changed archive is refused —,
/// of which only the eight files lldb-dap needs and the Python library its script interpreter loads
/// (<c>python/lib/python3.14</c>, without its tests and tools; lldb has no Python without it) are kept,
/// unchanged, with the licence texts of what they are made from, in <c>lldb/&lt;version&gt;/</c> under the home, shared by every toolchain that pins it.
/// It is unpacked beside the toolchains and moved into place only when all of it holds; a folder
/// of the version that is there is never fetched again. <c>LYRIC_LLDB_MIRROR</c> names another server
/// for the directory the archive is served from.
/// </summary>
public sealed class LldbFetch
{
    private readonly LldbPin _pin;
    private readonly string _base;
    private readonly HttpClient _http;
    private readonly TextWriter? _progress;

    public LldbFetch(LldbPin pin, string address, string userAgent, TextWriter? progress)
    {
        _pin = pin;
        _base = address.TrimEnd('/');
        _progress = progress;
        _http = ToolchainFetch.Client(userAgent, ToolchainFetch.DefaultStall, TimeSpan.FromMinutes(30));
    }

    /// <summary>The pin and the server as the environment sets them.</summary>
    public static LldbFetch ForUser(string version, TextWriter? progress)
    {
        var mirror = Environment.GetEnvironmentVariable("LYRIC_LLDB_MIRROR");
        return new LldbFetch(LldbPin.Current, string.IsNullOrWhiteSpace(mirror) ? LldbPin.Current.Url : mirror, $"lyric/{version}", progress);
    }

    /// <summary>What the install takes from the network, said before it does: the version, the archive, its size.</summary>
    public string Plan => $"lldb {_pin.Version}: {_pin.File} ({_pin.Size / 1048576.0:0} MB) from {_base}; the eight files lldb-dap needs and the Python library of its scripts are kept, with their licences (that library is about 32 MB; the installed folder as a whole about 180 MB)";

    private static string Top(string file) => file.EndsWith(".zip", StringComparison.Ordinal) ? file[..^4] : file;

    /// <summary>Installs the pinned lldb into <paramref name="home"/>; <c>false</c> where it is there already.</summary>
    /// <exception cref="ToolchainException"><c>LYR-CLI0023</c> where it cannot be had, <c>LYR-CLI0024</c> where
    /// the archive is not the pinned one or lacks a file.</exception>
    public bool Install(ToolchainHome home)
    {
        var target = LyricHome.LldbDirectory(home.Root, _pin.Version);
        if (File.Exists(LyricHome.LldbDapBinary(home.Root, _pin.Version))) return false;
        var partial = home.Partial();
        try
        {
            var file = Path.Combine(partial, _pin.File);
            ToolchainFetch.Download(_http, _progress, $"{_base}/{_pin.File}", file, new ChannelArchive(_pin.File, _pin.Size, _pin.Sha256));
            var tree = Path.Combine(partial, "lldb");
            Extract(file, tree);
            File.Delete(file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try { Directory.Move(tree, target); }
            catch (IOException) when (File.Exists(LyricHome.LldbDapBinary(home.Root, _pin.Version))) { return false; }
            return true;
        }
        finally
        {
            try { Directory.Delete(partial, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The licence texts of what the eight files are made from: LLVM (and libc++, libunwind) under
    /// Apache-2.0 with the LLVM exceptions, Python under the PSF licence, winpthreads under its own.</summary>
    private static readonly (string From, string To)[] Licences =
    [
        ("LICENSE.TXT", "LLVM-LICENSE.TXT"),
        ("python/LICENSE.txt", "Python-LICENSE.txt"),
        ("x86_64-w64-mingw32/share/mingw32/COPYING.winpthreads.txt", "winpthreads-COPYING.txt"),
    ];

    private void Extract(string file, string tree)
    {
        var top = Top(_pin.File);
        try
        {
            using var zip = ZipFile.OpenRead(file);
            Directory.CreateDirectory(Path.Combine(tree, "bin"));
            Directory.CreateDirectory(Path.Combine(tree, "licenses"));
            foreach (var member in LldbPin.Members) Take(zip, $"{top}/bin/{member}", Path.Combine(tree, "bin", member));
            foreach (var (from, to) in Licences) Take(zip, $"{top}/{from}", Path.Combine(tree, "licenses", to));
            TakeLibrary(zip, $"{top}/{LldbPin.PythonLibrary}/", Path.Combine(tree, LldbPin.PythonLibrary.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new ToolchainException("LYR-CLI0024", $"{_pin.File} cannot be unpacked: {e.Message}", "nothing was installed");
        }
        // with the writer: the binary is built without reflection-based serialization
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            json.WriteStartObject();
            json.WriteString("version", _pin.Version);
            json.WriteString("package", _pin.Package);
            json.WriteString("file", _pin.File);
            json.WriteNumber("size", _pin.Size);
            json.WriteString("sha256", _pin.Sha256);
            json.WriteString("url", $"{_pin.Url}/{_pin.File}");
            json.WriteStartArray("files");
            foreach (var member in LldbPin.Members) json.WriteStringValue(member);
            json.WriteEndArray();
            json.WriteEndObject();
        }
        File.WriteAllBytes(Path.Combine(tree, "source.json"), bytes.ToArray());
    }

    /// <summary>What of the Python library lldb's interpreter does not need: tests, the installer, the IDE and its demos.</summary>
    private static readonly string[] LibrarySkipped = ["test/", "tests/", "ensurepip/", "idlelib/", "tkinter/", "turtledemo/", "config-3.14/", "pydoc_data/", "venv/", "lib2to3/"];

    /// <summary>The library under <paramref name="prefix"/> written to <paramref name="to"/>, of the same layout: lldb
    /// finds its Python beside the folder of its DLLs, as <c>python/lib/python3.14</c>, with the <c>lldb</c> module in
    /// <c>site-packages</c>. A name that leaves the folder is a broken archive.</summary>
    private void TakeLibrary(ZipArchive zip, string prefix, string to)
    {
        var any = false;
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal) || entry.FullName.EndsWith('/')) continue;
            var relative = entry.FullName[prefix.Length..];
            if (relative.Split('/').Contains("..") || relative.Contains('\\') || Path.IsPathRooted(relative))
                throw new ToolchainException("LYR-CLI0024", $"{_pin.File} holds a name that leaves its folder: {entry.FullName}", "nothing was installed");
            if (LibrarySkipped.Any(skipped => relative.StartsWith(skipped, StringComparison.Ordinal) || relative.Contains("/" + skipped, StringComparison.Ordinal))) continue;
            var target = Path.Combine(to, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target);
            any = true;
        }
        if (!any || !File.Exists(Path.Combine(to, "site-packages", "lldb", "__init__.py")))
            throw new ToolchainException("LYR-CLI0024", $"{_pin.File} holds no {prefix}site-packages/lldb", "nothing was installed");
    }

    /// <summary>The entry <paramref name="name"/> written to <paramref name="to"/>, a fixed path of ours.</summary>
    private void Take(ZipArchive zip, string name, string to)
    {
        var entry = zip.GetEntry(name) ?? throw new ToolchainException("LYR-CLI0024", $"{_pin.File} holds no {name}", "nothing was installed");
        entry.ExtractToFile(to);
    }
}
