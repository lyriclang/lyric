/* Shared-runtime visibility and DLL linkage (`liblyric.so` / `liblyric.dylib` / `lyric.dll`). */
#ifndef LYR_EXPORT_H
#define LYR_EXPORT_H

#if defined(LYR_BUILDING_RUNTIME_SHARED)
#  if defined(_WIN32) || defined(__CYGWIN__)
#    define LYR_RT_API __declspec(dllexport)
#  elif defined(__GNUC__) || defined(__clang__)
#    define LYR_RT_API __attribute__((visibility("default")))
#  else
#    define LYR_RT_API
#  endif
#elif defined(LYR_USING_RUNTIME_SHARED)
#  if defined(_WIN32) || defined(__CYGWIN__)
#    define LYR_RT_API __declspec(dllimport)
#  else
#    define LYR_RT_API
#  endif
#else
#  define LYR_RT_API
#endif

#endif
