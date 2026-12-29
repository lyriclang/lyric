using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>What of a module's interface a <see cref="ModuleFingerprint"/> takes in.</summary>
[Flags]
public enum FingerprintFactors
{
    None = 0,
    /// <summary>Functions: name, mutability, generics and their constraints, parameters (types, defaults), result, throws, extern ABI.</summary>
    Functions = 1 << 0,
    /// <summary>The fields of structs and classes, private ones too: they decide layout, whether a type holds an object, and whether it contains itself.</summary>
    Fields = 1 << 1,
    /// <summary>Enum variants and their payloads, in order.</summary>
    Variants = 1 << 2,
    /// <summary>Interface members, their associated types, and the interfaces a declaration names after <c>::</c>.</summary>
    Interfaces = 1 << 3,
    /// <summary>Aliases, <c>let</c> and <c>var</c> of the module and <c>static let</c> of a type: the types they have.</summary>
    Bindings = 1 << 4,
    /// <summary>Which visibility word every declaration has.</summary>
    Visibility = 1 << 5,
    /// <summary>Generic parameters of types and aliases, and the attributes of declarations.</summary>
    Generics = 1 << 6,
    /// <summary>What <c>pub import</c> passes on.</summary>
    Reexports = 1 << 7,
    /// <summary>Every <c>extend</c> and conformance block, whatever its visibility word: a block acts without being imported.</summary>
    Extensions = 1 << 8,
    /// <summary>The bodies a check of another module reads: <c>inline</c> functions (set in place at the caller), macros (run when the importer is read),
    /// and the defaults of an interface that write <c>comptime</c> code (each conformer expands its own copy). A module that declares a macro is
    /// hashed whole, since the interpreter that runs the macro reads what the macro calls and the module's globals.</summary>
    Bodies = 1 << 9,
    /// <summary>For a module with a macro: the whole tree of every module it reaches through its references, the standard library apart.
    /// The interpreter that runs the macro runs what the macro calls, in whatever module.</summary>
    MacroClosure = 1 << 10,
    All = (1 << 11) - 1,
}

/// <summary>
/// A hash over everything of a module an importer's check can depend on, as the declarations of the module say it:
/// the signature of what it exports, the fields of its types, its variants, the interfaces they name. Not its
/// bodies, its comments, its layout or its private functions. A change to a body leaves it as it was; a change to
/// a signature does not.
///
/// <para>Written from the declarations and the resolver's binding, so that a type is named by its module
/// and its name — two modules declaring <c>Point</c> are two types — and a <c>let</c> without a written type by the
/// type the checker found. The hash is salted with the toolchain version, so a cache is never read across versions.</para>
/// </summary>
public static class ModuleFingerprint
{
    /// <summary>The fingerprint a check of the module depends on: 32 hex digits, 128 bits.</summary>
    public static string Of(ModuleSymbol module, BindingResult binding, TypeResult types, string toolchain,
        FingerprintFactors factors = FingerprintFactors.All) =>
        Hash(Text(module, binding, types, toolchain, factors));

    /// <summary>The text the fingerprint hashes, one line a fact: for a test that wants to say what differs.</summary>
    public static string Text(ModuleSymbol module, BindingResult binding, TypeResult types, string toolchain,
        FingerprintFactors factors = FingerprintFactors.All) =>
        Write(module, binding, types, toolchain, factors).ToString();

    /// <summary>The modules whose names the fingerprint's text carries — the declaring modules of the types the module's
    /// declarations name. The text names them and no more: a change inside one of them does not change this module's fingerprint.</summary>
    public static IReadOnlyCollection<string> Mentions(ModuleSymbol module, BindingResult binding, TypeResult types) =>
        Write(module, binding, types, "", FingerprintFactors.All).Named.Where(n => n != module.FullName).Order(StringComparer.Ordinal).ToList();

