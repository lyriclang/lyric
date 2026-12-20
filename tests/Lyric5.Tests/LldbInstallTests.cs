using System.IO.Compression;
using System.Security.Cryptography;
using Lyric5.Build;
using Lyric5.Toolchain;
using static Lyric5.Tests.ToolchainFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>lyric toolchain install lldb</c> (Windows' debugger, spec 14): the pinned archive from a
/// server on this machine — never the real one —: eight files and three licence texts kept, in a folder
/// of the lldb's version under the home; an archive that is not the pinned bytes, or lacks a file,
/// refused with nothing left; a folder that is there never fetched again.
/// </summary>
[Collection(nameof(LoopbackMirror))]
public class LldbInstallTests
{
    private const string Package = "llvm-mingw-test-ucrt-x86_64";

    private static byte[] Archive(string? without = null)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string text)
            {
                if (name == without) return;
                using var entry = new StreamWriter(zip.CreateEntry($"{Package}/{name}").Open());
                entry.Write(text);
            }
            foreach (var member in LldbPin.Members) Add($"bin/{member}", $"the bytes of {member}");
            Add("bin/lldb.exe", "not kept");
            Add("python/lib/python3.14/os.py", "the library");
            Add("python/lib/python3.14/site-packages/lldb/__init__.py", "the lldb module");
            Add("python/lib/python3.14/test/test_os.py", "not kept");
            Add("python/lib/python3.14/json/tool/x.py", "kept");
            Add("python/include/python3.14/Python.h", "not kept");
            Add("LICENSE.TXT", "LLVM licence");
            Add("python/LICENSE.txt", "PSF licence");
            Add("x86_64-w64-mingw32/share/mingw32/COPYING.winpthreads.txt", "winpthreads licence");
        }
        return bytes.ToArray();
    }

    private static LldbPin PinOf(byte[] archive, string address) =>
        new("9.9.9", Package, $"{Package}.zip", archive.Length, Convert.ToHexStringLower(SHA256.HashData(archive)), address);

    private static ToolchainHome FreshHome() => new(TestDirectories.Fresh("lyric5-lldb-home-"));

    private static LldbFetch Fetch(LldbPin pin, MirrorServer server) => new(pin, server.Address, "lyric/test", progress: null);

    [Fact]
    public void Install_keeps_the_eight_files_and_the_licences_under_the_lldb_version_and_fetches_once()
    {
        var archive = Archive();
        using var server = new MirrorServer(TestDirectories.Fresh("lyric5-lldb-mirror-"));
        server.Served[$"/{Package}.zip"] = archive;
        var pin = PinOf(archive, server.Address);
        var home = FreshHome();

        Assert.True(Fetch(pin, server).Install(home));
        var dir = LyricHome.LldbDirectory(home.Root, "9.9.9");
        Assert.Equal(Path.Combine(home.Root, "lldb", "9.9.9"), dir);
        Assert.True(home.IsLldbInstalled("9.9.9"));
        foreach (var member in LldbPin.Members) Assert.Equal($"the bytes of {member}", File.ReadAllText(Path.Combine(dir, "bin", member)));
        Assert.False(File.Exists(Path.Combine(dir, "bin", "lldb.exe")), "a file lldb-dap does not need was kept");
        Assert.Equal("LLVM licence", File.ReadAllText(Path.Combine(dir, "licenses", "LLVM-LICENSE.TXT")));
        Assert.Equal("PSF licence", File.ReadAllText(Path.Combine(dir, "licenses", "Python-LICENSE.txt")));
        Assert.Equal("winpthreads licence", File.ReadAllText(Path.Combine(dir, "licenses", "winpthreads-COPYING.txt")));
        Assert.Equal("the library", File.ReadAllText(Path.Combine(dir, "python", "lib", "python3.14", "os.py")));
        Assert.Equal("the lldb module", File.ReadAllText(Path.Combine(dir, "python", "lib", "python3.14", "site-packages", "lldb", "__init__.py")));
        Assert.True(File.Exists(Path.Combine(dir, "python", "lib", "python3.14", "json", "tool", "x.py")));
        Assert.False(File.Exists(Path.Combine(dir, "python", "lib", "python3.14", "test", "test_os.py")), "a test of Python was kept");
        Assert.False(Directory.Exists(Path.Combine(dir, "python", "include")), "Python's headers were kept");
        Assert.Contains(pin.Sha256, File.ReadAllText(Path.Combine(dir, "source.json")));
        Assert.Empty(Directory.GetDirectories(home.Toolchains));

        // there already: said, nothing fetched
        var asked = server.Asked.Count;
        Assert.False(Fetch(pin, server).Install(home));
        Assert.Equal(asked, server.Asked.Count);
    }

    [Fact]
    public void An_archive_that_is_not_the_pinned_bytes_is_refused_and_nothing_is_left()
    {
        var archive = Archive();
        using var server = new MirrorServer(TestDirectories.Fresh("lyric5-lldb-mirror-"));
        server.Served[$"/{Package}.zip"] = [.. archive.Take(archive.Length - 1), (byte)(archive[^1] ^ 1)];
        var home = FreshHome();

        var refused = Assert.Throws<ToolchainException>(() => Fetch(PinOf(archive, server.Address), server).Install(home));
        Assert.Equal("LYR-CLI0024", refused.Code);
        Assert.False(Directory.Exists(LyricHome.LldbDirectory(home.Root, "9.9.9")));
        Assert.Empty(Directory.GetDirectories(home.Toolchains));
    }

    [Fact]
    public void An_archive_without_one_of_the_files_is_refused_and_nothing_is_left()
    {
        var archive = Archive(without: "bin/libunwind.dll");
        using var server = new MirrorServer(TestDirectories.Fresh("lyric5-lldb-mirror-"));
        server.Served[$"/{Package}.zip"] = archive;
        var home = FreshHome();

        var refused = Assert.Throws<ToolchainException>(() => Fetch(PinOf(archive, server.Address), server).Install(home));
        Assert.Equal("LYR-CLI0024", refused.Code);
        Assert.Contains("libunwind.dll", refused.Message);
        Assert.False(Directory.Exists(LyricHome.LldbDirectory(home.Root, "9.9.9")));
        Assert.Empty(Directory.GetDirectories(home.Toolchains));
    }

    [Fact]
    public void An_archive_without_the_lldb_python_module_is_refused_and_nothing_is_left()
    {
        var archive = Archive(without: "python/lib/python3.14/site-packages/lldb/__init__.py");
        using var server = new MirrorServer(TestDirectories.Fresh("lyric5-lldb-mirror-"));
        server.Served[$"/{Package}.zip"] = archive;
        var home = FreshHome();

        var refused = Assert.Throws<ToolchainException>(() => Fetch(PinOf(archive, server.Address), server).Install(home));
        Assert.Equal("LYR-CLI0024", refused.Code);
        Assert.False(Directory.Exists(LyricHome.LldbDirectory(home.Root, "9.9.9")));
    }

    [Fact]
    public void A_server_that_does_not_have_the_archive_is_unreachable_not_refused()
    {
        var archive = Archive();
        using var server = new MirrorServer(TestDirectories.Fresh("lyric5-lldb-mirror-"));
        var home = FreshHome();
        var failed = Assert.Throws<ToolchainException>(() => Fetch(PinOf(archive, server.Address), server).Install(home));
        Assert.Equal("LYR-CLI0023", failed.Code);
        Assert.False(home.IsLldbInstalled("9.9.9"));
    }

    [Fact]
    public void The_pin_the_binary_carries_names_a_version_an_archive_a_size_and_a_hash()
    {
        var pin = LldbPin.Current;
        Assert.Matches(@"^\d+\.\d+\.\d+$", pin.Version);
        Assert.EndsWith(".zip", pin.File);
        Assert.True(pin.Size > 1_000_000);
        Assert.Matches("^[0-9a-f]{64}$", pin.Sha256);
        Assert.StartsWith("https://", pin.Url);
        Assert.Equal(8, LldbPin.Members.Length);
        Assert.Null(LyricHome.InstalledLldbDap(TestDirectories.Fresh("lyric5-lldb-none-")));
    }
}
