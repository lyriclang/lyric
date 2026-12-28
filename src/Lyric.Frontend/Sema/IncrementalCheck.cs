using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>What <see cref="IncrementalCheck.Apply"/> did: the results to go on with, how many modules it checked of how many there are,
/// and, when it could not do it, why — the caller then checks the whole program. Where the edit is refused before the module is given its
/// new tree (the declarations differ, the text is broken outside a body, the module cannot be swapped) the program is as it was, the source
/// text of the file included, and the model may still be asked about places; where the fallback comes after the swap (the registry of
/// extension blocks changed, more than half of the modules depend on it) the model is made of the new tree and the old results are not
/// to be used again.</summary>
public sealed record IncrementalResult(TypeResult Types, int Checked, int Total, string? Fallback, IReadOnlyList<Diagnostic>? Reader = null)
{
    /// <summary>What the reader says of the new text of the edited file: the syntax errors of the text as it is now, whatever the check
    /// has said before. Empty when the text reads whole.</summary>
    public IReadOnlyList<Diagnostic> ReaderMessages => Reader ?? [];

    public bool Done => Fallback is null;

    /// <summary>The edit was refused before anything of the model was changed: the text it stands on is the one it had, and what was said of it stands.</summary>
    public bool Kept { get; init; }
}

/// <summary>
/// The check of an edited program that goes on from the check of the one before it: the edited module is given its new tree (it keeps its
/// symbols, <see cref="Compilation.TryReplaceBodies"/>) and checked alone, with the modules whose messages point into it. When its
/// fingerprint is what it was, nothing another module reads has changed and that is all. When it is not, the modules that depend on it are
/// checked as well — over and over, while a module they check changes its fingerprint — and the whole program is checked again
/// when the registry of extension blocks changed or more than half of the modules are in the set.
/// </summary>
public static class IncrementalCheck
{
    /// <param name="newText">The text of the edited module's file.</param>
    /// <param name="afterTheModule">Called where the edited module changed what others read, when what is said of it and of the modules checked with it
    /// is what the end will say, and the modules that depend on it are still to be checked (they say what they say after it). Not called otherwise.</param>
    /// <param name="toolchain">What the fingerprints are salted with (any one string, the same for the run).</param>
    public static IncrementalResult Apply(Compilation compilation, BindingResult binding, DiagnosticEngine diagnostics, TypeResult types,
        ModuleSymbol module, string newText, string toolchain, Func<ModuleSymbol, TypeResult, string>? fingerprint = null, bool warnings = true,
        Action? afterTheModule = null)
    {
        // a test says what a changed interface does by saying what the fingerprint is
        string Print(ModuleSymbol m, TypeResult t) => fingerprint?.Invoke(m, t) ?? ModuleFingerprint.Of(m, binding, t, toolchain);
        var total = compilation.Modules.Count;
        types.CollectRetired = true;
        IncrementalResult Fallback(string why) => new(types, 0, total, why);

        var file = compilation.AstOf(module).Span.File;
        var before = Print(module, types);
        var registryBefore = ModuleFingerprint.Registry(compilation, binding, types, toolchain, module);

        // the new text is read to see what it is; the old one is put back where the edit is refused before the tree is given, so that what the
        // model says of places is still the text it was made of
        var oldText = compilation.Sources.GetText(file);
        compilation.Sources.Update(file, newText);
        var reader = new DiagnosticEngine(compilation.Sources);
        var read = ParsedModule.Parse(compilation.Sources, file, reader);
        var parsed = read.Ast;
        var said = reader.Diagnostics.ToArray();
        IncrementalResult Refused(string why)
        {
            compilation.Sources.Update(file, oldText);
            return (said.Length > 0 ? new IncrementalResult(types, 0, total, why, said) : Fallback(why)) with { Kept = true };
        }
        // a text the reader has a say on is taken in place when what it says lies in function bodies and the declarations are the same text:
        // the way a text is while it is typed in
        if (said.Length > 0 && !InBodies(parsed, said)) return Refused("the new text has messages of the reader outside the bodies of functions");
        if (compilation.TryReplaceBodies(module, parsed, binding, types, read.Documentation) is { } refused)
        {
            // declarations that differ are taken in place as well, where the module can be declared again with the symbols it keeps
            if (refused != "the declarations differ") return Refused(refused);
            if (compilation.TryReplaceDeclarations(module, parsed, binding, types, out var afterTheSwap, read.Documentation) is { } notDeclared) return Refused(notDeclared);
            if (afterTheSwap is not null) return new(types, 0, total, afterTheSwap, said);
        }
        // what the reader said of the old text is gone; the declarations it could not read are the new text's
        diagnostics.TakeBackReader(file);
        diagnostics.ReplaceUnparsed(file, reader.UnparsedSpans);

        var checkedModules = new HashSet<ModuleSymbol>(ReferenceEqualityComparer.Instance);
        TypeChecker? lastChecker = null;
        var names = compilation.Modules.ToDictionary(m => m.FullName);
        TypeResult Check(IEnumerable<ModuleSymbol> set)
        {
            var scope = new HashSet<ModuleSymbol>(set, ReferenceEqualityComparer.Instance);
            foreach (var one in scope) { checkedModules.Add(one); types.RemoveFrom(one); diagnostics.TakeBack(one.FullName); }
            // an implicit block taken back when a module was checked is tried again when the module is: what held it back may have gone
            var index = compilation.Modules.Select((m, i) => (m, i)).ToDictionary(x => x.m, x => x.i, ReferenceEqualityComparer.Instance);
            compilation.Extensions.Reinstate(scope, compilation.CachedExtensionCount, b => (b.Phase, index.GetValueOrDefault(b.Module), b.Sequence));
            lastChecker = new TypeChecker(compilation, binding, diagnostics, scope: scope, continuing: types);
            var result = lastChecker.Check();
            UnbindRetired(binding, result);
            return result;
        }

        // what the model keeps of the dependencies is made again for the modules that were checked, and for those whose own list holds one of them:
        // their lists went through its mentions. A table that was never made is made when it is first wanted, from what the model is then.
        void Renew(IEnumerable<ModuleSymbol> rechecked)
        {
            if (compilation.DependencyTable is not { } table) return;
            var gone = rechecked.Select(m => m.FullName).ToHashSet(StringComparer.Ordinal);
            var again = compilation.Modules.Where(m => gone.Contains(m.FullName) || !table.TryGetValue(m.FullName, out var held) || held.Any(gone.Contains))
                .Select(m => m.FullName).ToHashSet(StringComparer.Ordinal);
            foreach (var (name, list) in ReverseDependencies(compilation, binding, types, toolchain, again)) table[name] = list;
        }

        // what said something that points into the module says it again: its lines may have moved
        var first = new List<ModuleSymbol> { module };
        foreach (var home in diagnostics.HomesPointingInto(file)) first.Add(names[home]);
        types = Check(first);
        Renew(first);
        // what the reader says now is said under the module, so that the next edit takes it back
        var reporting = diagnostics.HomeFor;
        diagnostics.HomeFor = _ => module.FullName;
        foreach (var d in said) diagnostics.Report(d);
        diagnostics.HomeFor = reporting;

        var changed = new Queue<ModuleSymbol>();
        if (Print(module, types) != before) changed.Enqueue(module);
        if (ModuleFingerprint.Registry(compilation, binding, types, toolchain, module) != registryBefore)
            return new(types, checkedModules.Count, total, "the extension blocks of the program changed");

        // an interface that changed is the dependents' to check, which takes its time: what is said of the modules checked so far is said first, as
        // the passes after the check say it, and what the dependents say comes after it. The later passes take back and say again what they say of
        // their own modules only, so that the end is what one pass over all of them says.
        var early = false;
        if (changed.Count > 0)
        {
            Semantics.AfterTheCheckAgain(compilation, binding, diagnostics, types, lastChecker!, warnings, first);
            early = true;
            afterTheModule?.Invoke();
        }

        // the dependents of the modules whose interface changed; theirs are checked in turn
        var reverse = changed.Count > 0 ? (compilation.DependencyTable ??= ReverseDependencies(compilation, binding, types, toolchain, null)) : null;
        while (changed.Count > 0)
        {
            var from = changed.Dequeue();
            // the library cannot change in the course of a program's check, and what it holds of the program's types (the defaults it expands for
            // them) is the checks of the modules that own those types; an edit of a library module itself has its dependents among the library
            var inLibrary = from.FullName.StartsWith("std.", StringComparison.Ordinal);
            if (inLibrary) return new(types, checkedModules.Count, total, "the interface of a module of the library changed");
            var dependents = compilation.Modules.Where(m => !ReferenceEquals(m, from) && reverse![m.FullName].Contains(from.FullName)
                                                            && !checkedModules.Contains(m) && !m.FullName.StartsWith("std.", StringComparison.Ordinal)).ToList();
            if (dependents.Count == 0) continue;
            if (checkedModules.Count + dependents.Count > total / 2)
                return new(types, checkedModules.Count, total, "more than half of the modules depend on what changed");
            var prints = dependents.ToDictionary(m => m, m => Print(m, types), ReferenceEqualityComparer.Instance);
            types = Check(dependents);
            Renew(dependents);
            foreach (var m in dependents)
                if (Print(m, types) != prints[m]) changed.Enqueue(m);
        }

        // the passes that read the whole program, for the modules that were checked again: for the dependents' part, what was said of the first set stands
        if (first.Count == checkedModules.Count && early)
            return new(types, checkedModules.Count, total, null, said);
        Semantics.AfterTheCheckAgain(compilation, binding, diagnostics, types, lastChecker!, warnings,
            early ? checkedModules.Except(first, ReferenceEqualityComparer.Instance).Cast<ModuleSymbol>().ToList() : checkedModules);
        return new(types, checkedModules.Count, total, null, said);
    }