    /// <summary>What the check of a module depends on: the modules its references are bound in, those of the types of every
    /// expression it typed, and, over and over, those the fingerprints of these name (a private field of a type of one of them
    /// has a type of another, and its fields decide what the first holds). The module itself is not in it.</summary>
    /// <param name="bound">The modules the names written in the module's text are bound to (see <see cref="BoundModules"/>); a type written in a
    /// declaration and used in no expression is a dependence as well.</param>
    public static IReadOnlyCollection<string> Dependencies(ModuleSymbol module, Compilation compilation, BindingResult binding, TypeResult types,
        IReadOnlyCollection<string>? bound = null)
    {
        var byName = compilation.Modules.ToDictionary(m => m.FullName);
        var seen = new HashSet<string>();
        var work = new Stack<string>();
        void Add(string? name)
        {
            if (name is null || name == module.FullName || !byName.ContainsKey(name) || !seen.Add(name)) return;
            work.Push(name);
        }
        foreach (var m in types.ReferencedModules(module)) Add(m.FullName);
        if (bound is not null) foreach (var n in bound) Add(n);
        foreach (var t in types.ExpressionTypesOf(module))
            TypeFacts.Display(t, symbol => { Add(symbol.Home?.FullName); return symbol.Name; });
        while (work.Count > 0)
            foreach (var n in Mentions(byName[work.Pop()], binding, types)) Add(n);
        return seen.Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>For each module, the modules the names its text writes are bound to: one pass over the resolver's bindings, by the file a node stands in.</summary>
    public static Dictionary<string, HashSet<string>> BoundModules(Compilation compilation, BindingResult binding, ISet<string>? only = null)
    {
        var owner = new Dictionary<FileId, ModuleSymbol>();
        foreach (var m in compilation.Modules) owner[compilation.AstOf(m).Span.File] = m;
        var bound = compilation.Modules.Where(m => only is null || only.Contains(m.FullName)).ToDictionary(m => m.FullName, _ => new HashSet<string>());
        foreach (var (node, symbol) in binding.AllBindings)
            if (owner.TryGetValue(node.Span.File, out var home) && bound.TryGetValue(home.FullName, out var homeBound) && TypeResult.DeclaringModule(symbol) is { } target && !ReferenceEquals(target, home))
                homeBound.Add(target.FullName);
        return bound;
    }

    /// <summary>A hash over every extension block of the program, as the blocks say themselves, in no order: what a module that adds,
    /// takes out or changes a block does to every other module, whether it imports it or not. The inline-array blocks that
    /// <c>T[n]</c> makes in the core module are in it, so that the lengths in use are.</summary>
    /// <param name="own">A module whose blocks for the types it declares itself are left out: what they do to the others goes through the module's
    /// own fingerprint, which the modules that import it are checked again for; a block that reaches into another module's type, or any type, is in.</param>
    public static string Registry(Compilation compilation, BindingResult binding, TypeResult types, string toolchain, ModuleSymbol? own = null)
    {
        var lines = new List<string>();
        foreach (var block in compilation.Extensions.Blocks)
        {
            if (own is not null && ReferenceEquals(block.Module, own) && !block.IsBlanketTarget && block.Target is { } target && ReferenceEquals(target.Home, own)) continue;
            var w = new Writer(block.Module, binding, types, FingerprintFactors.All);
            w.Extend(block.Decl, "");
            lines.Add(block.Module.FullName + "|" + w.ToString().Replace("\n", "\u0001"));
        }
        lines.Sort(StringComparer.Ordinal);
        return Hash(toolchain + "\n" + string.Join("\n", lines));
    }

    // the modules a module's references reach, over and over, but the standard library: it cannot change in the course of a run
    private static IEnumerable<ModuleSymbol> Reached(ModuleSymbol module, TypeResult types)
    {
        var seen = new HashSet<ModuleSymbol>(ReferenceEqualityComparer.Instance) { module };
        var work = new Stack<ModuleSymbol>();
        work.Push(module);
        var found = new List<ModuleSymbol>();
        while (work.Count > 0)
            foreach (var next in types.ReferencedModules(work.Pop()))
                if (!next.FullName.StartsWith("std.", StringComparison.Ordinal) && seen.Add(next)) { found.Add(next); work.Push(next); }
        return found.OrderBy(m => m.FullName, StringComparer.Ordinal);
    }

    private static Writer Write(ModuleSymbol module, BindingResult binding, TypeResult types, string toolchain, FingerprintFactors factors)
    {
        var w = new Writer(module, binding, types, factors);
        w.Line("toolchain " + toolchain);
        w.Line("module " + module.FullName);
        if (module.Declaration is Lyric.AST.Module ast)
        {
            if ((factors & FingerprintFactors.Generics) != 0)
                foreach (var a in ast.Attributes) w.Attribute(a);
            foreach (var decl in ast.Declarations) w.Declaration(decl, "");
            if ((factors & FingerprintFactors.Bodies) != 0 && ast.Declarations.OfType<FunctionDecl>().Any(f => f.IsMacro))
            {
                w.Line("whole " + w.Whole(ast));
                if ((factors & FingerprintFactors.MacroClosure) != 0)
                    foreach (var reached in Reached(module, types))
                        w.Line("reached " + reached.FullName + " " + (reached.Declaration is { } tree ? w.Whole(tree) : ""));
            }
        }
        return w;
    }

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 16).ToLowerInvariant();

