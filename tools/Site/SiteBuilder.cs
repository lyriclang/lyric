using System.Text;
using System.Text.RegularExpressions;
using Lyric.Core;
using Lyric5.Doc;
using Lyric5.Doc.Api;
using Lyric5.Build;

namespace Lyric5.Site;

/// <summary>The pages of one version of the site, from the repository's files.</summary>
public static partial class SiteBuilder
{
    public const string HomePath = "index.html";
    public const string ReleasesPath = "releases/index.html";
    public const string DownloadPath = "download/index.html";

    /// <summary>The self-contained program beside the start page's headline.</summary>
    public const string HeroProgram = """
        import std.io { println };
        import std.core { ParseError };

        struct Port :: Equatable & Hashable {
            number: int,
        }

        fn parsePort(text: string): Port throws ParseError {
            let n = try int.parse(text);
            return Port { number = n };
        }

        fn main(): void {
            let p = try! parsePort("8080");
            println(f"{p:?} == 8080: {p == Port { number = 8080 }}");
        }
        """;

    /// <summary>The request handler example file kept for reference tests.</summary>
    public const string HomeProgramFile = "examples/jsonserver/src/main.lyr";
    public const string HomeProgramFunction = "handle";

    /// <summary>The repository above <paramref name="start"/>: the first directory that holds
    /// <c>CHANGELOG.md</c> and <c>stdlib5/</c>.</summary>
    public static string FindRepository(string start)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CHANGELOG.md")) && Directory.Exists(Path.Combine(dir.FullName, "stdlib5")))
                return dir.FullName;
        throw new DirectoryNotFoundException($"no repository above {start}");
    }

    /// <summary>The Book's sources, its contents in <c>SUMMARY.md</c>.</summary>
    public const string BookDirectory = "docs/book";
    public const string BookPath = "book/index.html";
    public const string SummaryFile = "SUMMARY.md";

    /// <summary>The diagnostic catalog of the repository.</summary>
    public const string CatalogFile = "src/Lyric.Core/diagnostics.toml";

    /// <summary>The commit of the specification the toolchain is built against.</summary>
    public const string SpecPinFile = "spec.pin";

    /// <summary>The commit <c>spec.pin</c> names.</summary>
    public static string SpecPin(string root) => File.ReadAllText(Path.Combine(root, SpecPinFile)).Trim();

    /// <summary>The version's pages: the start page, the Book, the diagnostic catalog, the
    /// releases, the download page, the standard library, and the specification where a checkout
    /// of it is given.</summary>
    /// <param name="gitRef">The branch or tag a link into the repository's files points at.</param>
    public static List<Page> Build(string root, string version, string gitRef, SpecSource? spec = null)
    {
        var bookDir = Path.Combine(root, BookDirectory);
        var summaryText = File.ReadAllText(Path.Combine(bookDir, SummaryFile));
        var summary = Book.ReadSummary(summaryText, SummaryFile);
        var chapterTexts = summary.Chapters.ToDictionary(c => c, c => File.ReadAllText(Path.Combine(bookDir, c.File)));
        var catalog = DiagnosticCatalog.Read(File.ReadAllText(Path.Combine(root, CatalogFile)));
        IReadOnlyList<SpecChapter> specChapters = spec is null ? [] : SpecPages.Chapters(spec);
        var std = StdOf(root, version);

        var paths = new List<string> { HomePath, ReleasesPath, DownloadPath, BookPath };
        paths.AddRange(summary.Chapters.Select(c => SiteContext.FileOf(Book.PageOf(c))));
        paths.AddRange(CatalogPages.Paths(catalog));
        if (spec is not null) paths.AddRange(SpecPages.Paths(specChapters));
        paths.AddRange(DocPages.PathsOf(std));
        var site = new SiteContext(version, paths, SiteContext.DefaultAreas);

        var changelog = File.ReadAllText(Path.Combine(root, "CHANGELOG.md"));
        var pages = new List<Page>
        {
            new(HomePath, Pages.Home(site, HomePath, Home(HeroProgram, version))),
            new(ReleasesPath, Pages.Article(site, ReleasesPath, Releases(changelog, gitRef))),
            new(DownloadPath, Pages.Article(site, DownloadPath, Download())),
            new(BookPath, Pages.Article(site, BookPath, BookIndex(summary, summaryText, gitRef))),
        };
        foreach (var chapter in summary.Chapters)
        {
            var path = SiteContext.FileOf(Book.PageOf(chapter));
            pages.Add(new Page(path, Pages.Article(site, path, BookChapter(summary, chapter, chapterTexts[chapter], gitRef))));
        }
        pages.AddRange(CatalogPages.Build(site, catalog));
        if (spec is not null) pages.AddRange(SpecPages.Build(site, specChapters, spec.Commit));
        pages.AddRange(DocPages.Build(std, site));
        return pages;
    }

    /// <summary>The standard library's surface from the repository's <c>stdlib5</c>, read once per
    /// repository and version — every build of the site in one process takes the same.</summary>
    private static Surface StdOf(string root, string version) =>
        StdSurfaces.GetOrAdd((Path.GetFullPath(root), version), key =>
            DocRun.StdSurface(key.Version, Console.Error, Path.Combine(key.Root, "stdlib5"))
            ?? throw new InvalidOperationException($"the standard library under {key.Root} does not check"));

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Root, string Version), Surface> StdSurfaces = new();

    /// <summary>The Book's first page: its contents as <c>SUMMARY.md</c> writes them, each
    /// chapter a link, and the first chapter as the way on.</summary>
    public static ArticleContent BookIndex(BookSummary summary, string summaryText, string gitRef)
    {
        var rendered = Markdown.Render(summaryText, target => BookLink(summary, BookPath, target, gitRef), dropTitle: true);
        var first = summary.Chapters.Count > 0 ? ChapterLink(summary.Chapters[0]) : null;
        return new ArticleContent(summary.Title, rendered.Html, BookNavigation(summary), summary.Title, Next: first);
    }

    /// <summary>A chapter's page: its text under its own title, the Book's contents beside it,
    /// its headings on the right, and the chapters before and after it below.</summary>
    public static ArticleContent BookChapter(BookSummary summary, Chapter chapter, string text, string gitRef)
    {
        var path = SiteContext.FileOf(Book.PageOf(chapter));
        var rendered = Markdown.Render(
            text,
            target => BookLink(summary, path, target, gitRef),
            dropTitle: true,
            diagnosticHref: code => Layout.Href(path, $"diagnostics/{code}/"));
        var title = rendered.Headings.FirstOrDefault(h => h.Level == 1)?.Text ?? chapter.Label;
        var at = summary.Chapters.ToList().IndexOf(chapter);
        var previous = at == 0 ? new Link(summary.Title, "book/") : ChapterLink(summary.Chapters[at - 1]);
        var next = at + 1 < summary.Chapters.Count ? ChapterLink(summary.Chapters[at + 1]) : null;
        return new ArticleContent(title, rendered.Html, BookNavigation(summary), chapter.Label, previous, next, rendered.Headings);
    }

    private static Link ChapterLink(Chapter chapter) => new(chapter.Label, Book.PageOf(chapter));

    private static IReadOnlyList<Link> BookNavigation(BookSummary summary)
    {
        var links = new List<Link> { new(summary.Title, "book/") };
        foreach (var group in summary.Groups)
        {
            if (group.Heading is { } heading)
                links.Add(new Link(heading, "", IsHeader: true));
            links.AddRange(group.Chapters.Select(ChapterLink));
        }
        return links;
    }

    private static readonly string[] SiteAreas = ["book", "std", "spec", "diagnostics", "download", "releases"];

    /// <summary>
    /// Where a link of the Book's page at <paramref name="pagePath"/> points on the site: a
    /// chapter's file to the chapter's page, relative to the page, an anchor kept; a relative
    /// site route such as <c>../std/io/</c>, <c>../diagnostics/LYR-SEM0001/</c>, <c>../spec/...</c>,
    /// <c>../download/</c>, <c>../releases/</c> to that versioned site URL; another file of the
    /// repository, relative to the Book's directory, to that file on GitHub; a web address or an
    /// anchor as written.
    /// </summary>
    public static string BookLink(BookSummary summary, string pagePath, string target, string gitRef)
    {
        if (target.StartsWith('#') || target.Contains("://", StringComparison.Ordinal)
            || target.StartsWith("mailto:", StringComparison.Ordinal))
            return target;
        var hash = target.IndexOf('#');
        var file = hash < 0 ? target : target[..hash];
        var anchor = hash < 0 ? "" : target[hash..];
        if (summary.Chapters.FirstOrDefault(c => c.File == file) is { } chapter)
            return Layout.Href(pagePath, Book.PageOf(chapter)) + anchor;
        if (TrySiteAreaTarget(file, out var siteTarget))
            return Layout.Href(pagePath, siteTarget) + anchor;
        var repositoryPath = NormalizePath(BookDirectory + "/" + file);
        return RepositoryLink(repositoryPath + anchor, gitRef);
    }

    private static bool TrySiteAreaTarget(string file, out string siteTarget)
    {
        if (file.StartsWith("../", StringComparison.Ordinal))
        {
            var after = file[3..];
            foreach (var area in SiteAreas)
            {
                if (after == area)
                {
                    siteTarget = area + "/";
                    return true;
                }
                if (after.StartsWith(area + "/", StringComparison.Ordinal))
                {
                    if (area == "spec" && after.EndsWith(".md", StringComparison.Ordinal))
                        after = after[..^3] + "/";
                    else if (!after.EndsWith('/') && !after[(after.LastIndexOf('/') + 1)..].Contains('.'))
                        after += "/";
                    siteTarget = after;
                    return true;
                }
            }
        }
        siteTarget = "";
        return false;
    }

    private static string NormalizePath(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else parts.Add(part);
        }
        return string.Join('/', parts);
    }

    /// <summary>What the start page says, around <paramref name="program"/>.</summary>
    public static HomeContent Home(string program, string version = "dev") => new(
        Headline: "Lyric: native programs, plainly written.",
        Lead: "A statically typed language for applications, command-line tools and servers. "
              + "It compiles through C to one binary per program, runs its tasks on coroutines with "
              + "their own stacks, and says in a function's signature what it throws.",
        Primary: new Link("Get started", "book/getting-started/"),
        Secondary: new Link("Read the Book", "book/"),
        Program: program,
        Claims:
        [
            new Claim("Native binaries",
                "A program builds into one executable for Linux, macOS or Windows — no virtual machine to install beside it."),
            new Claim("Concurrency without colouring",
                "A task runs on a stack of its own, so any function may wait for input or output; none is marked async."),
            new Claim("Errors in the signature",
                "A function names what it throws; a caller handles it or passes it on with try — no error leaves unseen."),
        ],
        Entries:
        [
            new Entry(new Link("The Book", "book/"), "The language from the first program to a server, chapter by chapter."),
            new Entry(new Link("Standard library", "std/"), "Every module, type and function of std."),
            new Entry(new Link("Specification", "spec/"), "The rules of the language, precisely."),
        ],
        Status: version == "dev" ? "Development build (dev)" : $"Lyric {version}",
        LegacyNote: "Lyric 5 compiles to native binaries through C. Looking for the archived 1.x–4.x interpreted line (Lyric-Script)? See");

    /// <summary>The download page: install instructions per platform, <c>lyric toolchain</c>,
    /// editor LSP setup, and release links.</summary>
    public static ArticleContent Download()
    {
        const string markdown = """
            Lyric 5 is released as **stable** versions, tagged `vX.Y.Z` on
            [GitHub Releases](https://github.com/lyriclang/lyric/releases), and built continuously as the
            **`dev`** channel, from every change on `develop`: see [Releases](releases/). Windows and Linux
            are tested in full by every change; macOS is tested as far as possible, nightly and for every
            release, and its archive follows those of the other systems, usually within a day. Until it is
            there, `lyric toolchain install` on a Mac takes the newest version that has one for it and says
            that a newer one is not there yet.

            ## Installing

            Take the archive for your system from the newest
            [stable release](https://github.com/lyriclang/lyric/releases/latest), or, for a development build,
            from [the `dev` prerelease](https://github.com/lyriclang/lyric/releases/tag/dev), and unpack it
            where you keep tools. The archives are named `lyric-<version>-<system>`:

            | System | Archive |
            | --- | --- |
            | Linux, x64 | `lyric-<version>-linux-x64.tar.gz` |
            | Linux, ARM64 | `lyric-<version>-linux-arm64.tar.gz` |
            | macOS, Apple Silicon | `lyric-<version>-osx-arm64.tar.gz` |
            | macOS, Intel | `lyric-<version>-osx-x64.tar.gz` |
            | Windows, x64 | `lyric-<version>-win-x64.zip` |

            An archive holds the toolchain at its top level, with no folder around it: the `lyric` command
            beside `stdlib5/` and `runtime/`. So unpack it into a directory of its own and put that
            directory on your `PATH`. Each archive has a `.minisig` signature beside it; the release lists
            how to check one by hand.

            ### Linux and macOS

            ```sh
            mkdir -p ~/.local/lyric
            tar -xzf lyric-*-linux-x64.tar.gz -C ~/.local/lyric   # the archive of your system
            export PATH="$HOME/.local/lyric:$PATH"
            ```

            ### Windows (x64)

            ```powershell
            Expand-Archive -Path lyric-*-win-x64.zip -DestinationPath "$env:LOCALAPPDATA\lyric"
            ```

            Then add that directory to your `PATH`: in Windows Settings, search for "environment variables",
            choose "Edit environment variables for your account", and add it to the `Path` of your user.

            ### C compiler and verification

            Lyric compiles programs through C into native binaries. Install the pinned `zig` C compiler
            with `lyric toolchain install zig` (or ensure `zig`, `clang`, or `gcc` is on `PATH`, or
            set `LYRIC_CC`), then verify your installation:

            ```sh
            lyric --version
            ```

            For signature verification keys and step-by-step setup, see [Getting started](book/getting-started/).

            ## Managing toolchains

            `lyric toolchain` manages side-by-side toolchain installations under `~/.lyric` (or
            `LYRIC_HOME`), verifying signatures and hashes before activating them:

            ```sh
            lyric toolchain install stable       # or dev, or a version number
            lyric toolchain install zig          # installs the pinned Zig C compiler
            lyric toolchain list                 # installed toolchains (--available for channels)
            lyric toolchain default <version>    # sets the default toolchain
            lyric toolchain update               # installs the newest build on the active channel
            ```

            Pin a package's minimum toolchain in `lyric.toml`:

            ```toml
            [package]
            name = "hello"
            version = "0.1.0"
            toolchain = "5.0"
            ```

            ## Editor setup (LSP and debugger)

            The toolchain ships both a Language Server Protocol server (`lyric lsp`) and a Debug
            Adapter Protocol bridge (`lyric dap` over `lldb-dap`):

            - **Diagnostics, hover, go-to-definition, completion, rename, and quick fixes**: run `lyric lsp`
              over stdio.
            - **Source-level debugging**: run `lyric dap` with `lldb-dap` installed beside the toolchain.
            - **IDE extensions**: install the Lyric extension for VS Code or JetBrains IDEs, or point any
              LSP-capable editor (such as Neovim or Helix) at `lyric lsp`:

            ```toml
            # Example editor LSP command
            command = "lyric"
            args = ["lsp"]
            ```

            ## Releases

            Read the changelog on [Releases](releases/) or download release archives and checksums from
            [GitHub Releases](https://github.com/lyriclang/lyric/releases).
            """;

        var rendered = Markdown.Render(markdown, target =>
            target.Contains("://", StringComparison.Ordinal) || target.StartsWith('#')
                ? target
                : Layout.Href(DownloadPath, target));
        var nav = rendered.Headings
            .Where(h => h.Level == 2)
            .Select(h => new Link(h.Text, "#" + h.Anchor))
            .ToList();
        return new ArticleContent("Download", rendered.Html, nav, "Download", OnThisPage: rendered.Headings);
    }

    [GeneratedRegex(@"\[`design/v5/[^`]+`\]\(design/v5/[^)]+\)")]
    private static partial Regex InternalPlanLink();

    [GeneratedRegex(@"`design/v5/[^`]+`")]
    private static partial Regex InternalDesignCode();

    [GeneratedRegex(@"\*\*([^*\n]+?)\s*\(M\d+[a-c]?\*\*\s*—[\s\S]*?\*\*\):\*\*")]
    private static partial Regex MilestoneBoldHeading();

    /// <summary>The releases page: every version's section of the changelog, from the first
    /// <c>## </c> heading on, with the versions as the side navigation.</summary>
    public static ArticleContent Releases(string changelog, string gitRef)
    {
        var start = changelog.IndexOf("\n## ", StringComparison.Ordinal);
        var sections = start < 0 ? "" : SanitizeReleasesMarkdown(changelog[(start + 1)..]);
        var rendered = Markdown.Render(sections, target => RepositoryLink(target, gitRef));
        var versions = rendered.Headings
            .Where(h => h.Level == 2)
            .Select(h => new Link(h.Text, "#" + h.Anchor))
            .ToList();
        return new ArticleContent("Releases", rendered.Html, versions, "Releases");
    }

    private static string SanitizeReleasesMarkdown(string markdown)
    {
        var text = MilestoneBoldHeading().Replace(markdown, "**$1:**");
        text = InternalPlanLink().Replace(text, "the implementation plan");
        text = InternalDesignCode().Replace(text, "internal notes");
        return text;
    }

    /// <summary>
    /// Where a link of a repository file points on the site: a web address or an anchor as
    /// written, a path into the repository to that file on GitHub at <paramref name="gitRef"/>.
    /// The repository's documents are not pages of the site, and a version's page keeps
    /// pointing at the files as they were for it.
    /// </summary>
    public static string RepositoryLink(string target, string gitRef)
    {
        if (target.StartsWith('#') || target.Contains("://", StringComparison.Ordinal)
            || target.StartsWith("mailto:", StringComparison.Ordinal))
            return target;
        var path = target.StartsWith("./", StringComparison.Ordinal) ? target[2..] : target.TrimStart('/');
        return $"{Layout.Repository}/blob/{gitRef}/{path}";
    }

    /// <summary>The top-level function <paramref name="name"/> of a Lyric file, from its
    /// <c>fn</c> line to the closing brace at the start of a line.</summary>
    public static string FunctionOf(string source, string name)
    {
        var lines = source.ReplaceLineEndings("\n").Split('\n');
        var first = Array.FindIndex(lines, l => l.StartsWith($"fn {name}(", StringComparison.Ordinal));
        if (first < 0) throw new InvalidDataException($"no top-level fn {name}");
        var last = Array.FindIndex(lines, first, l => l == "}");
        if (last < 0) throw new InvalidDataException($"fn {name} has no closing brace at the start of a line");
        return string.Join('\n', lines[first..(last + 1)]);
    }
}
