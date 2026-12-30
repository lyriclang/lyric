- **A debug profile with `opt = 1` or higher kept no `NDEBUG` out with zig:** zig defines it from `-O1` on, so a thrown
  error had no stack trace, a coroutine got release's small stack and unreachable code trapped without a message.
