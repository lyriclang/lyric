using System.Text.Json;
using Lyric.Lsp;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Tests.Lsp;

/// <summary>
/// A server that stays up for a whole table of refactoring cases, and what a case needs of it: open
/// a program, ask for the refactorings over a selection or a cursor, apply the one that was offered
/// and open the result to see what the compiler says of it.
///
/// <para>Selections are written into the program: <c>‹…›</c> around the text to select, <c>§</c> for
/// a cursor. Neither is a character of the language, so a program keeps its meaning without them.</para>
/// </summary>
internal sealed class RefactorHarness : IAsyncDisposable
{
    public const string DisabledSupport = """{"textDocument":{"codeAction":{"disabledSupport":true}}}""";

    private readonly ServerHarness _server = new(new LspServerOptions { Debounce = TimeSpan.Zero, Version = "5.0.0" });
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lyric-lsp-refactor-" + Guid.NewGuid().ToString("N")[..8]);
    private int _count;

    public string Directory => _dir;

    /// <summary>Starts the server for a client with these capabilities; what the server says it can do.</summary>
    public async Task<JsonElement> StartAsync(string capabilities = DisabledSupport)
    {
        System.IO.Directory.CreateDirectory(_dir);
        var id = await _server.RequestAsync(LspMethods.Initialize, $"{{\"capabilities\":{capabilities}}}");
        var response = await _server.ReceiveResponseAsync(id);
        await _server.NotifyAsync(LspMethods.Initialized, "{}");
        return response.GetProperty("result").GetProperty("capabilities");
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        try { System.IO.Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>The program without the marks, and where they stood.</summary>
    public static (string Text, int Start, int End) Unmarked(string marked)
    {
        var cursor = marked.IndexOf('§');
        if (cursor >= 0)
        {
            var plain = marked.Remove(cursor, 1);
            return (plain, cursor, cursor);
        }

        var open = marked.IndexOf('‹');
        var close = marked.IndexOf('›');
        Assert.True(open >= 0 && close > open, "the program marks no selection");
        var text = marked.Remove(close, 1).Remove(open, 1);
        return (text, open, close - 1);
    }

    public async Task<(string Uri, JsonElement[] Diagnostics)> OpenAsync(string text, string? path = null)
    {
        path ??= Path.Combine(_dir, $"case{++_count}.lyr");
        var uri = DocumentUri.FromFilePath(path);
        await _server.NotifyAsync(LspMethods.DidOpen, JsonSerializer.Serialize(new
        {
            textDocument = new { uri, languageId = "lyric", version = 1, text },
        }));

        while (true)
        {
            var published = (await _server.ReceiveNotificationAsync(LspMethods.PublishDiagnostics)).GetProperty("params");
            if (published.GetProperty("uri").GetString() == uri)
                return (uri, published.GetProperty("diagnostics").EnumerateArray().ToArray());
        }
    }

    public async Task<JsonElement[]> ActionsAsync(string uri, string text, int start, int end, params string[] only)
    {
        var id = await _server.RequestAsync(LspMethods.CodeAction, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            range = new { start = Position(text, start), end = Position(text, end) },
            context = only.Length == 0
                ? (object)new { diagnostics = Array.Empty<object>() }
                : new { diagnostics = Array.Empty<object>(), only },
        }));
        return [.. (await _server.ReceiveResponseAsync(id)).GetProperty("result").EnumerateArray()];
    }

    public static object Position(string text, int offset)
    {
        var line = 0;
        var lineStart = 0;
        for (var i = 0; i < offset; i++)
            if (text[i] == '\n') { line++; lineStart = i + 1; }
        return new { line, character = offset - lineStart };
    }

    /// <summary>The text after the action's edits, applied the way a client applies them.</summary>
    public static string Apply(string text, JsonElement action, string uri)
    {
        var edits = action.GetProperty("edit").GetProperty("changes").GetProperty(uri).EnumerateArray()
            .Select(e => (
                Start: TextOffsets.ToOffset(text, ToPosition(e.GetProperty("range").GetProperty("start"))),
                End: TextOffsets.ToOffset(text, ToPosition(e.GetProperty("range").GetProperty("end"))),
                Text: e.GetProperty("newText").GetString()!))
            .OrderByDescending(e => e.Start)
            .ToList();

        for (var i = 0; i + 1 < edits.Count; i++)
            Assert.True(edits[i + 1].End <= edits[i].Start, "the edits of an action overlap");

        foreach (var e in edits) text = text[..e.Start] + e.Text + text[e.End..];
        return text;
    }

    private static Position ToPosition(JsonElement p) =>
        new() { Line = p.GetProperty("line").GetInt32(), Character = p.GetProperty("character").GetInt32() };

    public static string Title(JsonElement action) => action.GetProperty("title").GetString()!;

    public static string? Reason(JsonElement action) =>
        action.TryGetProperty("disabled", out var disabled) ? disabled.GetProperty("reason").GetString() : null;

    /// <summary>The codes of the errors among the diagnostics.</summary>
    public static string[] Errors(JsonElement[] diagnostics) =>
        [.. diagnostics.Where(d => d.TryGetProperty("severity", out var s) && s.GetInt32() == 1)
            .Select(d => d.GetProperty("code").GetString()!)];

    public static string[] Codes(JsonElement[] diagnostics) =>
        [.. diagnostics.Select(d => d.GetProperty("code").GetString()!).Order(StringComparer.Ordinal)];
}
