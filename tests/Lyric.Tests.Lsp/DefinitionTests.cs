using System.Text.Json;
using Lyric.Compiler;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Tests.Lsp;

/// <summary>
/// Where a name was declared.
///
/// <para>The cursor is marked with <c>$</c> in the program, and the expected target with <c>^</c>,
/// so both are visible in the fixture. A test that named line and column numbers would stop being
/// about its question the moment the fixture gained a line.</para>
///
/// <para>The <c>^</c> stands on the NAME of the declaration, which is what a jump selects.</para>
/// </summary>
public sealed class DefinitionTests
{
    /// <summary>
    /// Compiles a program in which <c>$</c> marks the cursor and <c>^</c> the expected name, and
    /// asserts the jump selects it.
    /// </summary>
    private static void JumpsToMarker(string marked)
    {
        var (program, cursor, expected) = Markers(marked);
        var path = Path.Combine(AppContext.BaseDirectory, "definition.lyr");

        var result = Single.Check(path, program);
        Assert.NotNull(result.Model);

        var file = DiagnosticMapper.FindFile(result.Sources, path);
        var target = DefinitionProvider.At(result.Model, result.Model.Entry, file, cursor);

        Assert.NotNull(target);
        Assert.Equal(file, target.File);
        Assert.Equal(expected, target.NameSpan.Start);

        // The containment every consumer relies on, asserted on every fixture rather than once:
        // the protocol requires the selection to lie inside the range it is shown in.
        Assert.True(target.NameSpan.Start >= target.Span.Start
            && target.NameSpan.End <= target.Span.End,
            $"the name span {target.NameSpan} is not inside the declaration {target.Span}");
    }

    private static DefinitionTarget? TargetAt(string marked, out CompileResult result)
    {
        var (program, cursor, _) = Markers(marked);
        var path = Path.Combine(AppContext.BaseDirectory, "definition.lyr");

        result = Single.Check(path, program);
        Assert.NotNull(result.Model);

        var file = DiagnosticMapper.FindFile(result.Sources, path);
        return DefinitionProvider.At(result.Model, result.Model.Entry, file, cursor);
    }

    /// <summary>Strips the two markers and returns the offsets they stood at.</summary>
    private static (string Program, int Cursor, int Expected) Markers(string marked)
    {
        var cursor = marked.IndexOf('$');
        Assert.True(cursor >= 0, "the fixture has no '$' marking the cursor");
        var withoutCursor = marked.Remove(cursor, 1);

        var expected = withoutCursor.IndexOf('^');
        if (expected < 0) return (withoutCursor, cursor, -1);

        var program = withoutCursor.Remove(expected, 1);

        // Each marker shifts everything after it by one. Removing the earlier one first means the
        // later offset is already correct; the earlier one needs no adjustment at all.
        return (program, cursor > expected ? cursor - 1 : cursor, expected);
    }

    [Fact]
    public void A_local_jumps_to_its_binding()
    {
        JumpsToMarker("fn main(): int {\n    let ^count = 1;\n    return c$ount;\n}\n");
    }

    [Fact]
    public void A_name_as_a_length_jumps_to_its_constant()
    {
        JumpsToMarker("const ^side = 2;\nfn main(): int {\n    let x: int[si$de] = [1, 2];\n    return x.length();\n}\n");
    }

    [Fact]
    public void A_parameter_jumps_to_the_parameter_list()
    {
        JumpsToMarker("fn twice(^n: int): int {\n    return n$ * 2;\n}\nfn main(): int { return twice(1); }\n");
    }

    [Fact]
    public void A_call_jumps_to_the_OVERLOAD_it_means()
    {
        // The name is not the answer: the editor has to land on the function that will
        // actually run, which is the one the argument COUNT chose (04 D4).
        JumpsToMarker(
            "fn show(n: int): int { return 1; }\n"
            + "fn ^show(a: int, b: int): int { return 2; }\n"
            + "fn main(): int {\n"
            + "    return sh$ow(1, 2);\n"
            + "}\n");
    }

