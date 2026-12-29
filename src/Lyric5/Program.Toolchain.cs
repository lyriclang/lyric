using Lyric5.Build;

namespace Lyric5;

public static partial class Program
{
    // --- toolchain -----------------------------------------------------------------------------

    /// <summary>
    /// <c>lyric toolchain install|list|default|remove|update</c>: the toolchains installed side by
    /// side under <see cref="ToolchainHome"/>, fetched and checked by <see cref="ToolchainFetch"/>.
    /// Each refusal is the environment's, exit 2.
    /// </summary>
    private static int Toolchain(string[] args)
    {
        if (Verbs.Read(Verbs.Find("toolchain")!, args, Unknown, out var unread) is not { } parsed) return unread;
        if (parsed.Rest is not null) return Unknown("unknown option '--' for 'toolchain'");
        var words = parsed.Words;
        var available = parsed.Flags.Contains("--available");
        if (words.Count == 0) return Unknown("'toolchain' takes an action: install, list, default, remove or update");
        if (parsed.Flags.Contains("--force") && words[0] != "remove") return Unknown("'--force' goes with 'toolchain remove'");
        if (available && words[0] != "list") return Unknown("'--available' goes with 'toolchain list'");
        var home = ToolchainHome.ForUser();
        try
        {
            home.SweepRemoved();
            return (words[0], words.Count) switch
            {
                ("install", 2) when words[1] == "zig" => ToolchainInstallZig(home),
                ("install", 2) when words[1] == "lldb" => ToolchainInstallLldb(home),
                ("remove", 2) when words[1] == "lldb" => Unknown("'toolchain remove lldb' takes the lldb version to remove: 'lyric toolchain list' says which are installed"),
                ("remove", 3) when words[1] == "lldb" => ToolchainRemoveLldb(home, words[2], parsed.Flags.Contains("--force")),
                ("install", 2) => ToolchainInstall(home, words[1]),
                ("list", 1) => available ? ToolchainAvailable(home) : ToolchainList(home),
                ("default", 1) => ToolchainDefault(home, null),
                ("default", 2) => ToolchainDefault(home, words[1]),
                ("remove", 2) => ToolchainRemove(home, words[1], parsed.Flags.Contains("--force")),
                ("update", 1) => ToolchainUpdate(home),
                ("install" or "remove", _) => Unknown($"'toolchain {words[0]}' takes one version"),
                ("default", _) => Unknown("'toolchain default' takes one version, or none to say the default"),
                ("list" or "update", _) => Unknown($"'toolchain {words[0]}' takes no version"),
                _ => Unknown(Suggest.Closest(words[0], ["install", "list", "default", "remove", "update"]) is { } near
                    ? $"no action '{words[0]}' for 'toolchain'; did you mean '{near}'?"
                    : $"no action '{words[0]}' for 'toolchain': install, list, default, remove or update"),
            };
        }
        catch (ToolchainException refused)
        {
            Say.Error(Console.Error, refused.Code, refused.Message, refused.Help);
            return 2;
        }
    }

    private static ToolchainFetch Fetcher() =>
        ToolchainFetch.ForUser(DisplayVersion(), Console.IsErrorRedirected ? null : Console.Error, warning => Console.Error.WriteLine($"warning: {warning}"));

    private static int ToolchainInstall(ToolchainHome home, string asked)
    {
        var fetch = Fetcher();
        var (release, channel) = fetch.Release(asked);
        if (!fetch.Install(home, release, channel))
        {
            Console.Out.WriteLine($"lyric {release.Version} is installed already");
            return 0;
        }
        Console.Out.WriteLine($"installed lyric {release.Version} in {home.DirectoryOf(release.Version)}");
        if (home.Default() is null) MakeDefault(home, release.Version);
        return 0;
    }

