using System.Text;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Sema;

namespace Lyric5.Doc;

/// <summary>
/// Lyric source as HTML with its tokens marked: <c>kw</c> for keywords, <c>ty</c> for type names
/// (a builtin type or a name that starts with a capital), <c>str</c> for strings and characters,
/// <c>num</c> for numbers and <c>com</c> for comments. The stylesheet gives the classes their
/// colours.
///
/// <para>The compiler's own lexer reads the code, so the page marks a word as the compiler reads
/// it. Text the lexer does not take without a complaint — a snippet that is not Lyric, or not
/// finished — comes out escaped and unmarked rather than half-marked.</para>
/// </summary>
public static class Highlighter
{
    /// <summary>The source as HTML, escaped, with the tokens in their spans. When
    /// <paramref name="typeHref"/> is given, type tokens it resolves are wrapped in links.</summary>
    public static string Highlight(string source, Func<string, string?>? typeHref = null)
    {
        var sources = new SourceManager();
        var file = sources.AddVirtual("snippet.lyr", source);
        var diagnostics = new DiagnosticEngine(sources);
        var lexer = new Lexer(sources, file, diagnostics, collectTrivia: true);

        var marks = new List<(int Start, int End, string Class, string? Href)>();
        while (true)
        {
            var token = lexer.Next();
            if (token.TokenKind == TokenKind.Eof) break;
            if (ClassOf(token.TokenKind, source, token.Span) is { } cls)
            {
                string? href = null;
                if (cls == "ty" && typeHref is not null)
                    href = typeHref(source.Substring(token.Span.Start, token.Span.End - token.Span.Start));
                marks.Add((token.Span.Start, token.Span.End, cls, href));
            }
        }
        if (diagnostics.Count > 0) return Html.Text(source);

        foreach (var trivia in lexer.CollectedTrivia)
            marks.Add((trivia.Span.Start, trivia.Span.End, "com", null));
        marks.Sort((a, b) => a.Start.CompareTo(b.Start));

        var sb = new StringBuilder(source.Length * 2);
        var at = 0;
        foreach (var (start, end, cls, href) in marks)
        {
            if (start < at || end > source.Length) continue;
            Html.AppendText(sb, source.AsSpan(at, start - at));
            if (href is not null)
                sb.Append("<a href=\"").Append(Html.Attr(href)).Append("\">");
            sb.Append("<span class=\"").Append(cls).Append("\">");
            Html.AppendText(sb, source.AsSpan(start, end - start));
            sb.Append("</span>");
            if (href is not null)
                sb.Append("</a>");
            at = end;
        }
        Html.AppendText(sb, source.AsSpan(at));
        return sb.ToString();
    }

