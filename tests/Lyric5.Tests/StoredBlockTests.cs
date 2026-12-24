using System.IO.Compression;
using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>std.compress</c> over data that hardly compresses, so that blocks other than the first are
/// written stored: <c>programs/storedblocks.lyr</c> compresses sizes around the block and the
/// window bounds at every level and reads its own streams back, and .NET's
/// <c>DeflateStream</c> reads each of them as a second implementation.
/// </summary>
[Collection("console")]
public class StoredBlockTests
{
    private static string ProgramText(string name, [System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "programs", name + ".lyr"));

    [Fact]
    public void Stored_blocks_after_the_first_hold_the_bytes_their_symbols_stand_for()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", ProgramText("storedblocks")));
        var (built, _, why) = Run("build", "--profile", "release", "-C", dir);
        Assert.True(built == 0, why);
        var host = Target.Host;
        var program = Path.Combine(dir, "out", "release", host.Triple, "app" + host.ExecutableSuffix);
        var work = Path.Combine(dir, "streams");
        Directory.CreateDirectory(work);

        var ran = ProcessRunner.Run(program, [work], TimeSpan.FromMinutes(10));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        Assert.Equal("wrong: 0", ran.Stdout.Replace("\r\n", "\n").TrimEnd());

        var streams = Directory.GetFiles(work, "*.deflate");
        Assert.Equal(3 * 12 * 10, streams.Length);
        var failures = new List<string>();
        foreach (var stream in streams)
        {
            var name = Path.GetFileName(stream);
            var plain = File.ReadAllBytes(Path.Combine(work, name[..name.IndexOf('.')] + ".bin"));
            using var unpacked = new MemoryStream();
            using (var s = new DeflateStream(File.OpenRead(stream), CompressionMode.Decompress)) s.CopyTo(unpacked);
            if (!unpacked.ToArray().AsSpan().SequenceEqual(plain))
                failures.Add($"{name}: .NET reads other bytes");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
