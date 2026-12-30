using Lyric.AST;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>Throwaway measurement: what deriving per function what it writes costs.</summary>
public sealed partial class TypeChecker
{
    private sealed class Effects
    {
        public readonly HashSet<Symbol> Globals = new(ReferenceEqualityComparer.Instance);
        public ulong Params; // bit 0: the receiver, bit i+1: parameter i
        public readonly List<(FunctionDecl Callee, int[] Args)> Calls = []; // a root per slot: -1 none, -2.. a global, >=0 slot
        public readonly List<Symbol> ArgGlobals = [];
        public readonly List<Effects> Callers = [];
    }

    private void JcProbe()
    {
        if (Environment.GetEnvironmentVariable("LYRIC_JC_COST") is null) return;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var all = new Dictionary<FunctionDecl, Effects>(ReferenceEqualityComparer.Instance);
        var order = new List<FunctionDecl>();

        void Declarations(Node node)
        {
            if (node is FunctionDecl f) { if (f.Body is not null) { all[f] = new Effects(); order.Add(f); } return; }
            foreach (var child in AstChildren.Of(node)) Declarations(child);
        }
        foreach (var module in _comp.InitializationOrder())
            if (Checks(module)) Declarations(_comp.AstOf(module));

        long nodes = 0, calls = 0, unresolved = 0;
        foreach (var fn in order)
        {
            var e = all[fn];
            // a root: -1 none, -2-k the k-th global of ArgGlobals, else the slot
            int Root(Expr x)
            {
                while (true)
                {
                    switch (x)
                    {
                        case MemberExpr m when _result.RefOf(m) is GlobalSymbol g: return Global(g);
                        case MemberExpr m: x = m.Target; continue;
                        case IndexExpr i: x = i.Target; continue;
                        case IdentifierExpr id:
                            var s = _result.RefOf(id);
                            if (s is ImportBindingSymbol ib) s = ib.Target;
                            if (s is GlobalSymbol gs) return Global(gs);
                            if (id.Name == "this") return 0;
                            if (s is ParameterSymbol)
                                for (var p = 0; p < fn.Parameters.Length && p < 63; p++)
                                    if (fn.Parameters[p].Name == id.Name) return p + 1;
                            return -1;
                        default: return x.GetType().Name.StartsWith("This", StringComparison.Ordinal) ? 0 : -1;
                    }
                }
                int Global(Symbol g) { e.ArgGlobals.Add(g); return -2 - (e.ArgGlobals.Count - 1); }
            }
            void Walk(Node node)
            {
                nodes++;
                if (node is AssignExpr a)
                {
                    // assigning a parameter's own name rebinds it and writes nothing of the caller's
                    var bare = a.Target is IdentifierExpr;
                    var root = Root(a.Target);
                    if (root <= -2) e.Globals.Add(e.ArgGlobals[-2 - root]);
                    else if (root >= 0 && !bare) e.Params |= 1UL << root;
                }
                else if (node is CallExpr call)
                {
                    calls++;
                    var symbol = _result.RefOf(call.Callee) ?? _result.RefOf(call);
                    if (symbol is ImportBindingSymbol bound) symbol = bound.Target;
                    if (symbol is FunctionSymbol { Declaration: FunctionDecl callee } && all.ContainsKey(callee))
                    {
                        var args = new int[call.Arguments.Length + 1];
                        args[0] = call.Callee is MemberExpr m ? Root(m.Target) : -1;
                        for (var i = 0; i < call.Arguments.Length; i++) args[i + 1] = Root(call.Arguments[i]);
                        e.Calls.Add((callee, args));
                    }
                    else unresolved++;
                }
                foreach (var child in AstChildren.Of(node)) Walk(child);
            }
            Walk(fn.Body!);
        }
        var collected = clock.Elapsed;

        foreach (var fn in order)
            foreach (var (callee, _) in all[fn].Calls)
                all[callee].Callers.Add(all[fn]);
        var queue = new Queue<Effects>(order.Select(f => all[f]));
        var queued = new HashSet<Effects>(queue);
        var steps = 0;
        while (queue.Count > 0)
        {
            var e = queue.Dequeue();
            queued.Remove(e);
            steps++;
            var (globals, pars) = (e.Globals.Count, e.Params);
            foreach (var (callee, args) in e.Calls)
            {
                var c = all[callee];
                e.Globals.UnionWith(c.Globals);
                for (var j = 0; j < args.Length && j < 64; j++)
                {
                    if ((c.Params & (1UL << j)) == 0) continue;
                    if (args[j] >= 0) e.Params |= 1UL << args[j];
                    else if (args[j] <= -2) e.Globals.Add(e.ArgGlobals[-2 - args[j]]);
                }
            }
            if (globals == e.Globals.Count && pars == e.Params) continue;
            foreach (var caller in e.Callers)
                if (queued.Add(caller)) queue.Enqueue(caller);
        }
        Console.Error.WriteLine($"jc: functions {order.Count}, nodes {nodes}, calls {calls} ({unresolved} unresolved), "
            + $"writes-global {all.Values.Count(v => v.Globals.Count > 0)}, writes-param {all.Values.Count(v => v.Params != 0)}, "
            + $"collect {collected.TotalMilliseconds:F0} ms, fixpoint {(clock.Elapsed - collected).TotalMilliseconds:F0} ms ({steps} steps)");
    }
}
