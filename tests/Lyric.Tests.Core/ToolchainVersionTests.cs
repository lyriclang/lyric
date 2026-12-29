using System.Reflection;
using Lyric.Core;

namespace Lyric.Tests.Core;

/// <summary>
/// The toolchain version stands at two places: as a C# constant in <see cref="ToolchainVersion.Value"/>,
/// where <c>lyric --version</c> reads it, and as <c>&lt;Version&gt;</c> in
/// <c>Directory.Build.props</c>, where the file properties of the binaries need it.
///
/// <para>One of the two has to be the source, and MSBuild cannot read a C# constant. Rather than
/// arguing the duplication away, it is guarded: when the numbers drift apart this test fails rather than
/// the user, to whom <c>lyric --version</c> says something other than the file properties of the exe.
/// </para>
///
/// <para>Exactly this fault happened once already, one level deeper: the Start section was indexed
/// differently by the writer than by the reader, and 1300 tests did not notice, because both readings
/// coincided by accident in the test programs.</para>
/// </summary>
public class ToolchainVersionTests
{
    [Fact]
    public void The_csharp_constant_matches_the_version_msbuild_stamped_into_the_assembly()
    {
        var stamped = typeof(ToolchainVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        Assert.NotNull(stamped);

        // The SDK appends '+<commit-sha>' in source-link builds. What matters is the part before it: the
        // number a human typed.
        var version = stamped!.Split('+')[0];

        Assert.Equal(ToolchainVersion.Value, version);
    }

    /// <summary>
    /// The numbers a development build carries (<c>DevVersion</c> in <c>Directory.Build.props</c>, read
    /// by dev.yml) are the next release's. After a release raises <c>Version</c> they have to be raised
    /// past it, or a dev build would sort below the release and a package pinned to the release would
    /// take it for too old.
    /// </summary>
    [Fact]
    public void The_numbers_of_a_development_build_are_larger_than_the_release_version()
    {
        var props = File.ReadAllText(Path.Combine(RepoRoot(), "Directory.Build.props"));
        var dev = System.Text.RegularExpressions.Regex.Match(props, @"<DevVersion>(\d+)\.(\d+)\.(\d+)</DevVersion>");
        Assert.True(dev.Success, "Directory.Build.props has no DevVersion");
        var released = System.Version.Parse(ToolchainVersion.Value);
        var next = new System.Version(int.Parse(dev.Groups[1].Value), int.Parse(dev.Groups[2].Value), int.Parse(dev.Groups[3].Value));
        Assert.True(next > released, $"DevVersion {next} is not larger than the release {released}: raise it with the release");
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

}
