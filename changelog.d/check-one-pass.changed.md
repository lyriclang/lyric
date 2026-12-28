- **`lyric check` checks the programs of a package and its library as one compilation:** a module
  several programs import is checked once, and an error in it is said once. Where one compilation
  would not say what the programs say one by one — a conformance that only some of them load and
  that the others could meet —, it checks program by program, as before. A declaration only one
  program uses is no longer reported as unused by another.
