using System.Text.Json;
using Lyric.Lsp;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The edit of an answer is versioned where the client reads versions — <c>documentChanges</c> —
/// and a plain <c>changes</c> map where it does not.
/// </summary>
public sealed class VersionedEditTests : IDisposable
{
    private const string WithDocumentChanges = """{"workspace":{"workspaceEdit":{"documentChanges":true}}}""";

    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "lyric-lsp-versioned-" + Guid.NewGuid().ToString("N")[..8]);

    public VersionedEditTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        File.WriteAllText(Path.Combine(_dir, "lyric.toml"), "[package]\nname = \"app\"\nversion = \"0.1.0\"\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private static string DidOpen(string uri, string text, int version) =>
        JsonSerializer.Serialize(new { textDocument = new { uri, languageId = "lyric", version, text } });

    private static async Task WaitForDiagnostics(ServerHarness harness, string uri)
    {
        while (true)
        {
            var published = await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);
            if (published.GetProperty("params").GetProperty("uri").GetString() == uri) return;
        }
    }

    private static async Task<JsonElement> QuickFixEditAsync(string? capabilities, string name)
    {
        var uri = DocumentUri.FromFilePath(Path.Combine(AppContext.BaseDirectory, $"versioned_{name}.lyr"));
        await using var harness = new ServerHarness(new LspServerOptions { Debounce = TimeSpan.Zero, Version = "5.0.0" });
        await harness.InitializeAsync(capabilities);
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, "fn main(): int {\n    var x = 1;\n    return x;\n}\n", 7));
        await WaitForDiagnostics(harness, uri);

        var id = await harness.RequestAsync(LspMethods.CodeAction, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            range = new { start = new { line = 0, character = 0 }, end = new { line = 99, character = 0 } },
            context = new { diagnostics = Array.Empty<object>() },
        }));
        var actions = (await harness.ReceiveResponseAsync(id)).GetProperty("result").EnumerateArray().ToArray();
        return Assert.Single(actions, a => a.GetProperty("title").GetString() == "write 'let'")
            .GetProperty("edit").Clone();
    }

    [Fact]
    public async Task A_code_action_carries_the_version_of_the_document_where_the_client_reads_documentChanges()
    {
        var edit = await QuickFixEditAsync(WithDocumentChanges, "with");
        Assert.False(edit.TryGetProperty("changes", out _));
        var change = Assert.Single(edit.GetProperty("documentChanges").EnumerateArray());
        Assert.Equal(7, change.GetProperty("textDocument").GetProperty("version").GetInt32());
        Assert.StartsWith("file:", change.GetProperty("textDocument").GetProperty("uri").GetString());
        var textEdit = Assert.Single(change.GetProperty("edits").EnumerateArray());
        Assert.Equal("let", textEdit.GetProperty("newText").GetString());
    }

    [Fact]
    public async Task A_code_action_is_a_plain_changes_map_for_a_client_that_does_not_say_otherwise()
    {
        var edit = await QuickFixEditAsync(null, "without");
        Assert.False(edit.TryGetProperty("documentChanges", out _));
        Assert.Single(edit.GetProperty("changes").EnumerateObject());

        var declined = await QuickFixEditAsync("""{"workspace":{"workspaceEdit":{"documentChanges":false}}}""", "declined");
        Assert.True(declined.TryGetProperty("changes", out _));
    }

    private async Task<JsonElement> RenameAsync(string? capabilities)
    {
        var utilText = "pub fn value(): int { return 1; }\n";
        var appText = "import app.util { value };\n\nfn main(): int { return value(); }\n";
        var util = Path.Combine(_dir, "src", "util.lyr");
        File.WriteAllText(util, utilText);
        File.WriteAllText(Path.Combine(_dir, "src", "app.lyr"), appText);
        var utilUri = DocumentUri.FromFilePath(util);

        await using var harness = new ServerHarness();
        await harness.InitializeAsync(capabilities);
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(utilUri, utilText, 3));
        await WaitForDiagnostics(harness, utilUri);

        var id = await harness.RequestAsync(LspMethods.Rename, JsonSerializer.Serialize(new
        {
            textDocument = new { uri = utilUri },
            position = new { line = 0, character = 8 },
            newName = "amount",
        }));
        return (await harness.ReceiveResponseAsync(id)).GetProperty("result").Clone();
    }

    [Fact]
    public async Task A_rename_versions_the_open_document_and_leaves_the_version_of_a_closed_file_null()
    {
        var result = await RenameAsync(WithDocumentChanges);
        Assert.False(result.TryGetProperty("changes", out _));

        var versions = result.GetProperty("documentChanges").EnumerateArray()
            .ToDictionary(
                c => Path.GetFileName(DocumentUri.TryToFilePath(c.GetProperty("textDocument").GetProperty("uri").GetString()!, out var p) ? p : ""),
                c => c.GetProperty("textDocument").GetProperty("version"));
        Assert.Equal(2, versions.Count);
        Assert.Equal(3, versions["util.lyr"].GetInt32());
        Assert.Equal(JsonValueKind.Null, versions["app.lyr"].ValueKind);
    }

    [Fact]
    public async Task A_rename_is_a_plain_changes_map_without_the_capability()
    {
        var result = await RenameAsync(null);
        Assert.False(result.TryGetProperty("documentChanges", out _));
        Assert.Equal(2, result.GetProperty("changes").EnumerateObject().Count());
    }
}
