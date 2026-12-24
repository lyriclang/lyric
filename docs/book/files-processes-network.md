# Files, processes, the network, and the terminal

A program talks to the world outside it through the standard library: [`std.io`](../std/io/) for
streams and buffers, [`std.fs`](../std/fs/) and [`std.path`](../std/path/) for files and
directories, [`std.process`](../std/process/) for child processes, [`std.net`](../std/net/) for
sockets and name resolution, and [`std.term`](../std/term/) for terminal styling and raw input.

Everything out there that can fail throws an `IoError`, whose `kind` (`IoErrorKind`) says what went
wrong, whose `path` says where, and whose `cause()` returns any underlying error. Operations that can
wait without bound — network sockets, child process pipes, and buffered streams over them — also
declare `Cancelled` in their `throws` clause so task cancellation and `withTimeout` stop them
cleanly.

## Streams and buffers (`std.io`)

Every byte source implements `Reader`, and every byte sink implements `Writer`:

```text
Reader:  mut fn read(into: Slice<uint8>): int throws [IoError, Cancelled]
Writer:  mut fn write(from: Slice<uint8>): int throws [IoError, Cancelled]
         mut fn flush(): void throws [IoError, Cancelled]
Seek:    mut fn seek(to: SeekFrom): int throws IoError
```

`read` returns `0` **only** at end-of-stream (or when handed an empty slice); returning fewer bytes
than the slice holds simply means that much was available right now. Similarly, `write` may accept
fewer bytes than handed to it. Extension methods on `Reader` and `Writer` handle looping for you:
`readExact`, `readToEnd`, `readToString`, `writeAll`, and `writeString`, plus `io.copy(r, w)` to
stream from any `Reader` into any `Writer`.

For console work, `print`, `println`, `eprint`, `eprintln`, and `flush` cover common text output,
while `stdin()`, `stdout()`, and `stderr()` expose `Stdin` and `ConsoleWriter` as stream values.

In memory and over streams, `std.io` provides:

- `ByteReader` (`Reader & Seek`) — reads from a `Slice<uint8>`.
- `ByteBuffer` (`Reader & Writer`) — an in-memory growing buffer.
- `BufReader<R>` (`Reader`) and `BufWriter<W>` (`Writer & Closeable`) — 8 KiB buffered wrappers.
- `TextReader<R>` (`readLine()`, `lines()`, `chars()`, `readToEnd()`, optional `skipBom: true`) and
  `TextWriter<W>` (`write()`, `writeLine()`).

> **Note:** `BufWriter` is `Closeable` because unwritten bytes sit in its 8 KiB buffer until `flush()`
> or `close()`. Dropping an unclosed `BufWriter` triggers the `closeable-never-closed` warning
> ([`LYR-SEM0144`](../diagnostics/LYR-SEM0144/)). When wrapping a `File`, bind the `File` with
> `using let` *before* wrapping it in `BufWriter`: `using let` closes in reverse declaration order,
> so `BufWriter` flushes before `File` closes.

```lyric
import std.io { BufWriter, ByteBuffer, TextReader, TextWriter, println };

fn main(): void throws Error {
    let wire = ByteBuffer.new();
    {
        using let buffered = BufWriter.new(wire);
        let out = TextWriter.new(buffered);
        try out.writeLine("alpha");
        try out.writeLine("beta");
    }

    let reader = TextReader.new(wire);
    while (let line = try reader.readLine()) {
        println(f"read: {line}");
    }
}
```

```output
read: alpha
read: beta
```

## Files, directories, and paths (`std.fs`, `std.path`)

The quickest way to read or write an entire file is with `readText`, `readBytes`, `writeText`,
`writeBytes`, and `appendText`. `std.path.join` builds paths with the host's separator (`/` on POSIX,
`\` on Windows):

```lyric
import std.fs { appendText, exists, readText, removeAll, tempDir, writeText };
import std.io { print, println };
import std.path { join };

fn main(): void throws Error {
    let dir = try tempDir();
    let notes = join(dir, "notes.txt");
    try writeText(notes, "first\nsecond\n");
    try appendText(notes, "third\n");
    print(try readText(notes));
    try removeAll(dir);
    println(exists(dir));
}
```

```output
first
second
third
false
```

`tempDir()` and `tempFile()` create unique temporary paths under the OS temp directory (`os.tempDir()`);
nothing removes them automatically, so clean them up with `removeAll` or `remove`.

A path with a NUL byte is refused by every function that takes one (`InvalidInput`; `exists` answers `false`):
the system would read it to that byte and open another file than the one the program checked.

### Streaming lines and handling `IoError`

For large files, avoid loading everything into memory at once. `lines(path)` returns a `FileLinesIter`
(`Iterator & Closeable`), which streams UTF-8 lines lazily and closes its file handle automatically
at EOF, on error, or when `using let` exits early:

```lyric
import std.fs { lines };
import std.io { IoError, IoErrorKind, println };

