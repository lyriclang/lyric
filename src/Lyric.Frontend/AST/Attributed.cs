using Lyric.Core;

namespace Lyric.AST;

/// <summary>
/// A declaration with attributes begins at the first of them — at the <c>@</c>, or at the
/// <c>@[</c> of a group. Its span holds them, and so what goes by where a declaration begins
/// takes them with it: the doc comment above, the blank line before. What goes by where the
/// declaration's own text begins — its signature, its fold, the brace of its body — asks here.
/// </summary>
public static class Attributed
{
    public static AttributeNode[] Of(Node node) => node switch
    {
        FunctionDecl d => d.Attributes,
        StaticBindingDecl d => d.Attributes,
        FieldDecl d => d.Attributes,
        StructDecl d => d.Attributes,
        ClassDecl d => d.Attributes,
        EnumDecl d => d.Attributes,
        EnumVariant d => d.Attributes,
        InterfaceDecl d => d.Attributes,
        ExtendDecl d => d.Attributes,
        AssociatedTypeDecl d => d.Attributes,
        GlobalBindingDecl d => d.Attributes,
        TypeAliasDecl d => d.Attributes,
        Param d => d.Attributes,
        _ => [],
    };

    /// <summary>Where the first word of the declaration itself stands in <paramref name="text"/>,
    /// the text of its file.</summary>
    public static int TextStart(string text, Node node) => After(text, Of(node), node.Span);

    /// <summary>The first offset of <paramref name="declaration"/> behind
    /// <paramref name="attributes"/> that is not their punctuation, white space or a comment; its
    /// start where none of them stand in it.</summary>
    public static int After(string text, AttributeNode[] attributes, Span declaration)
    {
        if (attributes.Length == 0) return declaration.Start;
        var last = attributes[^1].Span;
        if (last.File != declaration.File || last.Start < declaration.Start || last.End >= declaration.End
            || declaration.End > text.Length)
            return declaration.Start;

        var at = last.End;
        while (at < declaration.End)
        {
            if (char.IsWhiteSpace(text[at]) || text[at] is ',' or ']') at++;
            else if (string.CompareOrdinal(text, at, "//", 0, 2) == 0)
            {
                var line = text.IndexOf('\n', at);
                at = line < 0 ? declaration.End : line + 1;
            }
            else if (string.CompareOrdinal(text, at, "/*", 0, 2) == 0)
            {
                var close = text.IndexOf("*/", at + 2, StringComparison.Ordinal);
                at = close < 0 ? declaration.End : close + 2;
            }
            else return at;
        }
        return declaration.Start;
    }
}
