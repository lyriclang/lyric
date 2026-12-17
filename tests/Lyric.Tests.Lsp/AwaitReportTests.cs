using Lyric.Lsp;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The wait for an analysis of a version, at the moment the analysis has said its piece but its
/// run is not over yet. The run of a text is "planned" until it has also told the client what it
/// found and looked at the files that read this one; a question arriving in that stretch must not
/// wait for a settle that has already happened.
/// </summary>
public sealed class AwaitReportTests
{
    private const string Clean = "fn main(): int {\n    return 0;\n}\n";
    private const string Broken = "fn main(: int {\n    return 0;\n}\n";

    [Fact]
    public async Task A_wait_that_comes_after_the_settle_of_a_text_with_a_syntax_error_returns_at_once()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "await_report_after_settle.lyr");
        var uri = DocumentUri.FromFilePath(path);
        var documents = new DocumentStore();

        // The run of the second version is held after its report, where the server tells the client
        // that an analysis is complete: published, settled, and still planned.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new AnalysisService(documents,
            (_, _) => Task.CompletedTask, (_, _, _) => Task.CompletedTask, TimeSpan.Zero,
            onAnalysisComplete: async cancellationToken =>
            {
                if (documents.ByUri(uri)?.Version != 2) return;
                held.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            });

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var first = documents.Set(uri, 1, Clean)!;
            service.Schedule(first);
            await service.AwaitReportAsync(first, () => service.LastGood(path)?.Version == 1, limit.Token);

            var second = documents.Set(uri, 2, Broken)!;
            service.Schedule(second);
            await held.Task.WaitAsync(limit.Token);

            // The text has a syntax error: the model of the first version stays, so nothing a
            // predicate can see says that the second was reported.
            await service.AwaitReportAsync(second, () => service.LastGood(path)?.Version == 2, limit.Token);
            Assert.Equal(1, service.LastGood(path)?.Version);
        }
        finally { release.TrySetResult(); }
    }
}
