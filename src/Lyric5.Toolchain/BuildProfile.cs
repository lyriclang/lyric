namespace Lyric5.Toolchain;

/// <summary>
/// A build profile: one of the four built in — <c>debug</c>,
/// <c>release</c>, and the sanitizers' <c>asan</c> and <c>tsan</c> — or one a manifest
/// names, which inherits from one. A profile is its fields over its base; the base decides what no
/// field does: the sanitizer, the frame pointers it needs, the C runtime's assertions.
/// </summary>
/// <param name="Name">What <c>--profile</c> names, and the directory under <c>out/</c>.</param>
/// <param name="Base">The built-in profile it comes from.</param>
/// <param name="Opt">The C optimization level, 0 to 3.</param>
/// <param name="DebugInfo">Debug information in the binary.</param>
/// <param name="Lto">Link-time optimization over the program and the runtime — ThinLTO; no
/// built-in profile asks for it (after the IR optimizer its gain was within the
/// noise, its cost a third more build time). <see cref="CBuild"/> keeps it off the link line and
/// off macOS.</param>
/// <param name="DenyWarnings">A warning fails the build.</param>
/// <param name="OverflowChecks">Integer overflow panics; off only where a profile says so
/// — then <c>+ - *</c> and negation wrap.</param>
/// <param name="FastMath">The program's floating point is no longer IEEE-exact.</param>
public sealed record BuildProfile(string Name, Profile Base, int Opt, bool DebugInfo, bool Lto,
    bool DenyWarnings, bool OverflowChecks, bool FastMath)
{
    /// <summary>The runtime's collector the build links: the own one unless the profile's
    /// field <c>gc</c> or <c>--gc</c> asks for Boehm.</summary>
    public Collector Gc { get; init; } = Collector.Immix;

    /// <summary>The own collector's check of the descriptors' maps: a word of a marked
    /// object that its map does not name and that points at an unmarked object ends the program
    /// with the type and the word. For the toolchain's tests; no profile field sets it.</summary>
    public bool GcVerify { get; init; }

    /// <summary>The runtime linkage mode: statically archived <c>liblyr.a</c> or dynamically linked <c>liblyric</c>.</summary>
    public RuntimeLinkage Runtime { get; init; } = RuntimeLinkage.Static;

    /// <summary><c>opt = "size"</c>: the C compiler optimizes for a small binary (<c>-Os</c>,
    /// as small as <c>-Oz</c> gives and faster where the two differ). <see cref="Opt"/> is 2 then,
    /// which is what the compiler's own optimizer goes by.</summary>
    public bool OptSize { get; init; }

    /// <summary>The level as the manifest writes it: <c>0</c> to <c>3</c> or <c>size</c>.</summary>
    public string OptName => OptSize ? "size" : Opt.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The C compiler's optimization flag.</summary>
    public string OptFlag => OptSize ? "-Os" : $"-O{Opt}";

    /// <summary>The field <c>stdOpt</c>: the level of the standard library's units where the manifest
    /// names one, as <see cref="Opt"/> and <see cref="OptSize"/> hold theirs.</summary>
    public int? StdOpt { get; init; }

    /// <inheritdoc cref="StdOpt"/>
    public bool StdOptSize { get; init; }

    /// <summary>What the standard library's units are compiled with. A profile that names no
    /// <c>stdOpt</c> gives std the program's level; one that comes from <c>debug</c> gives it 2 at
    /// least: maps, text and sorting run several times as fast, and the program's own code stays as
    /// it is written for a debugger. Checks stay as the profile has them.</summary>
    private (int Level, bool Size) Std =>
        StdOpt is { } named ? (named, StdOptSize)
        : Base == Profile.Debug && !OptSize ? (Math.Max(Opt, 2), false)
        : (Opt, OptSize);

    /// <summary><see cref="Std"/> as the manifest would write it.</summary>
    public string StdOptName => Std.Size ? "size" : Std.Level.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What std's units add behind the profile's flags.</summary>
    public IReadOnlyList<string> StdFlags => StdOptName == OptName ? [] : [Std.Size ? "-Os" : $"-O{Std.Level}"];

    /// <summary>The CPU the build may assume (<see cref="TargetCpus"/>): the program's C units, the
    /// packages' and the runtime's are compiled for it. The baseline unless named.</summary>
    public string TargetCpu { get; init; } = TargetCpus.Baseline;

    /// <summary>What a library's build adds to every unit, the runtime's among them: code a library
    /// may be loaded anywhere with, and for a shared library every symbol hidden but its API's
    /// (<c>lyric build --lib</c>). Empty for a program.</summary>
    public IReadOnlyList<string> Linkage { get; init; } = [];

    /// <summary>The names <c>--profile</c> knows without a manifest.</summary>
    public static readonly IReadOnlyList<string> BuiltIn = ["debug", "release", "asan", "tsan"];

    public static BuildProfile Of(Profile profile) => profile switch
    {
        Profile.Debug => new("debug", profile, 0, true, false, false, true, false),
        Profile.Release => new("release", profile, 2, true, false, false, true, false),
        Profile.Asan => new("asan", profile, 1, true, false, false, true, false),
        _ => new("tsan", profile, 1, true, false, false, true, false),
    };

    /// <summary>A built-in profile where a profile is asked for.</summary>
    public static implicit operator BuildProfile(Profile profile) => Of(profile);

    /// <summary>The built-in profile of that name, or <c>null</c>.</summary>
    public static BuildProfile? Named(string name) =>
        name switch
        {
            "debug" => Of(Profile.Debug),
            "release" => Of(Profile.Release),
            "asan" => Of(Profile.Asan),
            "tsan" => Of(Profile.Tsan),
            _ => null,
        };

    /// <summary>ASan and TSan runtimes ship with clang, not with zig cc.</summary>
    public bool RequiresClang => Base.RequiresClang();

    /// <summary>Optimization and debug flags every unit of the profile gets.</summary>
    public IReadOnlyList<string> Codegen
    {
        get
        {
            // Memory is read through another type than it was written with (Ptr.cast, a byte
            // buffer read as words): the language allows it, so the C compiler must not assume
            // otherwise.
            var flags = new List<string> { OptFlag, DebugInfo ? "-g" : "-g0" };
            flags.Add("-fno-strict-aliasing");
            // zig defines NDEBUG by itself from -O1 on, and the runtime's headers go by it: a throw would keep no
            // trace, 'unreachable' would trap and a coroutine's stack would be release's. Release alone has it.
            flags.Add(Base == Profile.Release ? "-DNDEBUG" : "-UNDEBUG");
            if (Base is Profile.Asan or Profile.Tsan) flags.Add("-fno-omit-frame-pointer");
            if (Lto) flags.Add("-flto=thin");
            if (Gc == Collector.Boehm) flags.Add("-DLYR_GC_BOEHM");
            if (GcVerify) flags.Add("-DLYR_GC_VERIFY");
            if (Runtime == RuntimeLinkage.Shared && !Linkage.Contains("-DLYR_BUILDING_RUNTIME_SHARED"))
                flags.Add("-DLYR_USING_RUNTIME_SHARED");
            flags.AddRange(Linkage);
            return flags;
        }
    }

    /// <summary>The sanitizer's instrumentation, the base's.</summary>
    public IReadOnlyList<string> Instrumentation => Base.Instrumentation();

    /// <summary>What the program's own units add: fast-math is the program's, never the runtime's,
    /// whose formatting of a float stays exact.</summary>
    public IReadOnlyList<string> ProgramFlags => FastMath ? ["-ffast-math", "-ffp-contract=fast"] : [];
}

/// <summary>Whether compiled Lyric code links the runtime statically or dynamically.</summary>
public enum RuntimeLinkage { Static, Shared }
