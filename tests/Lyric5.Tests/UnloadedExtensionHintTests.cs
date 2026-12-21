using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A method a block adds is visible where the block's module is imported. Where that module is
/// loaded nowhere in the program, the report of the missing member names it all the same — a module
/// of the standard library, or one of the package's own files nothing imports — with the import.
/// Through <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class UnloadedExtensionHintTests
{
    private static string Check(string main, params (string Path, string Text)[] more)
    {
        var dir = Package([("lyric.toml", AppManifest), ("src/main.lyr", main), .. more]);
        var (exit, _, error) = Run("check", "-C", dir);
        return exit == 0 ? "" : error;
    }

    [Fact]
    public void A_module_of_the_standard_library_is_named()
    {
        var error = Check("fn main(): void {\n    let xs: int[] = [1, 2, 3];\n    let _ = xs.asPtr();\n}\n");
        Assert.Contains("error[LYR-SEM0012]: 'int[]' has no member 'asPtr'", error);
        Assert.Contains("'asPtr' is added by a block in module 'std.ffi', which no module of this program loads — write 'import std.ffi;'", error);
    }

    [Fact]
    public void A_file_of_the_package_that_nothing_imports_is_named()
    {
        var error = Check(
            "import app.input { Input };\nfn main(): void {\n    let i = Input { n = 4 };\n    let _ = i.doubled();\n}\n",
            ("src/input.lyr", "pub struct Input { pub n: int }\n"),
            ("src/more.lyr", "import app.input { Input };\nextend Input {\n    pub fn doubled(): int { return this.n * 2; }\n}\n"));
        Assert.Contains("error[LYR-SEM0012]: 'Input' has no member 'doubled'", error);
        Assert.Contains("'doubled' is added by a block in module 'app.more', which no module of this program loads — write 'import app.more;'", error);
    }

    [Fact]
    public void A_member_no_module_adds_keeps_its_message()
    {
        var error = Check("fn main(): void {\n    let xs: int[] = [1, 2, 3];\n    let _ = xs.nothingLikeIt();\n}\n");
        Assert.Contains("error[LYR-SEM0012]: 'int[]' has no member 'nothingLikeIt'", error);
        Assert.DoesNotContain("is added by a block", error);
    }

    [Fact]
    public void The_import_makes_the_call_check()
    {
        Assert.Equal("", Check("import std.ffi;\nfn main(): void {\n    let xs: int[] = [1, 2, 3];\n    let _ = xs.asPtr();\n}\n"));
    }
}
