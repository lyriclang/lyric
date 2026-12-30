# Data, formats, and time

Programs rarely live on strings and integers alone: they read configuration files, exchange JSON,
encode binary payloads, verify checksums, compress archives, format timestamps across time zones,
and search logs with regular expressions. Lyric's standard library ships these batteries directly,
all built in pure Lyric with zero external runtime dependencies.

## Quick reference

| Module | What it handles | Primary types & entry points | Error types | Reference |
|---|---|---|---|---|
| `std.codec` | Format-independent serialization | `Encode`, `Decode`, `Codable`, `@Codec`, `Bytes`, `Value` | `EncodeError`, `DecodeError` | [`std.codec`](../std/codec/) |
| `std.json` | Strict RFC 8259 JSON | `encode`, `decode`, `encodeTo`, `decodeFrom`, `parse`, `JsonValue`, `JsonOptions` | `JsonError`, `EncodeError`, `DecodeError` | [`std.json`](../std/json/) |
| `std.toml` | TOML 1.0 documents | `encode`, `decode`, `encodeTo`, `decodeFrom`, `parse`, `TomlValue`, `TomlTable`, `TomlDatetime` | `TomlError`, `EncodeError`, `DecodeError` | [`std.toml`](../std/toml/) |
| `std.encoding` | Bytes ↔ text & integer endianness | `Base64`, `Base64Url`, `Hex`, `Utf16`, `fromBytesLE`/`BE`, `toBytesLE`/`BE` | `EncodingError` | [`std.encoding`](../std/encoding/) |
| `std.crypto` | Digests, HMAC, CSPRNG | `Digest`, `Sha256`, `Sha512`, `sha256`, `Hmac`, `randomBytes`, `randomUint64`, `constantTimeEq` | — (`LYR-RT0015` if OS RNG unavailable) | [`std.crypto`](../std/crypto/) |
| `std.compress` | DEFLATE, zlib, and gzip | `Gzip`, `Zlib`, `Deflate`, `GzipReader`/`Writer`, `ZlibReader`/`Writer`, `DeflateReader`/`Writer` | `CompressError`, `IoError` | [`std.compress`](../std/compress/) |
| `std.time` | Clocks, spans, dates, time zones | `Duration`, `Instant`, `Monotonic`, `Date`, `Time`, `DateTime`, `Zone` | `TimeError`, `ParseError` | [`std.time`](../std/time/) |
| `std.regex` | Linear-time RE2 regular expressions | `Regex`, `Match`, `Matches` | `RegexError` | [`std.regex`](../std/regex/) |

## Structured data: `std.codec`, `std.json`, and `std.toml`

Lyric separates *how a type describes its shape* ([`std.codec`](../std/codec/)) from *the wire
format* ([`std.json`](../std/json/), [`std.toml`](../std/toml/)).

### Deriving codecs with `Codable` and `@Codec`

Adding `:: Codable` to a `struct`, `class`, or `enum` synthesizes both `Encode` and `Decode` at
compile time using `std.meta` reflection — as long as every field type also conforms to `Codable`.
The `@Codec` attribute customizes the wire representation:

| Attribute form | Target | Effect |
|---|---|---|
| `@Codec { rename = .SnakeCase }` / `.CamelCase` | Type | Rewrites all field names on the wire |
| `@Codec { denyUnknown = true }` | Type | Fails decoding with `DecodeErrorKind.UnknownField` on extra keys |
| `@Codec { tag = "kind" }` | Enum | Encodes variants internally tagged (`{"kind":"Moved",...}`) |
| `@Codec { name = "mail" }` | Field | Overrides that field's wire name |
| `@Codec { skip = true }` | Field | Omits the field when encoding; decodes as `null` (use `?T`) |

```lyric
import std.codec { Codable, Codec, DecodeError };
import std.io { println };
import std.json { JsonOptions, decode, encode };

@Codec { rename = .SnakeCase, denyUnknown = true }
struct Account :: Codable & Equatable {
    userId: int,
    @Codec { name = "mail" }
    emailAddress: ?string,
    @Codec { skip = true }
    sessionToken: ?string = null,
}

fn main(): void throws Error {
    let acc = Account { userId = 42, emailAddress = "ada@example.org", sessionToken = "secret" };
    let compact = try encode(acc);
    println(compact);

    let pretty = try encode(acc, JsonOptions { pretty = true, sortKeys = true });
    println(pretty);

    let back = try decode<Account>(compact);
    println(back.userId);
    println(back.sessionToken == null);

    try {
        let _ = try decode<Account>("{\"user_id\": 1, \"extra\": true}");
    } catch (e: DecodeError) {
        println(e.message());
    }
}
```

