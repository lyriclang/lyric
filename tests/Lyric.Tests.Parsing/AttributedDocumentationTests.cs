using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;

namespace Lyric.Tests.Parsing;

/// <summary>A declaration with attributes begins at its first <c>@</c> — at the <c>@[</c> of a
/// group —, so the doc comment written above them is its own.</summary>
public class AttributedDocumentationTests
{
    private const string Source = """
        /// module
        @[
            A,
            B,
        ]
        module;

        /// struct
        @[A, B]
        pub struct Grouped {
            /// field
            @[
                A,
                B,
            ]
            x: int,

            /// stackedField
            @A
            @B
            y: int,

            /// method
            @[A, B]
            pub fn method(): void { }

            /// constant
            @[A, B]
            pub static let constant: int = 1;
        }

        /// klass
        @[
            A,
            B,
        ]
        pub class Klass {
            /// visible
            @[A, B]
            pub var visible: int = 0,
        }

        /// choice
        @[A, B]
        pub enum Choice {
            /// first
            @[A, B]
            First,
            Second,
        }

        /// shape
        @[A, B]
        pub interface Shape {
            /// area
            @[A, B]
            fn area(): int;
        }

        /// meters
        @[A, B]
        pub type Meters = int;

        /// global
        @[A, B]
        pub let global: int = 1;

        /// function
        @[
            A,
            B,
        ]
        pub fn function(
            /// parameter
            @[A, B] parameter: int,
        ): void { }

        /// stacked
        @A
        @B
        pub fn stacked(): void { }
        """;

    [Fact]
    public void The_doc_comment_above_a_declarations_attributes_is_the_declarations()
    {
        var sources = new SourceManager();
        var diagnostics = new DiagnosticEngine(sources);
        var parsed = ParsedModule.Parse(sources, sources.AddVirtual("doc.lyr", Source), diagnostics);
        Assert.Equal([], diagnostics.Diagnostics.Select(d => $"{d.Code} {Source[..d.Span.Start].Count(c => c == '\n') + 1}: {d.Message}"));

        var found = new Dictionary<string, string?>();
        var stack = new Stack<Node>([parsed.Ast]);
        while (stack.TryPop(out var node))
        {
            // a binding names what its declaration names, and carries no doc of its own
            if (node is INamedDecl named && node is not BindingStmt && named.Name.Length > 0)
                found[named.Name.ToLowerInvariant()] = parsed.Documentation.Of(node);
            foreach (var child in AstChildren.Of(node)) stack.Push(child);
        }

        string[] documented = ["grouped", "x", "y", "method", "constant", "klass", "visible", "choice", "first", "shape",
            "area", "meters", "global", "function", "parameter", "stacked"];
        string[] says = ["struct", "field", "stackedField", "method", "constant", "klass", "visible", "choice", "first", "shape",
            "area", "meters", "global", "function", "parameter", "stacked"];
        Assert.Equal(
            documented.Zip(says, (name, doc) => $"{name}: {doc}"),
            documented.Select(name => $"{name}: {found.GetValueOrDefault(name)?.Trim()}"));
        Assert.Equal("module", parsed.Documentation.Of(parsed.Ast.Header!)?.Trim());
    }
}