    [Fact]
    public void A_call_jumps_to_the_function()
    {
        JumpsToMarker("fn ^twice(n: int): int { return n * 2; }\nfn main(): int {\n    return tw$ice(1);\n}\n");
    }

    [Fact]
    public void A_parent_in_an_interfaces_list_jumps_to_the_interface()
    {
        // the walk over the tree left an interface's parents out: the cursor found nothing there
        JumpsToMarker("interface ^Base { fn id(): int; }\ninterface Child :: [Ba$se] { }\nfn main(): int { return 1; }\n");
    }

    [Fact]
    public void A_type_name_jumps_to_the_type()
    {
        JumpsToMarker("struct ^P { x: int, }\nfn main(): int {\n    let p: P$ = P { x = 1 };\n    return p.x;\n}\n");
    }

    [Fact]
    public void A_loop_variable_jumps_to_itself_rather_than_to_the_loop()
    {
        // The case a whole-declaration target got most wrong: a ForInStmt spans its body, so the
        // jump used to select every line of the loop. Without this fixture an implementation that
        // answers with the statement span stays green on all the others, whose declarations are
        // short enough for the difference to be invisible.
        JumpsToMarker(
            "fn main(): int {\n    var total = 0;\n    for (^n in 0..10) {\n        total = total + 1;\n"
            + "        total = total + n$;\n    }\n    return total;\n}\n");
    }

    [Fact]
    public void A_catch_binding_jumps_to_itself_rather_than_to_the_clause()
    {
        JumpsToMarker(
            "fn boom(): int throws { throw Error { message = \"x\" }; }\nfn main(): int {\n"
            + "    try {\n        return boom();\n    } catch (^e) {\n        let m = e$;\n"
            + "        return 1;\n    }\n}\n");
    }

    [Fact]
    public void A_struct_initializer_jumps_to_the_type_it_names()
    {
        // It used to answer with nothing, because recording the initializer's type would have made
        // the type checker read 'Pair<int> { a = 6 }.a' as a static member access. The receiver
        // question is read off the TYPE now, so the table is free to say what the name refers to.
        JumpsToMarker(
            "struct ^Point { x: int, }\nfn main(): int {\n    let p = Poi$nt { x = 1 };\n"
            + "    return p.x;\n}\n");
    }

    [Fact]
    public void A_global_jumps_to_its_name_and_not_to_the_pub()
    {
        // The symbol declares from the GlobalBindingDecl, which opens at 'pub'. Reaching the name
        // means reaching through the binding it wraps.
        JumpsToMarker("pub let ^answer = 42;\nfn main(): int {\n    return ans$wer;\n}\n");
    }

    [Fact]
    public void An_enum_variant_jumps_to_its_name()
    {
        JumpsToMarker(
            "enum Shape {\n    ^Circle(float),\n    Square(float),\n}\nfn main(): int {\n"
            + "    let s = Shape.Ci$rcle(1.0);\n    return 0;\n}\n");
    }

    [Fact]
    public void A_field_jumps_to_its_declaration()
    {
        JumpsToMarker("struct P { ^x: int, }\nfn main(): int {\n    let p = P { x = 1 };\n    return p.x$;\n}\n");
    }

    [Fact]
    public void A_payload_field_named_in_an_initializer_jumps_to_its_declaration()
    {
        // The field of a variant's payload has no symbol of its own; the jump used to land on the
        // variant around it.
        JumpsToMarker("enum E {\n    A { ^code: int },\n    B,\n}\nfn main(): int {\n    let e: E = .A { co$de = 1 };\n    return 0;\n}\n");
    }

    [Fact]
    public void The_enum_of_a_qualified_variant_initializer_jumps_to_the_enum()
    {
        // 'E.A { … }' binds to the variant; the cursor on 'E' means the enum.
        JumpsToMarker("enum ^E {\n    A { code: int },\n    B,\n}\nfn main(): int {\n    let e = $E.A { code = 1 };\n    return 0;\n}\n");
    }