```output
{"user_id":42,"mail":"ada@example.org"}
{
  "mail": "ada@example.org",
  "user_id": 42
}
42
true
unknown field: member 'extra' (at Account)
```

> **Note:** `std.json` implements RFC 8259 strictly: non-finite floats (`NaN`, `inf`, `-inf`) cannot
> be represented in JSON and throw `EncodeError`. Map keys must serialize as strings or integers.

### Dynamic trees: `JsonValue` and `TomlValue`

When data has an open-ended or partially known schema, parse straight into a dynamic tree with
`json.parse(text)` (`JsonValue`) or `toml.parse(text)` (`TomlValue`), then query with `[]`, `.at(i)`,
or `.path("servers[0].host")`:

```lyric
import std.codec { Codable, Codec };
import std.io { println };
import std.toml;

@Codec { rename = .SnakeCase }
struct ServerConfig :: Codable & Equatable {
    host: string,
    port: int,
    maxRetries: ?int,
}

fn main(): void throws Error {
    let raw = "host = \"127.0.0.1\"\nport = 8080\n";
    let cfg = try toml.decode<ServerConfig>(raw);
    println(f"{cfg.host}:{cfg.port}");
    println(try toml.encode(cfg));

    let doc = try toml.parse("[service]\ntags = [\"api\", \"v5\"]\n");
    println(doc.path("service.tags[1]")?.asString() ?? "none");
}
```

```output
127.0.0.1:8080
host = "127.0.0.1"
port = 8080

v5
```

Two important differences between JSON and TOML in Lyric:

1. **TOML has no `null`:** `toml.encode` omits optional fields whose value is `null`, whereas
   `json.encode` writes `"key":null` (unless skipped with `@Codec { skip = true }`).
2. **TOML root is always a table:** Calling `toml.encode` on a bare scalar or array throws
   `EncodeError`; wrap top-level documents in a struct or `Map<string, V>`.

## Encodings and byte conversions (`std.encoding`)

[`std.encoding`](../std/encoding/) converts raw bytes (`Slice<uint8>`) to text and back, and reads
or writes fixed-width integers in little-endian (`LE`) or big-endian (`BE`) byte order:

- `Base64` (`encode`, `decode`) — RFC 4648 standard `+`/`/` alphabet, strict `=` padding, no whitespace.
- `Base64Url` (`encode`, `decode`, `encodeUnpadded`, `decodeUnpadded`) — URL- and filename-safe
  `-`/`_` alphabet (RFC 4648 §5, RFC 7515 JWS).
- `Hex` (`encode`, `decode`) — lowercase hex output; case-insensitive decoding.
- `Utf16` (`encode`, `decode`) — `uint16[]` code units with surrogate-pair validation.
- Fixed-width integer extensions on `int8`, `int16`, `int32`, `int`, `uint8`, `uint16`, `uint32`,
  `uint`: `.toBytesLE()`, `.toBytesBE()`, `.fromBytesLE(slice)`, `.fromBytesBE(slice)`.

```lyric
import std.encoding { Base64, Base64Url, EncodingError, Hex };
import std.io { println };

fn main(): void throws EncodingError {
    let payload = "Lyric 5".bytes();
    let b64 = Base64.encode(payload[..]);
    let hex = Hex.encode(payload[..]);
    let url = Base64Url.encodeUnpadded([0xFBu8, 0xFFu8, 0xBFu8][..]);
    println(b64);
    println(hex);
    println(url);

    let decoded = try Base64.decode(b64);
    println(string.fromUtf8Lossy(decoded[..]));

    let be = 0x12345678u32.toBytesBE().toArray();
    println(Hex.encode(be[..]));
    println(uint32.fromBytesBE(be[..]) == 0x12345678u32);
}
```

```output
THlyaWMgNQ==
4c797269632035
-_-_
Lyric 5
12345678
true
```

> **Warning:** `fromBytesLE` and `fromBytesBE` expect a slice of the exact byte width of the integer
> type (e.g., 4 bytes for `uint32`, 8 bytes for `int`) and panic if given any other length.

