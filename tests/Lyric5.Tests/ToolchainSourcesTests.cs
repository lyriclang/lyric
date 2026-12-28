using System.Net;
using System.Net.Sockets;
using System.Text;
using Lyric5.Build;
using Lyric5.Toolchain;
using static Lyric5.Tests.ToolchainFixture;

namespace Lyric5.Tests;

/// <summary>
/// What an install does with more than one source and more than one key: a source that cannot be
/// reached, or that serves something refused, is followed by the next one and said; only what holds
/// is accepted, wherever it came from; an index older than one this machine has seen is refused; and
/// the keys in the binary are the ones in <c>tooling/release-keys</c>.
/// </summary>
[Collection(nameof(LoopbackMirror))]
public class ToolchainSourcesTests
{
    private const string Newest = "9.0.0-dev.20261102+bbbbbbb";

    private static string Fixture(string name) => Path.Combine(Fixtures, name);

    private static byte[] Forged()
    {
        var forged = File.ReadAllBytes(Path.Combine(Mirror, "dev.json"));
        forged[forged.Length / 2] ^= 1;
        return forged;
    }

    /// <summary>A fetch over mirrors in order, with the fixtures' key; what it warns of lands in <paramref name="warnings"/>.</summary>
    internal static ToolchainFetch Fetch(List<string> warnings, string? seen, params string[] addresses) =>
        new([.. addresses.Select(ToolchainSource.OfMirror)], _ => [MinisignKey.Parse(KeyLine("key.pub"))], "lyric/test", null, warnings.Add, seen);

    private static string ArchivePath(string version)
    {
        var rid = Target.Host.Triple switch
        {
            "x86_64-linux-gnu" => "linux-x64",
            "aarch64-linux-gnu" => "linux-arm64",
            "x86_64-windows-gnu" => "win-x64",
            "aarch64-macos" => "osx-arm64",
            _ => "osx-x64",
        };
        return $"/{ToolchainHome.ChannelOf(version)}/lyric-{ToolchainHome.WithoutBuild(version)}-{rid}.{(OperatingSystem.IsWindows() ? "zip" : "tar.gz")}";
    }

    [Fact]
    public void A_mirror_that_cannot_be_reached_is_followed_by_the_next_source_in_silence()
    {
        using var second = new MirrorServer();
        var warnings = new List<string>();
        var index = Fetch(warnings, null, MirrorServer.Unreachable(), second.Address).Index(ChannelIndex.Dev);
        Assert.Equal(Newest, index.Newest!.Version);
        Assert.Empty(warnings);
    }

