using Lyric.Core;
using System.Text.RegularExpressions;

namespace Lyric5.Build;

/// <summary>A package a manifest depends on: read from a
/// directory or from a git repository — a registry's version is no part of 5.0.</summary>
/// <param name="Path">The package's directory, absolute, for <c>{ path = "…" }</c>.</param>
/// <param name="Git">The repository and its revision, for <c>{ git = "…" }</c>.</param>
/// <param name="Line">The line it is written on, for what is refused about it.</param>
public sealed record Dependency(string Name, string? Path, GitSource? Git, int Line)
{
    /// <summary>Where the package is read from, as a message says it.</summary>
    public string Describe() => Git?.ToString() ?? $"'{Path}'";
}

/// <summary>A git repository and the revision of it a dependency reads: a tag, a
/// branch, a commit — or, none named, the branch the repository's <c>HEAD</c> names.</summary>
public sealed record GitSource(string Url, GitRefKind Kind, string? Ref)
{
    /// <summary>The form a repository's URL is compared, cached and locked in:
    /// a <c>/</c> and a <c>.git</c> at the end dropped, the scheme and the host in lower
    /// case — <c>HTTPS://Example.com/org/geo.git/</c> is <c>https://example.com/org/geo</c>. The
    /// rest keeps its case, a user's name as a path's; <c>https</c> and <c>ssh</c> to one host stay
    /// two URLs. Git reaches a repository through this form too: a local one by its suffixes, a
    /// host by its own rule.</summary>
    public static string Normalize(string url)
    {
        var text = url;
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0)
        {
            var start = scheme + 3;
            var end = text.IndexOf('/', start);
            if (end < 0) end = text.Length;
            var host = start + text[start..end].LastIndexOf('@') + 1;   // after a user, if there is one
            text = text[..scheme].ToLowerInvariant() + text[scheme..host] + text[host..end].ToLowerInvariant() + text[end..];
        }
        else if (text.IndexOf('@') is var at and >= 0 && text.IndexOf(':', at + 1) is var colon and > 0)
        {
            text = text[..(at + 1)] + text[(at + 1)..colon].ToLowerInvariant() + text[colon..];   // user@host:path
        }
        text = text.TrimEnd('/');
        if (text.EndsWith(".git", StringComparison.Ordinal)) text = text[..^4].TrimEnd('/');
        return text;
    }

    public string Revision => Kind switch
    {
        GitRefKind.Tag => $"tag '{Ref}'",
        GitRefKind.Branch => $"branch '{Ref}'",
        GitRefKind.Rev => $"commit '{Ref}'",
        _ => "its default branch",
    };

    public override string ToString() => $"{Url} at {Revision}";
}

public enum GitRefKind { Default, Tag, Branch, Rev }

/// <summary>A program of the package besides its <c>src/main.lyr</c>:
/// <c>[[bin]] name = "tool" entry = "src/tool.lyr"</c>.</summary>
/// <param name="Entry">The entry module's file, absolute: a module of the package.</param>
/// <param name="Window"><c>console = false</c>: on Windows the program opens no console window.</param>
public sealed record Binary(string Name, string Entry, int Line, bool Window = false);

/// <summary>The least toolchain that builds the package.</summary>
public sealed record ToolchainPin(SemVer Minimum, int Line);

/// <summary>
/// A package's manifest, <c>lyric.toml</c>: read, never run.
/// <c>[package]</c> names the package — the first segment of its module paths —, its
/// version and its edition. A section or a key the toolchain does not know is an error, as an
/// unknown option is.
/// </summary>
public sealed partial record Manifest(string File, string Name, string Version, string Edition)
{
    /// <summary><c>[dependencies]</c>: the packages this one imports from.</summary>
    public IReadOnlyList<Dependency> Dependencies { get; init; } = [];

    /// <summary><c>[build-dependencies]</c>: what the package's build script imports from —
    /// a graph of the script's own, which the package's program does not see.</summary>
    public IReadOnlyList<Dependency> BuildDependencies { get; init; } = [];

    /// <summary>The root of a build script's own graph: the package's manifest seen as the
    /// script's — its dependencies the package's build dependencies —, with no script of its own.</summary>
    public bool IsScript { get; init; }

    /// <summary><c>[override]</c>: a package of the graph read from another directory,
    /// wherever it is asked for — the root manifest's alone count.</summary>
    public IReadOnlyList<Dependency> Overrides { get; init; } = [];

