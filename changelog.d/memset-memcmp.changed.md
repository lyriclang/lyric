- **Faster memory clearing and comparing on Windows and musl:** programs built with zig no longer use its byte-by-byte
  `memset` and `memcmp`, which makes allocating objects and comparing strings noticeably faster.
