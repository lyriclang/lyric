- **`fastMath` now permits the three things `@Float` names, in your own package only.** It used to
  pass `-ffast-math` to the C compiler for every unit of the program: std, the dependencies, and the
  assumption that no float is NaN or infinite. All of that is gone. NaN, infinity and `-0.0` behave
  as in any build. A program that relied on `fastMath` to speed up a dependency or a loop inside
  `std` computes it exactly now; write `@Float` on your own function for a fast loop. Only a C
  compiler based on clang acts on a permission.
