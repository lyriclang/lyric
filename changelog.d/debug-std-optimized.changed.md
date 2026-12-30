- **A debug build optimizes the standard library:** std and its generic code are compiled with `-O2` in profiles that
  come from `debug`, so maps, JSON, sorting and text run several times as fast; your own code and your packages stay
  unoptimized, and the checks stay on. The new profile field `stdOpt` sets std's level (`stdOpt = 0` turns it off).
