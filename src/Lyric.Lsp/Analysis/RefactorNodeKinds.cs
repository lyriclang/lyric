using Lyric.AST;

namespace Lyric.Lsp.Analysis;

/// <summary>How the effects analysis treats a kind of syntax node.</summary>
public enum NodeVerdict
{
    /// <summary>A case of its own in the analysis: it knows what evaluating this node does.</summary>
    Handled,

    /// <summary>Evaluating it is evaluating its children in the order they are written, and nothing else.</summary>
    Container,

    /// <summary>Its children, and something a reader could see: a loop, a deferred call, a jump.</summary>
    Acts,

    /// <summary>Not understood: a refactoring that meets it in the code it moves, or in code it
    /// moves past, refuses.</summary>
    Opaque,
}

/// <summary>
/// Every kind of syntax node, with the verdict the effects analysis gives it. A kind that is not in
/// the table is treated as <see cref="NodeVerdict.Opaque"/>, so a node type added to the syntax
/// tree makes the refactorings refuse around it until someone decides what it does; a test fails
/// until the table has an entry for it.
/// </summary>
public static class RefactorNodeKinds
{
    private static readonly Dictionary<Type, NodeVerdict> Table = Build();

    public static NodeVerdict Of(Type node) => Table.GetValueOrDefault(node, NodeVerdict.Opaque);

    public static bool Has(Type node) => Table.ContainsKey(node);

    private static Dictionary<Type, NodeVerdict> Build()
    {
        var table = new Dictionary<Type, NodeVerdict>();
        void Add(NodeVerdict verdict, params Type[] kinds)
        {
            foreach (var kind in kinds) table[kind] = verdict;
        }

        Add(NodeVerdict.Handled,
            typeof(IntLiteralExpr), typeof(FloatLiteralExpr), typeof(StringLiteralExpr), typeof(ByteStringExpr),
            typeof(CharLiteralExpr), typeof(BoolLiteralExpr), typeof(NullLiteralExpr), typeof(ImplicitMemberExpr),
            typeof(IdentifierExpr), typeof(ThisExpr), typeof(LambdaExpr), typeof(UnaryExpr), typeof(PostfixExpr),
            typeof(BinaryExpr), typeof(AssignExpr), typeof(CastExpr), typeof(CallExpr), typeof(IndexExpr),
            typeof(MemberExpr), typeof(ArrayLitExpr), typeof(StructInitExpr), typeof(VariantInitExpr), typeof(WithExpr),
            typeof(InterpolatedStringExpr), typeof(InterpHole), typeof(TryExpr), typeof(ThrowExpr),
            typeof(BindingStmt),
            typeof(NullableType), typeof(PointerType), typeof(NamedType), typeof(ArrayType), typeof(ThrowingType), typeof(TupleType),
            typeof(FunctionType), typeof(ErrorType), typeof(FieldTypeByInfo), typeof(ValueTypeNode));

        Add(NodeVerdict.Container,
            typeof(InterpText), typeof(StructInitField), typeof(WithField), typeof(TupleLitExpr), typeof(RangeExpr),
            typeof(SliceRangeExpr), typeof(TypeTestExpr), typeof(LetCondExpr), typeof(IfExpr), typeof(MatchExpr),
            typeof(BlockExpr), typeof(Block), typeof(TailExprStmt), typeof(ExprStmt), typeof(IfStmt), typeof(MatchStmt),
            typeof(TryStmt), typeof(CatchClause), typeof(MatchArm), typeof(LetPatternStmt), typeof(DestructuringStmt),
            typeof(LambdaParam),
            typeof(WildcardPattern), typeof(LiteralPattern), typeof(BindingPattern), typeof(TypePattern),
            typeof(TypeSetPattern), typeof(VariantPattern), typeof(TuplePattern), typeof(RangePattern),
            typeof(OrPattern), typeof(ArrayPattern), typeof(RestPattern), typeof(FieldPattern));

        Add(NodeVerdict.Acts,
            typeof(ComptimeExpr), typeof(ComptimeIfExpr), typeof(LoopExpr), typeof(FieldByInfoExpr),
            typeof(PayloadByInfoExpr), typeof(TypePathExpr), typeof(AtIdentifierExpr), typeof(StructInitRound),
            typeof(ReturnStmt), typeof(YieldStmt), typeof(BreakStmt), typeof(ContinueStmt), typeof(ThrowStmt),
            typeof(DeferStmt), typeof(ImportStmt), typeof(ForInStmt), typeof(WhileStmt), typeof(DoWhileStmt),
            // asked while compiling, its condition and its text the statement's own: nothing of it
            // is bound to a name or moved
            typeof(ComptimeAssertStmt));

        Add(NodeVerdict.Opaque,
            typeof(QuoteExpr), typeof(SpliceExpr), typeof(MacroCallExpr), typeof(ErrorExpr), typeof(ErrorStmt),
            typeof(ErrorPattern), typeof(ErrorDecl), typeof(Module), typeof(ModulePath), typeof(AttributeNode),
            typeof(ImportDecl), typeof(ImportSelective), typeof(ImportLeaf), typeof(ImportSubgroup),
            typeof(ImportAlias), typeof(GenericParam), typeof(Param), typeof(ThrowsClause), typeof(KeepsClause), typeof(FunctionDecl),
            typeof(ExternSpec), typeof(ExternBlock), typeof(StaticBindingDecl), typeof(FieldDecl), typeof(StructDecl),
            typeof(ClassDecl), typeof(EnumDecl), typeof(EnumVariant), typeof(InterfaceDecl), typeof(ExtendDecl),
            typeof(AssociatedTypeDecl), typeof(GlobalBindingDecl), typeof(TypeAliasDecl),
            // a member or a declaration of its own, as the other declarations
            typeof(ComptimeAssertDecl));

        return table;
    }
}
