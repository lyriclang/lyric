using Lyric.Lsp.Dap;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The place of a source file a PDB names by its package. Measured with lldb-dap on Windows: the
/// build writes <c>app/src/main.lyr</c> and the PDB says <c>C:\app\src\main.lyr</c>, a file that is
/// nowhere, so an editor shows no source where the program stops. The adapter writes the
/// package's place into the frames and breakpoints it passes on.
/// </summary>
public class DapSourcePathTests
{
    private static readonly IReadOnlyList<(string Name, string Place)> Places =
        [("app", @"C:\work\app"), ("geo", @"C:\work\libs\geo")];

    [Theory]
    [InlineData(@"C:\app\src\main.lyr", @"C:\work\app\src\main.lyr")]
    [InlineData(@"D:\geo\src\lib.lyr", @"C:\work\libs\geo\src\lib.lyr")]
    [InlineData("app/src/main.lyr", @"C:\work\app\src\main.lyr")]
    [InlineData("C:/app/src/util.lyr", @"C:\work\app\src\util.lyr")]
    [InlineData(@"C:\APP\src\main.lyr", @"C:\work\app\src\main.lyr")]
    public void A_name_the_build_wrote_is_the_file_in_its_package(string named, string expected) =>
        Assert.Equal(expected, DapAdapter.SourcePath(named, Places));

    [Theory]
    [InlineData(@"C:\lyric\runtime\src\init.c")]          // the runtime's: no package of this program
    [InlineData(@"C:\work\app\src\main.lyr")]             // a real path, whose first part is no package
    [InlineData("/app/src/main.lyr")]                     // an absolute path of a Unix machine is a real one
    [InlineData(@"C:\application\src\main.lyr")]          // a package's name is a whole part, not a prefix
    [InlineData(@"C:\app")]
    public void Any_other_path_is_left_as_lldb_gave_it(string named) =>
        Assert.Null(DapAdapter.SourcePath(named, Places));

    [Fact]
    public void A_place_with_slashes_keeps_them()
    {
        Assert.Equal("/home/me/app/src/main.lyr", DapAdapter.SourcePath("app/src/main.lyr", [("app", "/home/me/app/")]));
    }

    [Fact]
    public void The_longer_package_name_wins()
    {
        IReadOnlyList<(string, string)> nested = [("app", @"C:\a"), ("app/sub", @"C:\b")];
        Assert.Equal(@"C:\b\x.lyr", DapAdapter.SourcePath(@"C:\app\sub\x.lyr", nested));
    }
}
