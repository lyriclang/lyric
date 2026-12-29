namespace Lyric.AST;

/// <summary>
/// The children of a node, in source order.
///
/// <para>A <c>switch</c> rather than a visitor, and rather than reflection over the record members:
/// every case stands in one place, and the throwing <c>default</c> makes a new node type a build-time
/// question instead of a silent gap. A reflective walk would handle an added node without being
/// told, which sounds like an advantage until a node holds its children in a shape the walk does not
/// recognise — it would then be skipped, and whoever searches for the missing one finds nothing
/// wrong.</para>
///
/// <para>Source order matters. The consumer is a search for the node under a cursor, and it stops at
/// the first child that covers the offset; out of order, a later sibling could win over the one the
/// user is pointing at.</para>
///
/// <para>Leaves yield nothing rather than being absent from the switch: "this node has no children"
/// is an answer, and leaving it to the <c>default</c> would make it indistinguishable from "nobody
/// has said yet".</para>
/// </summary>
public static class AstChildren
{
    public static IEnumerable<Node> Of(Node node)
    {
        switch (node)
        {
            // --- module and declarations ---
            case Module m:
                foreach (var a in m.Attributes) yield return a;
                if (m.Header is not null) yield return m.Header;
                foreach (var d in m.Declarations) yield return d;
                break;

            case ModulePath:
                break;

            case AttributeNode at:
                foreach (var f in at.Fields) yield return f;
                if (at.Positional is not null) yield return at.Positional;
                break;

            case ImportDecl i:
                if (i.Clause is not null) yield return i.Clause;
                break;

            case ImportSelective s:
                foreach (var item in s.Items) yield return item;
                break;
            case ImportSubgroup g:
                foreach (var item in g.Items) yield return item;
                break;
            case ImportLeaf:
            case ImportAlias:
                break;

            case GenericParam g:
                foreach (var c in g.Constraints) yield return c;
                if (g.Default is not null) yield return g.Default;
                if (g.ValueType is not null) yield return g.ValueType;
                break;

            case Param p:
                foreach (var a in p.Attributes) yield return a;
                yield return p.Type;
                if (p.Default is not null) yield return p.Default;
                break;

            case ThrowsClause t:
                foreach (var thrown in t.Types) yield return thrown;
                break;

            case KeepsClause k:
                foreach (var kept in k.Types) yield return kept;
                break;

            // The ABI and the symbol are strings, not nodes: a leaf. The block a function was
            // written in is the formatter's; its functions are the module's declarations, walked
            // there — a walk into the block would reach each of them twice.
            // the spec points back at its block, which the declaration holds
            case ExternSpec:
            case ExternBlock:
                break;

            case FunctionDecl f:
                foreach (var a in f.Attributes) yield return a;
                if (f.Extern is not null) yield return f.Extern;
                foreach (var g in f.Generics) yield return g;
                foreach (var p in f.Parameters) yield return p;
                if (f.ReturnType is not null) yield return f.ReturnType;
                if (f.Keeps is not null) yield return f.Keeps;
                if (f.Throws is not null) yield return f.Throws;
                if (f.Body is not null) yield return f.Body;
                break;

            case ComptimeAssertDecl a:
                yield return a.Assert;
                break;

            case ComptimeAssertStmt a:
                yield return a.Condition;
                yield return a.Text;
                break;

            case StaticBindingDecl s:
                yield return s.Binding;
                break;

            case FieldDecl f:
                yield return f.Type;
                if (f.Default is not null) yield return f.Default;
                if (f.BitLow is not null) yield return f.BitLow;
                if (f.BitHigh is not null) yield return f.BitHigh;
                break;

            case StructDecl s:
                foreach (var a in s.Attributes) yield return a;
                foreach (var g in s.Generics) yield return g;
                foreach (var i in s.Interfaces) yield return i;
                if (s.Backing is not null) yield return s.Backing;
                foreach (var m in s.Members) yield return m;
                break;

            case ClassDecl c:
                foreach (var a in c.Attributes) yield return a;
                foreach (var g in c.Generics) yield return g;
                foreach (var i in c.Interfaces) yield return i;
                foreach (var m in c.Members) yield return m;
                break;

            case EnumDecl e:
                foreach (var a in e.Attributes) yield return a;
                foreach (var g in e.Generics) yield return g;
                foreach (var i in e.Interfaces) yield return i;
                foreach (var v in e.Variants) yield return v;
                // The associated types were not handed on: a 'type Item = …;' in an enum was a
                // node no walk over the tree came to — an interface's and a block's are.
                foreach (var t in e.Types) yield return t;
                foreach (var s in e.Statics) yield return s;
                foreach (var m in e.Methods) yield return m;
                foreach (var a in e.Asserts) yield return a;
                break;

            case EnumVariant v:
                foreach (var t in v.TupleFields ?? []) yield return t;
                foreach (var f in v.StructFields ?? []) yield return f;
                if (v.Value is { } value) yield return value;
                break;

            case InterfaceDecl i:
                foreach (var a in i.Attributes) yield return a;
                foreach (var parent in i.Interfaces) yield return parent;
                foreach (var t in i.Types) yield return t;
                foreach (var g in i.Generics) yield return g;
                foreach (var s in i.Statics) yield return s;
                foreach (var m in i.Members) yield return m;
                break;

            case ExtendDecl e:
                foreach (var g in e.Generics) yield return g;
                foreach (var t in e.Types) yield return t;
                yield return e.Target;
                foreach (var i in e.Interfaces) yield return i;
                foreach (var s in e.Statics) yield return s;
                foreach (var m in e.Methods) yield return m;
                break;

            case GlobalBindingDecl g:
                foreach (var a in g.Attributes) yield return a;
                yield return g.Binding;
                break;

            case AssociatedTypeDecl assoc:
                foreach (var b in assoc.Bounds) yield return b;
                if (assoc.Type is not null) yield return assoc.Type;
                break;
            case TypeAliasDecl a:
                foreach (var g in a.Generics) yield return g;
                yield return a.Aliased;
                break;

            case ErrorDecl:
                break;

            // --- statements ---
            case Block b:
                foreach (var s in b.Statements) yield return s;
                break;

            case TailExprStmt t:
                yield return t.Expr;
                break;

            case ImportStmt i:
                yield return i.Import;
                break;

            // the cleanup of a 'using' binding is listed with the scope's other defers, not walked from here
            case BindingStmt b:
                if (b.Type is not null) yield return b.Type;
                if (b.Initializer is not null) yield return b.Initializer;
                break;

            case DestructuringStmt d:
                yield return d.Pattern;
                if (d.Type is not null) yield return d.Type;
                yield return d.Initializer;
                break;

            case LetPatternStmt lp:
                yield return lp.Pattern;
                if (lp.Type is not null) yield return lp.Type;
                yield return lp.Initializer;
                if (lp.Else is not null) yield return lp.Else;
                break;

            case IfStmt i:
                yield return i.Condition;
                yield return i.Then;
                if (i.Else is not null) yield return i.Else;
                break;

            case WhileStmt w:
                yield return w.Condition;
                yield return w.Body;
                break;

            case DoWhileStmt d:
                // The body is written first, and the search relies on that.
                yield return d.Body;
                yield return d.Condition;
                break;

            case ForInStmt f:
                if (f.Pattern is not null) yield return f.Pattern;
                yield return f.Iterable;
                yield return f.Body;
                break;

            case BreakStmt br:
                if (br.Value is not null) yield return br.Value;
                break;
            case ContinueStmt:
                break;

            case ReturnStmt r:
                if (r.Value is not null) yield return r.Value;
                break;

            case YieldStmt y:
                if (y.Value is not null) yield return y.Value;
                break;

            case DeferStmt d:
                yield return d.Body;
                break;

            case ThrowStmt t:
                yield return t.Value;
                break;

            case MatchStmt m:
                yield return m.Scrutinee;
                foreach (var a in m.Arms) yield return a;
                break;

            case TryStmt t:
                yield return t.Body;
                foreach (var c in t.Catches) yield return c;
                break;

            case CatchClause c:
                if (c.BindingType is not null) yield return c.BindingType;
                foreach (var t in c.BindingTypes) yield return t;
                yield return c.Body;
                break;

            case ExprStmt e:
                yield return e.Expr;
                break;

            case ErrorStmt:
                break;

            // --- expressions ---
            case IntLiteralExpr:
            case FloatLiteralExpr:
            case StringLiteralExpr:
            case ByteStringExpr:
            case CharLiteralExpr:
            case BoolLiteralExpr:
            case NullLiteralExpr:
            case IdentifierExpr:
            case ImplicitMemberExpr:
            case ThisExpr:
            case ErrorExpr:
                break;

            case AtIdentifierExpr a:
                foreach (var arg in a.Arguments ?? []) yield return arg;
                break;

            case UnaryExpr u:
                yield return u.Operand;
                break;

            case ComptimeExpr ct:
                yield return ct.Inner;
                break;

            case ThrowExpr te:
                yield return te.Value;
                break;

            case TryExpr tr:
                yield return tr.Value;
                foreach (var c in tr.Catches) yield return c;
                break;

            case PostfixExpr p:
                yield return p.Operand;
                break;

            case BinaryExpr b:
                yield return b.Left;
                yield return b.Right;
                break;

            case AssignExpr a:
                yield return a.Target;
                yield return a.Value;
                break;

            case RangeExpr r:
                yield return r.Low;
                yield return r.High;
                break;

            case SliceRangeExpr sr:
                if (sr.Low is not null) yield return sr.Low;
                if (sr.High is not null) yield return sr.High;
                break;

            case TypeTestExpr tt:
                yield return tt.Operand;
                yield return tt.Type;
                break;
            case CastExpr c:
                yield return c.Operand;
                yield return c.Type;
                break;

            case CallExpr c:
                yield return c.Callee;
                foreach (var t in c.TypeArguments ?? []) yield return t;
                foreach (var a in c.Arguments) yield return a;
                break;

            case MacroCallExpr mc:
                foreach (var a in mc.Arguments) yield return a;
                if (mc.Trailing is not null) yield return mc.Trailing;
                break;

            // a quote's content is syntax, not code: the splices are the code
            // the quoted code is a template, no part of the program: only its splices are walked
            case QuoteExpr q:
                foreach (var s in q.Splices) yield return s;
                break;

            case SpliceExpr s:
                yield return s.Inner;
                break;

            case IndexExpr i:
                yield return i.Target;
                yield return i.Index;
                break;

            case FieldByInfoExpr byInfo:
                yield return byInfo.Target;
                yield return byInfo.Info;
                break;

            case PayloadByInfoExpr payload:
                yield return payload.Target;
                yield return payload.Variant;
                yield return payload.Field;
                break;

            case ComptimeIfExpr cif:
                yield return cif.Condition;
                yield return cif.Then;
                yield return cif.Else;
                break;

            case VariantInitExpr vi:
                yield return vi.Target;
                yield return vi.Variant;
                foreach (var f in vi.Fields) yield return f;
                foreach (var r in vi.Rounds) yield return r;
                break;

            case StructInitRound round:
                yield return round.Iterable;
                yield return round.Item;
                break;

            case MemberExpr m:
                // The member NAME is not a node of its own. Whoever wants it has to read it off this
                // node, which is why the search hands out the whole path rather than one node.
                yield return m.Target;
                break;

            case ArrayLitExpr a:
                foreach (var e in a.Elements) yield return e;
                break;

            case TupleLitExpr t:
                foreach (var e in t.Elements) yield return e;
                break;

            case InterpolatedStringExpr s:
                foreach (var segment in s.Segments) yield return segment;
                break;

            case InterpText:
                break;

            case InterpHole h:
                yield return h.Expr;
                break;

            case LambdaExpr l:
                foreach (var p in l.Parameters) yield return p;
                if (l.ReturnType is not null) yield return l.ReturnType;
                if (l.Throws is not null) yield return l.Throws;
                yield return l.Body;
                break;

            case LambdaParam p:
                if (p.Pattern is not null) yield return p.Pattern;
                if (p.Type is not null) yield return p.Type;
                break;

            case LetCondExpr lc:
                yield return lc.Pattern;
                yield return lc.Initializer;
                break;

            case IfExpr i:
                yield return i.Condition;
                yield return i.Then;
                yield return i.Else;
                break;

            case BlockExpr b:
                yield return b.Block;
                break;
            case LoopExpr l:
                yield return l.Body;
                break;

            case MatchExpr m:
                yield return m.Scrutinee;
                foreach (var a in m.Arms) yield return a;
                break;

            case StructInitExpr s:
                foreach (var t in s.TypeArguments) yield return t;
                foreach (var f in s.Fields) yield return f;
                foreach (var r in s.Rounds) yield return r;
                break;

            case WithExpr w:
                yield return w.Target;
                foreach (var f in w.Fields) yield return f;
                break;

            case WithField wf:
                yield return wf.Value;
                break;

            case StructInitField f:
                if (f.Info is not null) yield return f.Info;
                yield return f.Value;
                break;

            case TypePathExpr t:
                foreach (var a in t.TypeArguments) yield return a;
                break;

            // --- patterns ---
            case TypePattern tp:
                yield return tp.Type;
                break;
            case TypeSetPattern ts:
                foreach (var t in ts.Types) yield return t;
                break;
            case WildcardPattern:
            case BindingPattern:
            case RestPattern:
            case ErrorPattern:
                break;

            case LiteralPattern l:
                yield return l.Literal;
                break;

            case VariantPattern v:
                foreach (var e in v.TupleElements ?? []) yield return e;
                foreach (var f in v.StructFields ?? []) yield return f;
                break;

            case ArrayPattern ap:
                foreach (var element in ap.Elements) yield return element;
                break;

            case TuplePattern t:
                foreach (var e in t.Elements) yield return e;
                break;

            case RangePattern r:
                yield return r.Low;
                yield return r.High;
                break;

            case OrPattern o:
                foreach (var a in o.Alternatives) yield return a;
                break;

            case FieldPattern f:
                if (f.Pattern is not null) yield return f.Pattern;
                break;

            case MatchArm a:
                yield return a.Pattern;
                if (a.Guard is not null) yield return a.Guard;
                yield return a.Body;
                break;

            // --- type expressions ---
            case NullableType n:
                yield return n.Inner;
                break;

            case PointerType n:
                yield return n.Inner;
                break;

            case ThrowingType n:
                yield return n.Inner;
                foreach (var t in n.Thrown) yield return t;
                break;

            case FieldTypeByInfo n:
                yield return n.Owner;
                break;

            case NamedType n:
                foreach (var a in n.TypeArguments) yield return a;
                break;

            case ValueTypeNode v:
                yield return v.Value;
                break;

            case ArrayType a:
                yield return a.Element;
                break;

            case TupleType t:
                foreach (var e in t.Elements) yield return e;
                break;

            case FunctionType f:
                foreach (var p in f.Parameters) yield return p;
                yield return f.ReturnType;
                if (f.Throws is not null) yield return f.Throws;
                break;

            case ErrorType:
                break;

            default:
                // Total over today's node types. A new one arrives here rather than being walked
                // past, and the message names what has to be decided.
                throw new NotSupportedException(
                    $"AstChildren has no case for {node.GetType().Name}; add one when the node is added");
        }
    }
}
