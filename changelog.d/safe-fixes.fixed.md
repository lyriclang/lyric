- **Changes that did not compile:** four suggestions left code that was refused again. A lambda `p => …` that is
  handed a place was offered `&p => …` and now gets `(&p) => …`. A view (`Slice<T>`) where an array stands was offered
  `.toArray()`, which a view does not have; the offer is now `.iter().toArray()`. After a line that is already broken,
  as `P { x 1 }` is, no `;` is offered as a safe change, so `lyric fix` no longer writes one there. And the import of
  `std.core { arrayOf }` under `[x] * n` over objects is no safe change anymore: the line still has to be rewritten.
