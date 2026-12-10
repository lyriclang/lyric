using System.Text.Json;
using Lyric.Lsp;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Tests.Lsp;

/// <summary>
/// A package that cannot be loaded is said where the fault is — on its manifest — and the files of
/// the package get their syntax errors only: checked alone they would report every name of a
/// dependency that was not loaded as unknown, in files that are not at fault.
/// </summary>
public sealed class RefusedPackageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "lyric-lsp-refused-" + Guid.NewGuid().ToString("N")[..8]);

    private const string AppManifest = "[package]\nname = \"app\"\nversion = \"0.1.0\"\n";
    private const string WithEngine = AppManifest + "\n[dependencies]\nengine = { path = \"../engine\" }\n";
    private const string Broken = "[package]\nname = ";

    private const string ImportsTheEngine = """
        import engine.input { keyDown };

        fn main(): int { return if (keyDown(32)) 1 else 0; }
        """;

    public RefusedPackageTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "app", "src"));
        Directory.CreateDirectory(Path.Combine(_dir, "engine", "src"));
        File.WriteAllText(Path.Combine(_dir, "engine", "lyric.toml"), "[package]\nname = \"engine\"\nversion = \"1.0.0\"\n");
        File.WriteAllText(Path.Combine(_dir, "engine", "src", "input.lyr"), "pub fn keyDown(key: int): bool { return key == 32; }\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private string ManifestPath => Path.Combine(_dir, "app", "lyric.toml");
    private string EntryPath => Path.Combine(_dir, "app", "src", "main.lyr");
    private string ManifestUri => DocumentUri.FromFilePath(ManifestPath);
    private string EntryUri => DocumentUri.FromFilePath(EntryPath);

    private void WriteManifest(string text) => File.WriteAllText(ManifestPath, text);

    private static string DidOpen(string uri, string text) =>
        JsonSerializer.Serialize(new { textDocument = new { uri, languageId = "lyric", version = 1, text } });

    private static string DidChange(string uri, int version, string text) =>
        JsonSerializer.Serialize(new { textDocument = new { uri, version }, contentChanges = new[] { new { text } } });

    /// <summary>The newest diagnostics of each of these documents, read until every one has been
    /// published.</summary>
    private static async Task<Dictionary<string, JsonElement>> PublishedAsync(ServerHarness harness, params string[] uris)
    {
        var seen = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        while (!uris.All(seen.ContainsKey))
        {
            var message = await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);
            var parameters = message.GetProperty("params");
            seen[parameters.GetProperty("uri").GetString()!] = parameters.GetProperty("diagnostics").Clone();
        }
        return seen;
    }

    [Fact]
    public async Task A_broken_manifest_is_said_on_the_manifest_and_the_source_has_no_findings_of_resolution()
    {
        WriteManifest(Broken);
        await using var harness = new ServerHarness();
        await harness.InitializeAsync();

        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(EntryUri, ImportsTheEngine));
        var published = await PublishedAsync(harness, ManifestUri, EntryUri);

        var fault = Assert.Single(published[ManifestUri].EnumerateArray());
        Assert.Equal(1, fault.GetProperty("severity").GetInt32());
        Assert.StartsWith("LYR-", fault.GetProperty("code").GetString());
        Assert.Equal(1, fault.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
        Assert.NotEqual("", fault.GetProperty("message").GetString());

        // The counter-check is PackageTests.Without_the_dependency_the_import_is_unknown: a file
        // analysed alone reports its import.
        Assert.Empty(published[EntryUri].EnumerateArray());
    }

    [Fact]
    public async Task A_syntax_error_of_a_file_of_a_refused_package_is_still_reported()
    {
        WriteManifest(Broken);
        await using var harness = new ServerHarness();
        await harness.InitializeAsync();

        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(EntryUri, "fn main(: int { return 1; }\n"));
        var published = await PublishedAsync(harness, ManifestUri, EntryUri);

        Assert.Single(published[ManifestUri].EnumerateArray());
        var findings = published[EntryUri].EnumerateArray().ToList();
        Assert.NotEmpty(findings);
        Assert.All(findings, f => Assert.StartsWith("LYR-PAR", f.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task Repairing_the_manifest_withdraws_the_finding_and_brings_the_package_back()
    {
        WriteManifest(Broken);
        await using var harness = new ServerHarness();
        await harness.InitializeAsync();

        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(EntryUri, ImportsTheEngine));
        await PublishedAsync(harness, ManifestUri, EntryUri);

        WriteManifest(WithEngine);
        await harness.NotifyAsync(LspMethods.DidChangeWatchedFiles, JsonSerializer.Serialize(new
        {
            changes = new[] { new { uri = ManifestUri, type = 2 } },
        }));

        var cleared = await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);
        while (cleared.GetProperty("params").GetProperty("uri").GetString() != ManifestUri)
            cleared = await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);
        Assert.Empty(cleared.GetProperty("params").GetProperty("diagnostics").EnumerateArray());

        // And the package is analysed as one: a type error of the engine's module, which only a
        // compilation that holds the dependency says, now arrives on the entry.
        await harness.NotifyAsync(LspMethods.DidChange, DidChange(EntryUri, 2,
            "import engine.input { keyDown };\n\nfn main(): int { return keyDown(1); }\n"));
        // The repaired manifest started a run of its own, which publishes the entry as it was
        // opened; what is asked about is the text sent after it, so the publish of that version.
        JsonElement after;
        do
        {
            after = (await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics)).GetProperty("params");
        }
        while (after.GetProperty("uri").GetString() != EntryUri
               || !after.TryGetProperty("version", out var version) || version.GetInt32() != 2);
        Assert.NotEmpty(after.GetProperty("diagnostics").EnumerateArray());
    }

    [Fact]
    public async Task A_file_without_a_manifest_above_it_is_analysed_alone_as_before()
    {
        var path = Path.Combine(_dir, "alone.lyr");
        await using var harness = new ServerHarness();
        await harness.InitializeAsync();

        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(DocumentUri.FromFilePath(path), "fn main(): int { return nowhere; }\n"));
        var published = await PublishedAsync(harness, DocumentUri.FromFilePath(path));
        Assert.NotEmpty(published[DocumentUri.FromFilePath(path)].EnumerateArray());
    }

    /// <summary>A finder that refuses its first answers as the test says, then finds the package.</summary>
    private sealed class Finder(int refusals, bool transient)
    {
        public int Calls;

        public PackageUnit? Find(string path, out PackageUnit.Refusal? refused)
        {
            if (Interlocked.Increment(ref Calls) <= refusals)
            {
                refused = new PackageUnit.Refusal(path.Replace("main.lyr", "lyric.toml", StringComparison.Ordinal).Replace(Path.Combine("src", "lyric.toml"), "lyric.toml", StringComparison.Ordinal),
                    1, 1, 0, 0, "LYR-PKG0007", "git did not finish", transient);
                return null;
            }
            return PackageUnit.Find(path, out refused);
        }
    }

    [Fact]
    public async Task A_refusal_of_the_moment_is_asked_again_at_the_next_analysis()
    {
        WriteManifest(WithEngine);
        var finder = new Finder(refusals: 1, transient: true);
        await using var harness = new ServerHarness(new LspServerOptions { Debounce = TimeSpan.Zero, FindPackage = finder.Find });
        await harness.InitializeAsync();

        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(EntryUri, ImportsTheEngine));
        var first = await PublishedAsync(harness, ManifestUri, EntryUri);
        Assert.Single(first[ManifestUri].EnumerateArray());

        await harness.NotifyAsync(LspMethods.DidChange, DidChange(EntryUri, 2, ImportsTheEngine + "\n"));
        var second = await PublishedAsync(harness, ManifestUri, EntryUri);
        Assert.Empty(second[ManifestUri].EnumerateArray());
        Assert.Empty(second[EntryUri].EnumerateArray());
        Assert.True(finder.Calls >= 2, $"the package was looked for {finder.Calls} time(s)");
    }

    [Fact]
    public async Task A_refusal_of_the_package_is_remembered_until_the_manifest_changes()
    {
        WriteManifest(WithEngine);
        var finder = new Finder(refusals: 1, transient: false);
        await using var harness = new ServerHarness(new LspServerOptions { Debounce = TimeSpan.Zero, FindPackage = finder.Find });
        await harness.InitializeAsync();

        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(EntryUri, ImportsTheEngine));
        await PublishedAsync(harness, ManifestUri, EntryUri);
        await harness.NotifyAsync(LspMethods.DidChange, DidChange(EntryUri, 2, ImportsTheEngine + "\n"));
        await PublishedAsync(harness, EntryUri);

        Assert.Equal(1, finder.Calls);
    }
}
