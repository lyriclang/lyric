using System.Text.Json;
using Lyric.Lsp;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Tests.Lsp;

/// <summary>
/// Where the time of a completion or signature-help query goes: the phases the compile behind it
/// reports, what the server status keeps of them, and the log line of a slow query.
/// </summary>
public sealed class QueryPhaseTimesTests
{
    private static readonly string[] Phases = ["read", "parse", "load", "resolve", "check"];

    private const string Clean = "import std.io { println };\n\nfn main(): int {\n    println(\"hi\");\n    return 0;\n}\n";
    private const string TypeError = "fn main(): int {\n    let x: int = \"not an int\";\n    return 0;\n}\n";

    private static string BufferPath(string name) => Path.Combine(AppContext.BaseDirectory, name + ".lyr");

    [Theory]
    [InlineData(Clean)]
    [InlineData(TypeError)]
    public void A_single_file_check_reports_its_phases(string text)
    {
        var path = BufferPath("phases_check");
        var result = Single.Check(path, text);

        Assert.NotNull(result.Times);
        var names = result.Times!.Select(t => t.Phase).ToList();
        foreach (var phase in Phases) Assert.Contains(phase, names);
        Assert.All(result.Times!, t => Assert.True(t.Time >= TimeSpan.Zero));

        // the order the phases ran in
        Assert.True(names.IndexOf("read") < names.IndexOf("parse"));
        Assert.True(names.IndexOf("parse") < names.IndexOf("resolve"));
        Assert.True(names.IndexOf("resolve") < names.IndexOf("check"));
        Assert.NotNull(result.ModulesLoaded);
    }

    [Fact]
    public void A_file_that_imports_std_io_counts_the_modules_the_loader_supplied()
    {
        var withImport = Single.Check(BufferPath("loaded_some"), Clean);
        var without = Single.Check(BufferPath("loaded_none"), "fn main(): int {\n    return 0;\n}\n");

        Assert.True(withImport.ModulesLoaded >= 1);
        Assert.True(without.ModulesLoaded <= withImport.ModulesLoaded);
    }

    private static async Task<JsonElement> StatusAsync(ServerHarness harness)
    {
        var id = await harness.RequestAsync(LspMethods.ServerStatus, "{}");
        return (await harness.ReceiveResponseAsync(id)).GetProperty("result");
    }

    private static void AssertPhases(JsonElement status, string member)
    {
        var phases = status.GetProperty(member);
        foreach (var phase in new[] { "std" }.Concat(Phases))
        {
            var latency = phases.GetProperty(phase);
            Assert.True(latency.GetProperty("p50Ms").GetDouble() >= 0);
            Assert.True(latency.GetProperty("p95Ms").GetDouble() >= 0);
        }
    }