    /// <summary>What the check bound in the trees of expansions that are gone is taken out of the table of bindings.</summary>
    private static void UnbindRetired(BindingResult binding, TypeResult types)
    {
        var retired = types.TakeRetiredExpansions();
        if (retired.Count == 0) return;
        var gone = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Node>(retired);
        while (pending.Count > 0)
        {
            var n = pending.Pop();
            if (!gone.Add(n)) continue;
            foreach (var c in NodeText.Children(n)) pending.Push(c);
        }
        binding.Unbind(gone);
        types.ForgetNodes(gone);
    }

    private static bool InBodies(Module parsed, IReadOnlyList<Diagnostic> said)
    {
        var bodies = new List<Span>();
        var stack = new Stack<Node>();
        stack.Push(parsed);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (n is FunctionDecl { Body: { } body }) bodies.Add(body.Span);
            foreach (var c in NodeText.Children(n)) stack.Push(c);
        }
        return said.All(d => bodies.Any(b => d.Span.Start >= b.Start && d.Span.End <= b.End)
                             && (d.Labels ?? []).All(l => l.Span.File != d.Span.File || bodies.Any(b => l.Span.Start >= b.Start && l.Span.End <= b.End)));
    }

    /// <summary>What each module's check depends on, as the model holds it after the edits taken in place (<paramref name="kept"/>: made once and kept from then
    /// on, so that the edits renew it), or made whole from the model as it stands.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyCollection<string>> DependenciesOf(Compilation compilation, BindingResult binding, TypeResult types,
        string toolchain, bool kept) =>
        kept ? compilation.DependencyTable ??= ReverseDependencies(compilation, binding, types, toolchain, null) : ReverseDependencies(compilation, binding, types, toolchain, null);

    /// <summary>What each module's check depends on, made from the model as it stands and not kept: for an editor that makes it after it opened a
    /// package, under a read lease, so that the first edit does not (it stops at its next module when <paramref name="cancellation"/> is). It is
    /// put in the model by <see cref="KeepDependencies"/> under the write lease.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyCollection<string>> MakeDependencies(Compilation compilation, BindingResult binding, TypeResult types,
        string toolchain, CancellationToken cancellation) => ReverseDependencies(compilation, binding, types, toolchain, null, cancellation);

    /// <summary>Puts what <see cref="MakeDependencies"/> made in the model, unless the model has a table already.</summary>
    public static void KeepDependencies(Compilation compilation, IReadOnlyDictionary<string, IReadOnlyCollection<string>> table) =>
        compilation.DependencyTable ??= new Dictionary<string, IReadOnlyCollection<string>>(table);

    private static Dictionary<string, IReadOnlyCollection<string>> ReverseDependencies(Compilation compilation, BindingResult binding,
        TypeResult types, string toolchain, ISet<string>? only, CancellationToken cancellation = default)
    {
        var bound = ModuleFingerprint.BoundModules(compilation, binding, only);
        return compilation.Modules.Where(m => only is null || only.Contains(m.FullName))
            .ToDictionary(m => m.FullName, m =>
            {
                cancellation.ThrowIfCancellationRequested();
                return ModuleFingerprint.Dependencies(m, compilation, binding, types, bound[m.FullName]);
            });
    }
}