## Cryptography and randomness (`std.crypto`)

[`std.crypto`](../std/crypto/) implements digests (`Sha256`, `Sha512`, plus legacy `Sha1` and `Md5`
only for formats that require them), generic `Hmac<D :: Digest>`, `constantTimeEq`, and system
CSPRNG functions `randomBytes(n)` and `randomUint64()`.

When verifying an HMAC tag or secret token, **always** compare digests with `constantTimeEq` rather
than `==`: standard slice equality stops at the first differing byte, leaking timing information.

```lyric
import std.crypto { Hmac, Sha256, constantTimeEq, sha256 };
import std.encoding { Hex };
import std.io { println };

fn main(): void {
    let hash = sha256("abc".bytes()[..]).toArray();
    println(Hex.encode(hash[..]));

    let key = "shared-secret".bytes();
    let mac = Hmac<Sha256>.new(key[..]);
    mac.update("method=GET".bytes()[..]);
    mac.update("&path=/items".bytes()[..]);
    let tag = mac.finish();

    let check = Hmac<Sha256>.new(key[..]);
    check.update("method=GET&path=/items".bytes()[..]);
    println(constantTimeEq(tag[..], check.finish()[..]));
}
```

```output
ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad
true
```

For tokens, nonces, and salts, read from the OS cryptographic random source (`getrandom` /
`getentropy` / `RtlGenRandom`):

```lyric,no_run
import std.crypto { randomBytes };
import std.encoding { Base64Url };
import std.io { println };

fn main(): void {
    let token = Base64Url.encodeUnpadded(randomBytes(24)[..]);
    println(token);
}
```

## Compression (`std.compress`)

[`std.compress`](../std/compress/) provides pure-Lyric DEFLATE (RFC 1951), zlib (RFC 1950), and
gzip (RFC 1952) compression in two styles:

- **In-memory helpers:** `Gzip.compress(bytes, level = 6)` / `Gzip.decompress(bytes)`, and matching
  `Zlib` and `Deflate` types.
- **Streaming adapters:** `GzipWriter<W>` / `GzipReader<R>`, `ZlibWriter<W>` / `ZlibReader<R>`, and
  `DeflateWriter<W>` / `DeflateReader<R>`, which compose with any `Reader` or `Writer` (such as a
  `File`, `TcpStream`, or `ByteBuffer`).

Compression levels run from `0` (stored, no compression) to `9` (best compression), defaulting to `6`;
invalid levels throw `CompressError`. Corrupt streams or mismatched CRC-32 / Adler-32 trailers throw
`IoError { kind = .InvalidData }` with a `CompressError` in `cause()`.

> **Important:** `GzipWriter`, `ZlibWriter`, and `DeflateWriter` implement `Closeable`. Always bind
> them with `using let` (or call `close()`) before reading the compressed output, because `close()`
> flushes the final DEFLATE block and writes the integrity trailer.

```lyric
import std.compress { Gzip, GzipReader, GzipWriter };
import std.io { ByteBuffer, println };

fn main(): void throws Error {
    let text = "hello hello hello hello, compressed world!";
    let packed = try Gzip.compress(text.bytes()[..]);
    let unpacked = try Gzip.decompress(packed[..]);
    println(try string.fromUtf8(unpacked[..]) == text);

    let wire = ByteBuffer.new();
    {
        using let gz = try GzipWriter<ByteBuffer>.new(wire, 9);
        try gz.writeString("streamed gzip payload");
    }
    let reader = GzipReader<ByteBuffer>.new(wire);
    println(try reader.readToString());
}
```

```output
true
streamed gzip payload
```

## Dates, times, durations, and zones (`std.time`)

[`std.time`](../std/time/) separates wall-clock time, monotonic time, and calendar arithmetic cleanly:

- `Duration` — a signed nanosecond span (`ofNanos`, `ofMicros`, `ofMillis`, `ofSeconds`, `ofMinutes`,
  `ofHours`, `parse("1h30m")`), supporting `+`, `-`, `*`, `/`, and comparison.
- `Monotonic` — steady clock that never jumps backwards (`Monotonic.now()`, `start.elapsed()`). Use
  it to measure elapsed durations.
- `Instant` — nanosecond timestamp in UTC since `1970-01-01T00:00:00Z` (`Instant.now()`,
  `ofEpochMillis`, `epochSecs`, `epochMillis`, `since`, `+ Duration`, `toDateTime(zone)`).
