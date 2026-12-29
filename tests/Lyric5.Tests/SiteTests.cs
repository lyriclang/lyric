using System.Globalization;
using System.Text.RegularExpressions;
using Lyric5.Doc;
using Lyric5.Site;
using Lyric5.Toolchain;

namespace Lyric5.Tests;

/// <summary>
/// The website's renderer and its tool: each page form against its golden
/// (<c>site/golden/*.html</c>; <c>LYRIC_UPDATE_SNAPSHOTS=1</c> rewrites them), the built site with
/// no link that leads nowhere and no request to another host, the palette's contrast, and the
/// highlighting of Lyric code by the compiler's lexer.
/// </summary>
public partial class SiteTests
{
    private static readonly string Root = RuntimeLayout.FindRoot(AppContext.BaseDirectory);
    private static readonly string Golden = Path.Combine(Root, "tests", "Lyric5.Tests", "site", "golden");

    private const string Program = "fn add(a: int, b: int): int {\n    return a + b; // the sum\n}";

    private const string Changelog = """
        # Changelog

        What this file is.

        ## v2.0.0 — today

        - **A change** ([the plan](design/plan.md)), shown:

        ```lyric
        let total = 1 + 2;
        ```

        ## v1.0.0

        The first. See [README](README.md#versioning), [Rust](https://www.rust-lang.org/) and [above](#v2.0.0-today).
        """;

    private static SiteContext Site(params string[] pages) => new("dev", pages, SiteContext.DefaultAreas);

    internal static void MatchesGolden(string name, string actual)
    {
        var path = Path.Combine(Golden, name + ".html");
        if (Environment.GetEnvironmentVariable("LYRIC_UPDATE_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(Golden);
            File.WriteAllText(path, actual);
        }
        Assert.True(File.Exists(path), $"no golden at {path}; set LYRIC_UPDATE_SNAPSHOTS=1 to write it");
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual);
    }

    [Fact]
    public void The_start_page_matches_its_golden()
    {
        var site = Site(SiteBuilder.HomePath, SiteBuilder.ReleasesPath);
        MatchesGolden("home", Pages.Home(site, SiteBuilder.HomePath, SiteBuilder.Home(Program)));
    }

    [Fact]
    public void An_article_page_matches_its_golden()
    {
        var site = Site(SiteBuilder.HomePath, SiteBuilder.ReleasesPath);
        MatchesGolden("article", Pages.Article(site, SiteBuilder.ReleasesPath, SiteBuilder.Releases(Changelog, "v2.0.0")));
    }

    [Fact]
    public void A_reference_page_matches_its_golden()
    {
        const string path = "std/collections/List/index.html";
        var site = Site(SiteBuilder.HomePath, path);
        var text = Markdown.Render("# List\n\nA growable array.\n\n## Methods\n\n### push\n\nAppends a value.\n\n```lyric\nxs.push(1);\n```\n", dropTitle: true);
        var page = new ReferenceContent("List", text.Html,
            [new Link("std.collections", "std/collections/"), new Link("List", "std/collections/List/")],
            "std.collections", text.Headings);
        MatchesGolden("reference", Pages.Reference(site, path, page));
    }

    private static readonly BookSummary Summary =
        Book.ReadSummary("# The Book\n\n- [Start](start.md)\n- [Next steps](next.md)\n- [Last](last.md)\n", "SUMMARY.md");

    private const string Chapter = """
        # Next steps

        After [the start](start.md#install), and before [the last](last.md); the
        [grammar](../Grammar.md) is elsewhere.

        ```lyric,no_run
        let x = 1;
        ```

        ```lyric
        println(2);
        ```

        ```output
        2
        ```
        """;

    [Fact]
    public void A_book_page_matches_its_golden()
    {
        var paths = new[] { SiteBuilder.HomePath, SiteBuilder.BookPath }
            .Concat(Summary.Chapters.Select(c => SiteContext.FileOf(Book.PageOf(c))));
        var site = Site([.. paths]);
        var chapter = Summary.Chapters[1];
        var path = SiteContext.FileOf(Book.PageOf(chapter));
        MatchesGolden("book", Pages.Article(site, path, SiteBuilder.BookChapter(Summary, chapter, Chapter, "main")));
    }

