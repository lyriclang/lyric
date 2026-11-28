using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// Terminal raw mode, event decoding, scoped restore via <c>using let</c>, and async-signal-safe
/// restore on panic or crash signal.
/// </summary>
[Collection("console")]
public class TermTests
{
    private const string ProgramSource = """
        import std.io { IoError, IoErrorKind, flush, println };
        import std.os { args };
        import std.term { KeyCode, TermDecoder, TermEvent, TermSession, isTerminal, StdStream };

        extern "C" fn cAbort(): void = "abort";

        fn showEvent(ev: TermEvent): string {
            return match (ev) {
                .Key(k) => match (k.code) {
                    .Char(c) => if (k.mods.ctrl) f"ctrl+{c}" else f"char:{c}",
                    .Right => if (k.mods.ctrl) "ctrl+right" else "right",
                    .Esc => "esc",
                    _ => "other-key",
                },
                .Mouse(m) => f"mouse:{m.col},{m.row}",
                .Resize(cols, rows) => f"resize:{cols}x{rows}",
                .Paste(text) => f"paste:{text}",
                .Eof => "eof",
            };
        }

        fn main(): void throws Error {
            let argv = args();
            let mode = if (argv.length() > 1) argv[1] else "non-tty";
            if (mode == "non-tty") {
                if (!isTerminal(StdStream.Stdin)) {
                    var unsupported = false;
                    try {
                        using let session = try TermSession.enter();
                        let _ = try session.readEvent(0);
                    } catch (e: IoError) {
                        unsupported = e.kind == IoErrorKind.Unsupported;
                    }
                    println(if (unsupported) "unsupported" else "unexpected");
                }
                return;
            }
            if (mode == "panic") {
                using let session = try TermSession.enter();
                println("READY");
                flush();
                let _ = try session.readEvent(50);
                panic("raw panic");
            }
            if (mode == "abort") {
                using let session = try TermSession.enter();
                println("READY");
                flush();
                let _ = try session.readEvent(50);
                cAbort();
            }
            if (mode == "events") {
                using let session = try TermSession.enter();
                println("READY");
                flush();
                var count = 0;
                while (count < 5) {
                    if (let ev = try session.readEvent(2000)) {
                        println(showEvent(ev));
                        flush();
                        count += 1;
                        if (let .Key(k) = ev) {
                            if (k.code == KeyCode.Char('c') && k.mods.ctrl) {
                                break;
                            }
                        }
                    } else {
                        println("timeout");
                        flush();
                        break;
                    }
                }
            }
        }
        """;

