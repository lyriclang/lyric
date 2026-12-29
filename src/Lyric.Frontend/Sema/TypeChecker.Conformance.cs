using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    private enum Provenance { Own, Inherent, Block, Default, Delegated, Blanket }

    /// <summary>Do two functions of one name take a number of arguments in common — a call could
    /// not tell them apart (08 §1.2 rule 2)?</summary>
    private static bool CountsOverlap(Symbol a, Symbol b)
    {
        if (a is not FunctionSymbol f || b is not FunctionSymbol g) return true;
        var (aMin, aMax) = ArityOf(f);
        var (bMin, bMax) = ArityOf(g);
        return aMin <= bMax && bMin <= aMax;
    }

    private void CheckMethodSet(TypeSymbol ts)
    {
        var entries = new List<(string Name, Provenance Kind, Symbol Symbol, Span Span, string Where)>();
        var blockOf = new Dictionary<Symbol, ExtensionBlock>(ReferenceEqualityComparer.Instance);
        foreach (var s in ts.Members.Symbols)
            if (s is FunctionSymbol own)
                entries.Add((own.Name, Provenance.Own, own, own.Declaration?.Span ?? default, $"'{ts.Name}'"));
        foreach (var ext in _comp.Extensions.MethodsFor(ts))
        {
            entries.Add((ext.Symbol.Name, ext.InConformanceBlock ? Provenance.Block : Provenance.Inherent,
                ext.Symbol, ext.Symbol.Declaration?.Span ?? default,
                ext.InConformanceBlock ? $"the conformance block of '{ts.Name}'" : $"an extension of '{ts.Name}'"));
            blockOf[ext.Symbol] = ext.Block;
        }
        // A blanket block's members reach the type where its constraints admit it —
        // BEHIND the type's own, as the lookup asks them: a kind of their own here, because one
        // the type has a member for is hidden, not a collision.
        foreach (var block in _comp.Extensions.Blocks)
            if (block.IsBlanketTarget && BlockSubstitution(block, SelfType(ts)) is not null
                // A conformance it gives that the type declares itself is the coherence check's
                // (SEM0133), not a second report about its methods.
                && !block.Decl.Interfaces.Any(node => Conformance.InterfaceOf(node, _binding) is { } given
                    && DeclaredInterfaceNodes(ts).Any(own => ReferenceEquals(Conformance.InterfaceOf(own, _binding), given))))
                foreach (var m in block.Methods)
                    entries.Add((m.Name, Provenance.Blanket, m, m.Declaration?.Span ?? default, "a blanket extension"));
        // A delegated interface's DEFAULTS run on the outer type and are not forwarded:
        // they are the ordinary defaults, and only the abstract members go to the field.
        foreach (var (iface, _) in InterfacesOf(ts))
            foreach (var m in iface.Members.Symbols)
                if (m is FunctionSymbol { Declaration: FunctionDecl { Body: not null, Generics.Length: 0 } } def)
                    entries.Add((def.Name, Provenance.Default, def, ts.Declaration?.Span ?? default, $"a default of '{iface.Name}'"));
        foreach (var (iface, field) in _result.DelegationsOf(ts))
            foreach (var m in iface.Members.Symbols)
                if (m is FunctionSymbol { IsStatic: false, Declaration: FunctionDecl { Body: null } } forwarded)
                    entries.Add((forwarded.Name, Provenance.Delegated, forwarded, ts.Declaration?.Span ?? default, $"'{iface.Name}' delegated to '{field}'"));

        foreach (var group in entries.GroupBy(e => e.Name, StringComparer.Ordinal))
        {
            var list = group.ToList();
            if (list.Count < 2) continue;
            var owns = list.Where(e => e.Kind == Provenance.Own).ToList();
            var inherent = list.Where(e => e.Kind == Provenance.Inherent).ToList();
            var blocks = list.Where(e => e.Kind == Provenance.Block).ToList();
            var defaults = list.Where(e => e.Kind == Provenance.Default).Select(e => e.Symbol).Distinct().ToList();
            var delegations = list.Where(e => e.Kind == Provenance.Delegated).ToList();
            var blankets = list.Where(e => e.Kind == Provenance.Blanket).ToList();
            var name = group.Key;

            // A blanket member. A name the type has — its own, an
            // extension's, a conformance block's, a default it inherits, a member it leaves to
            // a field — comes first on the type, and the blanket member is HIDDEN for it: a call
            // on the type reaches the type's, generic code that reaches the name through the
            // block's constraints calls the block's. Two functions of one name for one type, so
            // a warning where the type's stands. It was an error where the BLOCK stands — a
            // library's blanket block made a user's type an error in the library.
            if (blankets.Count > 0)
            {
                if (list.Count == blankets.Count)
                {
                    // Nothing of the type's: two blanket blocks that give it one name are two
                    // functions with nothing to choose between them.
                    for (var i = 1; i < blankets.Count; i++)
                        _de.Report("LYR-SEM0121", Severity.Error, blankets[i].Span,
                            $"'{name}' is added to '{ts.Name}' twice — a type holds one function of a name",
                            new DiagnosticNote(blankets[0].Span, "the other one is here"));
                    continue;
                }
                WarnHidden(ts, name, owns.Concat(inherent).Concat(blocks).ToList(), defaults, delegations.Count > 0,
                    blankets.Select(b => b.Span).ToList());
            }

            // An own member settles the name for every conformance; what else declares it collides
            // — except a block implementing ANOTHER INSTANCE of an interface the own member
            // implements too ('Mul<float>' beside the own 'mul' of 'Mul<int>'): the
            // operand picks between them, and the block's stays reachable qualified.
            if (owns.Count > 0)
            {
                foreach (var other in inherent.Concat(blocks))
                {
                    // The type's members are one scope with its inherent blocks' (08 §1.2 rule 1):
                    // a count none of its own takes is an overload beside them.
                    if (other.Kind == Provenance.Inherent && !owns.Any(own => CountsOverlap(own.Symbol, other.Symbol)))
                        continue;
                    if (other.Kind == Provenance.Block && blockOf.TryGetValue(other.Symbol, out var block)
                        && block.Decl.Interfaces.Any(n => ResolveType(n, DeclarationScope(ts)) is GenericInstance { Definition: var heterogeneous }
                            && heterogeneous.Members.LookupLocal(name) is FunctionSymbol))
                        continue;
                    _de.Report("LYR-SEM0121", Severity.Error, other.Span,
                        $"'{name}' is a member of '{ts.Name}' already"
                        + (other.Kind == Provenance.Inherent
                            ? " at this count, and a type holds one function of a name and a count — "
                            : ", and a type holds one function of a name — ")
                        + (other.Kind == Provenance.Block
                            ? $"'{ts.Name}.{name}' implements it for every conformance; drop this one"
                            : "rename the extension, or make it the member"),
                        new DiagnosticNote(owns.FirstOrDefault(own => CountsOverlap(own.Symbol, other.Symbol)) is { Symbol: not null } near
                            ? near.Span : owns[0].Span, $"'{name}' is declared here"));
                }
                continue;
            }

            // Inherent extensions: one, and not beside a default or a conformance's implementation.
            for (var i = 1; i < inherent.Count; i++)
                if (inherent.Take(i).FirstOrDefault(earlier => CountsOverlap(earlier.Symbol, inherent[i].Symbol)) is { Symbol: not null } clash)
                    _de.Report("LYR-SEM0121", Severity.Error, inherent[i].Span,
                        $"'{name}' is added to '{ts.Name}' twice at one count — a type holds one function of a name and a count",
                        new DiagnosticNote(clash.Span, "the other one is here"));
            if (inherent.Count > 0)
            {
                foreach (var block in blocks)
                    _de.Report("LYR-SEM0121", Severity.Error, block.Span,
                        $"'{name}' is both an extension of '{ts.Name}' and the implementation of a conformance — "
                        + "one function of a name: make the extension the implementation, or rename it",
                        new DiagnosticNote(inherent[0].Span, "the extension is here"));
                foreach (var def in defaults)
                    _de.Report("LYR-SEM0121", Severity.Error, inherent[0].Span,
                        $"'{name}' is a default of an interface '{ts.Name}' conforms to, and an extension of the "
                        + "same name is a second function of it — make the extension the conformance's "
                        + "implementation ('extend' with the interface), or rename it",
                        new DiagnosticNote(def.Declaration?.Span ?? default, "the default is here"));
                foreach (var d in delegations)
                    _de.Report("LYR-SEM0121", Severity.Error, inherent[0].Span,
                        $"'{name}' is forwarded by {d.Where}, and an extension of the same name is a second function of it");
                continue;
            }

            // Delegations: one field answers a name, and no default of another interface beside it.
            if (delegations.Count > 0)
            {
                var fields = delegations.Select(d => d.Where).Distinct().ToList();
                if (fields.Count > 1)
                    _de.Report("LYR-SEM0121", Severity.Error, delegations[0].Span,
                        $"'{name}' would be delegated twice on '{ts.Name}': {string.Join(" and ", fields)} — one function of a name; write '{name}' on '{ts.Name}'");
                else if (blocks.Count > 0 || defaults.Count > 0)
                    _de.Report("LYR-SEM0121", Severity.Error, delegations[0].Span,
                        $"'{name}' is forwarded by {delegations[0].Where} and also "
                        + (blocks.Count > 0 ? "implemented in a conformance block" : "a default of another interface")
                        + $" — one function of a name; write '{name}' on '{ts.Name}' or drop one");
                continue;
            }

            // Two defaults, nobody's implementation: the type decides.
            if (blocks.Count == 0 && defaults.Count > 1)
                _de.Report("LYR-SEM0043", Severity.Error, ts.Declaration?.Span ?? default,
                    $"'{ts.Name}' conforms to interfaces that both default '{name}' — implement '{name}' on "
                    + $"'{ts.Name}', one function for both",
                    defaults.Select(d => new DiagnosticNote(d.Declaration?.Span ?? default, "a default is here")).ToArray());
            // Conformance blocks each implementing the name for their interface are the one case
            // of two functions, scoped: the unqualified call is refused where it stands.
        }
    }

    /// <summary>
    /// The warning for a blanket member a type's own hides (<c>LYR-SEM0168</c>):
    /// where the type's member stands — the function the author wrote, in the body or in a
    /// block of the type; for a default the type inherits, or a member it leaves to a field, at
    /// the type, which is what its author wrote.
    /// </summary>
    private void WarnHidden(TypeSymbol ts, string name,
        List<(string Name, Provenance Kind, Symbol Symbol, Span Span, string Where)> written, List<Symbol> defaults,
        bool delegated, List<Span> hidden)
    {
        var (subject, at, reached) = written.Count > 0
            ? ($"'{ts.Name}.{name}'", (written[0].Symbol.Declaration as FunctionDecl)?.NameSpan ?? written[0].Span, "this one")
            : defaults.Count > 0
                ? ($"'{name}', a default of '{InterfaceNameOf(defaults[0])}',", TypeNameSpan(ts), "the default")
                : ($"'{name}', which '{ts.Name}' leaves to '{DelegatedTo(ts, name)}',", TypeNameSpan(ts), "the field's");
        if (!delegated && written.Count == 0 && defaults.Count == 0) return;
        _de.Report("LYR-SEM0168", Severity.Warning, at,
            $"{subject} hides the blanket member '{name}' for '{ts.Name}': a call on a '{ts.Name}' reaches {reached}, "
            + $"and generic code that reaches '{name}' through the block's constraints calls the block's — two "
            + "functions of one name; rename one, unless they are meant to differ",
            hidden.Select(span => new DiagnosticNote(span, "the blanket member is here")).ToArray());
    }

    /// <summary>The name of the interface a default belongs to.</summary>
    private static string InterfaceNameOf(Symbol member) =>
        (member as FunctionSymbol)?.Home?.Members.Symbols.OfType<TypeSymbol>()
            .FirstOrDefault(t => t.Kind == TypeSymbolKind.Interface && t.Members.Symbols.Contains(member))?.Name
        ?? "an interface";

    /// <summary>The field a type leaves a member to.</summary>
    private string DelegatedTo(TypeSymbol ts, string name)
    {
        foreach (var (iface, field) in _result.DelegationsOf(ts))
            if (iface.Members.LookupLocal(name) is FunctionSymbol) return field;
        return "a field";
    }

    /// <summary>Where a type's name stands in its declaration.</summary>
    private static Span TypeNameSpan(TypeSymbol ts) => ts.Declaration switch
    {
        StructDecl s => s.NameSpan,
        ClassDecl c => c.NameSpan,
        EnumDecl e => e.NameSpan,
        { } other => other.Span,
        null => default,
    };

    private bool DeclaredInModule(TypeSymbol ts, ModuleSymbol module) =>
        ReferenceEquals(module.Members.LookupLocal(ts.Name), ts);

    private static bool IsSealed(TypeSymbol iface) => iface.Declaration is InterfaceDecl { IsSealed: true };

    /// <summary>
    /// A sealed interface's conformers stand in the module that declares it — a type, a
    /// conformance block, a child interface alike; the set is closed there, and a match of type
    /// patterns over it may rely on that.
    /// </summary>
    private void RequireSealedInModule(TypeNode[] interfaces, ModuleSymbol module, string name)
    {
        foreach (var node in interfaces)
            foreach (var (iface, _) in ClosureOfNode(node))
                if (IsSealed(iface) && !DeclaredInModule(iface, module))
                    _de.Report("LYR-SEM0132", Severity.Error, NodeSpan(node),
                        $"'{iface.Name}' is sealed: its conformers stand in the module that declares it, and '{name}' does not");
    }

    /// <summary>The conformers of a sealed interface: the structs, classes and enums of its module
    /// that reach it, directly or through a parent, in their own list or in a conformance block
    /// of that module.</summary>
    private IEnumerable<TypeSymbol> SealedConformers(TypeSymbol iface)
    {
        var module = _comp.Modules.FirstOrDefault(m => DeclaredInModule(iface, m));
        if (module is null) yield break;
        bool Reaches(TypeNode node) => ClosureOfNode(node).Any(p => ReferenceEquals(p.iface, iface));
        var seen = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var symbol in module.Members.Symbols)
            if (symbol is TypeSymbol { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum } ts
                && DeclaredInModule(ts, module) && DeclaredInterfaceNodes(ts).Any(Reaches) && seen.Add(ts))
                yield return ts;
        foreach (var block in _comp.Extensions.Blocks)
            if (ReferenceEquals(block.Module, module)
                && block.Target is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum } target
                && block.Decl.Interfaces.Any(Reaches) && seen.Add(target))
                yield return target;
    }

    /// <summary>What the type patterns leave uncovered of a sealed interface's conformers, as the
    /// patterns to add.</summary>
    private List<string> MissingConformers(TypeSymbol iface, List<Pattern> pats)
    {
        var covered = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var p in pats)
            foreach (var node in p switch { TypePattern tp => new[] { tp.Type }, TypeSetPattern ts => ts.Types, _ => [] })
                if (node is NamedType nt && _binding.Resolve(nt) is { } bound
                    && (bound is ImportBindingSymbol ib ? ib.Target : bound) is TypeSymbol tested)
                    covered.Add(tested);
        return SealedConformers(iface).Where(c => !covered.Contains(c)).Select(c => $"_: {c.Name}").ToList();
    }

    // --- interface conformance with a signature match ---

    /// <summary>
    /// <c>Identity</c> is an object's: the equality it gives is the object itself, its
    /// hash the address. A struct or an enum is a value and has neither — refused where the
    /// synthesis meets it, and here for a block that writes the conformance by hand. The list comes
    /// back without what was refused: the members of a conformance that cannot be are not asked.
    /// </summary>
    private TypeNode[] RequireIdentityOfAnObject(TypeSymbol implementer, TypeNode[] interfaces, string name)
    {
        // A coroutine is an object too: std.core's block gives it Identity.
        if (_identity is null || implementer.Kind is TypeSymbolKind.Class or TypeSymbolKind.Interface
            || ReferenceEquals(implementer, _coroutine)) return interfaces;
        bool Refused(TypeNode node) => Conformance.InterfaceOf(node, _binding) is { } iface
            && Conformance.WithParents(iface, _binding).Any(p => ReferenceEquals(p, _identity));
        foreach (var node in interfaces.Where(Refused))
            _de.Report("LYR-SEM0135", Severity.Error, NodeSpan(node), Synthesis.IdentityOfAValue(name));
        return interfaces.Where(n => !Refused(n)).ToArray();
    }

    private void CheckTypeConformance(string typeName, TypeNode[] interfaces, ModuleSymbol module, string?[]? delegates = null)
    {
        if (module.Members.LookupLocal(typeName) is TypeSymbol ts)
            CheckTypeConformance(ts, interfaces, module, typeName, delegates);
    }

    // One matching implementation per abstract interface method, either an own member or a visible
    // extension; default methods may be missing. The signature has to match exactly.
    /// <param name="delegates">The field an entry delegates to (<c>Walker by legs</c>), by
    /// index: its members the type does not write itself are forwarded, and conformance is
    /// satisfied by that.</param>
    /// <param name="self">What <c>Self</c> is for the conformer: the block's target instance for a
    /// generic block (<c>List&lt;T&gt;</c> with the block's own T), else the type itself.</param>
    /// <param name="from">The block whose list this is, for a conformance an <c>extend</c> block
    /// declares; <c>null</c> for the type's own list.</param>
    private void CheckTypeConformance(TypeSymbol implementer, TypeNode[] interfaces, ModuleSymbol module, string name,
        string?[]? delegates = null, LyrType? self = null, ExtensionBlock? from = null)
    {
        if (interfaces.Length == 0) return;
        RequireSealedInModule(interfaces, module, name);
        interfaces = RequireIdentityOfAnObject(implementer, interfaces, name);
        var candidates = CandidateMethods(implementer, module);
        // A string reaches the members written once on its view — at a call, and as the
        // witness of a conformance alike: 'extend string :: [Contains<char>] { }' is
        // answered by the view's 'contains', a name the string's own blocks leave free.
        if (implementer is { Kind: TypeSymbolKind.Builtin, Name: "string" } && _stringView is { } ofText)
            foreach (var (viewName, viewMembers) in CandidateMethods(ofText, module))
                candidates.TryAdd(viewName, viewMembers);

        // Of several candidates of one name, those written where THIS conformance is declared
        // come first: two blocks of one type may each give a 'greet', one for 'Greeter'
        // and one for 'Waver', and a block's member is its own interfaces'. The first that fit
        // was the answer recorded for both conformances — and the record is what the lowering
        // reads: a static through a constraint, 'T.label()', called the other block's.
        if (from is not null)
            foreach (var sameName in candidates.Values)
            {
                if (sameName.Count < 2) continue;
                var here = sameName.Where(c => ReferenceEquals(_comp.Extensions.BlockOf(c), from)).ToList();
                if (here.Count == 0 || here.Count == sameName.Count) continue;
                var elsewhere = sameName.Where(c => !ReferenceEquals(_comp.Extensions.BlockOf(c), from)).ToList();
                sameName.Clear();
                sameName.AddRange(here);
                sameName.AddRange(elsewhere);
            }
        var delegated = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < interfaces.Length; i++)
        {
            if (delegates is null || i >= delegates.Length || delegates[i] is not { } field) continue;
            if (Conformance.InterfaceOf(interfaces[i], _binding) is not { } target) continue;
            foreach (var reached in Conformance.WithParents(target, _binding)) delegated.Add(reached);
            if (implementer.Members.LookupLocal(field) is not FieldSymbol fs)
            {
                _de.Report("LYR-SEM0123", Severity.Error, NodeSpan(interfaces[i]),
                    $"'{name}' delegates '{target.Name}' to '{field}', which is no field of it");
                continue;
            }
            // The field conforms to the interface, or is a value of it (or of a child of it).
            var fieldType = FieldType(fs);
            var ok = fieldType is NamedRef { Symbol: { Kind: TypeSymbolKind.Interface } held }
                ? Conformance.WithParents(held, _binding).Any(p => ReferenceEquals(p, target))
                : TypeFacts.SymbolOf(fieldType) is { } sym && ConformsTo(sym, target);
            if (!ok)
            {
                _de.Report("LYR-SEM0123", Severity.Error, NodeSpan(interfaces[i]),
                    $"'{name}' delegates '{target.Name}' to '{field}', and '{field}: "
                    + $"{TypeFacts.Display(fieldType)}' does not conform to it");
                continue;
            }
            foreach (var reached in Conformance.WithParents(target, _binding))
                _result.RecordDelegation(implementer, reached, field, fs);
        }
        // One instance list across the walk: a parent written out beside its child is checked
        // once, while two instances of one interface are still two conformances to check.
        var seen = new List<LyrType>();
        // A parent another block on the same shape gives, under constraints this block entails, is
        // that block's to answer, not this one's (ParentsGivenBeside).
        if (from is not null)
            foreach (var parent in ParentsGivenBeside(from)) seen.Add(WithoutFixations(new NamedRef(parent)));

        // A generic member of an interface with no value takes a conformer's own in the default's
        // place, checked against it below: no value's static type chooses between them. A GENERIC
        // interface refuses that for now (2.17): its defaults are still lowered for its value, so a
        // call would pick its target by the receiver's static type — the default through the
        // interface, the override through the concrete type — and a default calling the member on
        // 'this' would run past the conformer's own. SEM0079 refuses the same failure in a chain.
        foreach (var node in interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } iface) continue;
            foreach (var contributed in Conformance.WithParents(iface, _binding))
            {
                if (ReplacesGenericDefaults(contributed)) continue;
                foreach (var symbol in contributed.Members.Symbols)
                    if (symbol is FunctionSymbol { Generics.Length: > 0, Declaration: FunctionDecl { Body: not null } } generic
                        && candidates.TryGetValue(generic.Name, out var owns))
                        foreach (var own in owns)
                        {
                            if (own.Declaration is not { } ownDeclaration) continue;
                            _de.Report("LYR-SEM0082", Severity.Error, ownDeclaration.Span,
                                $"'{name}.{generic.Name}' stands in place of a generic default of the generic "
                                      + $"interface '{contributed.Name}', which is not possible yet — a default of "
                                      + $"'{contributed.Name}' that calls '{generic.Name}' on 'this' would not reach "
                                      + "it; give it another name",
                                new DiagnosticNote(generic.Declaration?.Span ?? default,
                                    $"'{generic.Name}' is declared here"));
                        }
            }
        }

        // The ENTRIES of this one list, resolved: an entry repeating an earlier one at the same
        // arguments is refused (3.6.0). Entries, not closures — a parent written out beside its
        // child is documenting style, and a repetition ACROSS declarations may live in another
        // module, where refusing it would let an upstream adoption break a downstream build.
        var entrySeen = new List<(LyrType Type, Span Span)>();

        foreach (var node in interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } direct)
            {
                // An unknown name was the resolver's error already; a known one that is not an
                // interface is this one. Until 2.15 it was NOTHING: the entry was skipped, so
                // 'struct S :: [Vec2]' declared a conformance nobody ever checked and nobody
                // reported — the quietest way for a mistake to survive a compiler.
                var written = node is NamedType nt ? _binding.Resolve(nt) : null;
                if (written is ImportBindingSymbol imported) written = imported.Target;
                if (written is not null and not ErrorSymbol)
                    _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                        $"only an interface can stand in the conformance list of '{name}' — "
                        + $"'{written.Name}' is not one");
                continue;
            }

            var entry = ResolveType(node, from?.MethodScope ?? _currentModule?.Members ?? _comp.Builtins);
            if (entrySeen.FirstOrDefault(e => LyrType.Equal(e.Type, entry)) is { Type: not null } first)
            {
                _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                    $"'{TypeFacts.Display(entry)}' repeats an earlier entry of this list — one "
                    + "conformance, declared once",
                    new DiagnosticNote(first.Span, "the first entry is here"));
                continue;
            }
            entrySeen.Add((entry, NodeSpan(node)));
            // A parent's associated type the interface's list fixes is the conformer's answer
            // (05 §8 rule 7).
            CheckFixedAnswers(node, direct, entry, self ?? SelfType(implementer), name);


            foreach (var (iface, subst) in ClosureOfNode(node, seen, from?.MethodScope))
            {
                if (iface.Declaration is not InterfaceDecl idecl) continue;
                var implied = ReferenceEquals(iface, direct) ? "" : $" (implied by '{direct.Name}')";

                foreach (var im in idecl.Members)
                {
                    // A generic DEFAULT that cannot be replaced (LYR-SEM0082 above) is no part of
                    // the contract. One that can is: a conformer's own of the name
                    // answers it and has its signature — compared below, as an abstract generic
                    // member's is, with the conformer's parameters read as the interface's.
                    if (im.Generics.Length > 0 && im.Body is not null && !ReplacesGenericDefaults(iface)) continue;
                    // Nor is a PRIVATE helper: the interface's defaults call it, no
                    // conformer answers it, and a method of its name in a conformer is the
                    // conformer's own.
                    if (im.IsPrivateHelper) continue;

                    var found = candidates.TryGetValue(im.Name, out var c) ? c : null;
                    if (found is null)
                    {
                        if (delegated.Contains(iface))
                        {
                            // Forwarded to the field (05 §5 rule 1) — a generic member too, one
                            // forwarder per use. A field of an interface holds no generic member:
                            // such an interface is no type of a value (LYR-SEM0126).
                            // As if 'mut fn m(…) { this.field.m(…); }' were written (05 §5): a
                            // 'mut fn' writes the field's value, so a VALUE in the field — a
                            // struct, an enum, a builtin — is in a 'var' field, as the written
                            // forwarder would need it (LYR-SEM0019 there). A reference — a class,
                            // a value of an interface — is written through, whatever the field.
                            if (im.IsMut && im.Body is null
                                     && _result.DelegationOf(implementer, iface) is { } to
                                     && implementer.Members.LookupLocal(to) is FieldSymbol { Declaration: FieldDecl { IsVar: false } } fixedField
                                     && FieldType(fixedField) is var heldType && !heldType.IsError
                                     && heldType is not (ArrayOf or CoroutineOf)
                                     && TypeFacts.KindOf(heldType) is not (TypeSymbolKind.Class or TypeSymbolKind.Interface))
                                _de.Report("LYR-SEM0019", Severity.Error, NodeSpan(node),
                                    $"'{name}' delegates 'mut fn {im.Name}' of '{iface.Name}' to '{to}', a value in a field "
                                    + $"that is no 'var' — forwarded, '{im.Name}' would write it; declare the field 'var {to}'",
                                    new DiagnosticNote(fixedField.Declaration?.Span ?? default, $"'{to}' is declared here"));
                            continue;
                        }
                        if (im.Body is null) // abstract and not implemented
                            _de.Report("LYR-SEM0020", Severity.Error, NodeSpan(node),
                                $"'{name}' does not implement abstract method '{im.Name}' of interface '{iface.Name}'{implied}",
                                from is not null && im.Name == "debug" && iface.Home is { FullName: "std.core" }
                                    ? [new DiagnosticNote(im.Span, $"'{im.Name}' is declared here"), DiagnosticNote.Help(
                                        "'debug' is derived at a type's declaration, never in an 'extend' block, and a type has it "
                                        + "without being asked — leave 'Debug' out of this list, or write 'debug' here")]
                                    : [new DiagnosticNote(im.Span, $"'{im.Name}' is declared here")]);
                        else _result.InheritedDefaults.Add(new InheritedDefault(iface, im, implementer, self ?? SelfType(implementer), NodeSpan(node)));
                        continue; // a default method is inherited
                    }
                    var at = self ?? SelfType(implementer);
                    var want = (FnType)Substitute(FnTypeOf(FnSym(iface, im.Name)!), WithSelf(subst, iface, at));
                    // An associated type the conformer did not answer was reported where it
                    // stands (SEM0128); the signature that reads it has nothing to compare.
                    if (ContainsError(want)) continue;

                    if (im.Generics.Length > 0)
                    {
                        var promisedGeneric = FnSym(iface, im.Name)!;
                        if (found.FirstOrDefault(candidate => GenericSignatureMismatch(want, promisedGeneric, candidate) is null)
                            is { } answering)
                        {
                            // Recorded as a plain member's answer is: no table holds a generic
                            // member, and the lowering asks which block's it is by the interface.
                            _result.RecordConformanceImpl(implementer, iface, im.Name,
                                InstanceOfConformance(iface, subst), answering, self);
                            CheckWitnessWord(answering, implementer, iface, name, NodeSpan(node));
                            CheckKeepsNoMore(im, answering, $"{name}.{im.Name}", NodeSpan(node));
                            CheckWritesNoMore(want, im, answering, $"{name}.{im.Name}", NodeSpan(node));
                            continue;
                        }
                        var differs = GenericSignatureMismatch(want, promisedGeneric, found[0])!;
                        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, DeclNameSpan(found[0].Declaration, NodeSpan(node)),
                            $"'{name}.{im.Name}' does not match interface '{iface.Name}'{implied}: {differs}")
                        {
                            Labels = im.NameSpan.File.IsValid ? [new LabeledSpan(im.NameSpan, "interface method declared here")] : null,
                        });
                        continue;
                    }

                    // With several candidates the CONFORMANCE decides which one is meant, so a
                    // match anywhere in the list satisfies it. Only when none fits is there
                    // something to report, and then the single-candidate case reports as before:
                    // one name, one implementation, one reason it does not match.
                    if (found.FirstOrDefault(candidate => SignatureMismatch(want, im, candidate, at) is null)
                        is { } satisfying)
                    {
                        // The lowering builds one vtable row per instance and cannot tell two
                        // overloads apart by name; this is the comparison it would otherwise have
                        // to repeat.
                        _result.RecordConformanceImpl(implementer, iface, im.Name,
                            InstanceOfConformance(iface, subst), satisfying, self);
                        // A generic member as the witness: the instance the lowering
                        // calls, its own parameters as the conformance bound them.
                        if (satisfying.Generics.Length > 0 && im.Generics.Length == 0
                            && WitnessArguments(want, satisfying, WitnessSignature(satisfying, at), OwnerSubstOf(satisfying, at)) is { } witness)
                            _result.RecordWitnessArguments(satisfying, InstanceOfConformance(iface, subst),
                                satisfying.Generics.Select(g => witness[g]).ToArray());
                        CheckWitnessWord(satisfying, implementer, iface, name, NodeSpan(node));
                        CheckKeepsNoMore(im, satisfying, $"{name}.{im.Name}", NodeSpan(node));
                        CheckWritesNoMore(want, im, satisfying, $"{name}.{im.Name}", NodeSpan(node));
                        CheckCloseWithinError(at, iface, im, satisfying, name, NodeSpan(node));
                        continue;
                    }

                    var impl = found[0];
                    if (found.Count > 1)
                        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, NodeSpan(node),
                            $"'{name}' has {found.Count} '{im.Name}', and none of them matches "
                            + $"interface '{iface.Name}'{implied}: expected "
                            + $"'{TypeFacts.Display(want)}'",
                            found.Select(candidate => new DiagnosticNote(
                                DeclNameSpan(candidate.Declaration, default),
                                $"this one is '{TypeFacts.Display(FnTypeOf(candidate))}'")).ToArray())
                        {
                            Labels = im.NameSpan.File.IsValid ? [new LabeledSpan(im.NameSpan, "interface method declared here")] : null,
                        });
                    else if (UnmetBoundOf(impl, at) is { } unmet)
                        ReportUnmetBound(im, iface, implied, impl, at, unmet, NodeSpan(node));
                    else if (SignatureMismatch(want, im, impl, at) is { } reason)
                        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, DeclNameSpan(impl.Declaration, NodeSpan(node)),
                            $"'{name}.{im.Name}' does not match interface '{iface.Name}'{implied}: {reason}")
                        {
                            Labels = im.NameSpan.File.IsValid ? [new LabeledSpan(im.NameSpan, "interface method declared here")] : null,
                        });
                }

                // Its constants (05 §7 rule 2): answered in the type's body or in a block, with the
                // type the interface writes, 'Self' read as the conformer.
                foreach (var st in idecl.Statics)
                {
                    if (iface.Members.LookupLocal(st.Binding.Name) is not GlobalSymbol promised) continue;
                    // The type's constant of the name — or, for a conformance a GENERIC block
                    // declares, the constant that block holds: one per instance of the block's
                    // parameters (04 §1 rule 6), and the instances the block reaches are the
                    // ones that conform.
                    if ((StaticOf(implementer, st.Binding.Name)
                         ?? (from is { Decl.Generics.Length: > 0 } ? from.MethodScope.LookupLocal(st.Binding.Name) as GlobalSymbol : null))
                        is not { } answer)
                    {
                        _de.Report("LYR-SEM0020", Severity.Error, NodeSpan(node),
                            $"'{name}' does not answer the static '{st.Binding.Name}' of interface '{iface.Name}'{implied} — "
                            + $"declare '{(st.Binding.IsConst ? "const" : "static let")} {st.Binding.Name}' on it",
                            new DiagnosticNote(st.Span, $"'{st.Binding.Name}' is declared here"));
                        continue;
                    }
                    CheckWitnessWord(answer, implementer, iface, name, NodeSpan(node));
                    // a 'const' of the interface is known while translating, and a 'static let' is not
                    if (st.Binding.IsConst && !IsConstant(answer))
                        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, DeclNameSpan(answer.Declaration, NodeSpan(node)),
                            $"'{name}.{st.Binding.Name}' does not match interface '{iface.Name}'{implied}: it is a 'static let', "
                            + $"and the interface declares a 'const' — declare 'const {st.Binding.Name}'")
                        {
                            Labels = st.Binding.NameSpan.File.IsValid ? [new LabeledSpan(st.Binding.NameSpan, "interface constant declared here")] : null,
                        });
                    var wanted = Substitute(GlobalTypeOf(promised), WithSelf(subst, iface, self ?? SelfType(implementer)));
                    var answered = GlobalTypeOf(answer);
                    if (!ContainsError(wanted) && !answered.IsError && !LyrType.Equal(wanted, answered))
                        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, DeclNameSpan(answer.Declaration, NodeSpan(node)),
                            $"'{name}.{st.Binding.Name}' does not match interface '{iface.Name}'{implied}: it is "
                            + $"'{TypeFacts.Display(answered)}', expected '{TypeFacts.Display(wanted)}'")
                        {
                            Labels = st.Binding.NameSpan.File.IsValid ? [new LabeledSpan(st.Binding.NameSpan, "interface constant declared here")] : null,
                        });
                }
            }
        }
    }

    /// <summary>
    /// The word of a member that answers an interface. A conformance is as visible as its type and its interface, whichever is narrower,
    /// and it cannot be narrowed — so a member that answers it and is written narrower, in
    /// the type's body or in an inherent block, would be called through the interface by callers
    /// its own name refuses. It says the conformance's word itself (<c>LYR-SEM0167</c>), as Swift
    /// asks of a witness.
    ///
    /// <para>A conformance block's members need no check: they take the block's visibility — the
    /// resolver declares them as wide as can be —, and a word on one is refused
    /// (<c>LYR-SEM0150</c>).</para>
    /// </summary>
    private void CheckWitnessWord(Symbol witness, TypeSymbol implementer, TypeSymbol iface, string typeName, Span entry)
    {
        var (written, how) = witness switch
        {
            FunctionSymbol fn => (fn.Visibility, $"{(fn.IsStatic ? "static " : "")}{(fn.IsMut ? "mut " : "")}fn {fn.Name}"),
            GlobalSymbol constant => (constant.Visibility, $"{(IsConstant(constant) ? "const" : "static let")} {constant.Name}"),
            _ => (Visibility.Public, ""),
        };
        var needed = implementer.Visibility < iface.Visibility ? implementer.Visibility : iface.Visibility;
        if (written >= needed || witness.Declaration is not { } declaration) return;
        // One member may answer the same interface from two lists, a parent written out beside
        // its child in another block: said once.
        if (!_witnessWordsSaid.Add(witness)) return;

        static string Said(Visibility visibility) => visibility switch
        {
            Visibility.Public => "pub",
            Visibility.Internal => "internal",
            _ => "private",
        };
        var at = declaration switch
        {
            FunctionDecl fn => fn.NameSpan,
            StaticBindingDecl constant => constant.NameSpan,
            _ => declaration.Span,
        };
        var write = needed == Visibility.Public ? $"'pub {how}'" : $"'{how}' — no word, or 'internal'";
        _de.Report("LYR-SEM0167", Severity.Error, at,
            $"'{witness.Name}' answers '{iface.Name}.{witness.Name}' for '{typeName}' and is {Said(written)}, but "
            + $"the conformance is {Said(needed)} — as visible as '{typeName}' and '{iface.Name}' — and "
            + $"would call it where its own name is refused: write {write}",
            new DiagnosticNote(entry, "the conformance is declared here"));
    }

    private readonly HashSet<Symbol> _witnessWordsSaid = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether a conformer's own member takes the place of a generic default of this
    /// interface: in Lyric 5, for an interface that is generic in
    /// nothing — the one whose defaults are instantiated per conformer.</summary>
    private bool ReplacesGenericDefaults(TypeSymbol iface) => iface.Generics.Length == 0;

    /// <summary>Why a conformer's generic member does not answer an abstract generic one of the
    /// interface, or <c>null</c>: as many type parameters, the same constraints on each, and
    /// the signature equal once the conformer's parameters are read as the interface's.</summary>
    private string? GenericSignatureMismatch(FnType want, FunctionSymbol promised, FunctionSymbol candidate)
    {
        if (candidate.Generics.Length != promised.Generics.Length)
            return $"it takes {candidate.Generics.Length} type parameter(s), the interface's member {promised.Generics.Length}";
        var renamed = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < candidate.Generics.Length; i++)
            renamed[candidate.Generics[i]] = new TypeParamType(promised.Generics[i]);
        for (var i = 0; i < candidate.Generics.Length; i++)
        {
            var asked = promised.Generics[i].Constraints.Select(ConstraintInterface).OfType<TypeSymbol>().ToHashSet(ReferenceEqualityComparer.Instance);
            var given = candidate.Generics[i].Constraints.Select(ConstraintInterface).OfType<TypeSymbol>().ToHashSet(ReferenceEqualityComparer.Instance);
            if (!asked.SetEquals(given))
                return $"its type parameter '{candidate.Generics[i].Name}' is constrained otherwise than the interface's '{promised.Generics[i].Name}'";
        }
        var have = Substitute(FnTypeOf(candidate), renamed);
        return LyrType.Equal(want, have) ? null
            : $"it is '{TypeFacts.Display(have)}', expected '{TypeFacts.Display(want)}'";
    }

    // The parent list of an interface: every entry an interface, no chain back to the declaring
    // one, and no member redeclared. An inherited member keeps its declaring interface — a name
    // occurring twice along one chain would make the same call dispatch differently through the
    // child and through the parent, so redeclaration is refused rather than given override
    // semantics the method tables do not have.
    private void CheckInterfaceParents(InterfaceDecl decl, ModuleSymbol module)
    {
        if (decl.Interfaces.Length == 0) return;
        if (module.Members.LookupLocal(decl.Name) is not TypeSymbol self) return;

        // SEVERAL parents since 2.16. The rule before it said one, on the grounds that a parent's
        // default method needs its own slot indexes to stay valid behind a child-typed receiver.
        // Measured: they do. The dispatch table is keyed by (concrete type, interface) and the
        // lowering emits a row per interface in the closure, so every parent keeps its own slot
        // numbering and nothing is remapped. What a second parent really costs is the rule below.

        // The same repetition rule the conformance list has (3.6.0): the ENTRIES of one parent
        // list, compared as resolved types, so '[G<int>, G<string>]' stays two entries and
        // '[P, P]' is one written twice.
        var entrySeen = new List<(LyrType Type, Span Span)>();

        foreach (var node in decl.Interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } parent)
            {
                // An unknown name was the resolver's error already; a known one that is not an
                // interface is this one.
                var s = node is NamedType nt ? _binding.Resolve(nt) : null;
                if (s is ImportBindingSymbol ib) s = ib.Target;
                if (s is not null and not ErrorSymbol)
                    _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                        $"only an interface can stand in the parent list of '{decl.Name}'");
                continue;
            }
            if (Conformance.WithParents(parent, _binding).Any(p => ReferenceEquals(p, self)))
            {
                _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                    ReferenceEquals(parent, self)
                        ? $"interface '{decl.Name}' cannot inherit itself"
                        : $"interface '{decl.Name}' inherits itself through '{parent.Name}' — the parent chain cannot be circular");
                continue;
            }

            var entry = ResolveType(node, DeclarationScope(self));
            if (entrySeen.FirstOrDefault(e => LyrType.Equal(e.Type, entry)) is { Type: not null } first)
                _de.Report("LYR-SEM0078", Severity.Error, NodeSpan(node),
                    $"'{TypeFacts.Display(entry)}' repeats an earlier entry of this list — one "
                    + "parent, named once",
                    new DiagnosticNote(first.Span, "the first entry is here"));
            else entrySeen.Add((entry, NodeSpan(node)));
        }

        // Seeding with 'self' keeps a cyclic chain from presenting the declaring interface's own
        // members as inherited ones. The set is shared across the parents, which is what makes a
        // DIAMOND cost nothing: a shared ancestor is walked once, so its members arrive once and
        // the two paths to it are indistinguishable afterwards — as they should be, since they
        // lead to the same declaration.
        var seen = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance) { self };
        var inherited = new Dictionary<string, (TypeSymbol Iface, FunctionSymbol Fn)>(StringComparer.Ordinal);

        // Per NODE rather than per symbol, so the clash can be reported at the entry that brought
        // the second one rather than at the whole declaration.
        foreach (var node in decl.Interfaces)
        {
            if (Conformance.InterfaceOf(node, _binding) is not { } parent) continue;

            foreach (var iface in Conformance.WithParents(parent, _binding, seen))
                foreach (var sym in iface.Members.Symbols)
                {
                    if (sym is not FunctionSymbol fn) continue;
                    if (inherited.TryAdd(fn.Name, (iface, fn))) continue;

                    // Two parents, one name, two declarations — the one thing several parents
                    // genuinely cost. A slot holds one method, and a call through the child would
                    // have to pick; there is no rule that picks correctly, so this is refused
                    // rather than resolved. (The same name reached twice through a diamond does
                    // not land here: the set above walked that ancestor once.)
                    var first = inherited[fn.Name];
                    _de.Report("LYR-SEM0079", Severity.Error, NodeSpan(node),
                        $"'{decl.Name}' inherits '{fn.Name}' from both '{first.Iface.Name}' and "
                        + $"'{iface.Name}' — one slot cannot hold two methods; rename one of them",
                        new DiagnosticNote(first.Fn.Declaration?.Span ?? default,
                            $"'{fn.Name}' is declared here"),
                        new DiagnosticNote(fn.Declaration?.Span ?? default,
                            $"and here"));
                }
        }

        foreach (var m in decl.Members)
            if (inherited.TryGetValue(m.Name, out var have))
                _de.Report("LYR-SEM0079", Severity.Error, m.Span,
                    $"'{m.Name}' redeclares a member of parent interface '{have.Iface.Name}' — "
                    + "an inherited member keeps its declaring interface; rename this one",
                    new DiagnosticNote(have.Fn.Declaration?.Span ?? default,
                        $"'{m.Name}' is declared here"));
    }

    /// <summary>A type that is an <c>Iterator</c> and <c>Closeable</c> throws in <c>close()</c> only
    /// what its <c>Error</c> allows: a loop over a generic iterator closes the
    /// instance's iterator where it is Closeable, and the one clause that covers the loop's
    /// <c>next()</c> covers that close too. Asked where a conformance to <c>Closeable</c> was
    /// verified — in the type's own list or in a block —, of the type that conforms.</summary>
    private void CheckCloseWithinError(LyrType at, TypeSymbol iface, FunctionDecl im, FunctionSymbol impl, string name, Span where)
    {
        if (_coreIterator is null || _closeable is null || !ReferenceEquals(iface, _closeable) || im.Name != "close") return;
        if (at.IsError || !Satisfies(at, _coreIterator, new NamedRef(_coreIterator))) return;
        if (FnSym(_coreIterator, "next") is not { } next) return;
        var allowed = ((FnType)Substitute(FnTypeOf(next), WithSelf(EmptySubst, _coreIterator, at))).Throws;
        if (allowed.Any(a => a.IsError)) return;
        foreach (var thrown in WitnessSignature(impl, at).Throws)
        {
            if (thrown.IsError || allowed.Any(a => ThrownCoveredBy(thrown, a, _currentModule))) continue;
            var error = allowed.Length == 0 ? "'never'" : string.Join(", ", allowed.Select(a => $"'{TypeFacts.Display(a)}'"));
            _de.Report("LYR-SEM0174", Severity.Error, impl.Declaration?.Span ?? where,
                $"'{name}.close' throws '{TypeFacts.Display(thrown)}', and the Error of the iterator '{name}' is {error} — "
                + "a Closeable iterator's close() throws only what its Error allows, so a loop that closes it is covered "
                + "by the clause that covers its next()",
                new DiagnosticNote(where, $"'{name}' is an Iterator and Closeable here"));
            return;
        }
    }

    /// <summary>Own methods plus visible extension methods, by name; the own one first.
    ///
    /// <para>ALL of them per name, not one: a type conforming to <c>Mul&lt;Vec2, Vec2&gt;</c> and
    /// <c>Mul&lt;float, Vec2&gt;</c> has two <c>mul</c>, and each conformance is served by the one
    /// whose signature it demands. Keeping a single candidate per name would report the other
    /// conformance as unimplemented against an implementation standing right there.</para></summary>
    private Dictionary<string, List<FunctionSymbol>> CandidateMethods(TypeSymbol ts, ModuleSymbol module)
    {
        var map = new Dictionary<string, List<FunctionSymbol>>();
        void Add(FunctionSymbol fn)
        {
            if (!map.TryGetValue(fn.Name, out var list)) map[fn.Name] = list = new List<FunctionSymbol>();
            if (!list.Any(f => ReferenceEquals(f, fn))) list.Add(fn);
        }

        foreach (var s in ts.Members.Symbols)
            if (s is FunctionSymbol fn) Add(fn);
        foreach (var ext in _comp.Extensions.MethodsFor(ts))
            if (_comp.Reaches(module, ext)) Add(ext.Symbol);
        return map;
    }

    private static FunctionSymbol? FnSym(TypeSymbol iface, string name) =>
        iface.Members.LookupLocal(name) as FunctionSymbol;

    // Signature comparison, invariant: arity, parameter types, return type, mut, and throws ⊆.
    /// <summary>The binding of a generic member's own parameters that makes it the plain interface
    /// member <paramref name="want"/>: its parameters and return unified with the
    /// member's, every own parameter bound, every constraint holding for what it bound. <c>null</c>
    /// where none does.</summary>
    private Dictionary<GenericParamSymbol, LyrType>? WitnessArguments(FnType want, FunctionSymbol impl, FnType have,
        Dictionary<GenericParamSymbol, LyrType>? ownerSubst = null)
    {
        if (want.Parameters.Length != have.Parameters.Length) return null;
        var found = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        using (_de.Mute())
        {
            for (var i = 0; i < want.Parameters.Length; i++) UnifyInfer(have.Parameters[i], want.Parameters[i], found, default);
            UnifyInfer(have.Return, want.Return, found, default);
        }
        var binding = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        foreach (var g in impl.Generics)
        {
            if (!found.TryGetValue(g, out var bound)) return null;
            binding[g] = bound;
        }
        var constraintSubst = ownerSubst is null
            ? binding
            : new Dictionary<GenericParamSymbol, LyrType>(binding, ReferenceEqualityComparer.Instance);
        if (ownerSubst is not null)
            foreach (var (param, bound) in ownerSubst) constraintSubst.TryAdd(param, bound);
        foreach (var g in impl.Generics)
            foreach (var c in g.Constraints)
                if (ConstraintInterface(c) is { } ci
                    && !Satisfies(binding[g], ci, Substitute(ResolveType(c, _currentModule?.Members ?? _comp.Builtins), constraintSubst)))
                    return null;
        return binding;
    }

    private Dictionary<GenericParamSymbol, LyrType>? OwnerSubstOf(FunctionSymbol member, LyrType? at)
    {
        if (at is null) return null;
        if (_comp.Extensions.BlockOf(member) is { Generics.Length: > 0 } block)
            return BlockSubstitution(block, at, open: true);
        if (at is GenericInstance gi && gi.Definition.Members.OverloadsLocal(member.Name).Any(m => ReferenceEquals(m, member)))
            return SubstMap(gi);
        return null;
    }

    /// <summary>The constraint of a block that keeps its member from the target: the block's parameter,
    /// the interface asked of it, and the target's parameter that stands for it, if one does.
    /// <c>null</c> where the block gives the member, or is not the target's at all.</summary>
    private (GenericParamSymbol Block, TypeSymbol Asked, GenericParamSymbol? Own)? UnmetBoundOf(FunctionSymbol impl, LyrType? at)
    {
        if (at is null || _comp.Extensions.BlockOf(impl) is not { Generics.Length: > 0 } block
            || BlockSubstitution(block, at) is not null) return null;
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        if (!TypeFacts.Match(BlockTargetType(block), at, map)) return null;
        foreach (var g in block.Generics)
            if (map.TryGetValue(g, out var bound))
                foreach (var c in g.Constraints)
                    if (ConstraintInterface(c) is { } asked
                        && !Satisfies(bound, asked, Substitute(ResolveType(c, block.MethodScope), map)))
                        return (g, asked, bound is TypeParamType own ? own.Param : null);
        return null;
    }

    /// <summary>A listed interface asks a member of every instance, and the block that has it gives it
    /// under a constraint: the constraint is what the type's declaration lacks.</summary>
    private void ReportUnmetBound(FunctionDecl wanted, TypeSymbol iface, string implied, FunctionSymbol impl, LyrType? at,
        (GenericParamSymbol Block, TypeSymbol Asked, GenericParamSymbol? Own) unmet, Span listed)
    {
        var parameter = unmet.Own?.Name ?? unmet.Block.Name;
        var target = TypeFacts.Display(at!);
        var bound = $"{parameter} :: [{unmet.Asked.Name}]";
        DiagnosticNote[]? notes = unmet.Own?.Declaration is GenericParam { Constraints.Length: 0 } declared
            ? [DiagnosticNote.Suggest($"declare the bound on '{parameter}'",
                new Replacement(new Span(declared.NameSpan.File, declared.NameSpan.End, declared.NameSpan.End),
                    $" :: [{unmet.Asked.Name}]", Applicability.NeedsReview))]
            : null;
        _de.Report(new Diagnostic("LYR-SEM0042", Severity.Error, DeclNameSpan(impl.Declaration, listed),
            $"'{target}' has '{wanted.Name}' only where '{bound}', and interface '{iface.Name}'{implied} "
            + $"asks it of every '{target}' — declare the type's '{parameter}' with that bound")
        {
            Labels = wanted.NameSpan.File.IsValid ? [new LabeledSpan(wanted.NameSpan, "interface method declared here")] : null,
            Notes = notes,
        });
    }

    /// <summary>A candidate's signature at the site's target: from a GENERIC block it speaks in that
    /// block's own parameters, which the target binds.</summary>
    private FnType WitnessSignature(FunctionSymbol impl, LyrType? at) =>
        at is not null && _comp.Extensions.BlockOf(impl) is { Generics.Length: > 0 } block
        && BlockSubstitution(block, at) is { } map
            ? (FnType)Substitute(FnTypeOf(impl), map)
            : FnTypeOf(impl);

    private string? SignatureMismatch(FnType want, FunctionDecl ifaceMethod, FunctionSymbol impl, LyrType? at = null)
    {
        var decl = (FunctionDecl)impl.Declaration!;
        // A candidate from a GENERIC block speaks in that block's own parameters: 'Pair<T>' of
        // 'extend<T :: [Equatable]> Pair<T>' is not the 'Pair<T>' of the site checking an
        // implied parent from another block. Read at this site's target, where the block's
        // parameters bind to ours.
        var have = WitnessSignature(impl, at);
        if (ifaceMethod.IsStatic != decl.IsStatic)
            return ifaceMethod.IsStatic ? "expected a static member" : "expected an instance member, found a static one";
        // A GENERIC member answers a plain one where its parameters bind to the member's:
        // 'contains<P :: [Pattern]>(p: P)' is 'Contains<char>.contains(x: char)' at
        // 'P = char', 'char' being a Pattern — read at that binding, and compared as written.
        if (impl.Generics.Length > 0 && ifaceMethod.Generics.Length == 0)
        {
            if (WitnessArguments(want, impl, have) is not { } binding)
                return $"its type parameters {string.Join(", ", impl.Generics.Select(g => $"'{g.Name}'"))} do not bind "
                       + $"to '{TypeFacts.Display(want)}' under their constraints";
            have = (FnType)Substitute(have, binding);
        }
        if (want.Parameters.Length != have.Parameters.Length)
            return $"expected {want.Parameters.Length} parameter(s), found {have.Parameters.Length}";
        for (var i = 0; i < want.Parameters.Length; i++)
            if (!LyrType.Equal(want.Parameters[i], have.Parameters[i]))
                return $"parameter {i + 1} is '{TypeFacts.Display(have.Parameters[i])}', expected '{TypeFacts.Display(want.Parameters[i])}'";
            else if (want.PlaceAt(i) != have.PlaceAt(i))
                return want.PlaceAt(i)
                    ? $"parameter {i + 1} takes a value, and the interface member's takes a place ('&')"
                    : $"parameter {i + 1} takes a place ('&'), and the interface member's takes a value";
        if (!LyrType.Equal(want.Return, have.Return))
            return $"returns '{TypeFacts.Display(have.Return)}', expected '{TypeFacts.Display(want.Return)}'";
        if (decl.IsMut && !ifaceMethod.IsMut)
            return "must not be 'mut'";
        // An implementation throws at most what the member allows: every type of its
        // set covered by the member's, both read at the conformance instance.
        if (have.Throws.FirstOrDefault(t => !want.Throws.Any(w => ThrownCoveredBy(t, w, _currentModule))) is { } extra)
            return want.Throws.Length == 0
                ? $"throws '{TypeFacts.Display(extra)}', and the interface member throws nothing"
                : $"throws '{TypeFacts.Display(extra)}', which the interface member's 'throws' does not cover";
        return null;
    }

    private static Span NodeSpan(TypeNode n) => n.Span;

    /// <summary>
    /// A second parameter of one name (<c>LYR-RES0001</c>, §7.1a).
    ///
    /// <para>It compiled. <c>fn f(x: int, x: int)</c> declared both, the first won every lookup,
    /// and the argument written for the second went nowhere — measured: <c>f(1, 2)</c> returning
    /// <c>x</c> answered 1. A second binding of a name can only replace the first or be
    /// unreachable, and both readings silently discard an argument the caller wrote out.</para>
    ///
    /// <para>The same rule as <c>LYR-RES0001</c> for a module or type body and
    /// <c>LYR-SEM0097</c> for a pattern; the parameter list was the one scope nobody had asked
    /// about. The CODE names the rule rather than the phase — the resolver never declares
    /// parameter symbols, so there is no RES-phase place to put it.</para>
    /// </summary>
    private void ReportDuplicateParameter(string name, Span at, Span? previous)
    {
        // '_' IS THE DELIBERATE NON-NAME (§7.1) and may repeat, here as in a pattern: 'fn g(_: int,
        // _: int)' says twice that it ignores an argument, which is not a collision but the way to
        // write one. A first version of this check refused it, and its own control test caught
        // that -- which is what a control is for.
        if (name == "_") return;

        _de.Report(new Diagnostic("LYR-RES0001", Severity.Error, at,
            $"'{name}' is already declared in this parameter list")
        {
            Labels = previous is { File.IsValid: true } where ? [new LabeledSpan(where, "first declared here")] : null,
        });
    }

}
