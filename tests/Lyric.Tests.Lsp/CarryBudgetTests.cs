using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Xunit.Abstractions;

namespace Lyric.Tests.Lsp;

/// <summary>
/// How long a model is kept when the edits taken in it are slow. The limit follows from what the package costs compiled whole: a model is kept for as
/// long as an edit in it is cheaper than that. The times are given to the service (<see cref="AnalysisService.Measured"/>), so that nothing here waits.
/// </summary>
public sealed class CarryBudgetTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lyric-lsp-budget-" + Guid.NewGuid().ToString("N")[..8]);

    private const string Main0 = "fn main(): int {\n    return 1;\n}\n";

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Package()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        File.WriteAllText(Path.Combine(_dir, "lyric.toml"), "[package]\nname = \"app\"\nversion = \"0.1.0\"\n");
        var main = Path.Combine(_dir, "src", "main.lyr");
        File.WriteAllText(main, Main0);
        return main;
    }

    /// <summary>A service whose full compiles take <paramref name="whole"/> and whose edits in the model take <paramref name="edit"/>, counted in
    /// <paramref name="wholes"/>.</summary>
    private AnalysisService Service(DocumentStore documents, TimeSpan whole, TimeSpan edit, int[] wholes, TimeSpan? fixedBudget = null) =>
        new(documents, (_, _) => Task.CompletedTask, (_, _, _) => Task.CompletedTask, TimeSpan.Zero)
        {
            CarryModels = true,
            CarryBudget = fixedBudget,
            Measured = (what, real) =>
            {
                if (what == "full") { wholes[0]++; return whole; }
                return what == "edit" ? edit : real;
            },
        };

    private static async Task<AnalysisService> OpenAsync(AnalysisService service, DocumentStore documents, string main, CancellationToken limit)
    {
        var doc = documents.Set(DocumentUri.FromFilePath(main), 1, Main0)!;
        service.Schedule(doc);
        await service.AwaitReportAsync(doc, () => service.FindingsOf(main)?.Version == 1, limit);
        return service;
    }

    private static async Task TypeAsync(AnalysisService service, DocumentStore documents, string main, int version, CancellationToken limit)
    {
        var doc = documents.Set(DocumentUri.FromFilePath(main), version, Main0 + $"\n// typed {version}\n")!;
        service.Schedule(doc);
        await service.AwaitReportAsync(doc, () => service.FindingsOf(main)?.Version == version, limit);
    }

    [Fact]
    public async Task A_package_whose_edits_take_longer_than_the_floor_but_far_less_than_its_full_compile_keeps_its_model_over_many_edits()
    {
        var main = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var wholes = new int[1];
        var documents = new DocumentStore();
        // the whole package takes 100 s, an edit 4 s: a tenth of the first is 10 s
        using var service = await OpenAsync(Service(documents, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(4), wholes), documents, main, limit.Token);
        var first = service.CarriedFor(main);
        Assert.NotNull(first);
        for (var version = 2; version <= 12; version++)
        {
            await TypeAsync(service, documents, main, version, limit.Token);
            Assert.Same(first, service.CarriedFor(main));
        }
        Assert.Equal(1, wholes[0]);
    }

    [Fact]
    public async Task A_package_where_an_edit_costs_as_much_as_the_full_compile_is_compiled_whole()
    {
        var main = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var wholes = new int[1];
        var documents = new DocumentStore();
        // an edit takes 20 s in a package that is compiled whole in 10 s
        using var service = await OpenAsync(Service(documents, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), wholes), documents, main, limit.Token);
        await TypeAsync(service, documents, main, 2, limit.Token);
        Assert.NotNull(service.CarriedFor(main));
        await TypeAsync(service, documents, main, 3, limit.Token);
        Assert.Null(service.CarriedFor(main));
        await TypeAsync(service, documents, main, 4, limit.Token);
        Assert.Equal(2, wholes[0]);
    }

    [Fact]
    public async Task The_limit_is_never_under_three_seconds_whatever_the_full_compile_took()
    {
        var main = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var wholes = new int[1];
        var documents = new DocumentStore();
        // a tenth of 10 s is 1 s: edits of 2.5 s are not slow, edits of 3.5 s are
        using var service = await OpenAsync(Service(documents, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2.5), wholes), documents, main, limit.Token);
        for (var version = 2; version <= 6; version++) await TypeAsync(service, documents, main, version, limit.Token);
        Assert.NotNull(service.CarriedFor(main));

        var slow = new int[1];
        var slowDocuments = new DocumentStore();
        using var slower = await OpenAsync(Service(slowDocuments, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(3.5), slow), slowDocuments, main, limit.Token);
        await TypeAsync(slower, slowDocuments, main, 2, limit.Token);
        await TypeAsync(slower, slowDocuments, main, 3, limit.Token);
        Assert.Null(slower.CarriedFor(main));
    }

    [Fact]
    public async Task A_model_dropped_for_edits_that_cost_less_than_the_full_compile_that_follows_is_kept_after_it_and_does_not_go_round_in_a_circle()
    {
        var main = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var wholes = new int[1];
        var documents = new DocumentStore();
        // the limit is 10 s, the edits take 40 s and the whole package 100 s: two edits drop the model, the full compile that follows costs more than
        // they did, and the edits after it are kept
        using var service = await OpenAsync(Service(documents, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(40), wholes), documents, main, limit.Token);
        await TypeAsync(service, documents, main, 2, limit.Token);
        await TypeAsync(service, documents, main, 3, limit.Token);
        Assert.Null(service.CarriedFor(main));
        await TypeAsync(service, documents, main, 4, limit.Token);
        var kept = service.CarriedFor(main);
        Assert.NotNull(kept);
        for (var version = 5; version <= 16; version++)
        {
            await TypeAsync(service, documents, main, version, limit.Token);
            Assert.Same(kept, service.CarriedFor(main));
        }
        output.WriteLine($"full compiles: {wholes[0]}");
        Assert.Equal(2, wholes[0]);
    }

    [Fact]
    public async Task A_limit_that_is_set_by_hand_stays_as_it_is_whatever_the_full_compile_took()
    {
        var main = Package();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var wholes = new int[1];
        var documents = new DocumentStore();
        using var service = await OpenAsync(
            Service(documents, TimeSpan.FromSeconds(1000), TimeSpan.FromSeconds(4), wholes, fixedBudget: TimeSpan.FromSeconds(3)), documents, main, limit.Token);
        await TypeAsync(service, documents, main, 2, limit.Token);
        await TypeAsync(service, documents, main, 3, limit.Token);
        Assert.Null(service.CarriedFor(main));
    }
}