    [Fact]
    public void A_later_name_of_a_type_path_jumps_to_the_associated_type()
    {
        // 'I.Iter.Item' binds to 'I'; the cursor on 'Iter' means Iterable's associated type, on
        // 'Item' the one of Iter's bound, Iterator.
        foreach (var (marked, name) in new[]
                 {
                     ("fn first<I :: [Iterable]>(i: I): ?I.It$er.Item {\n    return i.iter().next();\n}\nfn main(): int {\n    return 0;\n}\n", "Iter"),
                     ("fn first<I :: [Iterable]>(i: I): ?I.Iter.It$em {\n    return i.iter().next();\n}\nfn main(): int {\n    return 0;\n}\n", "Item"),
                     // the name of a named argument: Iterator's own
                     ("fn count<I :: [Iterator<It$em = int, Error = never>]>(it: I): int {\n    return 0;\n}\nfn main(): int {\n    return 0;\n}\n", "Item"),
                 })
        {
            var target = TargetAt(marked, out var result);
            Assert.NotNull(target);
            Assert.Equal(name, result.Sources.GetText(target.File).Substring(target.NameSpan.Start, target.NameSpan.Length));
            Assert.EndsWith("std/core.lyr", result.Sources.GetPath(target.File).Replace('\\', '/'));
        }
    }

    [Fact]
    public void A_module_jumps_to_its_file_and_selects_nothing()
    {
        // The module's node spans its whole file; selecting it selected everything.
        var target = TargetAt("import std.io;\n\nfn main(): int {\n    i$o.println(\"hi\");\n    return 0;\n}\n", out var result);
        Assert.NotNull(target);
        Assert.EndsWith("std/io.lyr", result.Sources.GetPath(target.File).Replace('\\', '/'));
        Assert.Equal(0, target.NameSpan.Start);
        Assert.Equal(0, target.NameSpan.Length);
    }

    [Fact]
    public void A_name_in_an_import_clause_jumps_to_what_it_imports()
    {
        // The name in the clause is no node; it jumps where a use of it jumps.
        var target = TargetAt("import std.io { pri$ntln };\n\nfn main(): int {\n    println(\"hi\");\n    return 0;\n}\n", out var result);
        Assert.NotNull(target);
        Assert.EndsWith("std/io.lyr", result.Sources.GetPath(target.File).Replace('\\', '/'));
        Assert.Equal("println", result.Sources.GetText(target.File).Substring(target.NameSpan.Start, target.NameSpan.Length));
    }

    [Theory]
    [InlineData("import std.i$o { println };")]
    [InlineData("import std.io$ { println };")]
    [InlineData("import std.i$o;")]
    [InlineData("import std.io as con$sole;")]
    public void A_name_of_an_import_path_jumps_to_the_module_it_names(string import)
    {
        // The path's names are no nodes either; the last one, or an alias, is the module's file.
        var target = TargetAt(import + "\n\nfn main(): int {\n    return 0;\n}\n", out var result);
        Assert.NotNull(target);
        Assert.EndsWith("std/io.lyr", result.Sources.GetPath(target.File).Replace('\\', '/'));
        Assert.Equal(0, target.NameSpan.Start);
        Assert.Equal(0, target.NameSpan.Length);
    }

    [Theory]
    [InlineData("import s$td.io { println };")]
    [InlineData("import std.io { println }$;")]
    [InlineData("im$port std.io { println };")]
    public void A_package_without_a_module_of_its_own_and_the_rest_of_the_import_jump_nowhere(string import)
    {
        // 'std' holds modules and is none: there is no file to open. The keyword and what follows
        // the clause are no names.
        Assert.Null(TargetAt(import + "\n\nfn main(): int {\n    return 0;\n}\n", out _));
    }

