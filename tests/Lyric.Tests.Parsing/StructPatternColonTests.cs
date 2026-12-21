using Lyric.Core;
using Lyric.Parsing;

namespace Lyric.Tests.Parsing;

/// <summary>
/// A struct pattern with a ':' where a field takes its pattern with '=': one error at the colon,
/// with the edit, and the rest of the match read as it is written.
/// </summary>
public class StructPatternColonTests
{
    private static IReadOnlyList<Diagnostic> Parse(string source)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", source);
        var de = new DiagnosticEngine(sm);
        new Parser(sm, id, de).ParseModule();
        return de.Diagnostics;
    }

    [Theory]
    [InlineData("match (e) { .A { x: _ } => {}, .B => {} }")]
    [InlineData("match (e) { .A { x: 1 | 2 } => {}, .B => {} }")]
    [InlineData("match (e) { .A { x: _, y = _ } => {}, .B => {} }")]
    [InlineData("match (e) { A { x: _ } => {}, .B => {} }")]
    public void A_colon_in_a_struct_pattern_is_one_error(string match)
    {
        var diagnostics = Parse($"enum E {{ A {{ x: int, y: int }}, B }}\nfn main(e: E): void {{\n    {match}\n}}\n");
        var error = Assert.Single(diagnostics, d => d.Severity == Severity.Error);
        Assert.Equal("LYR-PAR0037", error.Code);
        Assert.Contains("struct pattern", error.Message);
        Assert.Contains(error.Notes ?? [], n => n.Fix is { } fix && fix.Text.Contains('='));
    }

    [Fact]
    public void A_field_pattern_with_an_equals_sign_is_clean()
    {
        Assert.Empty(Parse("enum E { A { x: int }, B }\nfn main(e: E): void {\n    match (e) { .A { x = _ } => {}, .B => {} }\n}\n"));
    }
}