    private sealed class Writer
    {
        private readonly ModuleSymbol _module;
        private readonly BindingResult _binding;
        private readonly TypeResult _types;
        private readonly FingerprintFactors _f;
        private readonly StringBuilder _sb = new();

        public Writer(ModuleSymbol module, BindingResult binding, TypeResult types, FingerprintFactors factors)
        {
            _module = module;
            _binding = binding;
            _types = types;
            _f = factors;
            _lengths = new(types.LengthsFoundIn(module).OfType<Node>(), ReferenceEqualityComparer.Instance);
        }

        private readonly HashSet<Node> _lengths;

        public override string ToString() => _sb.ToString();

        /// <summary>The modules the text names, by full name.</summary>
        public HashSet<string> Named { get; } = [];

        public void Line(string text) => _sb.Append(text).Append('\n');

        private bool Has(FingerprintFactors f) => (_f & f) != 0;

        // What an importer in the package sees: the module's own word 'private' hides, no word reads as 'internal'.
        private static bool Seen(VisibilityWord v) => v != VisibilityWord.Private;

        private string Vis(VisibilityWord v) =>
            !Has(FingerprintFactors.Visibility) ? "" : v switch
            {
                VisibilityWord.Pub => "pub ",
                VisibilityWord.Private => "private ",
                _ => "internal ",
            };

        public void Declaration(Decl decl, string at)
        {
            switch (decl)
            {
                case ImportDecl { IsPublic: true } import when Has(FingerprintFactors.Reexports):
                    Line(at + "pub import " + string.Join('.', import.Path) + Clause(import.Clause));
                    break;
                case FunctionDecl fn when Seen(fn.Visibility) && Has(FingerprintFactors.Functions):
                    Function(fn, at);
                    break;
                // a private TYPE is written too: a visible type names it, and what it holds decides what the visible type holds
                case StructDecl s:
                    Aggregate(s.OpaqueIn is { } block ? "extern type in " + block.Visibility : s.IsUnion ? "union" : s.Backing is NamedType { Path: var stored } ? "bits " + string.Join('.', stored) : "struct", s.Visibility, s.Name, s.Generics, s.Interfaces, s.Delegates, s.Members, s.Attributes, at);
                    break;
                case ClassDecl c:
                    Aggregate("class", c.Visibility, c.Name, c.Generics, c.Interfaces, c.Delegates, c.Members, c.Attributes, at);
                    break;
                case EnumDecl e:
                    Enum(e, at);
                    break;
                case InterfaceDecl i:
                    Interface(i, at);
                    break;
                case TypeAliasDecl a when Has(FingerprintFactors.Bindings):
                    Line($"{at}{Vis(a.Visibility)}{(a.IsOpaque ? "opaque " : "")}type {a.Name}{GenericsText(a.Generics)} = {Type(a.Aliased)}");
                    Attributes(a.Attributes, at + "  ");
                    break;
                case ExtendDecl x when Has(FingerprintFactors.Extensions):
                    Extend(x, at);
                    break;
                case GlobalBindingDecl g when Seen(g.Visibility) && Has(FingerprintFactors.Bindings):
                    Line($"{at}{Vis(g.Visibility)}{(g.Binding.IsConst ? "const" : g.Binding.IsMutable ? "var" : "let")} {g.Name}: {BindingType(g, g.Binding)}{(g.Binding.IsConst ? Folded(g.Binding) : "")}");
                    Attributes(g.Attributes, at + "  ");
                    break;
            }
        }

