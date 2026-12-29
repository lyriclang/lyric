namespace Lyric.Resolver;

/// <summary>
/// The editions a package's manifest may name. The edition says how a package's own source is
/// read, never how another package's types behave: a program holds packages of several.
/// </summary>
public static class Editions
{
    public const string Five = "5";
    public const string FiveFour = "5.4";

    /// <summary>What a file outside every package is read in. The newest only once that edition is
    /// whole (ZS56): until then nobody is under its rules without saying so.</summary>
    public const string Default = Five;

    /// <summary>What the standard library of this toolchain is read in.</summary>
    public const string Std = Five;

    public static readonly IReadOnlyList<string> Known = [Five, FiveFour];
}
