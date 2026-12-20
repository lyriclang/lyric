using System.IO.Compression;
using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>std.compress</c> against a second implementation: a megabyte of image-like data — rows of
/// a filter byte and 1024 residuals, with symbols of every rarity (deep Huffman trees that need
/// their code lengths limited) and long repetitions — compressed here at every level and read by
/// .NET's <c>System.IO.Compression</c>, and compressed there and read here. The data is made by
/// <c>programs/synthimage.lyr</c>, a fixed generator; no file of anyone's is involved. What it
/// covers: the streams of the gzip tool (<c>programs/gzipfile.lyr</c>) over the whole stack,
/// writer and reader, levels 0 to 9, three data shapes. What it does not: other windows of data
/// sizes than this one, and zlib's own library (only .NET's, which is zlib underneath).
/// </summary>
[Collection("console")]
public class CompressOracleTests
{
    private static string ProgramText(string name, [System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "programs", name + ".lyr"));

    private static string Build(string program)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", ProgramText(program)));
        var (built, _, why) = Run("build", "-C", dir);
        Assert.True(built == 0, why);
        var host = Target.Host;
        return Path.Combine(dir, "out", "debug", host.Triple, "app" + host.ExecutableSuffix);
    }

    [Fact]
    public void Streams_of_image_like_data_are_read_by_dotnet_and_read_back_at_every_level()
    {
        var synth = Build("synthimage");
        var tool = Build("gzipfile");
        var work = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(tool))!, "oracle");
        Directory.CreateDirectory(work);
        var failures = new List<string>();
        foreach (var variant in new[] { 1, 2, 3 })
        {
            var plain = Path.Combine(work, $"plain{variant}.bin");
            var made = ProcessRunner.Run(synth, [variant.ToString(), plain], TimeSpan.FromMinutes(2));
            Assert.True(made.ExitCode == 0, made.Stderr);
            var bytes = File.ReadAllBytes(plain);
            Assert.Equal(1025 * 1024, bytes.Length);

            // ours, read by .NET
            foreach (var level in Enumerable.Range(0, 10))
            {
                var gz = Path.Combine(work, $"ours{variant}-{level}.gz");
                var packed = ProcessRunner.Run(tool, [$"-{level}", plain, gz], TimeSpan.FromMinutes(5));
                if (packed.ExitCode != 0) { failures.Add($"v{variant} level {level}: compress exit {packed.ExitCode}: {packed.Stderr}"); continue; }
                try
                {
                    using var unpacked = new MemoryStream();
                    using (var s = new GZipStream(File.OpenRead(gz), CompressionMode.Decompress)) s.CopyTo(unpacked);
                    if (!unpacked.ToArray().AsSpan().SequenceEqual(bytes))
                        failures.Add($"v{variant} level {level}: .NET reads other bytes");
                }
                catch (InvalidDataException e)
                {
                    failures.Add($"v{variant} level {level}: .NET refuses the stream ({e.Message})");
                }
            }

            // theirs, read by ours
            foreach (var level in new[] { CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.Optimal, CompressionLevel.SmallestSize })
            {
                var gz = Path.Combine(work, $"theirs{variant}-{level}.gz");
                using (var s = new GZipStream(File.Create(gz), level)) s.Write(bytes);
                var back = Path.Combine(work, $"back{variant}-{level}.bin");
                var unpacked = ProcessRunner.Run(tool, ["-d", gz, back], TimeSpan.FromMinutes(5));
                if (unpacked.ExitCode != 0) { failures.Add($"v{variant} .NET {level}: we refuse ({unpacked.Stderr})"); continue; }
                if (!File.ReadAllBytes(back).AsSpan().SequenceEqual(bytes))
                    failures.Add($"v{variant} .NET {level}: we read other bytes");
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
