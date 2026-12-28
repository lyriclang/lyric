- **A large program compiles:** a program that asks for more than 20 000 instances of generic
  functions was refused with `LYR-SEM0197` as one that does not terminate — a package with a few
  thousand tests is such a program. The count is 500 000, and the message says that the program is
  either endless or too large. Chains that do not end are refused at a depth of 128, as before.
- **A build that fails behind the check says the warnings a successful one says:** it showed those
  of the standard library and of the packages, and the ones `@Allow` and the lint levels take back,
  and the one error stood among thousands of them.