    /// <summary><c>include</c>: the files the package is made of, instead of the
    /// default; <c>null</c> where the default holds.</summary>
    public IReadOnlyList<string>? Include { get; init; }

    /// <summary><c>exclude</c>: files taken out of what the package is made of.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];

    /// <summary><c>[profile.&lt;name&gt;]</c>: the built-in profiles changed, the manifest's own
    /// named — the root manifest's alone count.</summary>
    public IReadOnlyDictionary<string, ProfileSpec> Profiles { get; init; } = new Dictionary<string, ProfileSpec>();

    /// <summary><c>[[bin]]</c>: the programs besides <c>src/main.lyr</c>.</summary>
    public IReadOnlyList<Binary> Binaries { get; init; } = [];

    /// <summary><c>console = false</c> of the <c>[[bin]]</c> that writes out the package's own
    /// program, <c>src/main.lyr</c>.</summary>
    public bool MainWindow { get; init; }

    /// <summary><c>toolchain</c>: the least toolchain that builds the package; <c>null</c> for any.</summary>
    public ToolchainPin? Toolchain { get; init; }

    /// <summary><c>comptimeBudget</c>: the steps one <c>comptime</c> site may take —
    /// the root manifest's counts; <c>null</c> for the toolchain's default.</summary>
    public long? ComptimeBudget { get; init; }

    /// <summary><c>ccTimeout</c>: how long one run of the C compiler may take —
    /// the root manifest's counts; <c>null</c> for the toolchain's limit.</summary>
    public TimeSpan? CcTimeout { get; init; }

    /// <summary><c>linkTimeout</c>: how long the link may take — the root manifest's counts;
    /// <c>null</c> for the toolchain's limit.</summary>
    public TimeSpan? LinkTimeout { get; init; }

    /// <summary><c>[lints]</c>: the levels the package gives its lints —
    /// each package's own, for its own files.</summary>
    public IReadOnlyList<LintSettings.Rule> Lints { get; init; } = [];

    /// <summary><c>[lib]</c>: the library output kinds declared by the package.</summary>
    public IReadOnlyList<LibraryKind> LibraryKinds { get; init; } = [];

    /// <summary><c>[trust] build-scripts</c>: the packages of the graph whose
    /// <c>build.lyr</c> may run — the root manifest's alone count; the root's own script always runs.</summary>
    public IReadOnlyList<string> TrustedScripts { get; init; } = [];

    /// <summary>The package's build script: <c>build.lyr</c> at its root, where there is one.</summary>
    public string? BuildScript => !IsScript && System.IO.File.Exists(System.IO.Path.Combine(Root, "build.lyr"))
        ? System.IO.Path.Combine(Root, "build.lyr") : null;

    /// <summary>The root of the build script's own graph: <c>build</c>, its dependencies the
    /// package's build dependencies, the root package's trust carried over.</summary>
    public Manifest ScriptRoot(Manifest root) => new(File, "build", Version, Edition)
    {
        Dependencies = BuildDependencies,
        TrustedScripts = root.TrustedScripts,
        IsScript = true,
    };

    /// <summary>Where its script writes the package's generated modules: <c>gen/</c>, the module
    /// space <c>&lt;package&gt;.gen</c>.</summary>
    public string GenRoot => System.IO.Path.Combine(Root, "gen");

    /// <summary><c>[native]</c>: the native part every target gets.</summary>
    public NativePart Native { get; init; } = NativePart.None;

    /// <summary><c>[native.linux]</c> and its siblings: what one operating system gets on top.</summary>
    public IReadOnlyDictionary<Lyric5.Toolchain.TargetOs, NativePart> NativePerSystem { get; init; } =
        new Dictionary<Lyric5.Toolchain.TargetOs, NativePart>();

    /// <summary><c>[native.x86_64-linux-gnu]</c> and its siblings: what one target gets on top of its
    /// operating system's table.</summary>
    public IReadOnlyDictionary<string, NativePart> NativePerTriple { get; init; } =
        new Dictionary<string, NativePart>(StringComparer.Ordinal);

    /// <summary><c>[native.vendor]</c>: the source trees the native part's paths name <c>@name/…</c>.</summary>
    public IReadOnlyList<VendorTree> Vendor { get; init; } = [];

    /// <summary>The native part a build for <paramref name="target"/> compiles and links: <c>[native]</c>,
    /// its operating system's table on top, its triple's on top of that.</summary>
    public NativePart NativeFor(Lyric5.Toolchain.Target target)
    {
        var part = NativePerSystem.TryGetValue(target.Os, out var system) ? Native.With(system) : Native;
        return NativePerTriple.TryGetValue(target.Triple, out var triple) ? part.With(triple) : part;
    }

