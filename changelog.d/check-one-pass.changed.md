- **`lyric check` checks the programs of a package and its library as one compilation:** a module
  several programs import is checked once. After a finding, or where a conformance stands apart in a
  module only some programs import, it checks program by program, as before. A declaration only one
  program uses is no longer reported as unused by another.
