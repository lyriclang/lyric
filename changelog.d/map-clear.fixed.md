- **`Map.clear()` and `Set.clear()` allocate nothing:** clearing an empty one does nothing, where it
  allocated two arrays; clearing a filled one empties its table and keeps it, so filling it again
  does not grow it anew. A map that was large once keeps that room. It holds on to none of the
  removed keys and values. A walk over an empty map
  goes on after a `clear`.
- **`Map.update` with an `f` that changes the map** writes under `k` where `k` then lies; before, a
  map that grew inside `f` lost the new value.
