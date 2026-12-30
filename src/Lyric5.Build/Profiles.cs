using Lyric.Core;
using System.Text.RegularExpressions;
using Lyric5.Toolchain;

namespace Lyric5.Build;

/// <summary>A <c>[profile.&lt;name&gt;]</c> table: the fields it sets —
/// <c>null</c> where it sets none — and, for a profile of the manifest's own, the one it inherits
/// from.</summary>
public sealed record ProfileSpec(string Name, string? Inherits, int? Opt, bool? DebugInfo, bool? Lto,
    bool? DenyWarnings, bool? OverflowChecks, bool? FastMath, Collector? Gc, RuntimeLinkage? Runtime, string? TargetCpu, int Line, bool OptSize = false,
    int? StdOpt = null, bool StdOptSize = false);

/// <summary>
/// The profiles of a program: the four built in, changed by the root
/// manifest's <c>[profile.debug]</c> and the like, and the ones the root manifest names, each over
/// the profile it inherits from. A dependency's profiles are not read: the program is built one way.
/// </summary>
public static partial class Profiles
{
    /// <summary>Says what of <paramref name="profile"/> is on its way out — the lint
    /// <c>deprecated-setting</c>, at the level the command line and the manifest give it —;
    /// <c>false</c> where that level denies it. <paramref name="collectorByFlag"/>: <c>--gc</c>
    /// chose the collector.</summary>
    public static bool SayRetired(BuildProfile profile, Manifest? manifest, LintArgs lints, bool collectorByFlag, TextWriter error)
    {
        if (profile.Gc != Collector.Boehm) return true;
        var own = new Dictionary<string, LintSettings> { [""] = new(lints.Rules, manifest?.Lints ?? []) };
        var (level, origin) = Pipeline.LintLevelsOf(own, "", profile)[""].LevelOf(DiagnosticCatalog.Entries["LYR-PKG0013"]);
        if (level == LintLevel.Allow) return true;
        var asked = collectorByFlag ? "'--gc boehm'" : $"'gc = \"boehm\"' of the profile '{profile.Name}'";
        var said = $"{asked} is deprecated and goes with Lyric 6 — leave it out for the built-in collector";
        if (level == LintLevel.Warn)
        {
            Say.Warning(error, "LYR-PKG0013", said);
            return true;
        }
        Say.ErrorWithNotes(error, "LYR-PKG0013", said,
            [new DiagnosticNote($"'deprecated-setting' is denied by {origin ?? "its own level"}")]);
        return false;
    }

