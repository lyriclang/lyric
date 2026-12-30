- **`Out = …` in a conformance list answers the associated type:** `struct V :: Add<Out = W>` needs no `type Out` of its own.
  Before, the list entry had no effect, so a `type Out` beside it that says something else built. It is an error now
  (`LYR-SEM0042`): make the two agree, or remove the one in the list.