    [Fact]
    public void The_target_carries_the_declaration_AND_the_name()
    {
        // Two spans rather than one, because a jump reveals the declaration and selects the name.
        // A struct with three members spans a whole line; the name is seven characters into it.
        var target = TargetAt(
            "struct Point { x: int, y: int, z: int, }\nfn main(): int {\n    let p: Po$int = Point { x = 1, y = 2, z = 3 };\n    return p.x;\n}\n",
            out var result);

        Assert.NotNull(target);

        var whole = SpanMapper.ToRange(result.Sources, target.Span);
        Assert.Equal(0, whole.Start.Character);
        Assert.Equal(40, whole.End.Character);

        var name = SpanMapper.ToRange(result.Sources, target.NameSpan);
        Assert.Equal(0, name.Start.Line);
        Assert.Equal(7, name.Start.Character);
        Assert.Equal(12, name.End.Character);
    }

    [Fact]
    public void A_name_that_does_not_resolve_has_no_target()
    {
        // The diagnostic on the same span already says the name is unknown. Offering the enclosing
        // statement instead would send the reader somewhere they did not ask about.
        Assert.Null(TargetAt("fn main(): int {\n    return nowh$ere;\n}\n", out _));
    }

    [Fact]
    public void A_builtin_type_has_no_target()
    {
        // 'int' is declared in no file. Answering with the enclosing binding would be worse than
        // answering with nothing.
        Assert.Null(TargetAt("fn main(): int {\n    let x: in$t = 1;\n    return x;\n}\n", out _));
    }

    [Fact]
    public void A_keyword_has_no_target()
    {
        Assert.Null(TargetAt("fn main(): int {\n    let x = 1;\n    ret$urn x;\n}\n", out _));
    }

    [Fact]
    public void A_standard_library_call_jumps_into_the_standard_library()
    {
        // The ordinary case, not an edge one. Those files are read from disk with their real paths,
        // so the span's file id names something an editor can open — which is the whole reason this
        // works without a second mechanism for "foreign" targets.
        var path = Path.Combine(AppContext.BaseDirectory, "stdlib-jump.lyr");
        const string program =
            "import std.io { println };\n\nfn main(): int {\n    println(\"hi\");\n    return 0;\n}\n";

        var result = Single.Check(path, program);
        Assert.NotNull(result.Model);

        var file = DiagnosticMapper.FindFile(result.Sources, path);
        var target = DefinitionProvider.At(result.Model, result.Model.Entry, file,
            program.IndexOf("println(\"hi\")") + 2);

        Assert.NotNull(target);
        Assert.NotEqual(file, target.File);

        var targetPath = result.Sources.GetPath(target.File);
        Assert.EndsWith("std/io.lyr", targetPath.Replace('\\', '/'));

        // A real path, so a URI can be built from it and the editor can open the file.
        Assert.True(File.Exists(targetPath));
    }

    private const string AliasProgram =
        "enum Color { Red, Num(int) }\ntype C = Color;\nstruct P { x: int }\ntype Q = P;\n"
        + "fn f(c: C, p: Q): int {\n    let Q { x } = p;\n    return x + match (c) { C.Red => 1, C.Num(n) => n };\n}\n";

    [Fact]
    public void A_qualifier_written_through_an_alias_jumps_to_the_alias()
    {
        JumpsToMarker(AliasProgram.Replace("type C", "type ^C").Replace("{ C.Red", "{ $C.Red"));
    }

    [Fact]
    public void A_field_pattern_written_through_an_alias_jumps_to_the_alias()
    {
        JumpsToMarker(AliasProgram.Replace("type Q", "type ^Q").Replace("let Q {", "let $Q {"));
    }

    [Fact]
    public void A_variant_written_through_an_alias_jumps_to_the_variant()
    {
        JumpsToMarker(AliasProgram.Replace("{ Red,", "{ ^Red,").Replace("C.Red", "C.$Red"));
    }
}

