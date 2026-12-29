- **`opt = "size"` in a profile, `--opt size` on the command line:** the C compiler optimizes for a small binary,
  the runtime included. With `debugInfo = false` a program that prints one line is about 90 KB instead of
  270 KB on Windows; code that works maps or JSON hard runs up to about a quarter slower. A `strip` or `panic`
  key or flag is refused with what Lyric has instead.