    private static async Task OpenAsync(ServerHarness harness, string uri, string text)
    {
        await harness.NotifyAsync(LspMethods.DidOpen, JsonSerializer.Serialize(new
        {
            textDocument = new { uri, languageId = "lyric", version = 1, text },
        }));
        await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);
    }

    [Fact]
    public async Task The_server_status_carries_per_phase_latencies_after_a_completion()
    {
        var uri = DocumentUri.FromFilePath(BufferPath("status_completion"));
        const string program = "struct Point { x: int, }\nfn main(): int {\n    let p = Point { x = 1 };\n    return p.;\n}\n";

        await using var harness = new ServerHarness();
        await harness.InitializeAsync();
        await OpenAsync(harness, uri, program);

        var before = await StatusAsync(harness);
        AssertPhases(before, "completionPhases");
        Assert.Equal(0, before.GetProperty("lastCompletionModulesLoaded").GetInt32());

        var id = await harness.RequestAsync(LspMethods.Completion, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            position = new { line = 3, character = 13 },
        }));
        await harness.ReceiveResponseAsync(id);

        var after = await StatusAsync(harness);
        AssertPhases(after, "completionPhases");
        AssertPhases(after, "signatureHelpPhases");
        Assert.True(after.GetProperty("lastCompletionModulesLoaded").GetInt32() >= 0);
        // the window holds one sample now, and a parse of any buffer takes measurable time
        Assert.True(after.GetProperty("completionPhases").GetProperty("check").GetProperty("p95Ms").GetDouble() > 0);
    }

    [Fact]
    public async Task The_server_status_carries_per_phase_latencies_after_a_signature_help()
    {
        var uri = DocumentUri.FromFilePath(BufferPath("status_signature"));
        const string program = "fn blend(first: int, second: int): int {\n    return first;\n}\nfn main(): int {\n    return blend(1, );\n}\n";

        await using var harness = new ServerHarness();
        await harness.InitializeAsync();
        await OpenAsync(harness, uri, program);

        var id = await harness.RequestAsync(LspMethods.SignatureHelp, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            position = new { line = 4, character = 18 },
        }));
        await harness.ReceiveResponseAsync(id);

        var status = await StatusAsync(harness);
        AssertPhases(status, "signatureHelpPhases");
        Assert.True(status.GetProperty("signatureHelpPhases").GetProperty("check").GetProperty("p95Ms").GetDouble() > 0);
    }

    private static async Task<List<string>> LogsUntilAnsweredAsync(ServerHarness harness, int id)
    {
        var logs = new List<string>();
        while (true)
        {
            var message = await harness.ReceiveAsync();
            if (message.TryGetProperty("method", out var method))
            {
                if (method.GetString() == LspMethods.LogMessage)
                    logs.Add(message.GetProperty("params").GetProperty("message").GetString()!);
                continue;
            }
            if (message.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.Number && value.GetInt32() == id)
                return logs;
        }
    }

    private static async Task<List<string>> CompleteAndCollectLogsAsync(LspServerOptions options, string name)
    {
        var uri = DocumentUri.FromFilePath(BufferPath(name));
        const string program = "struct Point { x: int, }\nfn main(): int {\n    let p = Point { x = 1 };\n    return p.;\n}\n";

        await using var harness = new ServerHarness(options);
        await harness.InitializeAsync();
        await OpenAsync(harness, uri, program);

        var id = await harness.RequestAsync(LspMethods.Completion, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            position = new { line = 3, character = 13 },
        }));
        return await LogsUntilAnsweredAsync(harness, id);
    }

    [Fact]
    public async Task A_query_over_the_threshold_writes_one_log_line_with_its_phases()
    {
        var logs = await CompleteAndCollectLogsAsync(
            new LspServerOptions { Debounce = TimeSpan.Zero, SlowQuery = TimeSpan.Zero }, "slow_query");

        var line = Assert.Single(logs, l => l.StartsWith("completion in ", StringComparison.Ordinal));
        Assert.Contains("slow_query.lyr:", line);
        Assert.Contains(" ms (", line);
        foreach (var phase in Phases) Assert.Contains(phase + " ", line);
    }

    [Fact]
    public async Task A_query_under_the_threshold_writes_nothing()
    {
        var logs = await CompleteAndCollectLogsAsync(
            new LspServerOptions { Debounce = TimeSpan.Zero, SlowQuery = TimeSpan.FromHours(1) }, "quick_query");

        Assert.DoesNotContain(logs, l => l.StartsWith("completion in ", StringComparison.Ordinal));
    }

    [Fact]
    public void The_log_line_has_the_shape_of_the_package_analysis_line()
    {
        var line = AnalysisService.SlowQuery("completion", "main.lyr", TimeSpan.FromMilliseconds(6858),
        [
            ("parse", TimeSpan.FromMilliseconds(3)),
            ("load", TimeSpan.FromMilliseconds(2100)),
            ("resolve", TimeSpan.FromMilliseconds(900)),
            ("check", TimeSpan.FromMilliseconds(3800)),
        ]);

        Assert.Equal("completion in main.lyr: 6858 ms (parse 3 ms, load 2100 ms, resolve 900 ms, check 3800 ms)", line);
        Assert.Equal("completion in main.lyr: 6858 ms", AnalysisService.SlowQuery("completion", "main.lyr", TimeSpan.FromMilliseconds(6858), null));
    }
}
