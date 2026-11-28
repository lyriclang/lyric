using System.Text.Json;
using Lyric.Lsp;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Tests.Lsp;

public sealed class LocalImportLspTests
{
    private static string BufferPath(string name) =>
        Path.Combine(AppContext.BaseDirectory, $"local_import_{name}.lyr");

    [Fact]
    public void ForbidImport_appears_in_module_attribute_completions()
    {
        const string src = "@$\nmodule;\nfn main(): void { }\n";
        var off = src.IndexOf('$');
        var path = BufferPath("mod_attr");
        var items = CompletionProvider.At(path, src.Remove(off, 1), off, Single.Options(path));
        Assert.NotNull(items);
        Assert.Contains(items, i => i.Label == "ForbidImport");

        const string fnSrc = "@$\nfn main(): void { }\n";
        var fnOff = fnSrc.IndexOf('$');
        var fnPath = BufferPath("fn_attr");
        var fnItems = CompletionProvider.At(fnPath, fnSrc.Remove(fnOff, 1), fnOff, Single.Options(fnPath));
        Assert.NotNull(fnItems);
        Assert.DoesNotContain(fnItems, i => i.Label == "ForbidImport");
    }

    [Fact]
    public void Completion_hover_definition_references_and_semantic_tokens_work_inside_local_import_block()
    {
        // Scope completion inside vs outside block
        const string compSrc = """
            fn f(): void {
                {
                    import std.math { abs };
                    let _ = a$
                }
            }
            """;
        var compOff = compSrc.IndexOf('$');
        var compPath = BufferPath("scope_in");
        var inItems = CompletionProvider.At(compPath, compSrc.Remove(compOff, 1), compOff, Single.Options(compPath));
        Assert.NotNull(inItems);
        Assert.Contains(inItems, i => i.Label == "abs");

        const string outsideSrc = """
            fn f(): void {
                {
                    import std.math { abs };
                    let _ = abs(-1);
                }
                let _ = a$
            }
            """;
        var outOff = outsideSrc.IndexOf('$');
        var outPath = BufferPath("scope_out");
        var outItems = CompletionProvider.At(outPath, outsideSrc.Remove(outOff, 1), outOff, Single.Options(outPath));
        Assert.NotNull(outItems);
        Assert.DoesNotContain(outItems, i => i.Label == "abs" && i.Detail != "auto-import from std.math");

        // Hover, Definition, References, SemanticTokens on local import & usage
        const string navSrc = """
            fn main(): int {
                import std.math { abs };
                return abs(-3);
            }
            """;
        var navPath = BufferPath("nav");
        var res = Single.Check(navPath, navSrc);
        Assert.NotNull(res.Model);
        var file = DiagnosticMapper.FindFile(res.Sources, navPath);
        Assert.True(file.IsValid);

        var importAbsOffset = navSrc.IndexOf("abs", StringComparison.Ordinal);
        var callAbsOffset = navSrc.IndexOf("abs(-3)", StringComparison.Ordinal);

        var hoverImport = HoverProvider.At(res.Model!, res.Model!.Entry, file, importAbsOffset);
        Assert.NotNull(hoverImport);
        Assert.Contains("abs", hoverImport.Markdown);

        var hoverCall = HoverProvider.At(res.Model!, res.Model!.Entry, file, callAbsOffset);
        Assert.NotNull(hoverCall);
        Assert.Contains("abs", hoverCall.Markdown);

        var defCall = DefinitionProvider.At(res.Model!, res.Model!.Entry, file, callAbsOffset);
        Assert.NotNull(defCall);

        var refs = ReferenceProvider.At(res.Model!, res.Model!.Entry, file, callAbsOffset, includeDeclaration: false);
        Assert.NotNull(refs);
        Assert.Contains(refs, r => r.File == file && r.Span.Start == callAbsOffset);

        var tokens = SemanticTokensProvider.Of(res.Model!, res.Model!.Entry, file, res.Sources);
        Assert.True(tokens.Count >= 5);
    }

    [Fact]
    public async Task OrganizeImports_leaves_local_block_imports_untouched_and_removeUnused_cleans_unused_local_imports()
    {
        const string program = """
            import std.io { println };
            import std.fs;

            fn main(): void {
                import std.math { abs };
                println("ok");
            }
            """;
        var uri = DocumentUri.FromFilePath(BufferPath("actions"));
        await using var harness = new ServerHarness(new LspServerOptions { Debounce = TimeSpan.Zero, Version = "5.0.0" });
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, JsonSerializer.Serialize(new
        {
            textDocument = new { uri, languageId = "lyric", version = 1, text = program },
        }));
        _ = await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);

        var organizeId = await harness.RequestAsync(LspMethods.CodeAction, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            range = new { start = new { line = 0, character = 0 }, end = new { line = 10, character = 0 } },
            context = new { diagnostics = Array.Empty<object>(), only = new[] { "source.organizeImports" } },
        }));
        var organizeActions = (await harness.ReceiveResponseAsync(organizeId)).GetProperty("result").EnumerateArray().ToArray();
        var organize = Assert.Single(organizeActions);
        var organizeEdits = organize.GetProperty("edit").GetProperty("changes").EnumerateObject().Single().Value.EnumerateArray().ToArray();
        // OrganizeImports only covers lines 0..1 (top-level header), leaving local import inside main() untouched
        Assert.All(organizeEdits, e => Assert.True(e.GetProperty("range").GetProperty("end").GetProperty("line").GetInt32() <= 1));

        var removeId = await harness.RequestAsync(LspMethods.CodeAction, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            range = new { start = new { line = 0, character = 0 }, end = new { line = 10, character = 0 } },
            context = new { diagnostics = Array.Empty<object>(), only = new[] { "source.removeUnused" } },
        }));
        var removeActions = (await harness.ReceiveResponseAsync(removeId)).GetProperty("result").EnumerateArray().ToArray();
        var remove = Assert.Single(removeActions);
        var removeEdits = remove.GetProperty("edit").GetProperty("changes").EnumerateObject().Single().Value.EnumerateArray().ToArray();
        Assert.Contains(removeEdits, e => e.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32() == 4);
    }
}
