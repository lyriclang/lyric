using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// Memory read through another type than it was written with, built in the optimizing profile: the
/// language lets <c>Ptr.cast</c> do it, so the optimizer may not treat the two types as disjoint
/// (the C compiler runs without type-based alias analysis). Through <c>Main</c>, so in the console
/// collection.
/// </summary>
[Collection("console")]
public class AliasingRunTests
{
    [Fact]
    public void A_cast_pointer_sees_what_another_type_wrote_in_the_release_profile()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import std.ffi { Ptr, alloc, free };

            fn twoHalves(p: Ptr<uint32>, q: Ptr<uint16>, v: uint16): uint32 {
                unsafe {
                    p.write(0);
                    q.write(v);
                    q.offset(1).write(v);
                    return p.read();
                }
            }

            fn sumOfWords(p: Ptr<int32>, q: Ptr<float32>, n: int): int {
                var sum = 0;
                unsafe {
                    var i = 0;
                    while (i < n) {
                        p.write(i as int32);
                        q.write(2.0);
                        sum = sum + (p.read() as int);
                        i = i + 1;
                    }
                }
                return sum;
            }

            fn main(): void {
                unsafe {
                    let m = alloc<int32>(4);
                    println(f"{twoHalves(m.cast<uint32>(), m.cast<uint16>(), 258)}");
                    println(f"{sumOfWords(m, m.cast<float32>(), 10)}");
                    free(m);
                }
            }
            """));
        var (exit, _, error) = Run("build", "-C", dir, "--profile", "release");
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var exe = Path.Combine(dir, "out", "release", host.Triple, "app" + host.ExecutableSuffix);
        Assert.True(File.Exists(exe), $"no binary {exe}");
        var ran = Lyric5.Toolchain.ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        // 258 is 0x0102: two halves make 0x01020102; every pass stores 2.0f, whose bits are 0x40000000
        Assert.Equal("16908546\n10737418240\n", ran.Stdout.Replace("\r\n", "\n"));
    }
}
