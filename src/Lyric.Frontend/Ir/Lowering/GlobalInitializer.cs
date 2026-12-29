using Lyric.AST;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Ir.Lowering;

/// <summary>
/// Builds the synthetic function that fills all global slots.
///
/// <para>It looks like any other function — no parameters, return type <c>void</c>, one block, one
/// <c>ret</c> — and is verified and executed as one. Its special role stands solely in the module
/// (<see cref="IrModule.GlobalInit"/>) and in the promise that a runtime calls it BEFORE the entry
/// point.</para>
///
/// <para>A FUNCTION RATHER THAN VALUES. A <c>static let ZERO: Vector3 =
/// Vector3 { … }</c> is an expression, not a literal — as a value in a table it would be
/// representable for scalars only, and the rest would need code anyway. A function can do everything
/// the lowering can do, and the instruction set gets no special case. CIL solves it the same way with
/// <c>.cctor</c>.</para>
///
/// <para>THE ORDER IS DECLARATION ORDER. A global may read an earlier declared one, not a later one;
/// that follows from filling the slots in sequence here, and it is the only order without a dependency
/// analysis. Reading a later one yields the zero value.</para>
/// </summary>
internal static class GlobalInitializer
{
    /// <summary>The name appears in the IR and must therefore be unable to collide with any Lyric
    /// identifier: <c>&lt;</c> is not allowed in an identifier.</summary>
    public const string Name = "<globals>";

    public static IrFunction Build(GlobalTable globals, TypeResult types,
        IReadOnlyDictionary<FunctionSymbol, FunctionId> functions, ImportTable imports,
        TypeTable typeTable, LambdaTable lambdas, InstanceTable instances)
    {
        // A binding whose site the program does not reach gets no initializer: its
        // site was not evaluated, and the slot - an empty range for the pruning, which drops it
        // with the others nobody touches - stays what nobody reads.
        var unreached = new HashSet<GlobalSymbol>(ReferenceEqualityComparer.Instance);
        if (typeTable.Comptime?.Skipped is { Count: > 0 } skippedSites)
        {
            var bindings = BindingSpans.Of(globals.Pending.Select(e => (e.Binding.Span, e.Symbol)));
            foreach (var site in skippedSites)
                if (bindings.Holding(types.ComptimeSites[site].Span) is { } holder) unreached.Add(holder);
        }
        bool Skipped((GlobalSymbol Symbol, BindingStmt Binding, ModuleSymbol Module) entry)
        {
            if (!unreached.Contains(entry.Symbol)) return false;
            globals.NoteInit(globals.IdOf(entry.Symbol), new BlockId(0), 0, 0);
            return true;
        }

        // A synthetic FunctionDecl: the FunctionLowerer works on a declaration, and building one here is
        // more honest than giving it a second entry point.
        var unexpanded = typeTable.Comptime?.Unexpanded;
        var body = new Block(
            globals.Pending
                .Where(entry => !Skipped(entry) && unexpanded?.Contains(entry.Module) != true)
                .Select(entry => (Stmt)new GlobalInitStmt(entry.Symbol, entry.Binding))
                .ToArray(),
            default);

        var decl = new FunctionDecl(
            Visibility: VisibilityWord.None, IsMut: false, IsStatic: false, Name: Name, Generics: [],
            Parameters: [], ReturnType: null, Throws: null, Body: body, Span: default) { NameSpan = default };

        return new FunctionLowerer(decl, Name, types, functions, imports, typeTable,
            ModuleLowerer.NoSubstitution, globals, lambdas, instances).Run();
    }

    /// <summary>The name of a global's own initializer: <c>&lt;global:i&gt;</c>, by its slot.</summary>
    public static string EachName(int global) => $"<global:{global}>";

    /// <summary>
    /// The hoisting pass's initializers: one function per global, which the interpreter
    /// runs at the global's first access — so code run at compile time runs no initializer it does
    /// not read, a module's that reaches the world among them (std.path's asks the platform).
    /// </summary>
    public static List<(GlobalId Global, IrFunction Function)> BuildEach(GlobalTable globals, TypeResult types,
        IReadOnlyDictionary<FunctionSymbol, FunctionId> functions, ImportTable imports,
        TypeTable typeTable, LambdaTable lambdas, InstanceTable instances)
    {
        var built = new List<(GlobalId, IrFunction)>();
        var unexpanded = typeTable.Comptime?.Unexpanded;
        foreach (var entry in globals.Pending.ToList())
        {
            // a module with sites still to expand: its initializers hold holes, and
            // the round reads none of its globals
            if (unexpanded?.Contains(entry.Module) == true) continue;
            var global = globals.IdOf(entry.Symbol);
            var name = EachName(global.Value);
            var decl = new FunctionDecl(
                Visibility: VisibilityWord.None, IsMut: false, IsStatic: false, Name: name, Generics: [],
                Parameters: [], ReturnType: null, Throws: null,
                Body: new Block([new GlobalInitStmt(entry.Symbol, entry.Binding)], default), Span: default) { NameSpan = default };
            built.Add((global, new FunctionLowerer(decl, name, types, functions, imports, typeTable,
                ModuleLowerer.NoSubstitution, globals, lambdas, instances).Run()));
        }
        return built;
    }
}

/// <summary>
/// "Fill this global slot with this initializer" — a statement that exists only in the synthetic
/// initializer.
///
/// <para>A node of its own rather than a repurposed <c>BindingStmt</c>: a <c>BindingStmt</c> creates a
/// LOCAL, and that is exactly what must not happen here. The difference in type makes the confusion
/// impossible instead of ruling it out through a condition in the lowerer.</para>
/// </summary>
internal sealed record GlobalInitStmt(GlobalSymbol Symbol, BindingStmt Binding)
    : Stmt(Binding.Span);
