using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Lyric5.Doc;

/// <summary>One heading of a page, for its contents and the navigation.</summary>
/// <param name="Anchor">The heading's id, without the leading <c>#</c>.</param>
public sealed record Heading(int Level, string Text, string Anchor);

/// <summary>A rendered Markdown document.</summary>
public sealed record RenderedMarkdown(string Html, IReadOnlyList<Heading> Headings);

/// <summary>
/// Markdown to HTML, with pipe tables and an id on every heading. A code block fenced as
/// <c>lyric</c> — its info string's first word — is highlighted by <see cref="Highlighter"/>, with a
/// note above it when it must not compile, panics, or is not run; <c>toml</c> and
/// <c>sh</c>/<c>bash</c> fences are highlighted too; a block fenced as <c>output</c> or
/// <c>diagnostic</c> is what a program printed, set apart from code; every other block is written
/// as escaped text.
/// </summary>
public static partial class Markdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseAutoIdentifiers()
        .Build();

    /// <summary>Heading ids as GitHub writes them — <c>## 8.5 Inline functions</c> is
    /// <c>85-inline-functions</c> —, for text whose links were written against GitHub.</summary>
    private static readonly MarkdownPipeline GitHubPipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseAutoIdentifiers(Markdig.Extensions.AutoIdentifiers.AutoIdentifierOptions.GitHub)
        .Build();

    [GeneratedRegex(@"^LYR-[A-Z]+\d{4}$")]
    private static partial Regex DiagnosticCodeExact();

    [GeneratedRegex(@"\bLYR-[A-Z]+\d{4}\b")]
    private static partial Regex DiagnosticCode();

    /// <summary>Renders <paramref name="markdown"/>.</summary>
    /// <param name="link">Rewrites each link's target; <c>null</c> leaves the targets as written.</param>
    /// <param name="dropTitle">Leaves the first level-1 heading out of the HTML, for a page form
    /// that writes the title itself; it is still in <see cref="RenderedMarkdown.Headings"/>.</param>
    /// <param name="gitHubAnchors">Gives the headings GitHub's ids instead of the site's own.</param>
    /// <param name="diagnosticHref">Resolves a diagnostic code such as <c>LYR-SEM0001</c> to its page URL.</param>
    /// <param name="autoLinkDiagnostics">Links diagnostic codes found in prose and inline code.</param>
    public static RenderedMarkdown Render(string markdown, Func<string, string>? link = null, bool dropTitle = false,
        bool gitHubAnchors = false, Func<string, string?>? diagnosticHref = null, bool autoLinkDiagnostics = false)
    {
        var pipeline = gitHubAnchors ? GitHubPipeline : Pipeline;
        var document = Markdig.Markdown.Parse(markdown, pipeline);

        if (link is not null)
        {
            foreach (var inline in document.Descendants<LinkInline>())
                if (!string.IsNullOrEmpty(inline.Url))
                    inline.Url = link(inline.Url);
        }

        if (autoLinkDiagnostics && diagnosticHref is not null)
            LinkDiagnosticCodes(document, diagnosticHref);

        var headings = document.Descendants<HeadingBlock>()
            .Select(h => new Heading(h.Level, PlainText(h.Inline), h.GetAttributes().Id ?? ""))
            .ToArray();

        if (dropTitle && document.OfType<HeadingBlock>().FirstOrDefault(h => h.Level == 1) is { } title)
            document.Remove(title);

        var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        pipeline.Setup(renderer);
        renderer.ObjectRenderers.ReplaceOrAdd<CodeBlockRenderer>(new HighlightingCodeBlockRenderer(diagnosticHref));
        renderer.ObjectRenderers.ReplaceOrAdd<HeadingRenderer>(new AnchorHeadingRenderer());
        renderer.Render(document);
        writer.Flush();
        return new RenderedMarkdown(writer.ToString().ReplaceLineEndings("\n"), headings);
    }

    private static void LinkDiagnosticCodes(MarkdownDocument document, Func<string, string?> diagnosticHref)
    {
        foreach (var leaf in document.Descendants<LeafBlock>())
        {
            if (leaf is CodeBlock || leaf.Inline is null) continue;
            RewriteContainer(leaf.Inline, diagnosticHref);
        }
    }

    private static void RewriteContainer(ContainerInline container, Func<string, string?> diagnosticHref)
    {
        var current = container.FirstChild;
        while (current is not null)
        {
            var next = current.NextSibling;
            switch (current)
            {
                case LinkInline:
                    break;
                case CodeInline code when DiagnosticCodeExact().IsMatch(code.Content)
                    && diagnosticHref(code.Content) is { } href:
                    var wrapped = new LinkInline { Url = href };
                    wrapped.AppendChild(new CodeInline(code.Content));
                    code.ReplaceBy(wrapped);
                    break;
                case LiteralInline lit:
                    RewriteLiteral(lit, diagnosticHref);
                    break;
                case ContainerInline nested:
                    RewriteContainer(nested, diagnosticHref);
                    break;
            }
            current = next;
        }
    }

    private static void RewriteLiteral(LiteralInline lit, Func<string, string?> diagnosticHref)
    {
        var text = lit.Content.ToString();
        var matches = DiagnosticCode().Matches(text);
        if (matches.Count == 0) return;

        var replacements = new List<Inline>();
        var pos = 0;
        var changed = false;
        foreach (Match m in matches)
        {
            if (diagnosticHref(m.Value) is not { } href) continue;
            changed = true;
            if (m.Index > pos)
                replacements.Add(new LiteralInline(text[pos..m.Index]));
            var anchor = new LinkInline { Url = href };
            anchor.AppendChild(new CodeInline(m.Value));
            replacements.Add(anchor);
            pos = m.Index + m.Length;
        }
        if (!changed) return;
        if (pos < text.Length)
            replacements.Add(new LiteralInline(text[pos..]));

        Inline anchorPoint = lit;
        for (var i = 0; i < replacements.Count; i++)
        {
            if (i == 0)
            {
                lit.ReplaceBy(replacements[0]);
                anchorPoint = replacements[0];
            }
            else
            {
                anchorPoint.InsertAfter(replacements[i]);
                anchorPoint = replacements[i];
            }
        }
    }

    /// <summary>The text of an inline sequence without its markup: emphasis and code give their
    /// content, so a heading reads the same in the navigation as on the page.</summary>
    private static string PlainText(ContainerInline? inline)
    {
        if (inline is null) return "";
        var sb = new StringBuilder();
        foreach (var child in inline.Descendants())
            sb.Append(child switch
            {
                LiteralInline literal => literal.Content.ToString(),
                CodeInline code => code.Content,
                _ => "",
            });
        return sb.ToString();
    }

    /// <summary>The first word of a fence's info string: <c>lyric</c> in <c>```lyric,no_run</c>.</summary>
    internal static string FenceLanguage(string? info)
    {
        if (string.IsNullOrEmpty(info)) return "";
        var end = info.AsSpan().IndexOfAny(", \t");
        return end < 0 ? info : info[..end];
    }

    /// <summary>What a reader is told above a snippet that is not a whole working program: one that
    /// must fail or panic says so and with which code, one that only compiles or is skipped says so.</summary>
    internal static (string Class, string Html)? SnippetNote(string? info, Func<string, string?>? diagnosticHref = null)
    {
        if (string.IsNullOrEmpty(info)) return null;
        foreach (var part in info.Split(','))
        {
            var word = part.Trim();
            if (word.StartsWith("compile_fail=", StringComparison.Ordinal))
            {
                var code = word["compile_fail=".Length..];
                return ("fails", $"Does not compile — the compiler reports {CodeHtml(code, diagnosticHref)}");
            }
            if (word == "compile_fail") return ("fails", "Does not compile");
            if (word.StartsWith("should_panic=", StringComparison.Ordinal))
            {
                var code = word["should_panic=".Length..];
                return ("fails", $"Panics at run time with {CodeHtml(code, diagnosticHref)}");
            }
            if (word == "no_run") return ("no-run", "Compiles; not run here");
            if (word == "ignore") return ("no-run", "Not compiled or run here");
        }
        return null;
    }

    private static string CodeHtml(string code, Func<string, string?>? diagnosticHref)
    {
        if (DiagnosticCodeExact().IsMatch(code) && diagnosticHref?.Invoke(code) is { } href)
            return $"<a href=\"{Html.Attr(href)}\"><code>{Html.Text(code)}</code></a>";
        return $"<code>{Html.Text(code)}</code>";
    }

    private sealed class AnchorHeadingRenderer : HeadingRenderer
    {
        private static readonly string[] HeadingNames = ["h1", "h2", "h3", "h4", "h5", "h6"];

        protected override void Write(HtmlRenderer renderer, HeadingBlock obj)
        {
            var index = obj.Level - 1;
            var tag = (uint)index < (uint)HeadingNames.Length ? HeadingNames[index] : "h6";
            if (renderer.EnableHtmlForBlock)
            {
                renderer.Write('<').Write(tag);
                renderer.WriteAttributes(obj);
                renderer.Write('>');
            }
            renderer.WriteLeafInline(obj);
            if (renderer.EnableHtmlForBlock)
            {
                if (obj.Level is 2 or 3 && obj.GetAttributes().Id is { Length: > 0 } id)
                    renderer.Write($"<a class=\"heading-anchor\" href=\"#{Html.Attr(id)}\" aria-label=\"Link to this section\">#</a>");
                renderer.Write("</").Write(tag).WriteLine('>');
            }
            renderer.EnsureLine();
        }
    }

    private sealed class HighlightingCodeBlockRenderer(Func<string, string?>? diagnosticHref) : HtmlObjectRenderer<CodeBlock>
    {
        protected override void Write(HtmlRenderer renderer, CodeBlock block)
        {
            var language = block is FencedCodeBlock fenced ? FenceLanguage(fenced.Info) : "";
            var lines = block.Lines.Lines;
            var text = new StringBuilder();
            for (var i = 0; i < block.Lines.Count; i++)
            {
                if (i > 0) text.Append('\n');
                text.Append(lines[i].Slice.AsSpan());
            }
            var raw = text.ToString();

            renderer.EnsureLine();
            if (language is "output" or "diagnostic")
            {
                renderer.Write("<pre class=\"").Write(language).Write("\"><code>").Write(Html.Text(raw)).WriteLine("</code></pre>");
                return;
            }
            if (language == "lyric")
            {
                var kind = SnippetNote(block is FencedCodeBlock f ? f.Info : null, diagnosticHref);
                if (kind is { } note)
                    renderer.Write("<p class=\"snippet-note ").Write(note.Class).Write("\">").Write(note.Html).WriteLine("</p>");
                renderer.Write("<div class=\"code-block\">")
                    .Write(kind is { Class: "fails" } ? "<pre class=\"fails\">" : "<pre>")
                    .Write("<code class=\"language-lyric\">").Write(Highlighter.Highlight(raw));
            }
            else if (language == "toml")
                renderer.Write("<div class=\"code-block\"><pre><code class=\"language-toml\">").Write(Highlighter.HighlightToml(raw));
            else if (language is "sh" or "bash")
                renderer.Write("<div class=\"code-block\"><pre><code class=\"language-").Write(Html.Attr(language)).Write("\">").Write(Highlighter.HighlightShell(raw));
            else if (language.Length > 0)
                renderer.Write("<div class=\"code-block\"><pre><code class=\"language-").Write(Html.Attr(language)).Write("\">").Write(Html.Text(raw));
            else
                renderer.Write("<div class=\"code-block\"><pre><code>").Write(Html.Text(raw));
            renderer.Write("</code></pre><button class=\"copy-code\" type=\"button\" aria-label=\"Copy code\" hidden=\"hidden\">Copy</button>");
            renderer.WriteLine("</div>");
        }
    }
}
