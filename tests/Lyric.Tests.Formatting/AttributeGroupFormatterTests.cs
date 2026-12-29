using Lyric.Core;
using Lyric.Formatting;

namespace Lyric.Tests.Formatting;

/// <summary>A comment above an attribute group stands above it after every run of the formatter:
/// the declaration begins at the <c>@[</c>, not at the group's first name.</summary>
public class AttributeGroupFormatterTests
{
    private const string Long = "Tooltip { text = \"Metres per second, before anything slows the player down or speeds it up\" }";

    private static string Format(string source)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var formatted = Formatter.Format(sm, sm.AddVirtual("<test>", source), de);
        Assert.False(de.HasErrors, "the test source did not parse");
        return formatted!;
    }

    private static void FormatsOnce(string source)
    {
        var once = Format(source);
        Assert.Equal(once, Format(once));
    }

    [Fact]
    public void Two_attributes_under_a_doc_comment_are_grouped_and_stay_under_it()
    {
        var once = Format($$"""
            pub class Player {
                /// How fast the player walks, in metres per second.
                @Range { min = 0.0, max = 100.0 }
                @{{Long}}
                pub var speed: float64 = 4.0,
            }

            """);
        Assert.Contains("    /// How fast the player walks, in metres per second.\n    @[\n", once);
        Assert.Equal(once, Format(once));
    }

    [Theory]
    [InlineData("/// doc\n@[\n    A,\n    {0},\n]\npub struct S {{ x: int }}\n")]
    [InlineData("/// doc\n@[\n    A,\n    {0},\n]\npub fn f(): void {{ }}\n")]
    [InlineData("// note\n@[\n    A,\n    {0},\n]\npub class C {{ x: int }}\n")]
    [InlineData("pub struct S {{\n    /// doc\n    @[\n        A,\n        {0},\n    ]\n    x: int,\n}}\n")]
    [InlineData("pub struct S {{\n    y: int,\n\n    /// doc\n    @[\n        A,\n        {0},\n    ]\n    pub fn f(): void {{ }}\n}}\n")]
    [InlineData("pub enum E {{\n    /// doc\n    @[\n        A,\n        {0},\n    ]\n    One,\n}}\n")]
    [InlineData("pub interface I {{\n    /// doc\n    @[\n        A,\n        {0},\n    ]\n    fn f(): void;\n}}\n")]
    [InlineData("/// doc\n@[\n    A,\n    {0},\n]\npub let value: int = 1;\n")]
    [InlineData("/// doc\n@[\n    A,\n    {0},\n]\npub type Meters = int;\n")]
    [InlineData("// about\n@[\n    A,\n    {0},\n]\nmodule;\n\nfn main(): void {{ }}\n")]
    public void A_comment_above_a_group_over_lines_stays_above_it(string shape)
    {
        var once = Format(string.Format(shape, Long));
        Assert.Matches(@"(///|//) (doc|note|about)\n *@\[\n", once);
        Assert.Equal(once, Format(once));
    }

    [Theory]
    [InlineData("@[\n    A,\n    // why\n    B,\n]\npub fn f(): void {{ }}\n")]
    [InlineData("@[A, B]\n// why\npub fn f(): void {{ }}\n")]
    [InlineData("pub struct S {{\n    @[A, B]\n    /// doc\n    x: int,\n}}\n")]
    public void A_comment_in_or_under_a_group_settles_at_once(string shape) => FormatsOnce(string.Format(shape));
}
