using System.Runtime.CompilerServices;
using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// <c>==</c> on a generic type whose <c>:: [Equatable]</c> holds for its arguments that are
/// <c>Equatable</c> themselves: the message names the argument that is not, and the text for a type
/// with no conformance at all stays.
/// </summary>
public class UnmetBoundEqualityTests
{
    private static string RepoRoot([CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    private static Diagnostic[] Errors(string program)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", "import std.core { Equatable };\n" + program);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de);
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);
        return de.Diagnostics.Where(d => d.Severity == Severity.Error).ToArray();
    }

    [Fact]
    public void The_message_names_the_argument_that_is_not_equatable()
    {
        var errors = Errors("""
            struct Tex { id: int }
            struct Handle<T> :: [Equatable] { idx: int }
            fn f(a: Handle<Tex>, b: Handle<Tex>): bool { return a != b; }
            """);
        var error = Assert.Single(errors);
        Assert.Equal("LYR-SEM0059", error.Code);
        Assert.Contains("'Tex' to be 'Equatable'", error.Message);
        Assert.Contains(error.Notes ?? [], n => n.Message.Contains("declare 'Tex' with ':: [Equatable]'"));
    }

    [Fact]
    public void An_equatable_argument_compares()
    {
        Assert.Empty(Errors("""
            struct Tex :: [Equatable] { id: int }
            struct Handle<T> :: [Equatable] { idx: int }
            fn f(a: Handle<Tex>, b: Handle<Tex>): bool { return a != b; }
            """));
    }

    [Fact]
    public void A_type_with_no_conformance_keeps_its_message()
    {
        var errors = Errors("""
            struct Box<T> { v: int }
            fn f(a: Box<int>, b: Box<int>): bool { return a == b; }
            """);
        var error = Assert.Single(errors);
        Assert.Equal("LYR-SEM0059", error.Code);
        Assert.Contains("equality comes from 'Equatable'", error.Message);
    }
}