        private void Function(FunctionDecl fn, string at, bool ofInterface = false)
        {
            var flags = (fn.IsMut ? "mut " : "") + (fn.IsStatic ? "static " : "") + (fn.IsInline ? "inline " : "") + (fn.IsMacro ? "macro " : "");
            var ps = string.Join(", ", fn.Parameters.Select(p =>
                (p.IsParams ? "params " : "") + (p.IsEllipsis ? "ellipsis " : "") + (p.IsKept ? "keep " : "") + (p.IsPlace ? "&" : "") + string.Concat(p.Attributes.Select(a => AttributeText(a) + " "))
                + p.Name + ": " + Type(p.Type) + (p.Default is { } d ? " = " + Structure(d) : "")));
            var extern_ = fn.Extern is { } x ? $" extern \"{x.Abi}\"{(x.Symbol is { } s ? " = " + s : "")}{(x.Block is { } eb ? " block " + eb.Visibility : "")}{(fn.CVariadic is not null ? " ..." : "")}" : "";
            Line($"{at}{Vis(fn.Visibility)}{flags}fn {fn.Name}{GenericsText(fn.Generics)}({ps}): {(fn.ReturnType is { } r ? Type(r) : "void")}"
                 + (fn.ReturnGrouped ? " grouped" : "")
                 + (fn.Keeps is { } k ? " keep [" + (k.This ? "this; " : "") + string.Join(", ", k.Types.Select(Type)) + "]" : "")
                 + (fn.Throws is { } t ? " throws [" + string.Join(", ", t.Types.Select(Type)) + "]" : "")
                 + extern_ + (fn.Body is null ? " abstract" : "")
                 + (Has(FingerprintFactors.Bodies) && fn.Body is { } body && Reads(fn, body, ofInterface) ? " body " + Structure(body) : ""));
            if (Has(FingerprintFactors.Generics)) Attributes(fn.Attributes, at + "  ");
        }

        private void Aggregate(string keyword, VisibilityWord vis, string name, GenericParam[] generics, TypeNode[] interfaces,
            string?[]? delegates, Decl[] members, AttributeNode[] attributes, string at)
        {
            Line($"{at}{Vis(vis)}{keyword} {name}{GenericsText(generics)}{Interfaces(interfaces)}"
                 + (Has(FingerprintFactors.Interfaces) && delegates is not null ? " by [" + string.Join(", ", delegates.Select(d => d ?? "-")) + "]" : ""));
            if (Has(FingerprintFactors.Generics)) Attributes(attributes, at + "  ");
            foreach (var m in members)
                switch (m)
                {
                    // a private field is written too: it is layout, and decides what the type holds
                    case FieldDecl f when Has(FingerprintFactors.Fields):
                        Line($"{at}  field {Vis(f.Visibility)}{(f.IsVar ? "var " : "")}{f.Name}: {Type(f.Type)}{(f.BitLow is { } low ? " at " + Structure(low) : "")}{(f.BitHigh is { } high ? "..=" + Structure(high) : "")}{(f.Default is { } d ? " = " + Structure(d) : "")}{(f.Recovered ? " recovered" : "")}");
                        if (Has(FingerprintFactors.Generics)) Attributes(f.Attributes, at + "    ");
                        break;
                    case FunctionDecl fn when Seen(fn.Visibility) && Has(FingerprintFactors.Functions):
                        Function(fn, at + "  ");
                        break;
                    case StaticBindingDecl sb when Seen(sb.Visibility) && Has(FingerprintFactors.Bindings):
                        Static(sb, at + "  ");
                        break;
                    case AssociatedTypeDecl a when Has(FingerprintFactors.Interfaces):
                        Associated(a, at + "  ");
                        break;
                    case ComptimeAssertDecl asserted when Has(FingerprintFactors.Generics):
                        Assertion(asserted, at + "  ");
                        break;
                }
        }

        // asked of every instance an importer makes
        private void Assertion(ComptimeAssertDecl asserted, string at) =>
            Line($"{at}assert {Structure(asserted.Assert)}");

        private void Static(StaticBindingDecl st, string at)
        {
            Line($"{at}{Vis(st.Visibility)}{(st.Binding.IsConst ? "const" : "static let")} {st.Name}: {BindingType(st, st.Binding)}{Folded(st.Binding)}");
            if (Has(FingerprintFactors.Generics)) Attributes(st.Attributes, at + "  ");
        }

        // a body another module's check reads: set in place, run as a macro, or expanded once for each conformer; of the defaults of an
        // interface those that write compile-time code count, whether or not the checker has found them to build a Self
        private bool Reads(FunctionDecl fn, Node body, bool ofInterface) =>
            fn.IsInline || fn.IsMacro || _types.IsMetaDefault(fn) || ofInterface && Structure(body).Contains("Comptime", StringComparison.Ordinal);