/// <summary>Go-to-definition across the wire.</summary>
public sealed class DefinitionProtocolTests
{
    private const string Program = "fn main(): int {\n    let count = 1;\n    return count;\n}\n";

    private static string BufferPath([System.Runtime.CompilerServices.CallerMemberName] string name = "") =>
        Path.Combine(AppContext.BaseDirectory, $"{name.ToLowerInvariant()}.lyr");

    private static string DidOpen(string uri, string text) =>
        JsonSerializer.Serialize(new
        {
            textDocument = new { uri, languageId = "lyric", version = 1, text },
        });

    private static string PositionAt(string uri, int line, int character) =>
        JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            position = new { line, character },
        });

    [Fact]
    public async Task The_capability_is_announced()
    {
        await using var harness = new ServerHarness();

        var id = await harness.RequestAsync(LspMethods.Initialize, "{}");
        var response = await harness.ReceiveResponseAsync(id);

        Assert.True(response.GetProperty("result").GetProperty("capabilities")
            .GetProperty("definitionProvider").GetBoolean());
    }

    [Fact]
    public async Task A_definition_in_the_same_file_keeps_the_uri_the_client_sent()
    {
        // Echoed rather than rebuilt. The client asked about this spelling, and a rebuilt one is a
        // different string for the same file — see DocumentUri on why those do not compare equal.
        const string asSent = "file:///c%3A/nowhere/same-file.lyr";
        await using var harness = new ServerHarness();
        await harness.InitializeAsync();

        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(asSent, Program));
        await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);

        var id = await harness.RequestAsync(LspMethods.Definition, PositionAt(asSent, 2, 12));
        var response = await harness.ReceiveResponseAsync(id);

        var result = response.GetProperty("result");
        Assert.Equal(asSent, result.GetProperty("uri").GetString());

        // On 'count', not on the 'let' that opens the statement.
        var start = result.GetProperty("range").GetProperty("start");
        Assert.Equal(1, start.GetProperty("line").GetInt32());
        Assert.Equal(8, start.GetProperty("character").GetInt32());
    }

    [Fact]
    public async Task A_client_without_link_support_gets_a_plain_location()
    {
        // The counter-check to the test below. Without it a server that always answers with a link
        // would pass that one, and this client cannot read the object it would receive.
        var uri = DocumentUri.FromFilePath(BufferPath());
        await using var harness = new ServerHarness();
        await harness.InitializeAsync();

        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, Program));
        await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);

        var id = await harness.RequestAsync(LspMethods.Definition, PositionAt(uri, 2, 12));
        var result = (await harness.ReceiveResponseAsync(id)).GetProperty("result");

        Assert.Equal(JsonValueKind.Object, result.ValueKind);
        Assert.True(result.TryGetProperty("range", out _));
        Assert.False(result.TryGetProperty("targetRange", out _));
    }

    [Fact]
    public async Task A_client_with_link_support_gets_the_declaration_and_the_name()
    {
        var uri = DocumentUri.FromFilePath(BufferPath());
        await using var harness = new ServerHarness();
        await harness.InitializeAsync(ServerHarness.DefinitionLinkSupport);

        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, Program));
        await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);

        var id = await harness.RequestAsync(LspMethods.Definition, PositionAt(uri, 2, 12));
        var result = (await harness.ReceiveResponseAsync(id)).GetProperty("result");

        // An array, which is what the protocol asks for on this branch.
        Assert.Equal(JsonValueKind.Array, result.ValueKind);
        var link = result[0];

        Assert.Equal(uri, link.GetProperty("targetUri").GetString());

        // The whole binding statement, 'let' through ';'.
        var whole = link.GetProperty("targetRange");
        Assert.Equal(4, whole.GetProperty("start").GetProperty("character").GetInt32());
        Assert.Equal(18, whole.GetProperty("end").GetProperty("character").GetInt32());

        // The name inside it.
        var name = link.GetProperty("targetSelectionRange");
        Assert.Equal(8, name.GetProperty("start").GetProperty("character").GetInt32());
        Assert.Equal(13, name.GetProperty("end").GetProperty("character").GetInt32());
    }

    [Fact]
    public async Task A_definition_in_another_file_gets_a_uri_built_from_its_path()
    {
        var uri = DocumentUri.FromFilePath(BufferPath());
        const string program =
            "import std.io { println };\n\nfn main(): int {\n    println(\"hi\");\n    return 0;\n}\n";

        await using var harness = new ServerHarness();
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, program));
        await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);

        // Line 3, on 'println'.
        var id = await harness.RequestAsync(LspMethods.Definition, PositionAt(uri, 3, 6));
        var response = await harness.ReceiveResponseAsync(id);

        var target = response.GetProperty("result").GetProperty("uri").GetString();

        Assert.NotNull(target);
        Assert.NotEqual(uri, target);
        Assert.StartsWith("file:///", target);
        Assert.EndsWith("std/io.lyr", target);

        // The point of building it: the client has to be able to turn it back into a file.
        Assert.True(DocumentUri.TryToFilePath(target, out var back) && File.Exists(back));
    }

    [Fact]
    public async Task A_position_with_no_definition_answers_null_rather_than_an_error()
    {
        var uri = DocumentUri.FromFilePath(BufferPath());
        await using var harness = new ServerHarness();
        await harness.InitializeAsync();

        await harness.NotifyAsync(LspMethods.DidOpen, DidOpen(uri, Program));
        await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);

        var id = await harness.RequestAsync(LspMethods.Definition, PositionAt(uri, 0, 200));
        var response = await harness.ReceiveResponseAsync(id);

        Assert.Equal(JsonValueKind.Null, response.GetProperty("result").ValueKind);
        Assert.False(response.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task A_definition_in_a_file_that_was_never_opened_answers_null()
    {
        await using var harness = new ServerHarness();
        await harness.InitializeAsync();

        var id = await harness.RequestAsync(
            LspMethods.Definition, PositionAt(DocumentUri.FromFilePath(BufferPath()), 0, 0));
        var response = await harness.ReceiveResponseAsync(id);

        Assert.Equal(JsonValueKind.Null, response.GetProperty("result").ValueKind);
    }

    [Fact]
    public void Grouped_import_subgroup_leaf_and_self_jump_to_targets()
    {
        static DefinitionTarget? JumpAt(string programWithMarker, out CompileResult result)
        {
            var offset = programWithMarker.IndexOf('$');
            Assert.True(offset >= 0);
            var program = programWithMarker.Remove(offset, 1);
            var path = Path.Combine(AppContext.BaseDirectory, "grouped_def.lyr");
            result = Single.Check(path, program);
            Assert.NotNull(result.Model);
            var file = DiagnosticMapper.FindFile(result.Sources, path);
            return DefinitionProvider.At(result.Model, result.Model.Entry, file, offset);
        }

        var leaf = JumpAt("import std { io { pri$ntln } };\nfn main(): void { println(\"a\"); }\n", out var r1);
        Assert.NotNull(leaf);
        Assert.EndsWith("std/io.lyr", r1.Sources.GetPath(leaf.File).Replace('\\', '/'));

        var sub = JumpAt("import std { i$o { println } };\nfn main(): void { println(\"a\"); }\n", out var r2);
        Assert.NotNull(sub);
        Assert.EndsWith("std/io.lyr", r2.Sources.GetPath(sub.File).Replace('\\', '/'));

        var selfLeaf = JumpAt("import std { io { se$lf } };\nfn main(): void { io.println(\"a\"); }\n", out var r3);
        Assert.NotNull(selfLeaf);
        Assert.EndsWith("std/io.lyr", r3.Sources.GetPath(selfLeaf.File).Replace('\\', '/'));
    }
}
