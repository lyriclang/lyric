using Lyric.Compiler;
using Lyric.Core;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;
using Lyric.Parsing;

namespace Lyric.Tests.Lsp;

/// <summary>
/// Where a new import goes: after the last import, else after the module header, else after the
/// leading <c>//!</c> block, else at the top — for the quick fix and for completion's auto-import
/// alike, since both take the position from one function.
/// </summary>
public sealed class ImportPlacementTests
{
    private const string Body = "fn main(): void {\n    let m: ?Bucket<string, int> = null;\n}\n";

    private static string BufferPath([System.Runtime.CompilerServices.CallerMemberName] string name = "") =>
        Path.Combine(AppContext.BaseDirectory, $"place_{name.ToLowerInvariant()}.lyr");

    private static WorkspaceSymbolIndex IndexWithBucket()
    {
        var index = new WorkspaceSymbolIndex();
        var depPath = Path.Combine(AppContext.BaseDirectory, "place_dep.lyr");
        var dep = SourceCompiler.Check(
            ScriptSource.FromBuffer(depPath, "pub struct Bucket<K, V> { len: int }\n", "app.collections"), Single.Options(depPath));
        Assert.NotNull(dep.Model);
        index.UpdateCompilation(dep.Model!, dep.Sources);
        return index;
    }

    private static int QuickFixLine(string text, string path)
    {
        var uri = DocumentUri.FromFilePath(path);
        var res = Single.Check(path, text);
        Assert.NotNull(res.Model);
        var diags = res.Diagnostics.SortedSnapshot();
        Assert.Contains(diags, d => d.Code == "LYR-SEM0011");

        // The syntax of the buffer, as the server hands it over.
        var sources = new SourceManager();
        var engine = new DiagnosticEngine(sources);
        var file = sources.AddVirtual(path, text);
        var parsed = ParsedModule.Parse(sources, file, engine);
        var syntax = new AnalysisService.CachedSyntax(1, sources, file, parsed.Ast);

        var actions = CodeActionProvider.At(path, uri,
            new Lyric.Lsp.Protocol.Range { Start = new Position { Line = 0, Character = 0 }, End = new Position { Line = 99, Character = 0 } },
            res.Sources, diags, snapshot: null, "5.0.0", IndexWithBucket(), syntax: syntax);
        var import = Assert.Single(actions, a => a.Title == "Import 'Bucket' from app.collections");
        var edit = Assert.Single(import.Edit.Changes![uri]);
        Assert.Equal(0, edit.Range.Start.Character);
        Assert.Equal(edit.Range.Start, edit.Range.End);
        return edit.Range.Start.Line;
    }

    private static int CompletionLine(string textWithCursor, string path)
    {
        var offset = textWithCursor.IndexOf('$');
        var text = textWithCursor.Remove(offset, 1);
        var items = CompletionProvider.At(path, text, offset, Single.Options(path), index: IndexWithBucket());
        Assert.NotNull(items);
        var bucket = Assert.Single(items!, i => i.Label == "Bucket");
        var edit = Assert.Single(bucket.AdditionalTextEdits!);
        Assert.Equal("import app.collections { Bucket };\n", edit.NewText);
        return edit.Range.Start.Line;
    }

    private const string Completing = "fn main(): void {\n    let m = Buck$;\n}\n";

    [Fact]
    public void After_the_last_import()
    {
        var path = BufferPath();
        const string imports = "import std.io { println };\nimport std.fmt { format };\n";
        Assert.Equal(2, QuickFixLine(imports + Body, path));
        Assert.Equal(2, CompletionLine(imports + Completing, path));
    }

    [Fact]
    public void After_the_module_header_when_there_is_no_import()
    {
        var path = BufferPath();
        Assert.Equal(1, QuickFixLine("module;\n" + Body, path));
        Assert.Equal(1, CompletionLine("module;\n" + Completing, path));

        // Documentation above the header stays above it.
        Assert.Equal(2, QuickFixLine("//! docs\nmodule;\n" + Body, path));
        Assert.Equal(2, CompletionLine("//! docs\nmodule;\n" + Completing, path));
    }

    [Fact]
    public void After_the_leading_module_documentation_when_there_is_no_header()
    {
        var path = BufferPath();
        const string docs = "//! one\n//! two\n";
        Assert.Equal(2, QuickFixLine(docs + Body, path));
        Assert.Equal(2, CompletionLine(docs + Completing, path));
    }

    [Fact]
    public void At_the_top_when_nothing_leads_the_file()
    {
        var path = BufferPath();
        Assert.Equal(0, QuickFixLine(Body, path));
        Assert.Equal(0, CompletionLine(Completing, path));

        // A '//!' that is not at the top is not module documentation.
        Assert.Equal(0, QuickFixLine("// plain\n//! later\n" + Body, path));
    }
}
