- **A module binding with a `comptime` site kept its value only where something read the binding by name:** an
  initializer that does more than give its value — `let read = announced(answer);` — got `0` for
  `let answer = comptime (6 * 7);` where nothing else read `answer`.
