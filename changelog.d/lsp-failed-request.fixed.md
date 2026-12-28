- **A request the language server fails at is answered:** where a handler threw, the server sent
  nothing, and the editor waited for good. It now answers with an error that names the failure, and
  logs it.