    /// <summary>The zig this toolchain pins, under the home, where the search for a C compiler
    /// takes it before the PATH.</summary>
    private static int ToolchainInstallZig(ToolchainHome home)
    {
        var version = Lyric5.Toolchain.LyricHome.ZigVersion;
        if (!ZigFetch.ForUser(DisplayVersion(), Console.IsErrorRedirected ? null : Console.Error).Install(home, version))
        {
            Console.Out.WriteLine($"zig {version} is installed already");
            return 0;
        }
        Console.Out.WriteLine($"installed zig {version} in {home.ZigDirectoryOf(version)}");
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LYRIC_CC")))
            Console.Out.WriteLine("  = note: LYRIC_CC is set, and names the C compiler over it");
        return 0;
    }

    /// <summary>The lldb this toolchain pins, under the home, where <c>lyric dap</c> takes it on Windows. Elsewhere
    /// the system's lldb is the debugger and nothing is fetched.</summary>
    private static int ToolchainInstallLldb(ToolchainHome home)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Out.WriteLine("on this system lyric dap uses the lldb the system has (lldb-dap on the PATH, or LYRIC_LLDB_DAP); nothing to install");
            return 0;
        }
        var version = Lyric5.Toolchain.LldbPin.Current.Version;
        var fetch = LldbFetch.ForUser(DisplayVersion(), Console.IsErrorRedirected ? null : Console.Error);
        if (home.IsLldbInstalled(version))
        {
            Console.Out.WriteLine($"lldb {version} is installed already");
            return 0;
        }
        Console.Out.WriteLine(fetch.Plan);
        if (!fetch.Install(home))
        {
            Console.Out.WriteLine($"lldb {version} is installed already");
            return 0;
        }
        Console.Out.WriteLine($"installed lldb {version} in {Lyric5.Toolchain.LyricHome.LldbDirectory(home.Root, version)}");
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LYRIC_LLDB_DAP")))
            Console.Out.WriteLine("  = note: LYRIC_LLDB_DAP is set, and names the lldb-dap over it");
        return 0;
    }

    /// <summary>An installed lldb removed: refused for the one this toolchain pins unless forced, as a toolchain in use is.</summary>
    private static int ToolchainRemoveLldb(ToolchainHome home, string version, bool force)
    {
        var dir = Lyric5.Toolchain.LyricHome.LldbDirectory(home.Root, version);
        if (version.Contains('/') || version.Contains('\\') || version.StartsWith('.') || !Directory.Exists(dir))
            throw new ToolchainException("LYR-CLI0025", $"lldb {version} is not installed");
        if (version == Lyric5.Toolchain.LldbPin.Current.Version && !force)
            throw new ToolchainException("LYR-CLI0025", $"lldb {version} is the one this toolchain ({DisplayVersion()}) debugs with", "--force removes it anyway; lyric toolchain install lldb installs it again");
        Directory.Delete(dir, recursive: true);
        Console.Out.WriteLine($"removed lldb {version}");
        return 0;
    }

    /// <summary>The default set and said, with the advice to put <c>bin</c> on the PATH where it
    /// is not.</summary>
    private static void MakeDefault(ToolchainHome home, string version)
    {
        home.SetDefault(version);
        Console.Out.WriteLine($"lyric {version} is the default");
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!path.Any(entry => string.Equals(Path.TrimEndingDirectorySeparator(entry), home.Bin, comparison)))
            Console.Out.WriteLine($"  = help: {home.Bin} on the PATH runs it as {ToolchainHome.BinaryName}");
    }

    private static int ToolchainList(ToolchainHome home)
    {
        var installed = home.Installed();
        if (installed.Count == 0) Console.Out.WriteLine($"no toolchain is installed in {home.Toolchains}");
        var chosen = home.Default();
        foreach (var version in installed) Console.Out.WriteLine(version == chosen ? $"{version} (default)" : version);
        var zig = Lyric5.Toolchain.LyricHome.ZigVersion;
        if (home.IsZigInstalled(zig)) Console.Out.WriteLine($"zig {zig} (the C compiler)");
        var lldbRoot = Path.Combine(home.Root, "lldb");
        if (Directory.Exists(lldbRoot))
            foreach (var dir in Directory.EnumerateDirectories(lldbRoot).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal))
                if (home.IsLldbInstalled(dir))
                    Console.Out.WriteLine(dir == Lyric5.Toolchain.LldbPin.Current.Version ? $"lldb {dir} (the debugger of this toolchain)" : $"lldb {dir}");
        return 0;
    }

    /// <summary>The versions both channels offer, the newest first; a channel that cannot be
    /// fetched is said and skipped, unless neither can.</summary>
    private static int ToolchainAvailable(ToolchainHome home)
    {
        var fetch = Fetcher();
        var installed = home.Installed().ToHashSet(StringComparer.Ordinal);
        ToolchainException? missed = null;
        var any = false;
        foreach (var channel in new[] { ChannelIndex.Stable, ChannelIndex.Dev })
        {
            ChannelIndex index;
            try { index = fetch.Index(channel); }
            catch (ToolchainException unreachable) when (unreachable.Code == "LYR-CLI0023")
            {
                missed = unreachable;
                Console.Error.WriteLine($"the channel '{channel}': {unreachable.Message}");
                continue;
            }
            any = true;
            foreach (var release in index.Releases.OrderByDescending(r => r.Number))
                Console.Out.WriteLine($"{release.Version,-34} {channel,-6} {release.Date}{(installed.Contains(release.Version) ? "  installed" : "")}");
        }
        if (!any && missed is not null) throw missed;
        return 0;
    }

    private static int ToolchainDefault(ToolchainHome home, string? asked)
    {
        if (asked is null)
        {
            Console.Out.WriteLine(home.Default() is { } chosen ? chosen : $"no default: {home.Config} names none");
            return 0;
        }
        MakeDefault(home, Installed(home, asked));
        return 0;
    }

    private static int ToolchainRemove(ToolchainHome home, string asked, bool force)
    {
        var version = Installed(home, asked);
        var left = home.Remove(version, ToolchainHome.Running(AppContext.BaseDirectory), force);
        Console.Out.WriteLine($"removed lyric {version}");
        if (left is not null)
            Console.Out.WriteLine($"  = note: a process still holds files of it; {left} is deleted by the next toolchain command");
        return 0;
    }

    /// <summary>The newest of the default's channel installed beside it and made the default; the
    /// old one stays until it is removed.</summary>
    private static int ToolchainUpdate(ToolchainHome home)
    {
        var current = home.Default()
                      ?? throw new ToolchainException("LYR-CLI0025", "there is no default to update", "lyric toolchain install stable — or dev — installs one");
        var channel = ToolchainHome.ChannelOf(current);
        var fetch = Fetcher();
        var index = fetch.Index(channel);
        var triple = Lyric5.Toolchain.Target.Host.Triple;
        // the archives of a system may follow those of the others: what is newer and has none for this one is not to be installed
        var (newest, waiting) = index.For(triple);
        if (newest is null || !SemVer.IsNewer(newest.Version, current))
        {
            if (waiting is not null && SemVer.IsNewer(waiting.Version, current))
                Console.Out.WriteLine($"lyric {current} is the newest of the channel '{channel}' for {triple}: {waiting.Version} has no archive for it yet");
            else
                Console.Out.WriteLine($"lyric {current} is the newest of the channel '{channel}'");
            return 0;
        }
        if (waiting is not null)
            Console.Error.WriteLine($"warning: lyric {waiting.Version} has no archive for {triple} yet; the newest that has one is {newest.Version}");
        if (fetch.Install(home, newest, channel))
            Console.Out.WriteLine($"installed lyric {newest.Version} in {home.DirectoryOf(newest.Version)}");
        MakeDefault(home, newest.Version);
        Console.Out.WriteLine($"  = note: lyric {current} stays until 'lyric toolchain remove {current}'");
        return 0;
    }

    /// <summary>The installed version <paramref name="asked"/> names.</summary>
    private static string Installed(ToolchainHome home, string asked) =>
        home.Resolve(asked) ?? throw new ToolchainException("LYR-CLI0025", $"lyric {asked} is not installed in {home.Toolchains}",
            $"lyric toolchain install {asked}");
}
