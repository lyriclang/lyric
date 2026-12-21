using System.Reflection;
using System.Text.RegularExpressions;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// Every collection the checker keeps has a class (<see cref="CheckerTables"/>): the module's, the
/// program's, or a cache. The incremental checker (strand F) takes its tables apart by that class; a
/// table added without one would be taken apart wrongly, and nothing else would notice.
/// </summary>
public class CheckerTablesTests
{
    private static readonly Type Checker = typeof(TypeResult).Assembly.GetType("Lyric.Sema.TypeChecker", throwOnError: true)!;

    /// <summary>The class a row's owner names: the checker's two, and the resolver's tables the checker writes into (F2 step 0).</summary>
    private static Type TypeOfOwner(string owner) =>
        owner == "TypeChecker" ? Checker
        : typeof(TypeResult).Assembly.GetTypes().Single(t => t.Name == owner && (t.Namespace ?? "").StartsWith("Lyric.", StringComparison.Ordinal));

    private static string NameOf(FieldInfo field) =>
        Regex.Match(field.Name, @"^<(\w+)>k__BackingField$") is { Success: true } backing ? backing.Groups[1].Value : field.Name;

    private static bool IsCollection(Type type) =>
        type != typeof(string)
        && (typeof(System.Collections.IEnumerable).IsAssignableFrom(type) || type.IsArray
            || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>)));

    /// <summary>The collection fields of a class, static ones too, named as the code names them.</summary>
    internal static IReadOnlyList<string> CollectionsOf(Type type) =>
        type.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(f => IsCollection(f.FieldType)).Select(NameOf).Order(StringComparer.Ordinal).ToList();

    /// <summary>What belongs to a module is kept in that module's container: no such table goes back into the result.</summary>
    [Fact]
    public void The_result_holds_no_table_that_belongs_to_a_module() =>
        Assert.Empty(CheckerTables.All.Where(r => r.Owner == "TypeResult" && r.Class == TableClass.Module).Select(r => r.Name));

    [Theory]
    [InlineData("TypeChecker")]
    [InlineData("TypeResult")]
    [InlineData("Compilation")]
    [InlineData("ExtensionRegistry")]
    [InlineData("BindingResult")]
    [InlineData("ModuleSymbol")]
    [InlineData("ExtensionBlock")]
    [InlineData("SymbolTable")]
    [InlineData("ModuleTables")]
    [InlineData("ModuleIndex")]
    public void Every_collection_has_a_class_and_every_class_a_collection(string owner)
    {
        var type = TypeOfOwner(owner);
        var fields = CollectionsOf(type);
        var rows = CheckerTables.All.Where(r => r.Owner == owner).Select(r => r.Name).Order(StringComparer.Ordinal).ToList();

        var unclassified = fields.Except(rows).ToList();
        Assert.True(unclassified.Count == 0,
            $"{owner} has collections without a class: {string.Join(", ", unclassified)} — add a row to CheckerTables.cs "
            + "and the evidence (who writes, who reads) to docs/internals/checker-tables.md");
        var stale = rows.Except(fields).ToList();
        Assert.True(stale.Count == 0, $"CheckerTables names fields {owner} does not have: {string.Join(", ", stale)}");
        Assert.Equal(rows.Count, rows.Distinct().Count());
    }

    [Fact]
    public void Every_row_says_why_and_a_constant_is_static()
    {
        foreach (var row in CheckerTables.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(row.Why), $"{row.Owner}.{row.Name} has no evidence");
            if (row.Class != TableClass.Constant || row.Owner is not ("TypeChecker" or "TypeResult")) continue;
            var type = TypeOfOwner(row.Owner);
            var field = type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault(f => f.Name == row.Name);
            Assert.True(field is { IsInitOnly: true }, $"{row.Owner}.{row.Name} is a constant: it must be a static readonly field");
        }
    }
}
