/*
 * memset and memcmp for the targets where zig's own are loops over single bytes: zig cc links them
 * from its compiler_rt as weak symbols on Windows and on musl, so a definition here is the one that
 * is linked. Every other compiler and C library keeps its own: the build leaves this file out there
 * (RuntimeLayout), and out of a static library, which a C host links beside its own.
 *
 * Built with -fno-builtin, or the compiler would turn the loops back into calls of the functions
 * they define, and with -O2 in every profile. Only what the target's baseline has: the 16-byte
 * vector is SSE2 on x86-64 and NEON on ARM64.
 */
#include <stddef.h>
#include <stdint.h>

#if !defined(_WIN32)
#define LYR_MEM_LOCAL __attribute__((visibility("hidden")))
#else
#define LYR_MEM_LOCAL
#endif

typedef uint8_t v16 __attribute__((vector_size(16), aligned(1), may_alias));
typedef uint64_t u64 __attribute__((aligned(1), may_alias));
typedef uint32_t u32 __attribute__((aligned(1), may_alias));

#define STORE16(at, value) (*(v16 *)(at) = (value))

LYR_MEM_LOCAL void *memset(void *destination, int value, size_t length)
{
    uint8_t *p = destination;
    uint8_t byte = (uint8_t)value;

    /* the small lengths first, two stores that may overlap: most calls clear a small object */
    if (length <= 16) {
        uint64_t word = UINT64_C(0x0101010101010101) * byte;
        if (length >= 8) {
            *(u64 *)p = word;
            *(u64 *)(p + length - 8) = word;
        } else if (length >= 4) {
            *(u32 *)p = (uint32_t)word;
            *(u32 *)(p + length - 4) = (uint32_t)word;
        } else if (length != 0) {
            p[0] = byte;
            p[length >> 1] = byte;
            p[length - 1] = byte;
        }
        return destination;
    }

    v16 wide = { byte, byte, byte, byte, byte, byte, byte, byte, byte, byte, byte, byte, byte, byte, byte, byte };
    if (length <= 32) {
        STORE16(p, wide);
        STORE16(p + length - 16, wide);
        return destination;
    }
    STORE16(p, wide);
    STORE16(p + 16, wide);
    if (length > 64) {
        /* 64 bytes at a time from the first address of 16 past the start, up to the last 64 */
        uint8_t *at = (uint8_t *)(((uintptr_t)p + 32) & ~(uintptr_t)15);
        uint8_t *last = p + length - 64;
        for (; at < last; at += 64) {
            STORE16(at, wide);
            STORE16(at + 16, wide);
            STORE16(at + 32, wide);
            STORE16(at + 48, wide);
        }
        STORE16(last, wide);
        STORE16(last + 16, wide);
    }
    STORE16(p + length - 32, wide);
    STORE16(p + length - 16, wide);
    return destination;
}

/* Both targets are little-endian: the first byte that differs is the most significant one once the
 * bytes are swapped. */
static inline int order64(uint64_t a, uint64_t b)
{
    return __builtin_bswap64(a) < __builtin_bswap64(b) ? -1 : 1;
}

static inline int order32(uint32_t a, uint32_t b)
{
    return __builtin_bswap32(a) < __builtin_bswap32(b) ? -1 : 1;
}

#define SAME_OR_RETURN8(at)                        \
    do {                                           \
        uint64_t x = *(const u64 *)(a + (at));     \
        uint64_t y = *(const u64 *)(b + (at));     \
        if (x != y) return order64(x, y);          \
    } while (0)

LYR_MEM_LOCAL int memcmp(const void *left, const void *right, size_t length)
{
    const uint8_t *a = left;
    const uint8_t *b = right;

    if (length >= 16) {
        size_t at = 0;
        for (; at + 32 <= length; at += 32) {
            SAME_OR_RETURN8(at);
            SAME_OR_RETURN8(at + 8);
            SAME_OR_RETURN8(at + 16);
            SAME_OR_RETURN8(at + 24);
        }
        if (at + 16 <= length) {
            SAME_OR_RETURN8(at);
            SAME_OR_RETURN8(at + 8);
        }
        /* the last 16, which may overlap what was compared and found equal */
        SAME_OR_RETURN8(length - 16);
        SAME_OR_RETURN8(length - 8);
        return 0;
    }
    if (length >= 8) {
        SAME_OR_RETURN8(0);
        SAME_OR_RETURN8(length - 8);
        return 0;
    }
    if (length >= 4) {
        uint32_t x = *(const u32 *)a, y = *(const u32 *)b;
        if (x != y) return order32(x, y);
        x = *(const u32 *)(a + length - 4);
        y = *(const u32 *)(b + length - 4);
        if (x != y) return order32(x, y);
        return 0;
    }
    for (size_t at = 0; at < length; at++)
        if (a[at] != b[at]) return a[at] < b[at] ? -1 : 1;
    return 0;
}

/* The same two under a name of the runtime's: an address that equals memset's says these are the
 * ones linked. */
LYR_MEM_LOCAL extern __typeof__(memset) lyr_mem_set __attribute__((alias("memset")));
LYR_MEM_LOCAL extern __typeof__(memcmp) lyr_mem_cmp __attribute__((alias("memcmp")));
