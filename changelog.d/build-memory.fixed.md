- `lyric build`, `run` and `test` hold much less memory once the program is compiled: the C is
  written a unit at a time, and what compiled the program is given back before the C compiler runs
  and before the program or the tests start.