        public void Extend(ExtendDecl x, string at)
        {
            Line($"{at}extend{GenericsText(x.Generics)} {Type(x.Target)}{Interfaces(x.Interfaces)} {Vis(x.Visibility)}".TrimEnd());
            if (Has(FingerprintFactors.Generics)) Attributes(x.Attributes, at + "  ");
            if (Has(FingerprintFactors.Interfaces)) foreach (var a in x.Types) Associated(a, at + "  ");
            // every method: the names of a block meet those of other blocks whatever the word before them
            foreach (var m in x.Methods) Function(m, at + "  ");
            foreach (var st in x.Statics) Static(st, at + "  ");
        }

        private void Enum(EnumDecl e, string at)
        {
            Line($"{at}{Vis(e.Visibility)}enum {e.Name}{GenericsText(e.Generics)}{Interfaces(e.Interfaces)}");
            if (Has(FingerprintFactors.Variants))
                foreach (var v in e.Variants)
                {
                    Line($"{at}  variant {v.Name}"
                         + (v.TupleFields is { } tf ? "(" + string.Join(", ", tf.Select(Type)) + ")" : "")
                         + (v.StructFields is { } sf ? " {" + string.Join(", ", sf.Select(f => string.Concat(f.Attributes.Select(a => AttributeText(a) + " ")) + (f.IsVar ? "var " : "") + f.Name + ": " + Type(f.Type)
                             + (f.Default is { } fd ? " = " + Structure(fd) : "") + (f.Recovered ? " recovered" : ""))) + "}" : "")
                         + (v.Value is { } value ? " = " + Structure(value) : ""));
                    if (Has(FingerprintFactors.Generics)) Attributes(v.Attributes, at + "    ");
                }
            if (Has(FingerprintFactors.Functions))
                foreach (var m in e.Methods.Where(m => Seen(m.Visibility))) Function(m, at + "  ");
            if (Has(FingerprintFactors.Interfaces))
                foreach (var a in e.Types) Associated(a, at + "  ");
            if (Has(FingerprintFactors.Bindings))
                foreach (var st in e.Statics.Where(st => Seen(st.Visibility))) Static(st, at + "  ");
            if (Has(FingerprintFactors.Generics)) foreach (var asserted in e.Asserts) Assertion(asserted, at + "  ");
            if (Has(FingerprintFactors.Generics)) Attributes(e.Attributes, at + "  ");
        }

        private void Interface(InterfaceDecl i, string at)
        {
            Line($"{at}{Vis(i.Visibility)}interface {i.Name}{GenericsText(i.Generics)}{Interfaces(i.Interfaces)}");
            if (Has(FingerprintFactors.Generics)) Attributes(i.Attributes, at + "  ");
            if (!Has(FingerprintFactors.Interfaces)) return;
            if (i.IsSealed) Line(at + "  sealed");
            // a default's body is not part of what an importer checks against; whether there is one is
            foreach (var fn in i.Members.Where(m => !m.IsPrivateHelper)) Function(fn, at + "  member ", ofInterface: true);
            foreach (var a in i.Types) Associated(a, at + "  ");
            foreach (var st in i.Statics) Static(st, at + "  ");
        }

        // the value of a 'static let' or a 'const' is taken where it is read, and by the check of the constants that name it: it is part of the interface
        // ... and of a constant the number too: it stands for one declared elsewhere, and can be a length
        private string Folded(BindingStmt binding) => binding.Initializer is not { } init ? ""
            : " = " + Structure(init) + (binding.FoldedNumber is { } number ? " (" + number.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")" : "");

        private void Associated(AssociatedTypeDecl a, string at)
        {
            Line($"{at}type {a.Name}" + (a.Bounds.Length > 0 ? " :: " + string.Join(" & ", a.Bounds.Select(Type)) : "") + (a.Type is { } t ? " = " + Type(t) : ""));
            if (Has(FingerprintFactors.Generics)) Attributes(a.Attributes, at + "  ");
        }

        private string Interfaces(TypeNode[] interfaces) =>
            Has(FingerprintFactors.Interfaces) && interfaces.Length > 0 ? " :: " + string.Join(" & ", interfaces.Select(Type)) : "";

