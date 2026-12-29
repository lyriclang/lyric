using System.Reflection;
using Lyric.AST;
using Lyric.Core;

namespace Lyric.Tests.Sema;

/// <summary>
/// Every property of a declaration or a type in the tree is either in the text of a module's fingerprint, or on a list that says
/// why it is not. A field added to the tree that nobody put on either list goes red here, so that an importer's cache does not
/// miss it without anyone having decided so. The properties that are positions are left out (a layout is not a change).
/// </summary>
public class FingerprintCoverageTests
{
    private static readonly Type[] Others =
    [
        typeof(Param), typeof(GenericParam), typeof(EnumVariant), typeof(AttributeNode), typeof(ThrowsClause), typeof(KeepsClause), typeof(ExternSpec),
        typeof(ExternBlock), typeof(BindingStmt), typeof(Lyric.AST.Module),
    ];

    private static IEnumerable<string> Properties() =>
        typeof(Node).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(Node).IsAssignableFrom(t)
                && (typeof(Decl).IsAssignableFrom(t) || typeof(TypeNode).IsAssignableFrom(t) || typeof(ImportClause).IsAssignableFrom(t) || Others.Contains(t)))
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(p => p.PropertyType != typeof(Span) && p.Name != "EqualityContract")
                .Select(p => t.Name + "." + p.Name))
            .Order(StringComparer.Ordinal);

    /// <summary>Written into the text of the fingerprint (<c>ModuleFingerprint</c>), each by the factor that carries it.</summary>
    private static readonly HashSet<string> Written =
    [
        "ArrayType.Element", "ArrayType.Length", "AssociatedTypeDecl.Attributes", "AssociatedTypeDecl.Bounds", "AssociatedTypeDecl.Name", "AssociatedTypeDecl.Type",
        "AttributeNode.Fields", "AttributeNode.Path", "AttributeNode.Positional",
        "ClassDecl.Attributes", "ClassDecl.Delegates", "ClassDecl.Generics", "ClassDecl.Interfaces", "ClassDecl.Members", "ClassDecl.Name", "ClassDecl.Visibility",
        "EnumDecl.Attributes", "EnumDecl.Generics", "EnumDecl.Interfaces", "EnumDecl.Methods", "EnumDecl.Name", "EnumDecl.Statics", "EnumDecl.Types", "EnumDecl.Variants", "EnumDecl.Visibility",
        "EnumVariant.Attributes", "EnumVariant.Name", "EnumVariant.StructFields", "EnumVariant.TupleFields", "EnumVariant.Value",
        "ComptimeAssertDecl.Assert", "EnumDecl.Asserts",
        "ExtendDecl.Attributes", "ExtendDecl.Generics", "ExtendDecl.Interfaces", "ExtendDecl.Methods", "ExtendDecl.Statics", "ExtendDecl.Target", "ExtendDecl.Types", "ExtendDecl.Visibility",
        "BindingStmt.FoldedNumber", "BindingStmt.IsConst", "BindingStmt.IsMutable", "BindingStmt.Name", "BindingStmt.Type", "ExternBlock.Visibility", "ExternSpec.Abi", "ExternSpec.Block", "ExternSpec.Symbol",
        "FieldDecl.Attributes", "FieldDecl.BitHigh", "FieldDecl.BitLow", "FieldDecl.Default", "FieldDecl.IsVar", "FieldDecl.Name", "FieldDecl.Recovered", "FieldDecl.Type", "FieldDecl.Visibility",
        "FieldTypeByInfo.Info", "FieldTypeByInfo.Owner",
        "FunctionDecl.Attributes", "FunctionDecl.CVariadic", "FunctionDecl.Extern", "FunctionDecl.Generics", "FunctionDecl.IsInline", "FunctionDecl.IsMacro",
        "FunctionDecl.IsMut", "FunctionDecl.IsPrivateHelper", "FunctionDecl.IsStatic", "FunctionDecl.Keeps", "FunctionDecl.Name", "FunctionDecl.Parameters", "FunctionDecl.ReturnGrouped",
        "FunctionDecl.ReturnType", "FunctionDecl.Throws", "FunctionDecl.Visibility",
        "FunctionType.Abi", "FunctionType.Kept", "FunctionType.Parameters", "FunctionType.Places", "FunctionType.ReturnGrouped", "FunctionType.ReturnType", "FunctionType.Throws",
        "GenericParam.Constraints", "GenericParam.Default", "GenericParam.Name", "GenericParam.ValueType", "ValueTypeNode.Value",
        "GlobalBindingDecl.Attributes", "GlobalBindingDecl.Binding", "GlobalBindingDecl.Name", "GlobalBindingDecl.Visibility",
        "ImportAlias.Alias", "ImportDecl.Clause", "ImportDecl.IsPublic", "ImportDecl.Path", "ImportSelective.Names", "ImportSelective.Renames",
        "InterfaceDecl.Attributes", "InterfaceDecl.Generics", "InterfaceDecl.Interfaces", "InterfaceDecl.IsSealed", "InterfaceDecl.Members", "InterfaceDecl.Name",
        "InterfaceDecl.Statics", "InterfaceDecl.Types", "InterfaceDecl.Visibility",
        "Module.Attributes", "Module.Declarations",
        "NamedType.ArgumentNames", "NamedType.Path", "NamedType.TypeArguments", "NamedType.WritableView", "NullableType.Inner", "PointerType.Inner", "PointerType.Mutable",
        "Param.Attributes", "Param.Default", "Param.IsEllipsis", "Param.IsKept", "Param.IsParams", "Param.IsPlace", "Param.Name", "Param.Type",
        "StaticBindingDecl.Attributes", "StaticBindingDecl.Binding", "StaticBindingDecl.Name", "StaticBindingDecl.Visibility",
        "StructDecl.Attributes", "StructDecl.Backing", "StructDecl.Delegates", "StructDecl.Generics", "StructDecl.Interfaces", "StructDecl.IsUnion", "StructDecl.Members", "StructDecl.Name", "StructDecl.OpaqueIn", "StructDecl.Visibility",
        "ThrowingType.Inner", "ThrowingType.Thrown", "KeepsClause.This", "KeepsClause.Types", "ThrowsClause.Types", "TupleType.Elements", "TupleType.Labels",
        "TypeAliasDecl.Aliased", "TypeAliasDecl.Attributes", "TypeAliasDecl.Generics", "TypeAliasDecl.IsOpaque", "TypeAliasDecl.Name", "TypeAliasDecl.Visibility",
    ];

    /// <summary>Not in the text, and why.</summary>
    private static readonly Dictionary<string, string> NotWritten = new()
    {
        ["Module.NamesPointers"] = "follows from the pointer types the declarations write",
        ["AssociatedTypeDecl.BoundsBracketed"] = "how the source wrote a list, for the formatter",
        ["ClassDecl.InterfacesBracketed"] = "how the source wrote a list, for the formatter",
        ["EnumDecl.InterfacesBracketed"] = "how the source wrote a list, for the formatter",
        ["ExtendDecl.InterfacesBracketed"] = "how the source wrote a list, for the formatter",
        ["InterfaceDecl.InterfacesBracketed"] = "how the source wrote a list, for the formatter",
        ["ExternBlock.Head"] = "the ABI, which each function writes; a type in a block is a C one",
        ["StructDecl.InterfacesBracketed"] = "how the source wrote a list, for the formatter",
        ["GenericParam.ConstraintsBracketed"] = "how the source wrote a list, for the formatter",
        ["ClassDecl.IsPublic"] = "computed from the visibility, which is written",
        ["EnumDecl.IsPublic"] = "computed from the visibility, which is written",
        ["ExtendDecl.IsPublic"] = "computed from the visibility, which is written",
        ["FunctionDecl.IsPublic"] = "computed from the visibility, which is written",
        ["GlobalBindingDecl.IsPublic"] = "computed from the visibility, which is written",
        ["InterfaceDecl.IsPublic"] = "computed from the visibility, which is written",
        ["StaticBindingDecl.IsPublic"] = "computed from the visibility, which is written",
        ["StructDecl.IsPublic"] = "computed from the visibility, which is written",
        ["TypeAliasDecl.IsPublic"] = "computed from the visibility, which is written",
        ["FunctionDecl.Body"] = "a body is not what an importer checks against; whether there is one is written (abstract)",
        ["ImportSelective.Items"] = "the same names as Names and Renames, with their positions",
        ["ImportSelective.NameSpans"] = "positions",
        ["ExternSpec.SymbolSpan"] = "a position",
        ["ArrayType.LengthName"] = "its path is written where the node has no number of its own",
        ["NamedType.QuotedFrom"] = "set only in what a quote writes, which is the build's stage and not the module's interface",
        ["NamedType.IsArgument"] = "that the name stands in an argument list, which the list around it writes",
        ["Module.MayHoldConstants"] = "what the parser says of the tree for the walks over it, decided by what is written",
        ["Module.MayNameLengths"] = "what the parser says of the tree for the walks over it, decided by what is written",
        ["Module.Header"] = "the module's name is the module's own, written as its full name at the head",
        ["BindingStmt.Initializer"] = "the value of a module let is not the interface (the type of one with none written is the one the checker found, and that is written); the value of a static let or a const is written where Folded says it",
        ["BindingStmt.ConstSite"] = "the compile-time site around the initializer, built from it",
        ["BindingStmt.Cleanup"] = "a local statement, never a declaration of a module",
        ["BindingStmt.LocalFunction"] = "a local statement, never a declaration of a module",
        ["ExternBlock.Members"] = "the same functions are declarations of the module and are written one by one",
    };

    [Fact]
    public void Every_property_of_a_declaration_or_a_type_is_written_or_says_why_it_is_not()
    {
        var all = Properties().ToArray();
        var both = Written.Intersect(NotWritten.Keys).ToArray();
        Assert.True(both.Length == 0, "on both lists: " + string.Join(", ", both));
        var unlisted = all.Where(p => !Written.Contains(p) && !NotWritten.ContainsKey(p)).ToArray();
        Assert.True(unlisted.Length == 0,
            "a property of the tree that the fingerprint neither writes nor says why not (put it in ModuleFingerprint, or on the list with a reason): " + string.Join(", ", unlisted));
        var gone = Written.Concat(NotWritten.Keys).Where(p => !all.Contains(p)).ToArray();
        Assert.True(gone.Length == 0, "listed but not in the tree any more: " + string.Join(", ", gone));
    }
}