    [Fact]
    public void A_book_page_links_its_neighbours_and_shows_no_fence_kind()
    {
        var html = SiteBuilder.BookChapter(Summary, Summary.Chapters[1], Chapter, "main").Html;
        Assert.Contains("<a href=\"../../book/start/#install\">the start</a>", html);
        Assert.Contains("<a href=\"../../book/last/\">the last</a>", html);
        Assert.Contains("<a href=\"https://github.com/lyriclang/lyric/blob/main/docs/Grammar.md\">grammar</a>", html);
        Assert.Contains("<pre class=\"output\"><code>2</code></pre>", html);
        Assert.DoesNotContain("no_run", html);

        var first = SiteBuilder.BookChapter(Summary, Summary.Chapters[0], "# Start\n", "main");
        Assert.Equal(new Link("The Book", "book/"), first.Previous);
        Assert.Equal(new Link("Next steps", "book/next/"), first.Next);
        Assert.Null(SiteBuilder.BookChapter(Summary, Summary.Chapters[2], "# Last\n", "main").Next);
    }

    [Fact]
    public void The_built_start_page_leads_into_the_Book()
    {
        var home = SiteBuilder.Build(Root, "dev", "main").Single(p => p.Path == SiteBuilder.HomePath).Html;
        Assert.Contains("<a class=\"button primary\" href=\"book/getting-started/\">Get started</a>", home);
        Assert.Contains("<a class=\"button\" href=\"book/\">Read the Book</a>", home);
        Assert.Contains("<a href=\"book/\">Book</a>", home);
    }

    [Fact]
    public void The_built_site_carries_the_std_and_its_header_leads_there()
    {
        var pages = SiteBuilder.Build(Root, "dev", "main");
        var paths = pages.Select(p => p.Path).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("std/index.html", paths);
        Assert.Contains("std/collections/index.html", paths);
        Assert.Contains("std/collections/List/index.html", paths);
        Assert.Contains("id=\"method.push\"", pages.Single(p => p.Path == "std/collections/List/index.html").Html);
        Assert.Contains("<a href=\"std/\">std</a>", pages.Single(p => p.Path == SiteBuilder.HomePath).Html);
    }

    /// <summary>The site of the repository, built into a fresh directory.</summary>
    private static string BuildSite()
    {
        var output = Path.Combine(Path.GetTempPath(), "lyric5-site-" + Guid.NewGuid().ToString("N"));
        SiteWriter.Write(Path.Combine(output, "dev"), SiteBuilder.Build(Root, "dev", "main"));
        return output;
    }

    /// <summary>Every relative link of a built site that reaches no written file or no anchor
    /// there, and how many links were looked at.</summary>
    internal static (List<string> Broken, int Checked) LinksOf(string output) => SiteCheck.Links(output);

