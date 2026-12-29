- **An object no longer outlives its last reference in about one program start in a thousand:** where the heap began
  at a multiple of 4 GiB, two small numbers side by side on a stack were read as its address, and the first object of the
  program stayed alive with everything it holds. The heap now begins at no such address.