    /// <summary>The directory of the manifest: the package's root, where <c>out/</c> lies.</summary>
    public string Root => Path.GetDirectoryName(File)!;

    /// <summary>Where the package's modules are: <c>src/</c>.</summary>
    public string SourceRoot => Path.Combine(Root, "src");

    /// <summary>The editions this toolchain knows.</summary>
    private static readonly string[] Editions = ["5"];

    /// <summary>The keys of <c>[package]</c> the toolchain reads, and the ones that describe the
    /// package and change no build — for <c>lyric metadata</c>.</summary>
    private static readonly string[] PackageKeys =
        ["name", "version", "edition", "include", "exclude", "toolchain", "comptimeBudget", "ccTimeout", "linkTimeout"];

    private static readonly string[] DescriptiveStrings = ["description", "license", "repository"];

    /// <summary>Reads and checks <paramref name="file"/>.</summary>
    /// <exception cref="ManifestException">The manifest is not TOML, or not a manifest.</exception>
    public static Manifest Read(string file) => Parse(System.IO.File.ReadAllText(file), file);

    /// <summary>Checks <paramref name="source"/> as the manifest at <paramref name="file"/> — where
    /// its paths are relative to and its diagnostics point.</summary>
    /// <exception cref="ManifestException">The manifest is not TOML, or not a manifest.</exception>
    public static Manifest Parse(string source, string file)
    {
        TomlTable document;
        try
        {
            document = Toml.Parse(source);
        }
        catch (TomlException e)
        {
            throw new ManifestException("LYR-PKG0001", file, e.Line, e.Column, e.Message);
        }

        foreach (var key in document.Keys)
        {
            if (key is "package" or "dependencies" or "build-dependencies" or "override" or "profile" or "bin" or "native" or "trust" or "lints" or "lib") continue;
            throw FailAt("LYR-PKG0003", file, KeySpan(document, key), $"'{key}' is no part of a manifest");
        }

        if (!document.TryGet("package", out var found) || found is not TomlTable package)
            throw FailAt("LYR-PKG0002", file, KeySpan(document, "package"), "a manifest needs a [package] table");
        foreach (var key in package.Keys)
        {
            if (PackageKeys.Contains(key) || DescriptiveStrings.Contains(key) || key == "authors") continue;
            throw FailAt("LYR-PKG0003", file, KeySpan(package, key), $"[package] has no key '{key}'");
        }
        foreach (var key in DescriptiveStrings)
            if (package.TryGet(key, out var text) && text is not string)
                throw FailAt("LYR-PKG0002", file, ValueSpan(package, key), $"'{key}' is a string, not {Describe(text)}");
        if (package.TryGet("authors", out var authors) && (authors is not TomlArray list || list.Any(a => a is not string)))
            throw FailAt("LYR-PKG0002", file, ValueSpan(package, "authors"), "'authors' is an array of strings");

        var name = RequiredString(package, "name", file);
        if (!NamePattern().IsMatch(name))
            throw FailAt("LYR-PKG0002", file, ValueSpan(package, "name"),
                $"'{name}' is no package name: a lowercase letter, then letters, digits and '_' — the first segment of its module paths");
        if (name == "std")
            throw FailAt("LYR-PKG0002", file, ValueSpan(package, "name"), "'std' is the standard library's name");

        var version = RequiredString(package, "version", file);
        if (!SemVerPattern().IsMatch(version))
            throw FailAt("LYR-PKG0002", file, ValueSpan(package, "version"), $"'{version}' is no semantic version (MAJOR.MINOR.PATCH)");

        var edition = "5";
        if (package.TryGet("edition", out var given))
        {
            if (given is not string e || !Editions.Contains(e))
                throw FailAt("LYR-PKG0002", file, ValueSpan(package, "edition"),
                    $"edition {Describe(given)} is not one this toolchain knows: {string.Join(", ", Editions.Select(x => $"\"{x}\""))}");
            edition = e;
        }

        var (native, nativePerSystem, nativePerTriple, vendor) = NativePart.Read(document, file);
        return new Manifest(Path.GetFullPath(file), name, version, edition)
        {
            Native = native,
            NativePerSystem = nativePerSystem,
            NativePerTriple = nativePerTriple,
            Vendor = vendor,
            Dependencies = ReadDependencies(document, "dependencies", file),
            BuildDependencies = ReadBuildDependencies(document, file),
            Overrides = ReadDependencies(document, "override", file),
            Include = Patterns(package, "include", file),
            Exclude = Patterns(package, "exclude", file) ?? [],
            Profiles = global::Lyric5.Build.Profiles.Read(document, file),
            Binaries = ReadBinaries(document, file, name, out var mainWindow),
            MainWindow = mainWindow,
            Toolchain = ReadToolchain(package, file),
            TrustedScripts = ReadTrust(document, file),
            ComptimeBudget = ReadComptimeBudget(package, file),
            CcTimeout = ReadTimeout(package, file, "ccTimeout", "one run of the C compiler"),
            LinkTimeout = ReadTimeout(package, file, "linkTimeout", "the link"),
            Lints = ReadLints(document, file),
            LibraryKinds = ReadLibrary(document, file),
        };
    }

    /// <summary><c>[lib]</c>: <c>kind = ["static" | "cdylib" | "shared"]</c> (or a single string).</summary>
    private static List<LibraryKind> ReadLibrary(TomlTable document, string file)
    {
        var kinds = new List<LibraryKind>();
        if (!document.TryGet("lib", out var found)) return kinds;
        if (found is not TomlTable lib)
            throw FailAt("LYR-PKG0002", file, KeySpan(document, "lib"), "[lib] is a table: [lib] kind = [\"shared\"]");
        foreach (var key in lib.Keys)
            if (key != "kind")
                throw FailAt("LYR-PKG0003", file, KeySpan(lib, key), $"[lib] has no key '{key}'");
        if (!lib.TryGet("kind", out var given)) return kinds;
        static LibraryKind ParseKind(string k, string f, TomlSpan at) => k switch
        {
            "static" => LibraryKind.Static,
            "cdylib" => LibraryKind.Cdylib,
            "shared" => LibraryKind.Shared,
            _ => throw FailAt("LYR-PKG0002", f, at,
                $"[lib] kind '{k}' is unknown — expected \"static\", \"cdylib\", or \"shared\""),
        };
        if (given is string single)
        {
            kinds.Add(ParseKind(single, file, ValueSpan(lib, "kind")));
            return kinds;
        }
        if (given is not TomlArray list || list.Any(x => x is not string))
            throw FailAt("LYR-PKG0002", file, ValueSpan(lib, "kind"),
                "[lib] kind is a string or an array of \"static\", \"cdylib\", \"shared\"");
        for (var i = 0; i < list.Count; i++)
        {
            var item = (string)list[i];
            var kind = ParseKind(item, file, list.ItemSpan(i) is { Line: > 0 } isp ? isp : ValueSpan(lib, "kind"));
            if (!kinds.Contains(kind)) kinds.Add(kind);
        }
        return kinds;
    }

    /// <summary><c>[lints]</c>: <c>allow</c>, <c>warn</c> and <c>deny</c>, each
    /// an array of what it sets — a lint by its name or code, a group, or <c>warnings</c> for all. One
    /// selector stands in one of them: <c>deny = ["unused"]</c> beside <c>allow = ["unused"]</c> says
    /// two things of one thing.</summary>
    private static List<LintSettings.Rule> ReadLints(TomlTable document, string file)
    {
        var rules = new List<LintSettings.Rule>();
        if (!document.TryGet("lints", out var found)) return rules;
        if (found is not TomlTable lints)
            throw FailAt("LYR-PKG0002", file, KeySpan(document, "lints"), "[lints] is a table: [lints] deny = [\"unused-import\"]");
        foreach (var key in lints.Keys)
        {
            var level = key switch
            {
                "allow" => LintLevel.Allow,
                "warn" => LintLevel.Warn,
                "deny" => LintLevel.Deny,
                _ => throw FailAt("LYR-PKG0003", file, KeySpan(lints, key),
                    $"[lints] holds 'allow', 'warn' and 'deny', not '{key}'"),
            };
            lints.TryGet(key, out var given);
            if (given is not TomlArray list || list.Any(c => c is not string))
                throw FailAt("LYR-PKG0002", file, ValueSpan(lints, key),
                    $"{key} is an array of lints — a name, a group or a code: {key} = [\"unused-import\"]");
            for (var i = 0; i < list.Count; i++)
            {
                var selector = (string)list[i];
                var itemSpan = list.ItemSpan(i) is { Line: > 0 } isp ? isp : ValueSpan(lints, key);
                if (DiagnosticCatalog.Select(selector) is null)
                    throw FailAt("LYR-PKG0002", file, itemSpan,
                        DiagnosticCatalog.Nearest(selector) is { } near
                            ? $"no lint, group or warning code '{selector}'; did you mean '{near}'?"
                            : $"no lint, group or warning code '{selector}' — 'lyric explain <name>' says what a lint is");
                if (rules.Any(r => r.Selector == selector && r.Level != level))
                    throw FailAt("LYR-PKG0002", file, itemSpan,
                        $"'{selector}' stands in two of allow, warn and deny: one level each");
                rules.Add(new LintSettings.Rule(selector, level, $"[lints] {key} in {Path.GetFileName(file)}"));
            }
        }
        return rules;
    }

    /// <summary><c>comptimeBudget</c>: the steps one <c>comptime</c> site may
    /// take, a positive number; the root manifest's holds for the whole build.</summary>
    private static long? ReadComptimeBudget(TomlTable package, string file)
    {
        if (!package.TryGet("comptimeBudget", out var given)) return null;
        if (given is not long steps || steps <= 0)
            throw FailAt("LYR-PKG0002", file, ValueSpan(package, "comptimeBudget"),
                $"'comptimeBudget' is the positive number of steps one 'comptime' site may take, not {Describe(given)}");
        return steps;
    }

    /// <summary><c>ccTimeout</c>, <c>linkTimeout</c>: whole seconds, at most twenty days.</summary>
    private static TimeSpan? ReadTimeout(TomlTable package, string file, string key, string what)
    {
        if (!package.TryGet(key, out var given)) return null;
        if (given is not long seconds || seconds is <= 0 or > 20 * 86400)
            throw FailAt("LYR-PKG0002", file, ValueSpan(package, key),
                $"'{key}' is the positive number of seconds {what} may take, not {Describe(given)}");
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary><c>[build-dependencies]</c>: read as <c>[dependencies]</c> is; the name
    /// <c>build</c> is the script's own module and no package of its graph.</summary>
    private static IReadOnlyList<Dependency> ReadBuildDependencies(TomlTable document, string file)
    {
        var dependencies = ReadDependencies(document, "build-dependencies", file);
        if (dependencies.FirstOrDefault(d => d.Name == "build") is { } clash)
        {
            var span = document.TryGet("build-dependencies", out var found) && found is TomlTable bd
                ? KeySpan(bd, "build")
                : new TomlSpan(clash.Line, 1, clash.Line, 1);
            throw FailAt("LYR-PKG0002", file, span,
                "'build' is the build script's own module, and no package its script can import from");
        }
        return dependencies;
    }

    /// <summary><c>[trust] build-scripts = ["geo"]</c>: the packages whose build scripts
    /// may run, by name — pnpm 10's rule, against Cargo's and npm's running every one.</summary>
    private static List<string> ReadTrust(TomlTable document, string file)
    {
        var names = new List<string>();
        if (!document.TryGet("trust", out var found)) return names;
        if (found is not TomlTable trust)
            throw FailAt("LYR-PKG0002", file, KeySpan(document, "trust"), "[trust] is a table: [trust] build-scripts = [\"geo\"]");
        foreach (var key in trust.Keys)
            if (key != "build-scripts")
                throw FailAt("LYR-PKG0003", file, KeySpan(trust, key), $"[trust] has no key '{key}'");
        if (!trust.TryGet("build-scripts", out var given)) return names;
        if (given is not TomlArray list || list.Any(n => n is not string))
            throw FailAt("LYR-PKG0002", file, ValueSpan(trust, "build-scripts"), "build-scripts is an array of package names");
        for (var i = 0; i < list.Count; i++)
        {
            var name = (string)list[i];
            var itemSpan = list.ItemSpan(i) is { Line: > 0 } isp ? isp : ValueSpan(trust, "build-scripts");
            if (!NamePattern().IsMatch(name))
                throw FailAt("LYR-PKG0002", file, itemSpan, $"'{name}' is no package name");
            if (!names.Contains(name)) names.Add(name);
        }
        return names;
    }

    /// <summary><c>toolchain = "5.1"</c> or <c>">=5.1"</c>: the least toolchain that builds the
    /// package — or <c>"5.0.0-dev.20261119"</c>, the least development build, by its day. A pin the
    /// toolchain did not check would be a promise it did not keep.</summary>
    private static ToolchainPin? ReadToolchain(TomlTable package, string file)
    {
        if (!package.TryGet("toolchain", out var given)) return null;
        var at = ValueSpan(package, "toolchain");
        if (given is not string required || ToolchainPattern().Match(required) is not { Success: true } match)
            throw FailAt("LYR-PKG0002", file, at,
                $"toolchain {Describe(given)} is no toolchain requirement: \"5.1\" or \">=5.1\", the least toolchain that builds the package, or \"5.0.0-dev.20261119\", the least development build");
        var patch = match.Groups[3].Success ? long.Parse(match.Groups[3].Value) : 0;
        var dev = match.Groups[4].Success ? match.Groups[4].Value : null;
        return new ToolchainPin(new SemVer(long.Parse(match.Groups[1].Value), long.Parse(match.Groups[2].Value), patch, dev), at.Line);
    }

    /// <summary><c>[[bin]]</c>: each program a name and an entry — a module of the package, a
    /// <c>.lyr</c> file under <c>src/</c>. One name per program: the package's own,
    /// for <c>src/main.lyr</c>, included. An entry that says just that program again is taken
    /// once and adds none.</summary>
    private static List<Binary> ReadBinaries(TomlTable document, string file, string package, out bool mainWindow)
    {
        var binaries = new List<Binary>();
        mainWindow = false;
        if (!document.TryGet("bin", out var found)) return binaries;
        if (found is not TomlArray { OfTables: true } tables)
            throw FailAt("LYR-PKG0002", file, KeySpan(document, "bin"), "[[bin]] is an array of tables: [[bin]] name = \"tool\" entry = \"src/tool.lyr\"");
        var root = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(file))!;
        var source = System.IO.Path.Combine(root, "src");
        var main = System.IO.Path.Combine(source, "main.lyr");
        var restated = false;
        foreach (TomlTable table in tables)
        {
            foreach (var key in table.Keys)
                if (key is not ("name" or "entry" or "console"))
                    throw FailAt("LYR-PKG0003", file, KeySpan(table, key), $"[[bin]] has no key '{key}'");
            if (!table.TryGet("name", out var given) || given is not string name || !BinaryPattern().IsMatch(name))
                throw FailAt("LYR-PKG0002", file, table.Contains("name") ? ValueSpan(table, "name") : TableSpan(table),
                    "[[bin]] needs a name: a lowercase letter, then letters, digits, '_' and '-'");
            if (!table.TryGet("entry", out var at) || at is not string entry)
                throw FailAt("LYR-PKG0002", file, table.Contains("entry") ? ValueSpan(table, "entry") : TableSpan(table), $"[[bin]] '{name}' needs an entry: entry = \"src/{name}.lyr\"");
            var full = System.IO.Path.GetFullPath(entry, root);
            var relative = System.IO.Path.GetRelativePath(source, full);
            if (relative.StartsWith("..", StringComparison.Ordinal) || System.IO.Path.IsPathRooted(relative)
                || !full.EndsWith(".lyr", StringComparison.Ordinal))
                throw FailAt("LYR-PKG0002", file, ValueSpan(table, "entry"),
                    $"[[bin]] '{name}' enters at '{entry}', which is no module of the package: a .lyr file under src/");
            var window = false;
            if (table.TryGet("console", out var shown))
                window = shown is bool console ? !console
                    : throw FailAt("LYR-PKG0002", file, ValueSpan(table, "console"), $"'console' of [[bin]] '{name}' is true or false");
            // the package's own program written out: its name and its entry are the ones it has
            if (name == package && full == main && !restated && System.IO.File.Exists(main))
            {
                restated = true;
                mainWindow = window;
                continue;
            }
            if (binaries.Any(b => b.Name == name) || (name == package && System.IO.File.Exists(main)))
                throw FailAt("LYR-PKG0002", file, ValueSpan(table, "name"),
                    $"two programs are named '{name}'" + (name == package ? $" — src/main.lyr is '{package}'s" : ""));
            binaries.Add(new Binary(name, full, table.Line, window));
        }
        return binaries;
    }

    /// <summary><c>include</c> or <c>exclude</c>: patterns of the package's files.</summary>
    private static List<string>? Patterns(TomlTable package, string key, string file)
    {
        if (!package.TryGet(key, out var value)) return null;
        if (value is not TomlArray list || list.Any(p => p is not string))
            throw FailAt("LYR-PKG0002", file, ValueSpan(package, key), $"'{key}' is an array of patterns");
        var patterns = list.Cast<string>().ToList();
        for (var i = 0; i < patterns.Count; i++)
        {
            var pattern = patterns[i];
            if (!PackageContent.IsPattern(pattern))
                throw FailAt("LYR-PKG0002", file, list.ItemSpan(i) is { Line: > 0 } isp ? isp : ValueSpan(package, key),
                    $"'{pattern}' is no pattern of the package's files: relative to its root, '/' between directories, no '.' or '..'");
        }
        return patterns;
    }

    /// <summary>The keys of a dependency's table: where it is read from, and the revision of a
    /// repository — one of them.</summary>
    private static readonly string[] DependencyKeys = ["path", "git", "tag", "branch", "rev"];

    private static readonly string[] Revisions = ["tag", "branch", "rev"];

    /// <summary><c>name = { path = "…" }</c>, the path relative to the manifest's directory, or
    /// <c>name = { git = "…", tag | branch | rev = "…" }</c>. An override reads a directory.</summary>
    private static List<Dependency> ReadDependencies(TomlTable document, string section, string file)
    {
        var dependencies = new List<Dependency>();
        if (!document.TryGet(section, out var found)) return dependencies;
        if (found is not TomlTable table)
            throw FailAt("LYR-PKG0002", file, KeySpan(document, section), $"[{section}] is a table of packages");
        var root = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(file))!;
        foreach (var name in table.Keys)
        {
            table.TryGet(name, out var value);
            var keySpan = KeySpan(table, name);
            var valSpan = ValueSpan(table, name);
            var line = keySpan.Line;
            if (!NamePattern().IsMatch(name))
                throw FailAt("LYR-PKG0002", file, keySpan, $"'{name}' is no package name");
            if (value is string)
                throw FailAt("LYR-PKG0003", file, valSpan,
                    $"'{name}' asks a registry for a version, and there is none in 5.0 — give its directory or its repository: {name} = {{ path = \"…\" }}");
            if (value is not TomlTable spec)
                throw FailAt("LYR-PKG0002", file, valSpan, $"'{name}' is written {name} = {{ path = \"…\" }} or {name} = {{ git = \"…\" }}");
            foreach (var key in spec.Keys)
            {
                if (!DependencyKeys.Contains(key))
                    throw FailAt("LYR-PKG0003", file, KeySpan(spec, key), $"'{name}' has no key '{key}'");
                spec.TryGet(key, out var given);
                if (given is not string)
                    throw FailAt("LYR-PKG0002", file, ValueSpan(spec, key), $"'{key}' of '{name}' is a string, not {Describe(given)}");
            }
            var hasPath = spec.TryGet("path", out var path);
            var hasGit = spec.TryGet("git", out var url);
            var revisions = Revisions.Where(spec.Contains).ToList();
            if (hasPath && hasGit)
                throw FailAt("LYR-PKG0002", file, KeySpan(spec, "git"), $"'{name}' names a directory and a repository: one of them");
            if (hasPath)
            {
                if (revisions.Count > 0)
                    throw FailAt("LYR-PKG0002", file, KeySpan(spec, revisions[0]), $"'{revisions[0]}' of '{name}' names a revision of a repository, and '{name}' is a directory");
                dependencies.Add(new Dependency(name, System.IO.Path.GetFullPath((string)path, root), null, line));
                continue;
            }
            if (!hasGit)
                throw FailAt("LYR-PKG0002", file, valSpan, $"'{name}' needs a path or a git repository: {name} = {{ path = \"…\" }}");
            if (section == "override")
                throw FailAt("LYR-PKG0003", file, KeySpan(spec, "git"), $"an override reads a directory: {name} = {{ path = \"…\" }}");
            dependencies.Add(new Dependency(name, null, GitForm(name, (string)url, spec, revisions, file, line), line));
        }
        return dependencies;
    }

    /// <summary>The git form: a URL git reads, and at most one revision of the repository.</summary>
    internal static GitSource GitForm(string name, string url, TomlTable spec, List<string> revisions, string file, int line)
    {
        // the normal form first: a scheme in capitals is the scheme
        url = GitSource.Normalize(url);
        if (!GitUrlPattern().IsMatch(url))
            throw FailAt("LYR-PKG0002", file, ValueSpan(spec, "git"),
                $"'{url}' is no git repository: https://, http://, ssh://, git://, file:// or user@host:path");
        if (revisions.Count > 1)
            throw FailAt("LYR-PKG0002", file, KeySpan(spec, revisions[1]), $"'{name}' names a {revisions[0]} and a {revisions[1]}: one revision");
        if (revisions.Count == 0) return new GitSource(url, GitRefKind.Default, null);
        spec.TryGet(revisions[0], out var given);
        var revision = (string)given;
        var (kind, valid) = revisions[0] switch
        {
            "tag" => (GitRefKind.Tag, RefNamePattern().IsMatch(revision)),
            "branch" => (GitRefKind.Branch, RefNamePattern().IsMatch(revision)),
            _ => (GitRefKind.Rev, CommitPattern().IsMatch(revision)),
        };
        if (!valid)
            throw FailAt("LYR-PKG0002", file, ValueSpan(spec, revisions[0]), kind == GitRefKind.Rev
                ? $"'{revision}' is no commit: 7 to 64 hexadecimal digits"
                : $"'{revision}' is no {revisions[0]} name");
        return new GitSource(url, kind, revision);
    }

    private static string RequiredString(TomlTable table, string key, string file)
    {
        if (!table.TryGet(key, out var value))
            throw FailAt("LYR-PKG0002", file, TableSpan(table), $"[package] needs a '{key}'");
        if (value is not string text)
            throw FailAt("LYR-PKG0002", file, ValueSpan(table, key), $"'{key}' is a string, not {Describe(value)}");
        return text;
    }

    internal static TomlSpan KeySpan(TomlTable table, string key) =>
        table.TryGetKeySpan(key, out var span) ? span : TableSpan(table);

    internal static TomlSpan ValueSpan(TomlTable table, string key) =>
        table.TryGetValueSpan(key, out var span) ? span : KeySpan(table, key);

    internal static TomlSpan TableSpan(TomlTable table) =>
        table.Span != default ? table.Span : new TomlSpan(Math.Max(1, table.Line), 1, Math.Max(1, table.Line), 1);

    internal static ManifestException FailAt(string code, string file, TomlSpan span, string message, int exit = 1) =>
        new(code, file, Math.Max(1, span.Line), Math.Max(1, span.Column), message, exit, span.EndLine, span.EndColumn);

    private static string Describe(object value) => value switch
    {
        string s => $"\"{s}\"",
        long n => $"the number {n}",
        bool b => b ? "true" : "false",
        TomlArray => "an array",
        _ => "a table",
    };

    [GeneratedRegex("^[a-z][a-z0-9_]*$")]
    private static partial Regex NamePattern();

    /// <summary>Whether <paramref name="name"/> may name a package: the pattern, and not <c>std</c>.</summary>
    public static bool IsPackageName(string name) => NamePattern().IsMatch(name) && name != "std";

    [GeneratedRegex(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$")]
    private static partial Regex SemVerPattern();

    /// <summary>What git reads as a repository's address — a URL of its transports, or the scp
    /// form; never an option ('-…') or a transport that runs a command.</summary>
    [GeneratedRegex(@"^(?:(?:https?|ssh|git|file)://[^\s]+|[A-Za-z0-9._-]+@[A-Za-z0-9.-]+:[^\s]+)$")]
    private static partial Regex GitUrlPattern();

    /// <summary>A tag's or a branch's name as a manifest may write it: no option, no space, no
    /// revision syntax.</summary>
    [GeneratedRegex(@"^(?!.*\.\.)[A-Za-z0-9_][A-Za-z0-9._/+-]*$")]
    private static partial Regex RefNamePattern();

    [GeneratedRegex("^[0-9a-f]{7,64}$")]
    private static partial Regex CommitPattern();

    [GeneratedRegex("^[a-z][a-z0-9_-]*$")]
    private static partial Regex BinaryPattern();

    [GeneratedRegex(@"^(?:>=\s*)?(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})(?:\.(0|[1-9][0-9]{0,8})(?:-(dev\.[0-9]{8}))?)?$")]
    private static partial Regex ToolchainPattern();
}

/// <summary>A manifest the toolchain refuses: its code, file, line and column, and why —
/// exit 1; a package from git that cannot be reached is the environment's failure, exit 2.</summary>
public sealed class ManifestException(string code, string file, int line, int column, string message, int exit = 1, int endLine = 0, int endColumn = 0)
    : Exception(message)
{
    public string Code { get; } = code;
    public int Exit { get; } = exit;
    public string File { get; } = file;
    public int Line { get; } = line;
    public int Column { get; } = column;
    public int EndLine { get; } = endLine;
    public int EndColumn { get; } = endColumn;

    /// <summary>Whether the refusal is the moment's rather than the package's — git did not finish in
    /// time, or is not there: asking again may be answered otherwise, so a caller that remembers
    /// refusals must not remember this one.</summary>
    public bool Transient { get; init; }
}