    [Fact]
    public void The_built_site_has_no_link_that_leads_nowhere()
    {
        var output = BuildSite();
        try
        {
            var (broken, checkedLinks) = LinksOf(output);
            Assert.True(broken.Count == 0, "links that lead nowhere:\n  " + string.Join("\n  ", broken));
            Assert.True(checkedLinks > 20, $"only {checkedLinks} links were checked");
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    /// <summary>The check the publishing workflow runs over the built tree: a good tree passes, a
    /// link to a missing page, a missing anchor and a stylesheet from another host are each found.</summary>
    [Fact]
    public void The_site_check_finds_what_would_break_on_the_published_site()
    {
        var output = Directory.CreateTempSubdirectory("lyric5-site-check").FullName;
        try
        {
            void Write(string path, string text)
            {
                var file = Path.Combine(output, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text);
            }
            Write("index.html", "<a href=\"book/\">Book</a> <a href=\"book/#start\">start</a> <a href=\"/legacy/\">old</a> <a href=\"https://example.org/\">x</a>");
            Write("book/index.html", "<h1 id=\"start\">Start</h1> <a href=\"../\">home</a>");
            Write("site.css", "body { font-family: Inter; }");

            var good = SiteCheck.Run(output);
            Assert.True(good.Passed, string.Join("\n", good.Broken.Concat(good.External)));
            Assert.Equal(3, good.Checked);

            Write("book/index.html", "<h1 id=\"begin\">Start</h1> <a href=\"../spec/\">spec</a> <link rel=\"stylesheet\" href=\"https://fonts.example/a.css\">");
            Write("site.css", "@import url(\"https://fonts.example/b.css\");");
            var bad = SiteCheck.Run(output);
            Assert.False(bad.Passed);
            Assert.Equal(["book/index.html: ../spec/", "index.html: book/#start (no such anchor)"],
                bad.Broken.Select(b => b.Replace('\\', '/')).Order(StringComparer.Ordinal));
            // The link element, and in the stylesheet both the @import and its url().
            Assert.Equal(3, bad.External.Count);
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    [Fact]
    public void No_page_asks_another_host_for_anything()
    {
        var output = BuildSite();
        try
        {
            var offenders = SiteCheck.External(output);
            Assert.True(offenders.Count == 0, "requests to another host:\n  " + string.Join("\n  ", offenders));
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    [GeneratedRegex("url\\(\\s*\"(?<path>[^\"]+)\"\\s*\\)")]
    private static partial Regex CssUrl();

    [Fact]
    public void Every_font_the_stylesheet_names_is_shipped_with_its_licence()
    {
        var files = Theme.Files().Select(f => f.Path).ToHashSet();
        var urls = CssUrl().Matches(Theme.Text(Theme.Stylesheet)).Select(m => m.Groups["path"].Value).ToList();

        Assert.True(urls.Count >= 5, $"the stylesheet names {urls.Count} files");
        Assert.All(urls, url => Assert.Contains(url, files));
        Assert.Contains("fonts/Inter-LICENSE.txt", files);
        Assert.Contains("fonts/JetBrainsMono-OFL.txt", files);
    }

    [GeneratedRegex("--(?<name>[a-z]+):\\s*(?<value>#[0-9a-f]{6});")]
    private static partial Regex Colour();

    /// <summary>The colours of the block that opens with <paramref name="selector"/>.</summary>
    private static Dictionary<string, string> Palette(string css, string selector)
    {
        var start = css.IndexOf(selector + " {", StringComparison.Ordinal);
        Assert.True(start >= 0, $"no block {selector}");
        var end = css.IndexOf('}', start);
        return Colour().Matches(css[start..end]).ToDictionary(m => m.Groups["name"].Value, m => m.Groups["value"].Value);
    }

    private static readonly string Css = Theme.Text(Theme.Stylesheet);

    [Fact]
    public void The_palette_is_the_one_of_the_design()
    {
        var light = Palette(Css, ":root");
        var dark = Palette(Css, ":root[data-theme=\"dark\"]");
        Assert.Equal(("#ffffff", "#16181d", "#535a69", "#e1e4e9", "#f4f5f7", "#6440c4"),
            (light["bg"], light["text"], light["muted"], light["line"], light["surface"], light["accent"]));
        Assert.Equal(("#111317", "#e7e9ee", "#a3aab6", "#2b2f37", "#181b21", "#b29aff"),
            (dark["bg"], dark["text"], dark["muted"], dark["line"], dark["surface"], dark["accent"]));
        // The system's dark and the switch's dark are one palette.
        Assert.Equal(dark, Palette(Css, ":root:not([data-theme=\"light\"])"));
    }

    [Theory]
    [InlineData(":root")]
    [InlineData(":root[data-theme=\"dark\"]")]
    public void Every_text_colour_reads_at_4_5_to_1_on_its_grounds(string selector)
    {
        var palette = Palette(Css, selector);
        (string Fore, string Back)[] pairs =
        [
            ("text", "bg"), ("muted", "bg"), ("accent", "bg"), ("literal", "bg"),
            ("text", "surface"), ("muted", "surface"), ("accent", "surface"), ("literal", "surface"),
            ("bg", "accent"),
        ];
        var low = pairs
            .Select(p => (p.Fore, p.Back, Ratio: Contrast(palette[p.Fore], palette[p.Back])))
            .Where(p => p.Ratio < 4.5)
            .Select(p => $"{p.Fore} on {p.Back}: {p.Ratio.ToString("0.00", CultureInfo.InvariantCulture)}:1")
            .ToList();
        Assert.True(low.Count == 0, "below 4.5:1:\n  " + string.Join("\n  ", low));
    }

    /// <summary>The contrast ratio of two colours as WCAG 2 defines it.</summary>
    private static double Contrast(string a, string b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(string hex)
    {
        double Channel(int at)
        {
            var c = int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber) / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }

    [Fact]
    public void Lyric_code_is_marked_by_its_tokens()
    {
        const string source = "fn main(): int throws Error {\n    let s = \"hi\"; // greet\n    return 42;\n}";
        var html = Highlighter.Highlight(source);

        Assert.Contains("<span class=\"kw\">fn</span>", html);
        Assert.Contains("<span class=\"kw\">throws</span>", html);
        Assert.Contains("<span class=\"ty\">int</span>", html);
        Assert.Contains("<span class=\"ty\">Error</span>", html);
        Assert.Contains("<span class=\"str\">\"hi\"</span>", html);
        Assert.Contains("<span class=\"com\">// greet</span>", html);
        Assert.Contains("<span class=\"num\">42</span>", html);
        Assert.Equal(source, Unmarked(html));
    }

    [Fact]
    public void Code_the_lexer_refuses_stays_unmarked()
    {
        const string source = "let s = \"never closed <b>";
        Assert.Equal(Html.Text(source), Highlighter.Highlight(source));
    }

    private static string Unmarked(string html) =>
        Regex.Replace(html, "<[^>]+>", "").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");

    [Fact]
    public void Code_fences_highlight_lyric_toml_and_shell_and_render_copy_buttons()
    {
        var html = Markdown.Render("```lyric,no_run\nlet x = 1;\n```\n\n```toml\n[package]\nname = \"a\"\n```\n\n```sh\n$ export PATH=\"$HOME/bin:$PATH\"\nlyric --version # check\n```\n").Html;
        Assert.Contains("<div class=\"code-block\"><pre><code class=\"language-lyric\"><span class=\"kw\">let</span> x = <span class=\"num\">1</span>;</code></pre><button class=\"copy-code\" type=\"button\" aria-label=\"Copy code\" hidden=\"hidden\">Copy</button></div>", html);
        Assert.Contains("<code class=\"language-toml\"><span class=\"kw\">[package]</span>\n<span class=\"ty\">name</span> = <span class=\"str\">\"a\"</span></code></pre>", html);
        Assert.Contains("<code class=\"language-sh\"><span class=\"com\">$</span> <span class=\"kw\">export</span> PATH=<span class=\"str\">\"$HOME/bin:$PATH\"</span>\n<span class=\"kw\">lyric</span> --version <span class=\"com\"># check</span></code></pre>", html);
    }

    [Fact]
    public void A_snippet_that_must_fail_or_panic_says_so_and_links_the_code()
    {
        var fails = Markdown.Render("```lyric,compile_fail=LYR-SEM0138\nlet x = f();\n```\n",
            diagnosticHref: code => $"../../diagnostics/{code}/").Html;
        Assert.Contains("<p class=\"snippet-note fails\">Does not compile — the compiler reports <a href=\"../../diagnostics/LYR-SEM0138/\"><code>LYR-SEM0138</code></a></p>\n<div class=\"code-block\"><pre class=\"fails\">", fails);

        var panics = Markdown.Render("```lyric,should_panic=LYR-RT0002\nlet x: int8 = 127;\nprintln(f\"{x + 1}\");\n```\n",
            diagnosticHref: code => $"../../diagnostics/{code}/").Html;
        Assert.Contains("<p class=\"snippet-note fails\">Panics at run time with <a href=\"../../diagnostics/LYR-RT0002/\"><code>LYR-RT0002</code></a></p>", panics);

        var noRun = Markdown.Render("```lyric,no_run\nlet x = 1;\n```\n").Html;
        Assert.Contains("<p class=\"snippet-note no-run\">Compiles; not run here</p>", noRun);

        var ignored = Markdown.Render("```lyric,ignore\npseudocode();\n```\n").Html;
        Assert.Contains("<p class=\"snippet-note no-run\">Not compiled or run here</p>", ignored);

        var runs = Markdown.Render("```lyric\nlet x = 1;\n```\n").Html;
        Assert.DoesNotContain("snippet-note", runs);
    }

    [Theory]
    [InlineData("design/plan.md", "https://github.com/lyriclang/lyric/blob/main/design/plan.md")]
    [InlineData("README.md#versioning", "https://github.com/lyriclang/lyric/blob/main/README.md#versioning")]
    [InlineData("./docs/Grammar.md", "https://github.com/lyriclang/lyric/blob/main/docs/Grammar.md")]
    [InlineData("#v1-0-0", "#v1-0-0")]
    [InlineData("https://www.rust-lang.org/", "https://www.rust-lang.org/")]
    public void A_link_into_the_repository_points_at_its_file_on_GitHub(string target, string expected) =>
        Assert.Equal(expected, SiteBuilder.RepositoryLink(target, "main"));

    [Fact]
    public void A_page_the_version_lacks_is_named_not_linked()
    {
        var book = new Link("Book", "book/");
        Assert.Equal("<span class=\"pending\">Book</span>", Layout.Anchor(Site("index.html"), "index.html", book));
        var site = Site("index.html", "book/index.html", "releases/index.html");
        Assert.Equal("<a href=\"book/\">Book</a>", Layout.Anchor(site, "index.html", book));
        Assert.Equal("<a href=\"../book/\">Book</a>", Layout.Anchor(site, "releases/index.html", book));
        Assert.Equal("<a href=\"../\">Home</a>", Layout.Anchor(site, "releases/index.html", new Link("Home", "")));
    }

    [Fact]
    public void The_start_page_shows_a_self_contained_modern_hero_program()
    {
        var program = SiteBuilder.HeroProgram;
        Assert.Contains("fn main(): void", program);
        Assert.Contains("::", program);
        Assert.Contains(" & ", program);
        var lines = program.ReplaceLineEndings("\n").Split('\n');
        Assert.All(lines, line => Assert.True(line.Length <= 72, $"Hero line exceeds 72 columns ({line.Length}): {line}"));
        Assert.Contains("<span class=\"kw\">fn</span>", Highlighter.Highlight(program));

        var dir = PackageFixture.Package(("lyric.toml", PackageFixture.AppManifest), ("src/main.lyr", program));
        var project = Lyric5.Build.Project.ProgramsOf(dir)![0];
        var compiler = CCompiler.Locate() ?? throw new InvalidOperationException("no C compiler");
        var (exit, built) = Lyric5.Build.Pipeline.Build(
            new Lyric5.Build.BuildRequest(project, BuildProfile.Of(Profile.Debug), Target.Host, compiler, "5.0.0-test"),
            TextWriter.Null);
        Assert.Equal(0, exit);
        Assert.NotNull(built);
        var ran = ProcessRunner.Run(built!, [], TimeSpan.FromMinutes(1));
        Assert.Equal(0, ran.ExitCode);
        Assert.Contains("== 8080: true", ran.Stdout);
    }

    [Fact]
    public void The_built_start_page_has_status_badge_and_legacy_comparison()
    {
        var home = SiteBuilder.Build(Root, "dev", "main").Single(p => p.Path == SiteBuilder.HomePath).Html;
        Assert.Contains("Development build (dev)", home);
        Assert.Contains("href=\"/legacy/\"", home);
        Assert.Contains("Lyric-Script", home);
        Assert.Contains("<a href=\"download/\">Download</a>", home);
    }

    [Fact]
    public void The_download_page_is_built_with_install_toolchain_lsp_and_active_nav()
    {
        var pages = SiteBuilder.Build(Root, "dev", "main");
        var download = pages.Single(p => p.Path == SiteBuilder.DownloadPath).Html;
        Assert.Contains("<a class=\"current\" href=\"../download/\">Download</a>", download);
        Assert.Contains("Linux", download);
        Assert.Contains("macOS", download);
        Assert.Contains("Windows", download);
        Assert.Contains("lyric toolchain", download);
        Assert.Contains("lyric lsp", download);
        Assert.Contains("href=\"../releases/\"", download);
        Assert.Contains("https://github.com/lyriclang/lyric/releases", download);
    }

    [Fact]
    public void The_releases_page_renders_clean_bold_without_raw_markers_or_internal_paths()
    {
        var releases = SiteBuilder.Build(Root, "dev", "main").Single(p => p.Path == SiteBuilder.ReleasesPath).Html;
        Assert.DoesNotContain("**", releases);
        Assert.DoesNotContain("design/v5", releases);
        Assert.Contains("<strong>A runtime in C:</strong>", releases);
    }

    [Theory]
    [InlineData("../std/io/", "../../std/io/")]
    [InlineData("../diagnostics/LYR-SEM0001/", "../../diagnostics/LYR-SEM0001/")]
    [InlineData("../spec/01-lexical/", "../../spec/01-lexical/")]
    [InlineData("../spec/01-lexical.md#top", "../../spec/01-lexical/#top")]
    [InlineData("../download/", "../../download/")]
    [InlineData("../releases/", "../../releases/")]
    [InlineData("../book/", "../../book/")]
    [InlineData("../Grammar.md", "https://github.com/lyriclang/lyric/blob/main/docs/Grammar.md")]
    public void BookLink_resolves_site_routes_to_versioned_urls_and_repo_files_to_GitHub(string target, string expected)
    {
        var link = SiteBuilder.BookLink(Summary, "book/next/index.html", target, "main");
        Assert.Equal(expected, link);
    }

    [Fact]
    public void Book_summary_part_headers_and_chapter_toc_and_heading_anchors_render()
    {
        var summary = Book.ReadSummary("# Book\n\n## Part I: Basics\n\n- [First](first.md)\n", "SUMMARY.md");
        var site = Site(SiteBuilder.HomePath, SiteBuilder.BookPath, "book/first/index.html", "diagnostics/LYR-SEM0001/index.html");
        var article = SiteBuilder.BookChapter(summary, summary.Chapters[0], "# First\n\n## Section A\n\n### Sub B\n\n```lyric,compile_fail=LYR-SEM0001\nlet x = 1;\n```\n", "main");
        var html = Pages.Article(site, "book/first/index.html", article);

        Assert.Contains("<li class=\"sidebar-group\">Part I: Basics</li>", html);
        Assert.DoesNotContain("<a href=\"\">Part I: Basics</a>", html);
        Assert.Contains("<aside class=\"on-this-page\" aria-label=\"On this page\">", html);
        Assert.Contains("<li class=\"level-2\"><a href=\"#section-a\">Section A</a></li>", html);
        Assert.Contains("<li class=\"level-3\"><a href=\"#sub-b\">Sub B</a></li>", html);
        Assert.Contains("<h2 id=\"section-a\">Section A<a class=\"heading-anchor\" href=\"#section-a\"", html);
        Assert.Contains("href=\"../../diagnostics/LYR-SEM0001/\"", html);
    }

    [Fact]
    public void Std_pages_have_breadcrumbs_hide_empty_toc_link_diagnostics_and_link_signature_types()
    {
        var pages = SiteBuilder.Build(Root, "dev", "main");
        var stdIndex = pages.Single(p => p.Path == "std/index.html").Html;
        Assert.DoesNotContain("<aside class=\"on-this-page\"", stdIndex);

        var stdIo = pages.Single(p => p.Path == "std/io/index.html").Html;
        Assert.Contains("<nav class=\"breadcrumbs\" aria-label=\"Breadcrumb\">", stdIo);
        Assert.Contains("<a href=\"../../std/\">std</a>", stdIo);
        Assert.Contains("<span aria-current=\"page\">std.io</span>", stdIo);

        var stdFile = pages.Single(p => p.Path == "std/fs/File/index.html").Html;
        Assert.Contains("<a href=\"../../../std/\">std</a>", stdFile);
        Assert.Contains("<a href=\"../../../std/fs/\">std.fs</a>", stdFile);
        Assert.Contains("<span aria-current=\"page\">File</span>", stdFile);
        Assert.Contains("<a href=\"../../../std/io/IoError/\"><span class=\"ty\">IoError</span></a>", stdFile);

        var stdCore = pages.Single(p => p.Path == "std/core/index.html").Html;
        Assert.Contains("<a href=\"../../diagnostics/LYR-RT0008/\"><code>LYR-RT0008</code></a>", stdCore);
    }

    [Fact]
    public void Assets_contain_mobile_diag_nowrap_topbar_nowrap_subpath_switcher_copy_and_shortcuts()
    {
        Assert.Contains("table.codes td:first-child", Css);
        Assert.Contains("white-space: nowrap;", Css);
        Assert.Contains("flex-wrap: nowrap;", Css);

        var versionJs = Theme.Text(Theme.VersionScript);
        Assert.Contains("location.pathname.slice", versionJs);
        Assert.Contains("method: \"HEAD\"", versionJs);

        var navJs = Theme.Text(Theme.NavScript);
        Assert.Contains("copy-code", navJs);
        Assert.Contains("writeText", navJs);

        var searchJs = Theme.Text(Theme.SearchScript);
        Assert.Contains("key.toLowerCase() === \"k\"", searchJs);
        Assert.Contains("key === \"/\"", searchJs);
    }
}
