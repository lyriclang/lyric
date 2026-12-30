using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// Operator conformances of a generic type and of a scalar on the left: a block's own parameters are
/// bound where the operator is used, two interface arguments that could never be one type are two
/// conformances, and a scalar or a literal left of a type of the program's dispatches to the scalar's
/// block.
/// </summary>
public class OperatorGenericConformanceTests
{
    private const string Prelude = """
        import std.core { Add, Mul, Sub };
        struct W<T> { a: T }

        """;

    private const string Vectors = """
        extend<T :: [Add<Out = T>]> W<T> :: [Add<W<T>>] { type Out = W<T>; fn add(rhs: W<T>): W<T> { return W<T> { a = this.a + rhs.a }; } }
        extend<T :: [Add<Out = T>]> W<T> :: [Add<T>] { type Out = W<T>; fn add(rhs: T): W<T> { return W<T> { a = this.a + rhs }; } }

        """;

    private static DiagnosticEngine Check(string body)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = Library.Loader(sm, de) };
        var id = sm.AddVirtual("test.lyr", Prelude + body);
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);
        return de;
    }

    private static string Errors(DiagnosticEngine de) =>
        string.Join("\n", de.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => $"{d.Code}: {d.Message}"));

    private static void Allowed(string body) => Assert.Equal("", Errors(Check(body)));

    private static void Rejected(string body, string code) =>
        Assert.Contains(Check(body).Diagnostics, d => d.Severity == Severity.Error && d.Code == code);

    // ---- the block's parameter is bound where the operator is used

    [Fact]
    public void A_blocks_parameter_is_bound_in_the_result_of_the_operator() =>
        Allowed(Vectors + "fn f(v: W<float32>, s: float32): W<float32> { let a: W<float32> = v + v; let b: W<float32> = v + s; return a + b + 1.0; }");

    [Fact]
    public void A_compound_assignment_takes_the_blocks_parameter_too() =>
        Allowed(Vectors + "fn f(s: float32): void { var v = W<float32> { a = 1.0 }; v += v; v += s; v += 2.0; let w: W<float32> = v; let _ = w; }");

    [Fact]
    public void The_operand_of_another_element_type_is_still_refused() =>
        Rejected(Vectors + "fn f(v: W<float32>, w: W<int>): void { let _ = v + w; }", "LYR-SEM0003");

    [Fact]
    public void A_nested_instance_picks_the_block_by_the_operand() =>
        Allowed(Vectors + "extend W<float32> :: [Sub] { fn sub(rhs: W<float32>): W<float32> { return this; } }\n"
            + "fn f(v: W<W<float32>>, u: W<float32>): W<W<float32>> { return v + u; }");

    [Fact]
    public void Two_conformances_in_a_types_own_list_are_picked_by_the_operand() =>
        Allowed("struct P :: Add<P> & Add<int> { a: int, type Out = P;\n"
            + "    fn add(rhs: P): P { return rhs; }\n"
            + "    fn add(rhs: int): P { return this; } }\n"
            + "fn f(k: int): void { var p = P { a = 1 }; let q: P = p + k; p += 1; p += q; let _ = p + 2; }");

    // ---- two arguments that could never be one type

    // a set of types is a form the unification does not take apart: with a parameter in it, it may meet
    [Fact]
    public void A_form_that_is_not_taken_apart_may_meet_where_it_holds_a_parameter() =>
        Rejected("interface Source { type Item; fn pull(): Self.Item; }\n"
            + "extend<T :: [Source]> W<T> :: [Add<T.Item>] { type Out = W<T>; fn add(rhs: T.Item): W<T> { return this; } }\n"
            + "extend<T> W<T> :: [Add<int>] { type Out = W<T>; fn add(rhs: int): W<T> { return this; } }\n", "LYR-SEM0133");

    [Fact]
    public void Two_shape_blocks_whose_elements_can_never_be_those_types_are_two() =>
        Allowed("interface Named { fn named(): int; }\n"
            + "extend<T> (T, T) :: [Named] { fn named(): int { return 1; } }\n"
            + "extend (int, bool) :: [Named] { fn named(): int { return 2; } }\n");

    [Fact]
    public void A_type_and_the_type_around_it_are_two_conformances() => Allowed(Vectors);

    [Fact]
    public void Two_arguments_that_can_meet_are_still_refused() =>
        Rejected("extend<T> W<T> :: [Add<T>] { type Out = W<T>; fn add(rhs: T): W<T> { return this; } }\n"
            + "extend<T> W<T> :: [Add<int>] { type Out = W<T>; fn add(rhs: int): W<T> { return this; } }\n", "LYR-SEM0133");

    [Fact]
    public void Two_blocks_on_overlapping_instances_are_still_refused() =>
        Rejected("extend<T> W<T> :: [Add<int>] { type Out = W<T>; fn add(rhs: int): W<T> { return this; } }\n"
            + "extend W<float32> :: [Add<int>] { type Out = W<float32>; fn add(rhs: int): W<float32> { return this; } }\n", "LYR-SEM0133");

    [Fact]
    public void Two_parameters_that_must_differ_to_meet_are_two_conformances() =>
        Allowed("extend<T> W<T> :: [Add<(T, T)>] { type Out = W<T>; fn add(rhs: (T, T)): W<T> { return this; } }\n"
            + "extend<T> W<T> :: [Add<(int, bool)>] { type Out = W<T>; fn add(rhs: (int, bool)): W<T> { return this; } }\n");

    // ---- a scalar on the left

    private const string Scalar = """
        extend float32 :: [Add<W<float32>>] { type Out = W<float32>; fn add(rhs: W<float32>): W<float32> { return W<float32> { a = this + rhs.a }; } }

        """;

    [Fact]
    public void A_scalar_left_of_a_value_takes_the_scalars_block() =>
        Allowed(Scalar + "fn f(s: float32, v: W<float32>): W<float32> { return s + v; }");

    [Fact]
    public void A_literal_left_adapts_to_the_one_scalar_that_has_the_block() =>
        Allowed(Scalar + "fn f(v: W<float32>): W<float32> { let r: W<float32> = 2.0 + v; return r; }");

    [Fact]
    public void A_literals_own_type_wins_over_an_adaptation() =>
        Allowed(Scalar + "extend float :: [Add<W<float32>>] { type Out = float; fn add(rhs: W<float32>): float { return this; } }\n"
            + "fn f(v: W<float32>): float { return 2.0 + v; }");

    [Fact]
    public void A_literal_two_other_scalars_would_take_is_ambiguous() =>
        Rejected("extend int8 :: [Add<W<float32>>] { type Out = int8; fn add(rhs: W<float32>): int8 { return this; } }\n"
            + "extend int16 :: [Add<W<float32>>] { type Out = int16; fn add(rhs: W<float32>): int16 { return this; } }\n"
            + "fn f(v: W<float32>): void { let _ = 2 + v; }", "LYR-SEM0083");

    [Fact]
    public void A_scalar_without_the_block_is_refused_as_before() =>
        Rejected(Scalar + "fn f(s: int, v: W<float32>): void { let _ = s + v; }", "LYR-SEM0003");

    [Fact]
    public void Numbers_between_themselves_are_as_before() =>
        Allowed(Scalar + "fn f(a: float32, b: float32): float32 { return a + b + 2.0; }");

    // ---- a block parameter of the scalar that only the interface argument names (05 §13 rule 9)

    private const string Scaled = """
        extend<T :: [Mul<float32, Out = T>]> float32 :: [Mul<W<T>>] { type Out = W<T>; fn mul(rhs: W<T>): W<T> { return W<T> { a = rhs.a * this }; } }

        """;

    [Fact]
    public void The_right_operand_binds_the_scalar_blocks_parameter() =>
        Allowed(Scaled + "fn f(v: W<float32>, s: float32): W<float32> { let a: W<float32> = s * v; let b: W<float32> = 2.0 * v; let _ = a; return b; }");

    [Fact]
    public void A_bound_takes_the_scalars_open_block() =>
        Allowed(Scaled + "fn g<L :: [Mul<W<float32>, Out = W<float32>>]>(l: L, v: W<float32>): W<float32> { return l * v; }\n"
            + "fn f(v: W<float32>, s: float32): W<float32> { return g(s, v); }");

    [Fact]
    public void The_operand_binds_the_blocks_parameter_to_a_parameter_of_the_function() =>
        Allowed(Scaled + "fn f<E :: [Mul<float32, Out = E>]>(v: W<E>, s: float32): W<E> { return s * v; }");

    [Fact]
    public void The_bound_parameters_constraints_must_hold() =>
        Rejected(Scaled + "fn f(v: W<bool>, s: float32): void { let _ = s * v; }", "LYR-SEM0003");

    [Fact]
    public void An_open_block_and_an_instance_it_covers_are_one_conformance_twice() =>
        Rejected("extend<T> float32 :: [Mul<W<T>>] { type Out = W<T>; fn mul(rhs: W<T>): W<T> { return rhs; } }\n"
            + "extend float32 :: [Mul<W<int>>] { type Out = W<int>; fn mul(rhs: W<int>): W<int> { return rhs; } }\n", "LYR-SEM0133");

    [Fact]
    public void A_literal_two_scalars_open_blocks_take_is_ambiguous() =>
        Rejected("extend<T> int8 :: [Add<W<T>>] { type Out = W<T>; fn add(rhs: W<T>): W<T> { return rhs; } }\n"
            + "extend<T> int16 :: [Add<W<T>>] { type Out = W<T>; fn add(rhs: W<T>): W<T> { return rhs; } }\n"
            + "fn f(v: W<int>): void { let _ = 2 + v; }", "LYR-SEM0083");
}