        private string GenericsText(GenericParam[] generics) =>
            !Has(FingerprintFactors.Generics) || generics.Length == 0 ? ""
            : "<" + string.Join(", ", generics.Select(g => g.Name + (g.ValueType is { } vt ? ": const " + Type(vt) : "") + (_lengths.Contains(g) ? " length" : "") + (g.Constraints.Length > 0 ? " :: " + string.Join(" & ", g.Constraints.Select(Type)) : "") + (g.Default is { } gd ? " = " + Type(gd) : ""))) + ">";

        private void Attributes(AttributeNode[] attributes, string at)
        {
            foreach (var a in attributes) Attribute(a, at);
        }

        public void Attribute(AttributeNode a, string at = "") => Line(at + AttributeText(a));

        private string AttributeText(AttributeNode a) =>
            $"@{string.Join('.', a.Path)}" + string.Join("", a.Fields.Select(f => " " + Structure(f))) + (a.Positional is { } p ? " (" + Structure(p) + ")" : "");

        private string Clause(ImportClause? clause) => clause switch
        {
            null => "",
            ImportAlias a => " as " + a.Alias,
            ImportSelective s => " {" + string.Join(", ", s.Names.Select((n, i) => n + (s.Renames?[i] is { } r ? " as " + r : ""))) + "}",
            _ => " " + Structure(clause),
        };

        // the type of a binding: the one written, else the one the checker found for THIS declaration (a module let, or a static let of a
        // type, an enum, an interface or an extend block: found by the declaration, never by a name another binding of the module may share)
        private string BindingType(Decl owner, BindingStmt binding)
        {
            if (binding.Type is { } written) return Type(written);
            return _types.TypeOfDeclaredBinding(owner) is { } found ? TypeFacts.Display(found, Qualified) : "unchecked";
        }

        private string Type(TypeNode node) => node switch
        {
            NamedType n => NamedTypeText(n),
            ValueTypeNode n => Structure(n.Value),
            NullableType n => "?" + Type(n.Inner),
            PointerType n => (n.Mutable ? "*mut " : "*") + Type(n.Inner),
            ArrayType n => Type(n.Element) + (n.Length is { } len ? $"[{len}]" : n.LengthName is { } name ? $"[{string.Join('.', name.Path)}]" : "[]"),
            ThrowingType n => Type(n.Inner) + " throws [" + string.Join(", ", n.Thrown.Select(Type)) + "]",
            TupleType n => "(" + string.Join(", ", n.Elements.Select((e, i) => (n.Labels?[i] is { } l ? l + ": " : "") + Type(e))) + ")",
            FunctionType n => (n.Abi is { } abi ? $"extern \"{abi}\" " : "") + "fn(" + string.Join(", ", n.Parameters.Select((p, i) => (i < n.Kept.Length && n.Kept[i] ? "keep " : "") + (i < n.Places.Length && n.Places[i] ? "&" : "") + Type(p))) + ") -> " + Type(n.ReturnType)
                              + (n.Throws is { } t ? " throws [" + string.Join(", ", t.Types.Select(Type)) + "]" : "") + (n.ReturnGrouped ? " grouped" : ""),
            FieldTypeByInfo n => Type(n.Owner) + "." + n.Info,
            _ => Structure(node),
        };

        private string NamedTypeText(NamedType n)
        {
            var head = _binding.Resolve(n) switch
            {
                { } sym => Qualified(sym),
                null => string.Join('.', n.Path),
            };
            if (n.TypeArguments.Length == 0) return head;
            var args = n.TypeArguments.Select((a, i) => (n.ArgumentNames?[i] is { } an ? an + " = " : "") + Type(a));
            return head + (n.WritableView ? "<mut " : "<") + string.Join(", ", args) + ">";
        }

        // a symbol by its module and its name; a type parameter by its name, an import by what it brings
        private string Qualified(Symbol symbol)
        {
            switch (symbol)
            {
                case ImportBindingSymbol { Target: { } t }: return Qualified(t);
                case GenericParamSymbol g: return "'" + g.Name;
                case ModuleSymbol m: Named.Add(m.FullName); return m.FullName;
                default:
                    if (symbol.Home is not { } h) return symbol.Name;
                    Named.Add(h.FullName);
                    return h.FullName + "." + symbol.Name;
            }
        }

        private string Qualified(TypeSymbol symbol) => Qualified((Symbol)symbol);

        // a node as its tree without the positions
        private string Structure(Node node) => NodeText.Of(node);

        public string Whole(Node node) => Structure(node);
    }
}