    /// <summary>A listener that never accepts, its queue full: where the system drops the next
    /// handshake, a connection to it neither comes nor fails, and the connect timeout has to end it
    /// — a connect that blocks the thread too.</summary>
    [Fact]
    public void A_mirror_whose_connection_never_comes_is_given_up_for_the_next_source()
    {
        using var second = new MirrorServer();
        var hole = new TcpListener(IPAddress.Loopback, 0);
        hole.Start(1);
        var end = (IPEndPoint)hole.LocalEndpoint;
        var queued = Enumerable.Range(0, 4).Select(_ => new Socket(SocketType.Stream, ProtocolType.Tcp)).ToList();
        try
        {
            foreach (var socket in queued)
                _ = socket.ConnectAsync(end).ContinueWith(_ => { }, TaskScheduler.Default);
            Thread.Sleep(300);
            var warnings = new List<string>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var index = Fetch(warnings, null, $"http://127.0.0.1:{end.Port}", second.Address).Index(ChannelIndex.Dev);
            clock.Stop();
            Assert.Equal(Newest, index.Newest!.Version);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"the index took {clock.Elapsed}");
        }
        finally
        {
            foreach (var socket in queued)
                socket.Dispose();
            hole.Stop();
        }
    }

    [Fact]
    public void A_mirror_that_serves_a_forged_index_is_said_and_the_next_source_asked()
    {
        using var first = new MirrorServer();
        using var second = new MirrorServer();
        first.Served["/dev.json"] = Forged();
        var warnings = new List<string>();
        var index = Fetch(warnings, null, first.Address, second.Address).Index(ChannelIndex.Dev);
        Assert.Equal(Newest, index.Newest!.Version);
        var warning = Assert.Single(warnings);
        Assert.Contains($"the index of the channel 'dev' from {first.Address} is refused", warning);
    }

    [Fact]
    public void A_connection_that_sends_nothing_does_not_hold_the_mirrors_answers()
    {
        using var server = new MirrorServer();
        using var silent = new TcpClient();
        silent.Connect(IPAddress.Loopback, server.Port);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var index = Fetch([], null, server.Address).Index(ChannelIndex.Dev);
        clock.Stop();
        Assert.Equal(Newest, index.Newest!.Version);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"the index took {clock.Elapsed}");
    }

    [Fact]
    public void A_forged_index_at_every_source_installs_nothing()
    {
        using var first = new MirrorServer();
        using var second = new MirrorServer();
        first.Served["/dev.json"] = Forged();
        second.Served["/dev.json"] = Forged();
        var refused = Assert.Throws<ToolchainException>(() => Fetch([], null, first.Address, second.Address).Index(ChannelIndex.Dev));
        Assert.Equal("LYR-CLI0024", refused.Code);
        Assert.Contains(first.Address, refused.Message);
        Assert.Contains(second.Address, refused.Message);
    }

    [Fact]
    public void A_refusal_outweighs_a_source_that_cannot_be_reached()
    {
        using var first = new MirrorServer();
        first.Served["/dev.json"] = Forged();
        var refused = Assert.Throws<ToolchainException>(() => Fetch([], null, first.Address, MirrorServer.Unreachable()).Index(ChannelIndex.Dev));
        Assert.Equal("LYR-CLI0024", refused.Code);
    }

    [Fact]
    public void A_publish_between_the_two_requests_is_healed_by_fetching_the_pair_again()
    {
        using var server = new MirrorServer();
        // the index from before the publish, once; the signature and every later request from after it
        server.Once["/dev.json"] = Forged();
        var warnings = new List<string>();
        var index = Fetch(warnings, null, server.Address).Index(ChannelIndex.Dev);
        Assert.Equal(Newest, index.Newest!.Version);
        Assert.Empty(warnings);
        Assert.Equal(2, server.Asked.Count(path => path == "/dev.json"));
    }

    [Fact]
    public void An_archive_a_mirror_lacks_or_has_broken_comes_from_the_next_source()
    {
        using var first = new MirrorServer();
        using var second = new MirrorServer();
        var archive = ArchivePath(Newest);

        void Installs(params string[] expected)
        {
            var home = new ToolchainHome(TestDirectories.Fresh("lyric5-home-"));
            var warnings = new List<string>();
            var fetch = Fetch(warnings, null, first.Address, second.Address);
            var (release, channel) = fetch.Release(ChannelIndex.Dev);
            Assert.True(fetch.Install(home, release, channel));
            Assert.Equal(new[] { Newest }, home.Installed());
            var warning = Assert.Single(warnings);
            foreach (var part in expected) Assert.Contains(part, warning);
        }

        first.Missing.Add(archive);
        Installs($"{first.Address}{archive}: 404");
        first.Missing.Clear();

        var bytes = File.ReadAllBytes(Path.Combine(Mirror, archive.TrimStart('/')));
        var broken = bytes.ToArray();
        broken[broken.Length / 2] ^= 1;
        first.Served[archive] = broken;
        Installs("has the SHA-256");
    }

    [Fact]
    public void An_archive_broken_at_every_source_says_so_rather_than_that_one_was_missing()
    {
        using var first = new MirrorServer();
        using var second = new MirrorServer();
        var archive = ArchivePath(Newest);
        first.Missing.Add(archive);
        var broken = File.ReadAllBytes(Path.Combine(Mirror, archive.TrimStart('/')));
        broken[broken.Length / 2] ^= 1;
        second.Served[archive] = broken;

        var home = new ToolchainHome(TestDirectories.Fresh("lyric5-home-"));
        var fetch = Fetch([], null, first.Address, second.Address);
        var (release, channel) = fetch.Release(ChannelIndex.Dev);
        var refused = Assert.Throws<ToolchainException>(() => fetch.Install(home, release, channel));
        Assert.Equal("LYR-CLI0024", refused.Code);
        Assert.Empty(home.Installed());
    }

    [Fact]
    public void A_download_that_stops_sending_counts_as_a_source_that_is_gone()
    {
        using var second = new MirrorServer();
        var archive = ArchivePath(Newest);
        // the index is served as usual; the archive's first bytes come, then nothing more
        using var stalling = new TcpListener(IPAddress.Loopback, 0);
        stalling.Start();
        var port = ((IPEndPoint)stalling.LocalEndpoint).Port;
        using var hold = new ManualResetEventSlim();
        var serving = new Thread(() =>
        {
            try
            {
                using var client = stalling.AcceptTcpClient();
                var stream = client.GetStream();
                var buffer = new byte[4096];
                _ = stream.Read(buffer);
                stream.Write(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100000\r\nConnection: close\r\n\r\nabc"));
                hold.Wait(TimeSpan.FromSeconds(120));
            }
            catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException) { }
        }) { IsBackground = true };
        serving.Start();

        var home = new ToolchainHome(TestDirectories.Fresh("lyric5-home-"));
        var warnings = new List<string>();
        IReadOnlyList<ToolchainSource> sources =
        [
            new("stalling", channel => second.Address + "/" + ChannelIndex.FileName(channel), (_, _, _) => $"http://127.0.0.1:{port}{archive}"),
            ToolchainSource.OfMirror(second.Address),
        ];
        // the limit holds for the index too: a fixture mirror under a full suite can take longer than
        // a blink to answer, and an index that misses it lets the archive come from the mirror instead
        var fetch = new ToolchainFetch(sources, _ => [MinisignKey.Parse(KeyLine("key.pub"))], "lyric/test", null, warnings.Add, null, TimeSpan.FromSeconds(3));
        var (release, channel) = fetch.Release(ChannelIndex.Dev);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(fetch.Install(home, release, channel));
        clock.Stop();
        hold.Set();
        Assert.Equal(new[] { Newest }, home.Installed());
        Assert.Contains($"http://127.0.0.1:{port}{archive}: nothing came for 3 s", Assert.Single(warnings));
        // given up on by the stall's limit, not by the server closing in the end
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"it took {clock.Elapsed}");
    }

    [Fact]
    public void An_index_older_than_the_one_seen_here_is_refused_and_the_next_source_asked()
    {
        using var mirror = new MirrorServer();
        var seen = TestDirectories.Fresh("lyric5-seen-");
        var key = MinisignKey.Parse(KeyLine("key.pub"));

        Assert.Equal(1000, Fetch([], seen, mirror.Address).Index(ChannelIndex.Dev).Sequence);
        Assert.Equal("1000", File.ReadAllText(Path.Combine(seen, $"dev-{key.IdText}")).Trim());

        using var rolledBack = new MirrorServer();
        rolledBack.Served["/dev.json"] = File.ReadAllBytes(Fixture("older-dev.json"));
        rolledBack.Served["/dev.json.minisig"] = File.ReadAllBytes(Fixture("older-dev.json.minisig"));

        var alone = Assert.Throws<ToolchainException>(() => Fetch([], seen, rolledBack.Address).Index(ChannelIndex.Dev));
        Assert.Equal("LYR-CLI0024", alone.Code);
        Assert.Contains("it is number 999, and this machine has seen number 1000", alone.Message);

        var warnings = new List<string>();
        Assert.Equal(1000, Fetch(warnings, seen, rolledBack.Address, mirror.Address).Index(ChannelIndex.Dev).Sequence);
        Assert.Contains("it is number 999", Assert.Single(warnings));

        // the control: the same older index on a machine that has seen no newer one
        Assert.Equal(999, Fetch([], TestDirectories.Fresh("lyric5-seen-"), rolledBack.Address).Index(ChannelIndex.Dev).Sequence);
        // and the same number again is no rollback
        Assert.Equal(1000, Fetch([], seen, mirror.Address).Index(ChannelIndex.Dev).Sequence);
    }

    [Fact]
    public void The_numbers_of_one_signer_say_nothing_about_another_s()
    {
        using var rolledBack = new MirrorServer();
        rolledBack.Served["/dev.json"] = File.ReadAllBytes(Fixture("older-dev.json"));
        rolledBack.Served["/dev.json.minisig"] = File.ReadAllBytes(Fixture("older-dev.json.minisig"));
        var seen = TestDirectories.Fresh("lyric5-seen-");
        File.WriteAllText(Path.Combine(seen, "dev-0000000000000000"), "5000\n");
        Assert.Equal(999, Fetch([], seen, rolledBack.Address).Index(ChannelIndex.Dev).Sequence);
    }

    [Fact]
    public void Each_channel_accepts_its_own_key_and_the_reserve_and_not_the_other_channel_s()
    {
        string Ids(string channel) => string.Join(" ", ToolchainFetch.KeysOf(channel).Select(k => k.IdText));
        Assert.Equal("88FC8745E9E5D10C 4AD2F77EA29B9DA1", Ids(ChannelIndex.Dev));
        Assert.Equal("2CE7B166C1F1B873 4AD2F77EA29B9DA1", Ids(ChannelIndex.Stable));
    }

    [Theory]
    [InlineData("dev.pub", ToolchainFetch.DevKey)]
    [InlineData("stable.pub", ToolchainFetch.StableKey)]
    [InlineData("reserve.pub", ToolchainFetch.ReserveKey)]
    public void The_keys_in_the_binary_are_the_ones_in_the_repository(string file, string line)
    {
        var path = Path.Combine(RuntimeLayout.FindRoot(AppContext.BaseDirectory), "tooling", "release-keys", file);
        Assert.Equal(line, File.ReadAllText(path).Split('\n')[1].Trim());
    }

    [Fact]
    public void An_index_signed_by_any_of_the_keys_is_read_and_says_which()
    {
        var json = File.ReadAllBytes(Path.Combine(Mirror, "dev.json"));
        var signature = File.ReadAllText(Path.Combine(Mirror, "dev.json.minisig"));
        var key = MinisignKey.Parse(KeyLine("key.pub"));
        var other = MinisignKey.Parse(KeyLine("other.pub"));
        Assert.Equal(key.IdText, ChannelIndex.Read(json, signature, [other, key], ChannelIndex.Dev).SignedBy);
        Assert.Equal(key.IdText, ChannelIndex.Read(json, signature, [key, other], ChannelIndex.Dev).SignedBy);
        Assert.Throws<SignatureException>(() => ChannelIndex.Read(json, signature, [other], ChannelIndex.Dev));

        var forged = Forged();
        var refused = Assert.Throws<SignatureException>(() => ChannelIndex.Read(forged, signature, [other, key], ChannelIndex.Dev));
        Assert.Equal("the signature does not match the file", refused.Message);
    }

    private static string Archives(params string[] names)
    {
        var directory = TestDirectories.Fresh("lyric5-archives-");
        foreach (var name in names) File.WriteAllText(Path.Combine(directory, name), name);
        return directory;
    }

    [Fact]
    public void A_version_without_the_archive_of_a_system_is_an_index_that_system_reads_and_takes_the_newest_that_has_one()
    {
        var all = Archives("lyric-5.0.0-dev.3-abc-linux-x64.tar.gz", "lyric-5.0.0-dev.3-abc-win-x64.zip", "lyric-5.0.0-dev.3-abc-osx-arm64.tar.gz", "lyric-5.0.0-dev.3-abc-osx-x64.tar.gz");
        var withoutMac = Archives("lyric-5.0.0-dev.4-abc-linux-x64.tar.gz", "lyric-5.0.0-dev.4-abc-win-x64.zip", "lyric-5.0.0-dev.4-abc-linux-arm64.tar.gz");
        var first = ChannelIndex.Next(null, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(all, "5.0.0-dev.20261105+aaaaaaa", "2026-11-05"), 10, keep: 10);
        // the newest was made for two systems and the Mac's archive has not followed: what is written is read as any index is
        var read = ChannelIndex.Parse(ChannelIndex.Next(first, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(withoutMac, "5.0.0-dev.20261106+bbbbbbb", "2026-11-06"), 20, keep: 10).ToJson());
        Assert.Equal("5.0.0-dev.20261106+bbbbbbb", read.Newest!.Version);

        var (usable, waiting) = read.For("aarch64-macos");
        Assert.Equal("5.0.0-dev.20261105+aaaaaaa", usable!.Version);
        Assert.Equal("5.0.0-dev.20261106+bbbbbbb", waiting!.Version);
        // the other systems take the newest, and wait for nothing
        var (linux, linuxWaiting) = read.For("x86_64-linux-gnu");
        Assert.Equal("5.0.0-dev.20261106+bbbbbbb", linux!.Version);
        Assert.Null(linuxWaiting);
        // a system no version has an archive for has none to take, and the newest is what it waits for
        var (none, noneWaiting) = read.For("riscv64-linux-gnu");
        Assert.Null(none);
        Assert.Equal("5.0.0-dev.20261106+bbbbbbb", noneWaiting!.Version);
    }

    [Fact]
    public void The_newest_version_with_an_archive_for_each_system_stays_however_many_come_after_it()
    {
        var all = Archives("lyric-5.0.0-dev.3-abc-linux-x64.tar.gz", "lyric-5.0.0-dev.3-abc-osx-arm64.tar.gz");
        var linuxOnly = Archives("lyric-5.0.0-dev.4-abc-linux-x64.tar.gz");
        var index = ChannelIndex.Next(null, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(all, "5.0.0-dev.20261101+aaaaaaa", "2026-11-01"), 1, keep: 2);
        foreach (var (build, number) in new[] { ("bbbbbbb", 2L), ("ccccccc", 3L), ("ddddddd", 4L) })
            index = ChannelIndex.Next(index, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(linuxOnly, $"5.0.0-dev.2026110{number}+{build}", $"2026-11-0{number}"), number, keep: 2);
        // two kept by number, and the first, the last that has the Mac's archive
        Assert.Equal(["5.0.0-dev.20261104+ddddddd", "5.0.0-dev.20261103+ccccccc", "5.0.0-dev.20261101+aaaaaaa"], index.Releases.Select(r => r.Version));
        Assert.Equal("5.0.0-dev.20261101+aaaaaaa", index.NewestFor("aarch64-macos")!.Version);
    }

    [Fact]
    public void The_versions_kept_for_their_systems_are_ordered_by_number_whatever_the_order_of_the_systems()
    {
        var arm = Archives("lyric-5.0.0-dev.1-abc-linux-x64.tar.gz", "lyric-5.0.0-dev.1-abc-osx-arm64.tar.gz");
        var intel = Archives("lyric-5.0.0-dev.2-abc-linux-x64.tar.gz", "lyric-5.0.0-dev.2-abc-osx-x64.tar.gz");
        var linuxOnly = Archives("lyric-5.0.0-dev.3-abc-linux-x64.tar.gz");
        var index = ChannelIndex.Next(null, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(arm, "5.0.0-dev.20261101+aaaaaaa", "2026-11-01"), 1, keep: 1);
        index = ChannelIndex.Next(index, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(intel, "5.0.0-dev.20261102+bbbbbbb", "2026-11-02"), 2, keep: 5);
        // the newest alone is kept by number; the other two are each the last for one system
        index = ChannelIndex.Next(index, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(linuxOnly, "5.0.0-dev.20261103+ccccccc", "2026-11-03"), 3, keep: 1);
        Assert.Equal(["5.0.0-dev.20261103+ccccccc", "5.0.0-dev.20261102+bbbbbbb", "5.0.0-dev.20261101+aaaaaaa"], index.Releases.Select(r => r.Version));
    }

    [Fact]
    public void Archives_added_to_a_version_join_its_own_and_change_nothing_else()
    {
        var linux = Archives("lyric-5.0.0-dev.4-abc-linux-x64.tar.gz");
        var mac = Archives("lyric-5.0.0-dev.4-abc-osx-arm64.tar.gz", "lyric-5.0.0-dev.4-abc-osx-x64.tar.gz");
        var first = ChannelIndex.Next(null, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(linux, "5.0.0-dev.20261104+ddddddd", "2026-11-04"), 10, keep: 10);
        var index = ChannelIndex.Next(first, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(linux, "5.0.0-dev.20261105+eeeeeee", "2026-11-05"), 20, keep: 10);
        var added = ChannelIndex.Parse(ChannelIndex.Added(index, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(mac, "5.0.0-dev.20261104+ddddddd", "2026-11-04"), 30).ToJson());
        Assert.Equal(30, added.Sequence);
        Assert.Equal(["5.0.0-dev.20261105+eeeeeee", "5.0.0-dev.20261104+ddddddd"], added.Releases.Select(r => r.Version));
        Assert.Equal(["aarch64-macos", "x86_64-linux-gnu", "x86_64-macos"], added.Find("5.0.0-dev.20261104+ddddddd")!.Archives.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["x86_64-linux-gnu"], added.Find("5.0.0-dev.20261105+eeeeeee")!.Archives.Keys);
        // a version the channel does not offer, a target already there, a number that does not grow
        Assert.Throws<InvalidDataException>(() => ChannelIndex.Added(index, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(mac, "5.0.0-dev.20261103+ccccccc", "2026-11-03"), 30));
        Assert.Throws<InvalidDataException>(() => ChannelIndex.Added(added, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(mac, "5.0.0-dev.20261104+ddddddd", "2026-11-04"), 40));
        Assert.Throws<InvalidDataException>(() => ChannelIndex.Added(index, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(mac, "5.0.0-dev.20261104+ddddddd", "2026-11-04"), 20));
    }

    [Fact]
    public void The_channel_goes_on_when_the_numbers_of_a_development_build_change_from_5_0_0_to_5_2_0()
    {
        var directory = Archives("lyric-5.0.0-dev.3-abc-linux-x64.tar.gz", "lyric-5.0.0-dev.3-abc-win-x64.zip");
        const string old = "5.0.0-dev.20261227+aaaaaaa", renamed = "5.2.0-dev.20261228+bbbbbbb";
        var before = ChannelIndex.Next(null, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(directory, old, "2026-12-27"), 10, keep: 10);
        // the index read back from the channel, the one the next build takes as its predecessor
        var previous = ChannelIndex.Parse(before.ToJson());
        var after = ChannelIndex.Parse(ChannelIndex.Next(previous, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(directory, renamed, "2026-12-28"), 20, keep: 10).ToJson());
        Assert.Equal([renamed, old], after.Releases.Select(r => r.Version));
        Assert.Equal(renamed, after.Newest!.Version);
        Assert.Equal(renamed, after.For("x86_64-linux-gnu").Usable!.Version);

        // what is installed is updated to the new numbers, and an old pin by day takes the new build
        Assert.True(SemVer.IsNewer(renamed, old));
        Assert.False(SemVer.IsNewer(old, renamed));
        Assert.True(ToolchainCheck.Satisfies(renamed, new SemVer(5, 0, 0, "dev.20261119")));
        Assert.True(ToolchainCheck.Satisfies(renamed, new SemVer(5, 1, 0, null)));
        // a build of a day before the change is still older than any build after it, whatever its day
        Assert.True(SemVer.IsNewer("5.2.0-dev.20260101+ccccccc", "5.0.0-dev.20261231+ddddddd"));
        // both are development builds: the channel is the same one
        Assert.Equal(ChannelIndex.Dev, ToolchainHome.ChannelOf(renamed));
        Assert.Equal(ChannelIndex.Dev, ToolchainHome.ChannelOf(old));
    }

    [Fact]
    public void The_next_index_puts_the_new_version_first_and_keeps_as_many_as_asked()
    {
        var directory = Archives("lyric-5.0.0-dev.3-abc-linux-x64.tar.gz", "lyric-5.0.0-dev.3-abc-win-x64.zip", "lyric-5.0.0-dev.3-abc-win-x64.zip.minisig", "SHA256SUMS");
        ChannelIndex? index = null;
        // three builds of one day: they compare equal, and the newest is the one the file gives first
        foreach (var (build, number) in new[] { ("aaaaaaa", 10L), ("bbbbbbb", 20L), ("ccccccc", 30L) })
            index = ChannelIndex.Next(index, ChannelIndex.Dev, ChannelIndex.ReleaseFrom(directory, $"5.0.0-dev.20261105+{build}", "2026-11-05"), number, keep: 2);

        var read = ChannelIndex.Parse(index!.ToJson());
        Assert.Equal(30, read.Sequence);
        Assert.Equal(["5.0.0-dev.20261105+ccccccc", "5.0.0-dev.20261105+bbbbbbb"], read.Releases.Select(r => r.Version));
        Assert.Equal("5.0.0-dev.20261105+ccccccc", read.Newest!.Version);

        var archives = read.Newest.Archives;
        Assert.Equal(["x86_64-linux-gnu", "x86_64-windows-gnu"], archives.Keys.Order(StringComparer.Ordinal));
        var linux = archives["x86_64-linux-gnu"];
        Assert.Equal("lyric-5.0.0-dev.3-abc-linux-x64.tar.gz", linux.File);
        Assert.Equal(linux.File.Length, linux.Size);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(linux.File))), linux.Sha256);
        // the version's '+' stands as itself, for the eye and for the signature's reader
        Assert.Contains("\"5.0.0-dev.20261105+ccccccc\"", Encoding.UTF8.GetString(index.ToJson()));
    }

    [Fact]
    public void The_next_index_replaces_a_version_built_again_rather_than_listing_it_twice()
    {
        var directory = Archives("lyric-5.0.0-linux-x64.tar.gz");
        var release = ChannelIndex.ReleaseFrom(directory, "5.0.0", "2026-11-05");
        var again = ChannelIndex.Next(ChannelIndex.Next(null, ChannelIndex.Stable, release, 1, 10), ChannelIndex.Stable, release, 2, 10);
        Assert.Single(ChannelIndex.Parse(again.ToJson()).Releases);
    }

    [Fact]
    public void A_number_that_does_not_grow_or_an_index_of_another_channel_makes_no_next_index()
    {
        var release = ChannelIndex.ReleaseFrom(Archives("lyric-5.0.0-linux-x64.tar.gz"), "5.0.0", "2026-11-05");
        var first = ChannelIndex.Next(null, ChannelIndex.Stable, release, 5, 10);
        Assert.Contains("does not grow", Assert.Throws<InvalidDataException>(() => ChannelIndex.Next(first, ChannelIndex.Stable, release, 5, 10)).Message);
        Assert.Contains("stands where", Assert.Throws<InvalidDataException>(() => ChannelIndex.Next(first, ChannelIndex.Dev, release, 6, 10)).Message);
    }

    [Theory]
    [InlineData("lyric-5.0.0-riscv64.tar.gz", "names no target")]
    [InlineData("lyric-5.0.0-linux-x64.rpm", "names no target")]
    public void An_archive_without_a_target_of_a_release_is_refused(string name, string message)
    {
        var refused = Assert.Throws<InvalidDataException>(() => ChannelIndex.ReleaseFrom(Archives(name), "5.0.0", "2026-11-05"));
        Assert.Contains(message, refused.Message);
    }

    [Fact]
    public void Two_archives_for_one_target_or_none_at_all_are_refused()
    {
        Assert.Contains("two archives", Assert.Throws<InvalidDataException>(() => ChannelIndex.ReleaseFrom(Archives("lyric-a-linux-x64.tar.gz", "lyric-b-linux-x64.tar.gz"), "5.0.0", "2026-11-05")).Message);
        Assert.Contains("no archive", Assert.Throws<InvalidDataException>(() => ChannelIndex.ReleaseFrom(Archives("SHA256SUMS"), "5.0.0", "2026-11-05")).Message);
    }
}

