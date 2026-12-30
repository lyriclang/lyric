- **`targetCpu` in a profile, `--target-cpu` on the command line:** a build may assume more than the baseline
  CPU of its target — `x86-64-v2`, `x86-64-v3`, `x86-64-v4` or, on the command line only, `native`. The program,
  the C of its packages and the runtime are compiled for it. A program built this way ends on a processor that lacks the level with a
  message and exit status 101 instead of an illegal instruction. The default stays the baseline; `lyric doctor`
  says which level your machine reaches.