fn main(): void {
    try {
        using let iter = try lines("no/such/file.txt");
        for (line in iter) {
            println(line);
        }
    } catch (e: IoError) {
        if (e.kind == IoErrorKind.NotFound) {
            println(f"missing: {e.path ?? "?"}");
        }
    }
}
```

```output
missing: no/such/file.txt
```

Because `IoErrorKind` is `@NonExhaustive`, a `match (e.kind)` outside `std` requires a wildcard `_`
arm so future error kinds do not break existing code.

### `File`, `OpenOptions`, and directories

When you need explicit flags, seeking, or mixed read/write handles, open a [`File`](../std/fs/File/)
with `File.open`, `File.create`, or `File.openWith(path, OpenOptions { ... })`. `File` implements
`Reader & Writer & Seek & Closeable`:

- `OpenOptions` fields (all `false` by default): `read`, `write`, `append`, `create`, `truncate`.
- `seek(SeekFrom.Start(n) | .Current(n) | .End(n))` repositions the cursor and returns the new
  offset from the start.
- Directories & inspection: `createDir`, `createDirAll`, `remove`, `removeDir`, `removeAll`,
  `rename`, `copy`, `exists`, `metadata(path)` (`Metadata { size, modified, isFile, isDir,
  isSymlink, readonly }`), `canonicalize`, `absolute`, `readDir(path)` (`DirEntry`), and `walk(path)`
  (depth-first recursive traversal).

### Recipe: atomic file replacement

Writing directly over an existing config or state file with `writeText` truncates it first — if the
process crashes mid-write, the old contents are gone. Instead, write the new contents to a sibling
temporary file **in the same directory**, flush and close it, and then `rename` it into place. Keeping
both paths in the same directory avoids cross-filesystem rename failures (`fs.tempDir()` may live on
a different mount):

```lyric
import std.fs { File, createDirAll, readText, removeAll, rename, tempDir };
import std.io { BufWriter, print };
import std.path { fileName, join, parent };

fn writeAtomic(target: string, contents: string): void throws Error {
    let dir = parent(target);
    try createDirAll(dir);
    let staging = join(dir, f".{fileName(target)}.tmp");
    {
        using let f = try File.create(staging);
        using let w = BufWriter.new(f);
        try w.writeString(contents);
    }
    try rename(staging, target);
}

fn main(): void throws Error {
    let dir = try tempDir();
    let cfg = join(dir, "app.toml");
    try writeAtomic(cfg, "port = 8080\n");
    try writeAtomic(cfg, "port = 9090\n");
    print(try readText(cfg));
    try removeAll(dir);
}
```

```output
port = 9090
```

> **Tip:** On POSIX and Windows, a call on a regular `File` runs on `std.io`'s background I/O pool
> whenever the cooperative task scheduler is active, parking only the calling task while other tasks
> continue running.

## Child processes (`std.process`)

`Command` configures a subprocess: `program` (a path or executable name on `PATH`), `args`, optional
`cwd`, extra `env` pairs (`(string, string)[]`), and `Stdio` modes (`Inherit`, `Piped`, `Null`) for
`stdin`, `stdout`, and `stderr`:

```lyric,no_run
import std.io { println };
import std.process { Command };

fn main(): void throws Error {
    let git = Command { program = "git", args = ["--version"] };
    let out = try git.output();
    if (out.status.success()) {
        println(string.fromUtf8Lossy(out.stdout).trim());
    } else {
        println(f"git ended with {out.status.code() ?? -1}");
    }
}
```

- `Command.output()` sets `stdin = Stdio.Null`, pipes both `stdout` and `stderr`, drains both
  streams concurrently (so a noisy child never deadlocks on a full pipe buffer), and returns
  `Output { status, stdout, stderr }`.
- `Command.status()` inherits the parent's streams, waits for exit, and returns `ExitStatus`
  (`success()`, `code(): ?int`, `signal(): ?Signal`).
- `Command.spawn()` starts the process and returns `Child`, giving you `stdin: ?PipeWriter`,
  `stdout: ?PipeReader`, `stderr: ?PipeReader`, `wait()`, `kill()`, and `signal(Signal)`. Calling
  `child.wait()` automatically closes `child.stdin` first so a child reading stdin observes EOF
  instead of deadlocking with its parent.

## Networking (`std.net`)

[`std.net`](../std/net/) provides IP addresses (`IpAddr.V4`, `IpAddr.V6`), socket addresses
(`SocketAddr { ip, port }`, `SocketAddr.parse`), DNS resolution (`resolve(host)`), TCP
(`TcpListener`, `TcpStream`), and UDP (`UdpSocket`).

`TcpStream` implements `Reader & Writer & Closeable`, so every helper from `std.io` (`BufReader`,
`BufWriter`, `TextReader`, `copy`) works on network sockets unchanged. Calls park the current task
on the thread's poller (`epoll`/`kqueue` on POSIX, Winsock AFD on Windows) until ready, and stop with
`Cancelled` when bounded by `std.task.withTimeout`:

```lyric
import std.io { println };
import std.net { IpAddr, SocketAddr, TcpListener, TcpStream };
import std.task { spawn };