/// <summary>The tests that fill the process's thread pool: alone, after the others, so that
/// nothing else waits behind the blocked threads.</summary>
[CollectionDefinition(nameof(FullThreadPool), DisableParallelization = true)]
public sealed class FullThreadPool;

[Collection(nameof(FullThreadPool))]
public class ToolchainFetchOnAFullPoolTests
{
    /// <summary>
    /// In a process whose pool is busy — a test suite running in parallel, a host embedding the
    /// build — a fetch still comes through. How long it takes is not bounded: the handler makes
    /// each new connection on a pool thread (see <see cref="ToolchainFetch.Client"/>), so the fetch
    /// waits for the pool to grow by one. A bound of 5 s failed here with nothing wrong (6 s), and
    /// passed with the connect that awaited as well.
    /// </summary>
    [Fact]
    public void A_busy_thread_pool_does_not_fail_the_fetch()
    {
        using var server = new MirrorServer();
        // Not disposed: blocked work the pool has not started yet waits on it after the test returns,
        // and a disposed event would throw there, on a pool thread, and end the test host.
        var release = new ManualResetEventSlim();
        ThreadPool.GetMinThreads(out var workers, out _);
        // More blocked work than the pool has threads: no thread is free when the fetch begins.
        for (var i = 0; i < workers + 40; i++)
            ThreadPool.UnsafeQueueUserWorkItem(_ => release.Wait(), null);
        try
        {
            var index = ToolchainSourcesTests.Fetch([], null, server.Address).Index(ChannelIndex.Dev);
            Assert.Equal("9.0.0-dev.20261102+bbbbbbb", index.Newest!.Version);
        }
        finally
        {
            release.Set();
        }
    }
}

/// <summary>The source tests that run the command in this process: it writes to the console and
/// reads LYRIC_HOME, which every command test shares, so they run one after another with those.</summary>
[Collection("console")]
public class ToolchainSourcesCommandTests
{
    [Fact]
    public void An_install_remembers_the_number_under_the_home()
    {
        using var server = new MirrorServer();
        var home = Home(server);
        Assert.Equal(0, RunToolchain("install", "dev").Exit);
        var key = MinisignKey.Parse(KeyLine("key.pub"));
        Assert.Equal("1000", File.ReadAllText(Path.Combine(home.Root, "seen", $"dev-{key.IdText}")).Trim());
    }
}
