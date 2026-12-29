- Edition 5.4: `keep` in a function type (`fn(keep Slice<int>) -> void`) and at a lambda's
  parameter. A method that keeps more than its interface's signature says, and a function that
  keeps given where its type says it does not, are refused (LYR-SEM0246).
