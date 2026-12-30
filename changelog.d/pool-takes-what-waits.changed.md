- A pool's task begins on the first of the pool's threads that has nothing else to run; before, the
  threads got them each in turn, so a task could wait behind one that never waits while another
  thread was idle. Where a call of `parallelMap` fails, the pieces behind it that have not begun do
  not begin, and the first failing element decides between an error and a panic.