- `Date`, `Time`, `DateTime`, and `Zone` — proleptic Gregorian dates (`Date.of`, `Date.parse`,
  `dayOfWeek`, `plusDays`), times of day, and time zones (`Zone.utc`, `Zone.fixed(offset)`,
  `Zone.load("Europe/Berlin")`, `Zone.local()`). `Zone.local()` is `TZ` where set, else the system's
  zone; on Windows that is this year's rule, and `Zone.load` has no database to read there.

`DateTime.format(pattern)` and `DateTime.parseWith(pattern, text, zone = Zone.utc)` use UTS #35
patterns (`yyyy`, `MM`, `MMM`, `MMMM`, `dd`, `HH`, `hh`, `mm`, `ss`, `SSS`, `a`, `EEE`, `Z` for
`+0200`, `ZZZZ` for `GMT+02:00`, `ZZZZZ` for `+02:00` or `Z`, `XXX` for ISO offsets with `Z`).
Quotes (`'T'`) wrap literal characters:

```lyric
import std.core { ParseError };
import std.io { println };
import std.time { Date, DateTime, Duration, Time, TimeError, Zone };

fn main(): void throws [TimeError, ParseError] {
    let d = try Date.of(2026, 10, 24);
    let t = try Time.of(14, 30, 0);
    let plusTwo = try Zone.fixed(Duration.ofHours(2));
    let dt = DateTime.of(d, t, plusTwo);
    println(dt.show());

    let formatted = try dt.format("yyyy-MM-dd HH:mm ZZZZZ");
    println(formatted);

    let parsed = try DateTime.parseWith("yyyy-MM-dd HH:mm ZZZZZ", formatted);
    println(parsed.withZone(Zone.utc).show());

    let span = try Duration.parse("1h30m");
    println((parsed.toInstant() + span).show());
}
```

```output
2026-10-24T14:30:00+02:00
2026-10-24 14:30 +02:00
2026-10-24T12:30:00Z
2026-10-24T14:00:00Z
```

When measuring elapsed runtime or working with IANA zones on the host:

```lyric,no_run
import std.io { println };
import std.time { Instant, Monotonic, Zone };

fn main(): void throws Error {
    let started = Monotonic.now();
    let berlin = try Zone.load("Europe/Berlin");
    println(Instant.now().toDateTime(berlin).show());
    println(f"took {started.elapsed()}");
}
```

## Regular expressions (`std.regex`)

[`std.regex`](../std/regex/) compiles patterns into an NFA executed by a linear-time Pike VM in RE2
syntax. Every character of the input is visited at most once per active state, guaranteeing no
exponential backtracking on untrusted user patterns (and consequently omitting backreferences and
lookaround).

- `Regex.new(pattern)` throws `RegexError { offset, detail }` on invalid syntax.
- `isMatch(s)`, `find(s)`, `findFrom(s, byteOffset)`, and `findAll(s)` return `Match` values with
  byte offsets `start`, `end`, `value`, numbered `group(i)`, `span(i)`, and named `named(name)`
  (supporting both `(?P<name>...)` and `(?<name>...)`).
- `replace(s, template)` and `replaceAll(s, template)` expand `$0`, `$1`, `${name}`, and `$$`.
- `split(s)` splits on every match.

```lyric
import std.io { println };
import std.regex { Regex, RegexError };

fn main(): void throws RegexError {
    let logLine = try Regex.new("(?P<level>INFO|WARN|ERROR) (?P<msg>.+)");
    if (let m = logLine.find("2026-10-24 ERROR disk full")) {
        let level = m.named("level") ?? "?";
        let msg = m.named("msg") ?? "";
        println(f"{level}: {msg}");
    }

    let secret = try Regex.new("token=([A-Za-z0-9]+)");
    println(secret.replaceAll("token=abc123 user=ada", "token=***"));
}
```

```output
ERROR: disk full
token=*** user=ada
```

> **Tip:** `Match.start` and `Match.end` are UTF-8 **byte** offsets into the string, matching
> `s.bytes()[m.start..m.end]`. If you slice into a `string` by `Match` offsets, slice the byte view
> or convert via `string.fromUtf8Lossy` so multi-byte characters never cause an invalid slice panic.

Next, learn how Lyric tests, formats, documents, and checks packages:
[Testing and tools](testing-and-tools.md).
