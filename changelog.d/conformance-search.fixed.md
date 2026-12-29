- **A module with many conformance blocks on a scalar no longer slows every check of a program that imports it:** a
  question whether a type conforms to an interface looks only into the blocks that can give it.
