using System.Text.Json;
using Lyric.Lsp;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Tests.Lsp;

/// <summary>
/// Edits are computed on the text the client holds NOW. A change that arrives between an analysis
/// and a request moves every range the analysis knows, and a syntax error keeps an older snapshot
/// alive; an edit built from either lands somewhere other than where the user's cursor is.
/// </summary>
public sealed class StaleTextEditTests
{
    /// <summary>Long enough that a change sent right before a request has not been analysed when the
    /// request arrives, short enough that the tests that do wait for the analysis stay quick.</summary>
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(1500);

    private static string BufferPath([System.Runtime.CompilerServices.CallerMemberName] string name = "") =>
        Path.Combine(AppContext.BaseDirectory, $"stale_{name.ToLowerInvariant()}.lyr");

    private static string DidOpen(string uri, string text) =>
        JsonSerializer.Serialize(new { textDocument = new { uri, languageId = "lyric", version = 1, text } });

    private static string DidChange(string uri, int version, string text) =>
        JsonSerializer.Serialize(new
        {
            textDocument = new { uri, version },
            contentChanges = new[] { new { text } },
        });

    private static async Task WaitForVersionAsync(ServerHarness harness, int version)
    {
        while (true)
        {
            var published = (await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics)).GetProperty("params");
            if (published.TryGetProperty("version", out var v) && v.GetInt32() == version) return;
        }
    }

    private static string Apply(string text, IEnumerable<JsonElement> edits)
    {
        var ordered = edits
            .Select(edit => (
                Start: TextOffsets.ToOffset(text, ReadPosition(edit.GetProperty("range").GetProperty("start"))),
                End: TextOffsets.ToOffset(text, ReadPosition(edit.GetProperty("range").GetProperty("end"))),
                New: edit.GetProperty("newText").GetString()!))
            .OrderByDescending(edit => edit.Start);

        foreach (var (start, end, replacement) in ordered)
            text = text[..start] + replacement + text[end..];
        return text;
    }

    private static Position ReadPosition(JsonElement position) => new()
    {
        Line = position.GetProperty("line").GetInt32(),
        Character = position.GetProperty("character").GetInt32(),
    };

    private static IEnumerable<JsonElement> EditsOf(JsonElement action, string uri) =>
        action.GetProperty("edit").GetProperty("changes").GetProperty(uri).EnumerateArray();

    private static async Task<JsonElement> CodeActionsAsync(ServerHarness harness, string uri, string[]? only = null)
    {
        var id = await harness.RequestAsync(LspMethods.CodeAction, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            range = new { start = new { line = 0, character = 0 }, end = new { line = 99, character = 0 } },
            context = only is null
                ? (object)new { diagnostics = Array.Empty<object>() }
                : new { diagnostics = Array.Empty<object>(), only },
        }));
        return (await harness.ReceiveResponseAsync(id)).GetProperty("result");
    }

    [Fact]
    public async Task A_quick_fix_asked_right_after_a_change_edits_where_the_finding_is_now()
    {
        var uri = DocumentUri.FromFilePath(BufferPath());
        const string before = "fn main(): int {\n    var x = 1;\n    return x;\n}\n";
        const string after = "// one\n// two\n// three\n" + before;

        await using var harness = new ServerHarness(new LspServerOptions { Debounce = Debounce, Version = "5.0.0" });
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, before));
        await WaitForVersionAsync(harness, 1);

        // The change is not analysed yet when the request arrives.
        await harness.NotifyAsync(LspMethods.DidChange, DidChange(uri, 2, after));
        var actions = (await CodeActionsAsync(harness, uri)).EnumerateArray().ToArray();

        foreach (var action in actions.Where(a => a.GetProperty("title").GetString() == "write 'let'"))
        {
            var edit = Assert.Single(EditsOf(action, uri));
            var applied = Apply(after, [edit]);
            Assert.Equal(after.Replace("var x", "let x"), applied);
        }
    }

    [Fact]
    public async Task Organize_imports_after_a_syntax_error_and_a_shift_covers_the_imports_of_the_current_text()
    {
        var uri = DocumentUri.FromFilePath(BufferPath());
        const string imports = "import std.io { println };\nimport std.collections { Map };\n";
        const string before = imports + "fn helper(): int { return 1; }\nfn main(): int {\n    println(\"ok\");\n    return 0;\n}\n";
        const string after = "// header\n\n" + imports + "fn helper(: int { return 1; }\nfn main(): int {\n    println(\"ok\");\n    return 0;\n}\n";

        await using var harness = new ServerHarness(new LspServerOptions { Debounce = TimeSpan.Zero, Version = "5.0.0" });
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, before));
        await WaitForVersionAsync(harness, 1);
        await harness.NotifyAsync(LspMethods.DidChange, DidChange(uri, 2, after));
        await WaitForVersionAsync(harness, 2);

        var actions = (await CodeActionsAsync(harness, uri, ["source.organizeImports"])).EnumerateArray().ToArray();
        var organize = Assert.Single(actions);
        var applied = Apply(after, EditsOf(organize, uri));
        Assert.StartsWith("// header\n\nimport std.collections { Map };\nimport std.io { println };\nfn helper(: int", applied);
    }

    [Fact]
    public async Task Rename_asked_right_after_a_shifting_change_renames_the_symbol_of_the_current_text()
    {
        var uri = DocumentUri.FromFilePath(BufferPath());
        const string before = "fn value(): int { return 1; }\nfn main(): int { return value(); }\n";
        const string after = "// one\n" + before;

        await using var harness = new ServerHarness(new LspServerOptions { Debounce = Debounce });
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, before));
        await WaitForVersionAsync(harness, 1);
        await harness.NotifyAsync(LspMethods.DidChange, DidChange(uri, 2, after));

        var id = await harness.RequestAsync(LspMethods.Rename, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            position = new { line = 1, character = 4 },
            newName = "amount",
        }));
        var response = await harness.ReceiveResponseAsync(id);

        if (response.TryGetProperty("error", out var error))
        {
            Assert.Equal(JsonRpcErrorCodes.ContentModified, error.GetProperty("code").GetInt32());
            return;
        }
        var edits = response.GetProperty("result").GetProperty("changes").GetProperty(uri).EnumerateArray();
        Assert.Equal(after.Replace("value", "amount"), Apply(after, edits));
    }

    [Fact]
    public async Task PrepareRename_asked_right_after_a_shifting_change_names_the_range_of_the_current_text()
    {
        var uri = DocumentUri.FromFilePath(BufferPath());
        const string before = "fn value(): int { return 1; }\nfn main(): int { return value(); }\n";
        const string after = "// one\n" + before;

        await using var harness = new ServerHarness(new LspServerOptions { Debounce = Debounce });
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, before));
        await WaitForVersionAsync(harness, 1);
        await harness.NotifyAsync(LspMethods.DidChange, DidChange(uri, 2, after));

        var id = await harness.RequestAsync(LspMethods.PrepareRename, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            position = new { line = 1, character = 4 },
        }));
        var response = await harness.ReceiveResponseAsync(id);

        if (response.TryGetProperty("error", out var error))
        {
            Assert.Equal(JsonRpcErrorCodes.ContentModified, error.GetProperty("code").GetInt32());
            return;
        }
        var result = response.GetProperty("result");
        Assert.Equal("value", result.GetProperty("placeholder").GetString());
        Assert.Equal(1, result.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
    }

    [Fact]
    public async Task Rename_while_the_text_has_a_syntax_error_is_refused_with_that_reason()
    {
        var uri = DocumentUri.FromFilePath(BufferPath());
        const string before = "fn value(): int { return 1; }\nfn helper(): int { return 2; }\nfn main(): int { return value(); }\n";
        const string after = "// one\nfn value(): int { return 1; }\nfn helper(: int { return 2; }\nfn main(): int { return value(); }\n";

        await using var harness = new ServerHarness(new LspServerOptions { Debounce = TimeSpan.Zero });
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, before));
        await WaitForVersionAsync(harness, 1);
        await harness.NotifyAsync(LspMethods.DidChange, DidChange(uri, 2, after));
        await WaitForVersionAsync(harness, 2);

        var id = await harness.RequestAsync(LspMethods.Rename, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            position = new { line = 1, character = 4 },
            newName = "amount",
        }));
        var response = await harness.ReceiveResponseAsync(id);

        Assert.True(response.TryGetProperty("error", out var error), response.ToString());
        Assert.Equal(JsonRpcErrorCodes.RequestFailed, error.GetProperty("code").GetInt32());
        Assert.Equal("the file does not parse; rename needs a file without syntax errors", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task PrepareRename_while_the_text_has_a_syntax_error_is_refused_with_that_reason()
    {
        var uri = DocumentUri.FromFilePath(BufferPath());
        const string before = "fn value(): int { return 1; }\nfn helper(): int { return 2; }\nfn main(): int { return value(); }\n";
        const string after = "// one\nfn value(): int { return 1; }\nfn helper(: int { return 2; }\nfn main(): int { return value(); }\n";

        await using var harness = new ServerHarness(new LspServerOptions { Debounce = TimeSpan.Zero });
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, before));
        await WaitForVersionAsync(harness, 1);
        await harness.NotifyAsync(LspMethods.DidChange, DidChange(uri, 2, after));
        await WaitForVersionAsync(harness, 2);

        var id = await harness.RequestAsync(LspMethods.PrepareRename, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            position = new { line = 1, character = 4 },
        }));
        var response = await harness.ReceiveResponseAsync(id);

        Assert.True(response.TryGetProperty("error", out var error), response.ToString());
        Assert.Equal(JsonRpcErrorCodes.RequestFailed, error.GetProperty("code").GetInt32());
        Assert.Equal("the file does not parse; rename needs a file without syntax errors", error.GetProperty("message").GetString());
    }
}
