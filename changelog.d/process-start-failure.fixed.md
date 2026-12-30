- A C compiler or other tool that cannot be started — no memory, no permission, no such file — is reported with its
  name and the system's reason (`LYR-BLD0001`, exit 2), no longer as an internal compiler error (`LYR-ICE0001`).
  A compiler that could not be asked for its version once is asked again, not remembered as missing.