    /// <summary>TOML configuration as HTML with section headers, keys, strings, numbers/booleans and comments marked.</summary>
    public static string HighlightToml(string source)
    {
        var sb = new StringBuilder(source.Length * 2);
        var lines = source.Split('\n');
        for (var l = 0; l < lines.Length; l++)
        {
            if (l > 0) sb.Append('\n');
            var line = lines[l];
            var i = 0;
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) { sb.Append(line[i]); i++; }
            if (i < line.Length && line[i] == '[')
            {
                var close = line.LastIndexOf(']');
                var comment = FindComment(line, i);
                if (close > i && (comment < 0 || close < comment))
                {
                    Span(sb, "kw", line.AsSpan(i, close - i + 1));
                    i = close + 1;
                }
            }
            else if (i < line.Length && line[i] != '#')
            {
                var eq = FindOutsideQuotes(line, i, '=');
                if (eq > i)
                {
                    var keyEnd = eq;
                    while (keyEnd > i && (line[keyEnd - 1] == ' ' || line[keyEnd - 1] == '\t')) keyEnd--;
                    Span(sb, "ty", line.AsSpan(i, keyEnd - i));
                    Html.AppendText(sb, line.AsSpan(keyEnd, eq - keyEnd + 1));
                    i = eq + 1;
                }
            }

            while (i < line.Length)
            {
                var c = line[i];
                if (c == '#') { Span(sb, "com", line.AsSpan(i)); break; }
                if (c is '"' or '\'')
                {
                    var end = ScanQuoted(line, i, c);
                    Span(sb, "str", line.AsSpan(i, end - i));
                    i = end;
                    continue;
                }
                if (char.IsAsciiDigit(c) || (c is '+' or '-' && i + 1 < line.Length && char.IsAsciiDigit(line[i + 1])))
                {
                    var end = i + 1;
                    while (end < line.Length && (char.IsAsciiLetterOrDigit(line[end]) || line[end] is '_' or '.' or '-' or '+')) end++;
                    Span(sb, "num", line.AsSpan(i, end - i));
                    i = end;
                    continue;
                }
                if (char.IsAsciiLetter(c) && (i == 0 || !char.IsAsciiLetterOrDigit(line[i - 1]) && line[i - 1] != '_'))
                {
                    var end = i + 1;
                    while (end < line.Length && (char.IsAsciiLetterOrDigit(line[end]) || line[end] is '_' or '-')) end++;
                    var word = line.AsSpan(i, end - i);
                    if (word is "true" or "false") Span(sb, "num", word);
                    else Html.AppendText(sb, word);
                    i = end;
                    continue;
                }
                Html.AppendText(sb, line.AsSpan(i, 1));
                i++;
            }
        }
        return sb.ToString();
    }

    /// <summary>Shell commands (<c>sh</c>/<c>bash</c>) as HTML with prompts, comments, strings, variables and keywords marked.</summary>
    public static string HighlightShell(string source)
    {
        var sb = new StringBuilder(source.Length * 2);
        var lines = source.Split('\n');
        for (var l = 0; l < lines.Length; l++)
        {
            if (l > 0) sb.Append('\n');
            var line = lines[l];
            var i = 0;
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) { sb.Append(line[i]); i++; }
            if (i + 1 < line.Length && line[i] == '$' && line[i + 1] == ' ')
            {
                Span(sb, "com", "$");
                sb.Append(' ');
                i += 2;
            }
            while (i < line.Length)
            {
                var c = line[i];
                if (c == '#' && (i == 0 || line[i - 1] is ' ' or '\t'))
                {
                    Span(sb, "com", line.AsSpan(i));
                    break;
                }
                if (c is '"' or '\'')
                {
                    var end = ScanQuoted(line, i, c);
                    Span(sb, "str", line.AsSpan(i, end - i));
                    i = end;
                    continue;
                }
                if (c == '$' && i + 1 < line.Length && (char.IsAsciiLetter(line[i + 1]) || line[i + 1] is '_' or '{'))
                {
                    var end = i + 1;
                    if (line[end] == '{')
                    {
                        var close = line.IndexOf('}', end + 1);
                        end = close >= 0 ? close + 1 : line.Length;
                    }
                    else
                    {
                        while (end < line.Length && (char.IsAsciiLetterOrDigit(line[end]) || line[end] == '_')) end++;
                    }
                    Span(sb, "ty", line.AsSpan(i, end - i));
                    i = end;
                    continue;
                }
                if (char.IsAsciiLetter(c) && (i == 0 || line[i - 1] is ' ' or '\t' or ';' or '&' or '|' or '('))
                {
                    var end = i + 1;
                    while (end < line.Length && (char.IsAsciiLetterOrDigit(line[end]) || line[end] is '_' or '-')) end++;
                    var word = line.Substring(i, end - i);
                    if (ShellKeywords.Contains(word) && (end == line.Length || !char.IsAsciiLetterOrDigit(line[end]) && line[end] is not ('/' or '.' or '=')))
                        Span(sb, "kw", word);
                    else
                        Html.AppendText(sb, word);
                    i = end;
                    continue;
                }
                Html.AppendText(sb, line.AsSpan(i, 1));
                i++;
            }
        }
        return sb.ToString();
    }

    private static readonly HashSet<string> ShellKeywords =
    [
        "export", "cd", "mkdir", "tar", "echo", "cat", "curl", "rm", "cp", "mv",
        "if", "then", "else", "elif", "fi", "for", "in", "do", "done", "while", "case", "esac",
        "lyric", "lyric5", "dotnet", "git",
    ];

    private static void Span(StringBuilder sb, string cls, ReadOnlySpan<char> text)
    {
        sb.Append("<span class=\"").Append(cls).Append("\">");
        Html.AppendText(sb, text);
        sb.Append("</span>");
    }

    private static int ScanQuoted(string line, int start, char quote)
    {
        var i = start + 1;
        while (i < line.Length)
        {
            if (quote == '"' && line[i] == '\\' && i + 1 < line.Length) { i += 2; continue; }
            if (line[i] == quote) return i + 1;
            i++;
        }
        return line.Length;
    }

    private static int FindComment(string line, int start)
    {
        var quote = '\0';
        for (var i = start; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0')
            {
                if (quote == '"' && c == '\\') i++;
                else if (c == quote) quote = '\0';
            }
            else if (c is '"' or '\'') quote = c;
            else if (c == '#') return i;
        }
        return -1;
    }

    private static int FindOutsideQuotes(string line, int start, char target)
    {
        var quote = '\0';
        for (var i = start; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0')
            {
                if (quote == '"' && c == '\\') i++;
                else if (c == quote) quote = '\0';
            }
            else if (c is '"' or '\'') quote = c;
            else if (c == '#') return -1;
            else if (c == target) return i;
        }
        return -1;
    }

    private static string? ClassOf(TokenKind kind, string source, Span span) => kind switch
    {
        TokenKind.IntLiteral or TokenKind.FloatLiteral => "num",
        TokenKind.StringLiteral or TokenKind.ByteStringLiteral or TokenKind.CharLiteral
            or TokenKind.FStringStart or TokenKind.FStringChunk or TokenKind.FStringFormatSpec
            or TokenKind.FStringEnd => "str",
        TokenKind.DocComment => "com",
        TokenKind.Identifier => ClassOfName(source.Substring(span.Start, span.End - span.Start)),
        _ => Lexer.KeywordSpelling(kind) is not null ? "kw" : null,
    };

    /// <summary>The words the parser takes as keywords in their place but the lexer reads as
    /// names, marked where they can hardly be anything else. <c>type</c> and <c>with</c> are
    /// left out: they are common names of fields and functions.</summary>
    private static readonly HashSet<string> ContextualKeywords = ["throws", "sealed", "opaque", "extern"];

    private static string? ClassOfName(string name) =>
        ContextualKeywords.Contains(name) ? "kw" : IsTypeName(name) ? "ty" : null;

    private static bool IsTypeName(string name) =>
        name.Length > 0 && (char.IsUpper(name[0]) || TypeFacts.FromBuiltinName(name) is not null);
}
