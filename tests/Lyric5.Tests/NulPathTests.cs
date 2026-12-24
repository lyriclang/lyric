using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// The system reads a path to its first NUL byte: one with such a byte named another file than the
/// one a program had looked at. Every function of std.fs that takes a path refuses it.
/// </summary>
[Collection("console")]
public class NulPathTests
{
    [Fact]
    public void A_path_with_a_NUL_byte_is_refused_before_it_reaches_the_system()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println, IoError, IoErrorKind };
            import std.fs;
            import std.path { join };

            fn asked(what: string, call: fn() -> void throws IoError): void {
                try {
                    call();
                    println(f"{what}: went through");
                } catch (e: IoError) {
                    println(f"{what}: {if (e.kind == IoErrorKind.InvalidInput) "invalid input" else "another failure"}");
                }
            }

            fn main(): void throws Error {
                let dir = try fs.tempDir();
                let real = join(dir, "made.txt");
                let cut = real + "\0.png";
                let other = join(dir, "other");
                asked("writeText", () => try fs.writeText(cut, "x"));
                asked("writeBytes", () => try fs.writeBytes(cut, [1u8]));
                asked("appendText", () => try fs.appendText(cut, "x"));
                asked("File.create", () => { using let _ = try fs.File.create(cut); });
                println(f"made: {fs.exists(real)}");
                try fs.writeText(real, "kept");
                println(f"exists: {fs.exists(cut)}");
                asked("File.open", () => { using let _ = try fs.File.open(cut); });
                asked("readText", () => { let _ = try fs.readText(cut); });
                asked("readBytes", () => { let _ = try fs.readBytes(cut); });
                asked("lines", () => { let _ = try fs.lines(cut); });
                asked("metadata", () => { let _ = try fs.metadata(cut); });
                asked("createDir", () => try fs.createDir(cut));
                asked("createDirAll", () => try fs.createDirAll(cut));
                asked("remove", () => try fs.remove(cut));
                asked("removeDir", () => try fs.removeDir(dir + "\0x"));
                asked("removeAll", () => try fs.removeAll(cut));
                asked("rename from", () => try fs.rename(cut, other));
                asked("rename to", () => try fs.rename(real, other + "\0x"));
                asked("copy from", () => { let _ = try fs.copy(cut, other); });
                asked("copy to", () => { let _ = try fs.copy(real, other + "\0x"); });
                asked("readDir", () => { let _ = try fs.readDir(dir + "\0x"); });
                asked("walk", () => { let _ = try fs.walk(dir + "\0x"); });
                asked("canonicalize", () => { let _ = try fs.canonicalize(cut); });
                asked("absolute", () => { let _ = try fs.absolute(cut); });
                println(f"{try fs.readText(real)} {fs.exists(other)}");
                try fs.removeAll(dir);
            }

            """));
        string[] refused =
        [
            "File.open", "readText", "readBytes", "lines", "metadata", "createDir", "createDirAll", "remove", "removeDir",
            "removeAll", "rename from", "rename to", "copy from", "copy to", "readDir", "walk", "canonicalize", "absolute",
        ];
        var expected = string.Concat(new[] { "writeText", "writeBytes", "appendText", "File.create" }.Select(w => $"{w}: invalid input\n"))
                       + "made: false\nexists: false\n" + string.Concat(refused.Select(w => $"{w}: invalid input\n")) + "kept false\n";
        Assert.Equal(expected, BuildAndRun(root, "app", "build", "-C", root));
    }
}
