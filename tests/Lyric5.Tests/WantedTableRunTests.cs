using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// Method tables are built for the types a value of is made into an interface value. What reaches a
/// table by another way still finds it: a child interface's parent, a type test for a second
/// interface, a delegated member, a value made inside a method another table asked for. Through
/// <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class WantedTableRunTests
{
    private static string Output(string main)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        return BuildAndRun(dir, "app", "build", "-C", dir);
    }

    [Fact]
    public void A_type_test_for_a_second_interface_and_a_parent_finds_the_table()
    {
        Assert.Equal("named ada | tagged 7 | ada | 7 no\n", Output("""
            import std.io { println };

            interface Named { fn name(): string; }
            interface Person :: [Named] { fn age(): int; }
            interface Tagged { fn tag(): int; }

            class Member :: [Person, Tagged] {
                fn name(): string { return "ada"; }
                fn age(): int { return 36; }
                fn tag(): int { return 7; }
            }

            class Guest :: [Named] {
                fn name(): string { return "bo"; }
            }

            fn describe(v: Named): string {
                return match (v) {
                    t: Tagged => f"tagged {t.tag()}",
                    n: Named => n.name(),
                };
            }

            fn main(): void {
                let person: Person = Member { };
                let up: Named = person;
                let guest: Named = Guest { };
                let tagged = if (up is Tagged) "" else "not ";
                println(f"named {up.name()} | {describe(up)} | {person.name()} | {describe(up).length() - 1} {if (guest is Tagged) "yes" else "no"}");
            }
            """));
    }

    [Fact]
    public void A_delegated_member_of_a_field_type_made_into_no_value_elsewhere_is_called()
    {
        Assert.Equal("3 4\n", Output("""
            import std.io { println };

            interface Counter {
                fn get(): int;
                fn next(): int { return this.get() + 1; }
            }

            struct Inner :: [Counter] {
                n: int,
                fn get(): int { return this.n; }
            }

            class Outer :: [Counter by inner] {
                inner: Inner,
            }

            fn main(): void {
                let c: Counter = Outer { inner = Inner { n = 3 } };
                println(f"{c.get()} {c.next()}");
            }
            """));
    }

    [Fact]
    public void A_value_made_inside_a_method_only_a_table_asked_for_has_its_table()
    {
        Assert.Equal("5 1\n", Output("""
            import std.io { println };

            interface Show { fn show(): int; }

            struct Late :: [Show] { x: int, fn show(): int { return this.x; } }

            struct Box<T> :: [Show] {
                v: T,
                n: int,
                fn show(): int { let next: Show = Late { x = this.n }; return next.show(); }
            }

            struct Unused<T> :: [Show] {
                v: T,
                fn show(): int { return 0; }
            }

            fn main(): void {
                let held: Show = Box<string> { v = "a", n = 5 };
                let spare = Unused<int> { v = 1 };
                println(f"{held.show()} {spare.v}");
            }
            """));
    }
}