fn main(): void throws Error {
    using let listener = try TcpListener.bind(
        SocketAddr { ip = IpAddr.V4(127, 0, 0, 1), port = 0 }
    );
    let addr = try listener.localAddr();

    var server = spawn(() => {
        using let conn = try listener.accept();
        let buf: uint8[] = [0u8] * 16;
        let n = try conn.read(buf[..]);
        try conn.writeAll(buf[0..n]);
    });

    {
        using let client = try TcpStream.connect(addr);
        try client.writeAll("ping".bytes()[..]);
        let reply: uint8[] = [0u8] * 16;
        let n = try client.read(reply[..]);
        println(string.fromUtf8Lossy(reply[0..n]));
    }
    try server.await();
}
```

```output
ping
```

> **Note:** `std.net` provides TCP, UDP, and DNS (`resolve`); neither `std.net` nor `std.http`
> includes built-in TLS. When you need TLS, layer a TLS stream implementing `Reader & Writer` from a
> package or C binding (and pass it to `std.http`'s `transport` hook for HTTPS).

Higher-level HTTP client and server APIs live in [`std.http`](../std/http/), covered in
[Project: a server](project-server.md).

## The terminal (`std.term`)

[`std.term`](../std/term/) handles both formatted output (colors, cursor movement, terminal queries)
and interactive raw-mode input.

### Styling and terminal queries

- `isTerminal(StdStream.Stdin | .Stdout | .Stderr)` reports whether a stream is attached to a TTY
  rather than a pipe or file.
- `size(): ?(int, int)` returns `(cols, rows)` for stdout, or `null` when stdout is not a terminal.
- `colorsEnabled()` follows standard CLI conventions: `NO_COLOR` (non-empty) disables colors,
  else `FORCE_COLOR` (non-empty) enables them, else `TERM=dumb` disables them, else
  `isTerminal(StdStream.Stdout)` decides.
- `Style` combines `fg: ?Color`, `bg: ?Color`, and SGR flags (`bold`, `dim`, `italic`, `underline`,
  `inverse`, `strike`), where `Color` supports the 16 ECMA-48 colors, 256-color `Color.Index(n)`,
  and 24-bit `Color.Rgb(r, g, b)`.
  - `style.apply(text)` emits SGR escapes only when `colorsEnabled()` is true.
  - `style.force(text)` always emits SGR escapes (useful when passing `--color` explicitly).
- Cursor and screen helpers (`cursorUp`, `cursorDown`, `cursorTo`, `cursorHide`, `cursorShow`,
  `clearScreen`, `eraseLine`, `eraseToEndOfLine`, and `reset`) return the ANSI/ECMA-48 strings to
  print; on Windows the runtime enables virtual-terminal processing automatically.

### Decoding raw terminal events (`TermDecoder`)

[`TermDecoder`](../std/term/TermDecoder/) is a stateful, incremental parser that turns raw input
bytes (from a terminal or a byte stream in tests) into `TermEvent` values:

- `TermEvent.Key(KeyEvent { code: KeyCode, mods: KeyMods })` — ASCII & UTF-8 characters, arrows,
  function keys `F(1)`..`F(12)`, `Enter`, `Tab`, `BackTab`, `Backspace`, `Delete`, `Insert`, `Home`,
  `End`, `PageUp`, `PageDown`, `Esc`, and `shift` / `alt` / `ctrl` / `super` modifiers.
- `TermEvent.Mouse(MouseEvent { kind: MouseKind, col, row, mods })` — SGR mouse presses, releases,
  drags, moves, and scroll wheel events at 1-based `(col, row)`.
- `TermEvent.Paste(string)` — bracketed paste payloads (`ESC [ 200 ~ ... ESC [ 201 ~`).
- `TermEvent.Resize(int, int)` — terminal `(cols, rows)` changes.
- `TermEvent.Eof` — end of input.

Because escape sequences start with `ESC` (`27u8`), a lone `ESC` byte cannot immediately be
distinguished from the start of an arrow key like `ESC [ A`. Call `feed(bytes)` as chunks arrive,
drain complete events with `nextEvent()`, and call `flushTimeout()` after a short read timeout so a
lone `ESC` resolves to `KeyCode.Esc`:

```lyric
import std.io { println };
import std.term { KeyCode, TermDecoder, TermEvent };

fn describe(ev: TermEvent): string {
    return match (ev) {
        .Key(k) => match (k.code) {
            .Char(c) => if (k.mods.ctrl) f"ctrl+{c}" else f"char:{c}",
            .Up => "up",
            .Esc => "esc",
            _ => "other-key",
        },
        .Mouse(m) => f"mouse:{m.col},{m.row}",
        .Resize(cols, rows) => f"resize:{cols}x{rows}",
        .Paste(text) => f"paste:{text}",
        .Eof => "eof",
    };
}

fn main(): void {
    let dec = TermDecoder.new();
    dec.feed("a\u{1b}[A".bytes());
    while (let ev = dec.nextEvent()) {
        println(describe(ev));
    }

    // A lone ESC byte stays pending until flushTimeout() resolves it.
    dec.feed([27u8][..]);
    println(dec.nextEvent() == null);
    if (let escEv = dec.flushTimeout()) {
        println(describe(escEv));
    }
}
```

```output
char:a
up
true
esc
```

### Interactive raw mode (`TermSession`)

[`TermSession`](../std/term/TermSession/) puts standard input into raw mode, enables bracketed
paste and resize tracking, and optionally enables SGR mouse reporting with `enableMouse()` /
`disableMouse()`.

Two properties make `TermSession` safe in production CLI and TUI programs:

1. **Scoped cleanup (`using let`):** `TermSession` implements `Closeable`. Binding it with
   `using let session = try TermSession.enter();` restores the terminal's original `termios` /
   console mode automatically when the function returns or throws an error.
2. **Emergency panic and crash restore:** If a program panics or receives a fatal crash signal while
   a `TermSession` is open, the runtime's async-signal-safe hook restores the original terminal
   state automatically before exiting, so the user's shell is never left broken in raw mode.

`TermSession.enter()` throws `IoError` with `IoErrorKind.Unsupported` if `stdin` is not a terminal
(for example when piped or running in a headless CI runner) or if another raw session is already
active:

```lyric,ignore
import std.io { flush, print, println };
import std.term { KeyCode, TermEvent, TermSession, clearScreen, cursorTo };

fn main(): void throws Error {
    using let session = try TermSession.enter();
    session.enableMouse();
    print(clearScreen() + cursorTo(1, 1) + "Press keys or click (Ctrl+C to quit):\r\n");
    flush();

    while (true) {
        if (let ev = try session.readEvent(100)) {
            match (ev) {
                .Key(k) => {
                    if (k.code == KeyCode.Char('c') && k.mods.ctrl) {
                        break;
                    }
                    println(f"key: {k.debug()}\r");
                }
                .Mouse(m) => println(f"mouse: {m.debug()}\r"),
                .Resize(cols, rows) => println(f"resize: {cols}x{rows}\r"),
                .Paste(text) => println(f"pasted {text.length()} bytes\r"),
                .Eof => { break; },
            }
            flush();
        }
    }
}
```

## Module summary

| Module | Purpose | Key types & functions | Reference |
|---|---|---|---|
| `std.io` | Byte & text streams, console | `Reader`, `Writer`, `Seek`, `BufReader`, `BufWriter`, `TextReader`, `TextWriter`, `ByteBuffer`, `IoError` | [`std.io`](../std/io/) |
| `std.fs` | Files, directories, metadata | `File`, `OpenOptions`, `readText`, `writeText`, `lines`, `readDir`, `walk`, `rename`, `tempDir` | [`std.fs`](../std/fs/) |
| `std.path` | Lexical path manipulation | `join`, `normalize`, `parent`, `fileName`, `extension`, `stem`, `withExtension`, `relative` | [`std.path`](../std/path/) |
| `std.process` | Subprocesses & pipes | `Command`, `Stdio`, `Child`, `Output`, `ExitStatus`, `PipeReader`, `PipeWriter` | [`std.process`](../std/process/) |
| `std.net` | TCP, UDP, DNS resolution | `TcpListener`, `TcpStream`, `UdpSocket`, `IpAddr`, `SocketAddr`, `resolve` | [`std.net`](../std/net/) |
| `std.term` | Colors, ANSI sequences, raw TTY | `Style`, `Color`, `colorsEnabled`, `isTerminal`, `size`, `TermDecoder`, `TermSession`, `TermEvent` | [`std.term`](../std/term/) |

The next chapter covers serialization, encodings, hashing, compression, time, and regular
expressions: [Data, formats, and time](data-and-formats.md).