    /// <summary>What to say for a switch other toolchains have and Lyric does not.</summary>
    public static readonly IReadOnlyDictionary<string, string> Instead = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["strip"] = "debugInfo = false leaves the debug information out of the binary",
        ["panic"] = "a panic ends the program at once, so there is nothing to choose",
    };

    /// <summary>The fields a profile table may set.</summary>
    public static readonly string[] Fields = ["opt", "stdOpt", "debugInfo", "lto", "denyWarnings", "overflowChecks", "fastMath", "gc", "runtime", "targetCpu"];

    /// <summary>The profile named <paramref name="name"/>: built in, or the manifest's.</summary>
    /// <exception cref="ArgumentException">No profile has that name.</exception>
    public static BuildProfile Resolve(Manifest? manifest, string name)
    {
        var specs = manifest?.Profiles ?? new Dictionary<string, ProfileSpec>();
        var builtIn = BuildProfile.Named(name);
        if (builtIn is null && !specs.ContainsKey(name))
            throw new ArgumentException($"unknown profile '{name}': {string.Join(", ", Known(manifest))}");
        if (!specs.TryGetValue(name, out var spec)) return builtIn!;
        // A built-in changed by the manifest, or the manifest's own over what it inherits from
        // (the manifest's check refused a chain that does not end in a built-in).
        var over = builtIn ?? (Resolve(manifest, spec.Inherits!) with { Name = name });
        return over with
        {
            Opt = spec.Opt ?? over.Opt,
            OptSize = spec.Opt is null ? over.OptSize : spec.OptSize,
            StdOpt = spec.StdOpt ?? over.StdOpt,
            StdOptSize = spec.StdOpt is null ? over.StdOptSize : spec.StdOptSize,
            DebugInfo = spec.DebugInfo ?? over.DebugInfo,
            Lto = spec.Lto ?? over.Lto,
            DenyWarnings = spec.DenyWarnings ?? over.DenyWarnings,
            OverflowChecks = spec.OverflowChecks ?? over.OverflowChecks,
            FastMath = spec.FastMath ?? over.FastMath,
            Gc = spec.Gc ?? over.Gc,
            Runtime = spec.Runtime ?? over.Runtime,
            TargetCpu = spec.TargetCpu ?? over.TargetCpu,
        };
    }

    /// <summary>Every profile name the program knows, the built-in ones first.</summary>
    public static IEnumerable<string> Known(Manifest? manifest) =>
        BuildProfile.BuiltIn.Concat((manifest?.Profiles.Keys ?? Enumerable.Empty<string>())
            .Where(n => !BuildProfile.BuiltIn.Contains(n)).Order(StringComparer.Ordinal));

    /// <summary><c>[profile]</c>'s tables, checked: a name, the fields with their types, a manifest's
    /// own profile inheriting from one that exists, no built-in inheriting, no circle.</summary>
    /// <exception cref="ManifestException">A table is not a profile.</exception>
    public static Dictionary<string, ProfileSpec> Read(TomlTable document, string file)
    {
        var specs = new Dictionary<string, ProfileSpec>(StringComparer.Ordinal);
        if (!document.TryGet("profile", out var found)) return specs;
        if (found is not TomlTable profiles)
            throw Manifest.FailAt("LYR-PKG0002", file, Manifest.KeySpan(document, "profile"), "[profile] is a table of profiles: [profile.release]");
        foreach (var name in profiles.Keys)
        {
            profiles.TryGet(name, out var value);
            if (value is not TomlTable table)
                throw Manifest.FailAt("LYR-PKG0002", file, Manifest.ValueSpan(profiles, name), $"'{name}' is no profile: [profile.{name}] is a table");
            if (!NamePattern().IsMatch(name))
                throw Manifest.FailAt("LYR-PKG0002", file, Manifest.KeySpan(profiles, name), $"'{name}' is no profile name: a lowercase letter, then letters, digits, '_' and '-'");
            foreach (var key in table.Keys)
                if (!Fields.Contains(key) && key != "inherits")
                    throw Manifest.FailAt("LYR-PKG0003", file, Manifest.KeySpan(table, key),
                        $"[profile.{name}] has no key '{key}'" + (Instead.TryGetValue(key, out var instead) ? $" — {instead}" : ""));
            (int? Level, bool Size) Level(string key)
            {
                if (!table.TryGet(key, out var given)) return (null, false);
                if (given is "size") return (2, true);
                return given is long n && n is >= 0 and <= 3
                    ? ((int)n, false)
                    : throw Manifest.FailAt("LYR-PKG0002", file, Manifest.ValueSpan(table, key), $"'{key}' of [profile.{name}] is a level from 0 to 3 or \"size\"");
            }
            var (opt, optSize) = Level("opt");
            var (stdOpt, stdOptSize) = Level("stdOpt");
            bool? Flag(string key)
            {
                if (!table.TryGet(key, out var given)) return null;
                return given is bool b
                    ? b
                    : throw Manifest.FailAt("LYR-PKG0002", file, Manifest.ValueSpan(table, key), $"'{key}' of [profile.{name}] is true or false");
            }
            Collector? gc = null;
            if (table.TryGet("gc", out var collector))
            {
                gc = collector is string named ? Collectors.Parse(named) : null;
                if (gc is null)
                    throw Manifest.FailAt("LYR-PKG0002", file, Manifest.ValueSpan(table, "gc"), $"'gc' of [profile.{name}] is \"immix\" or \"boehm\"");
            }
            RuntimeLinkage? runtime = null;
            if (table.TryGet("runtime", out var rt))
            {
                runtime = rt switch
                {
                    "static" => RuntimeLinkage.Static,
                    "shared" => RuntimeLinkage.Shared,
                    _ => throw Manifest.FailAt("LYR-PKG0002", file, Manifest.ValueSpan(table, "runtime"),
                        $"'runtime' of [profile.{name}] is \"static\" or \"shared\""),
                };
            }
            string? cpu = null;
            if (table.TryGet("targetCpu", out var named2))
            {
                // 'native' is a word of the command line alone: a manifest is built on other
                // machines too, and each would build another program from it
                cpu = named2 is string word && word != TargetCpus.Native && TargetCpus.All.Contains(word) ? word
                    : throw Manifest.FailAt("LYR-PKG0002", file, Manifest.ValueSpan(table, "targetCpu"),
                        $"'targetCpu' of [profile.{name}] is \"baseline\", \"x86-64-v2\", \"x86-64-v3\" or \"x86-64-v4\""
                        + (named2 is TargetCpus.Native ? " — '--target-cpu native' builds for the machine that builds" : ""));
            }
            string? inherits = null;
            if (table.TryGet("inherits", out var parent))
                inherits = parent as string
                    ?? throw Manifest.FailAt("LYR-PKG0002", file, Manifest.ValueSpan(table, "inherits"), $"'inherits' of [profile.{name}] names a profile");
            var builtIn = BuildProfile.BuiltIn.Contains(name);
            if (builtIn && inherits is not null)
                throw Manifest.FailAt("LYR-PKG0002", file, Manifest.KeySpan(table, "inherits"), $"[profile.{name}] is built in and inherits from nothing");
            if (!builtIn && inherits is null)
                throw Manifest.FailAt("LYR-PKG0002", file, Manifest.TableSpan(table),
                    $"[profile.{name}] is the manifest's own and inherits from a profile: inherits = \"release\"");
            specs[name] = new ProfileSpec(name, inherits, opt, Flag("debugInfo"), Flag("lto"), Flag("denyWarnings"),
                Flag("overflowChecks"), Flag("fastMath"), gc, runtime, cpu, table.Line, optSize, stdOpt, stdOptSize);
        }
        // Every chain ends in a built-in profile.
        foreach (var spec in specs.Values.Where(s => s.Inherits is not null))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { spec.Name };
            for (var at = spec; at.Inherits is { } next; at = specs[next])
            {
                if (BuildProfile.BuiltIn.Contains(next)) break;
                if (!specs.ContainsKey(next))
                    throw Manifest.FailAt("LYR-PKG0002", file,
                        profiles.TryGet(at.Name, out var pt) && pt is TomlTable atTable ? Manifest.ValueSpan(atTable, "inherits") : new TomlSpan(at.Line, 1, at.Line, 1),
                        $"[profile.{at.Name}] inherits from '{next}', which is no profile");
                if (!seen.Add(next))
                    throw Manifest.FailAt("LYR-PKG0002", file,
                        profiles.TryGet(spec.Name, out var st) && st is TomlTable stTable ? Manifest.ValueSpan(stTable, "inherits") : new TomlSpan(spec.Line, 1, spec.Line, 1),
                        $"[profile.{spec.Name}] inherits from itself, through '{next}'");
            }
        }
        return specs;
    }

    [GeneratedRegex("^[a-z][a-z0-9_-]*$")]
    private static partial Regex NamePattern();
}
