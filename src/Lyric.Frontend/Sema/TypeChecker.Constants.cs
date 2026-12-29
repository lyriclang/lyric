using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// <c>const</c>: a value of the translation. It has no order: a constant is checked when it is first
/// read, wherever it stands, and one that reads itself through others is refused with the chain.
/// Its initializer is a <c>comptime</c> site; a <c>const</c> reads no binding the program sets.
/// </summary>
public sealed partial class TypeChecker
{
    private readonly record struct Constant(BindingStmt Binding, ModuleSymbol Module, SymbolTable Scope);

    /// <summary>The module and type constants of the modules this run checks.</summary>
    private readonly Dictionary<GlobalSymbol, Constant> _constants = new(ReferenceEqualityComparer.Instance);

    /// <summary>The constants being checked, the innermost last.</summary>
    private readonly List<GlobalSymbol> _constStack = [];

    /// <summary>More than zero inside a constant's initializer, a local one's too.</summary>
    private int _inConst;

    private static bool IsConstant(GlobalSymbol symbol) => symbol.Declaration switch
    {
        GlobalBindingDecl g => g.Binding.IsConst,
        StaticBindingDecl s => s.Binding.IsConst,
        _ => false,
    };

    private void CollectConstants(ModuleSymbol module)
    {
        void Add(SymbolTable scope, BindingStmt binding)
        {
            if (binding.IsConst && scope.LookupLocal(binding.Name) is GlobalSymbol symbol)
                _constants.TryAdd(symbol, new Constant(binding, module, scope));
        }

        foreach (var decl in _comp.AstOf(module).Declarations)
        {
            switch (decl)
            {
                case GlobalBindingDecl g: Add(module.Members, g.Binding); break;
                case StructDecl s when module.Members.LookupLocal(s.Name) is TypeSymbol t:
                    foreach (var sb in s.Members.OfType<StaticBindingDecl>()) Add(t.Members, sb.Binding);
                    break;
                case ClassDecl c when module.Members.LookupLocal(c.Name) is TypeSymbol t:
                    foreach (var sb in c.Members.OfType<StaticBindingDecl>()) Add(t.Members, sb.Binding);
                    break;
                case EnumDecl e when module.Members.LookupLocal(e.Name) is TypeSymbol t:
                    foreach (var sb in e.Statics) Add(t.Members, sb.Binding);
                    break;
                case ExtendDecl x when _comp.Extensions.Blocks.FirstOrDefault(b => ReferenceEquals(b.Decl, x)) is { } block:
                    foreach (var sb in x.Statics) Add(block.MethodScope, sb.Binding);
                    break;
            }
        }
    }

    /// <summary>The type of a constant, its initializer checked first where it has not been.</summary>
    private LyrType TypeOfConstant(GlobalSymbol symbol, Span span)
    {
        if (_globals.TryGetValue(symbol, out var known)) return known;
        // one of a module attached from an earlier check: settled there
        if (!_constants.TryGetValue(symbol, out var constant)) return _result.TypeOfGlobal(symbol);

        var entered = _constStack.IndexOf(symbol);
        if (entered >= 0)
        {
            var chain = string.Join(" → ", _constStack.Skip(entered).Append(symbol).Select(s => $"'{s.Name}'"));
            _de.Report("LYR-SEM0242", Severity.Error, constant.Binding.NameSpan,
                $"'{symbol.Name}' depends on itself: {chain}");
            // the members of the cycle are settled here, so that the cycle is said once
            foreach (var member in _constStack.Skip(entered)) Settle(member, LyrType.Error);
            return LyrType.Error;
        }

        var outerModule = _currentModule;
        var outerThis = _currentThis;
        var outerGlobal = _inGlobalInitializer;
        _currentModule = constant.Module;
        _currentThis = null;
        _inGlobalInitializer = true;
        _constStack.Add(symbol);
        LyrType type;
        try
        {
            type = CheckConstantBinding(constant.Binding, constant.Scope);
        }
        finally
        {
            _constStack.RemoveAt(_constStack.Count - 1);
            _currentModule = outerModule;
            _currentThis = outerThis;
            _inGlobalInitializer = outerGlobal;
        }

        // a cycle settled it while its initializer was checked: that stands
        return _globals.TryGetValue(symbol, out var settled) ? settled : Settle(symbol, type);
    }

    private LyrType Settle(GlobalSymbol symbol, LyrType type)
    {
        _globals[symbol] = type;
        _result.BindGlobal(symbol, type); // for the lowering
        return type;
    }

    /// <summary>A constant's type: the written one, else its value's; the value checked and its site
    /// recorded.</summary>
    private LyrType CheckConstantBinding(BindingStmt binding, SymbolTable scope, bool ofBlock = false)
    {
        var declared = binding.Type is { } written ? ValueTypeAt(ResolveType(written, scope), written.Span) : null;
        if (binding.ConstSite is not { } site)
        {
            _de.Report("LYR-SEM0243", Severity.Error, binding.Span, $"the constant '{binding.Name}' has no value");
            return declared ?? LyrType.Error;
        }

        var quiet = _de.ErrorCount;
        _inConst++;
        LyrType init;
        try
        {
            init = CheckComptime(site, scope, declared, binding.Name, mayBePerInstance: ofBlock);
            _result.SetType(site, init);
        }
        finally
        {
            _inConst--;
        }

        quiet = _de.ErrorCount - quiet;
        if (declared is not null)
        {
            if (init.IsError) return declared;
            CheckAssignable(site.Inner, init, declared, binding.Span);
            // a literal takes the written width: the site's value is that one, not the literal's own
            _result.SetType(site, _result.TypeOf(site.Inner));
            return declared;
        }

        if (quiet == 0 && Unfixed(init) is { } nothing)
        {
            _de.Report("LYR-SEM0010", Severity.Error, binding.Span,
                $"'{binding.Name}' needs a type — '{nothing}' fixes none on its own");
            return LyrType.Error;
        }

        return init;
    }
}
