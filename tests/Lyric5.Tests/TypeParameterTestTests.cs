using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A type test against a bounded type parameter, and the bound a <c>comptime</c> guard adds in its
/// branch. Through <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class TypeParameterTestTests
{
    [Fact]
    public void A_test_against_a_type_parameter_asks_for_the_instances_own_type()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            interface Named { fn name(): string; }
            struct S :: Named { fn name(): string { return "struct"; } }
            class C :: Named { fn name(): string { return "class"; } }
            enum E :: Named { A; fn name(): string { return "enum"; } }
            extend int :: Named { fn name(): string { return "int"; } }
            extend string :: Named { fn name(): string { return "string"; } }
            extend<T> T[] :: Named { fn name(): string { return "array"; } }
            extend<A, B> (A, B) :: Named { fn name(): string { return "tuple"; } }
            extend<T> ?T :: Named { fn name(): string { return "optional"; } }

            fn narrowed<T :: [Named]>(a: Named): string {
                if (a is T) { let t: T = a; return t.name(); }
                return "-";
            }
            fn arm<T :: [Named]>(a: Named): string {
                return match (a) { v: T => v.name(), _ => "-" };
            }
            fn set<T :: [Named]>(a: Named): string {
                return match (a) { v in [T] => v.name(), _ => "-" };
            }

            fn either<T :: [Named]>(a: Named): string {
                return match (a) { _ in [T, string] => "y", _ => "-" };
            }

            fn all<T :: [Named]>(a: Named, other: Named): void {
                println(f"{narrowed<T>(a)} {arm<T>(a)} {set<T>(a)} {narrowed<T>(other)} {arm<T>(other)} {set<T>(other)}");
            }

            fn main(): void {
                let xs: int[] = [1];
                let t: (int, string) = (1, "s");
                let o: ?int = 3;
                let n: Named = 1;
                let w: Named = "w";
                all<S>(S {}, n);
                all<C>(C {}, n);
                all<E>(E.A, n);
                all<int>(1, w);
                all<string>("s", n);
                all<int[]>(xs, n);
                all<(int, string)>(t, n);
                all<?int>(o, n);
                println(f"{either<S>(S {})} {either<S>("s")} {either<S>(n)}");
                let ss: string[] = ["a"];
                println(f"{narrowed<string[]>(xs)} {narrowed<(int, int)>(t)} {narrowed<?string>(o)} {narrowed<int[]>(ss)}");
            }
            """));
        Assert.Equal(
            """
            struct struct struct - - -
            class class class - - -
            enum enum enum - - -
            int int int - - -
            string string string - - -
            array array array - - -
            tuple tuple tuple - - -
            optional optional optional - - -
            y y -
            - - - -

            """.ReplaceLineEndings("\n"),
            BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void A_guarded_branch_has_the_bound_and_its_calls_ask_only_the_declared_ones()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import std.meta { hasConformance };

            interface Named { fn name(): string; }
            interface Aged { fn age(): int; }
            struct Cat :: Named & Aged { fn name(): string { return "cat"; } fn age(): int { return 3; } }

            fn called(n: Named): string { return n.name(); }

            // the recursion calls the same function with a type the guard does not hold for
            fn statement<T>(v: T): string {
                comptime if (hasConformance<T, Named>()) {
                    return v.name() + called(v) + statement(1);
                } else {
                    return ".";
                }
            }
            fn expression<T>(v: T): string {
                return comptime if (hasConformance<T, Named>()) v.name() + expression(true) else ".";
            }
            fn nested<T>(v: T): string {
                comptime if (hasConformance<T, Named>()) {
                    comptime if (hasConformance<T, Aged>()) {
                        return f"{v.name()} {v.age()} {nested(1)}";
                    }
                    return v.name() + nested("s");
                }
                return ".";
            }
            fn lambda<T>(v: T): string {
                comptime if (hasConformance<T, Named>()) {
                    let ask: fn() -> string = () => v.name() + lambda(1);
                    return ask();
                }
                return ".";
            }

            fn main(): void {
                println(statement(Cat {}));
                println(expression(Cat {}));
                println(nested(Cat {}));
                println(lambda(Cat {}));
            }
            """));
        Assert.Equal(
            """
            catcat.
            cat.
            cat 3 .
            cat.

            """.ReplaceLineEndings("\n"),
            BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Theory]
    [InlineData("fn f<T>(a: Named): bool { return a is T; }", "LYR-SEM0131")]
    [InlineData("fn f<T>(a: Named): string { return match (a) { v: T => \"t\", _ => \"-\" }; }", "LYR-SEM0131")]
    // the bound ends with its branch
    [InlineData("fn f<T>(v: T): string { comptime if (hasConformance<T, Named>()) { return v.name(); } else { return v.name(); } }", "LYR-SEM0")]
    [InlineData("fn f<T>(v: T): string { comptime if (hasConformance<T, Named>()) { } return v.name(); }", "LYR-SEM0")]
    public void What_has_no_bound_is_refused(string function, string code)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", $$"""
            import std.meta { hasConformance };

            interface Named { fn name(): string; }
            {{function}}
            fn main(): void {}
            """));
        var (exit, output, errors) = Run("check", "-C", dir);
        Assert.NotEqual(0, exit);
        Assert.Contains(code, output + errors);
    }
}