    private static string BuildTermApp()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", ProgramSource));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        var host = Target.Host;
        var exe = Path.Combine(dir, "out", "debug", host.Triple, "app" + host.ExecutableSuffix);
        Assert.True(File.Exists(exe), $"no binary {exe}");
        return exe;
    }

    [Fact]
    public void TermSession_reports_unsupported_on_non_tty_stdin()
    {
        var exe = BuildTermApp();
        var ran = ProcessRunner.Run(exe, ["non-tty"], TimeSpan.FromSeconds(30));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        Assert.Equal("unsupported\n", ran.Stdout.Replace("\r\n", "\n"));
    }

    [Fact]
    public void TermSession_decodes_pty_events_and_restores_on_panic_and_abort()
    {
        if (OperatingSystem.IsWindows()) return;
        if (CCompiler.FindOnPath("python3") is not { } python3) return;

        var exe = BuildTermApp();
        var script = """
            import fcntl, os, pty, select, struct, subprocess, sys, termios, time

            exe = sys.argv[1]

            def wait_for(fd, needle, timeout=5.0):
                buf = b""
                deadline = time.monotonic() + timeout
                while needle not in buf:
                    rem = deadline - time.monotonic()
                    assert rem > 0, f"timed out waiting for {needle!r}, got {buf!r}"
                    r, _, _ = select.select([fd], [], [], rem)
                    if not r:
                        continue
                    try:
                        chunk = os.read(fd, 4096)
                    except OSError:
                        break
                    if not chunk:
                        break
                    buf += chunk
                return buf

            def drain_until_eof(fd, timeout=5.0):
                buf = b""
                deadline = time.monotonic() + timeout
                while time.monotonic() < deadline:
                    r, _, _ = select.select([fd], [], [], 0.1)
                    if not r:
                        continue
                    try:
                        chunk = os.read(fd, 4096)
                    except OSError:
                        break
                    if not chunk:
                        break
                    buf += chunk
                return buf

            def run_pty(mode, interact):
                master, slave = pty.openpty()
                try:
                    attrs = termios.tcgetattr(slave)
                    attrs[3] |= termios.ECHO | termios.ICANON
                    termios.tcsetattr(slave, termios.TCSANOW, attrs)
                    proc = subprocess.Popen(
                        [exe, mode],
                        stdin=slave, stdout=slave, stderr=slave,
                        close_fds=True,
                        preexec_fn=os.setsid,
                    )
                    os.close(slave)
                    slave = -1
                    return interact(master, proc)
                finally:
                    if slave >= 0:
                        os.close(slave)
                    os.close(master)

            def test_events(master, proc):
                out = wait_for(master, b"READY")
                assert b"\x1b[?2004h" in out, f"missing paste enable in {out!r}"
                # verify raw mode active
                raw_attrs = termios.tcgetattr(master)
                assert not (raw_attrs[3] & termios.ECHO), "ECHO should be off in raw mode"
                assert not (raw_attrs[3] & termios.ICANON), "ICANON should be off in raw mode"

                os.write(master, b"a\x1b[1;5C\x1b[200~hi!\x1b[201~")
                out += wait_for(master, b"paste:hi!")
                fcntl.ioctl(master, termios.TIOCSWINSZ, struct.pack("HHHH", 42, 120, 0, 0))
                out += wait_for(master, b"resize:120x42")
                os.write(master, b"\x03")
                out += drain_until_eof(master)
                rc = proc.wait(timeout=5)
                assert rc == 0, f"events exited with {rc}, out={out!r}"
                for expected in [b"char:a", b"ctrl+right", b"paste:hi!", b"resize:120x42", b"ctrl+c", b"\x1b[?2004l"]:
                    assert expected in out, f"missing {expected!r} in {out!r}"
                restored = termios.tcgetattr(master)
                assert (restored[3] & termios.ECHO) and (restored[3] & termios.ICANON), "termios not restored after close"

            def test_restore_on_crash(master, proc, expect_rc_fn):
                out = wait_for(master, b"READY")
                raw_attrs = termios.tcgetattr(master)
                assert not (raw_attrs[3] & termios.ECHO), "ECHO should be off before crash"
                assert not (raw_attrs[3] & termios.ICANON), "ICANON should be off before crash"
                out += drain_until_eof(master)
                rc = proc.wait(timeout=5)
                expect_rc_fn(rc, out)
                assert b"\x1b[?2004l" in out, f"missing paste disable on restore in {out!r}"
                restored = termios.tcgetattr(master)
                assert (restored[3] & termios.ECHO) and (restored[3] & termios.ICANON), f"termios not restored: {restored!r}"

            run_pty("events", test_events)
            run_pty("panic", lambda m, p: test_restore_on_crash(
                m, p, lambda rc, out: assert_true(rc == 101 and b"panic [LYR-RT0008]: raw panic" in out, f"rc={rc}, out={out!r}")
            ))
            run_pty("abort", lambda m, p: test_restore_on_crash(
                m, p, lambda rc, out: assert_true(rc != 0 and b"SIGABRT" in out, f"rc={rc}, out={out!r}")
            ))
            print("PTY_OK")
            """;
        // Replace assert_true helper cleanly in Python script
        script = "def assert_true(cond, msg):\n    assert cond, msg\n" + script;

        var ran = ProcessRunner.Run(python3, ["-c", script, exe], TimeSpan.FromSeconds(60));
        Assert.True(ran.ExitCode == 0, $"python3 pty test failed (exit {ran.ExitCode}):\nstdout:\n{ran.Stdout}\nstderr:\n{ran.Stderr}");
        Assert.Contains("PTY_OK", ran.Stdout);
    }
}
