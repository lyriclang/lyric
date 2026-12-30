- **A busy process no longer stalls the tools the toolchain starts:** what a C compiler or a
  program writes is read on threads of its own. On a full thread pool nobody read, and on Windows
  the child then waited in its write until the time limit ended it.
- **A program killed for running too long is described:** the message names its age and CPU time,
  each thread's state, how many bytes had been read, and the thread pool of the process that
  waited.
