/* Strings in C, as far as the runtime has them: layout, UTF-8 validation,
 * comparison, number -> text, and a float's text -> value. Search, split, case mapping and the
 * integer parser are Lyric (std.string, std.core). */
#ifndef LYR_STRING_H
#define LYR_STRING_H

#include <string.h>

#include "lyr/panic.h"
#include "lyr/types.h"

/* A copy of `len` bytes as a string. The bytes are taken as they are; callers that got them from
 * outside validate first (lyr_utf8_valid). */
LYR_RT_API LyrStr *lyr_str_from_bytes(const void *bytes, int64_t len);

/* The name of the type behind an interface value: its table's first word is the descriptor, a
 * value type's box's, `box<…>` around the type's name. */
static inline LyrStr *lyr_type_name(const void *vt) {
    const char *name = (*(const LyrDesc *const *)vt)->name;
    size_t len = strlen(name);
    if (len > 5 && strncmp(name, "box<", 4) == 0 && name[len - 1] == '>') return lyr_str_from_bytes(name + 4, (int64_t)len - 5);
    return lyr_str_from_bytes(name, (int64_t)len);
}
#define LYR_TYPE_NAME(value) lyr_type_name((value).vt)

/* A copy of a NUL-terminated C string. */
LYR_RT_API LyrStr *lyr_str_from_cstr(const char *text);

/* Whether `len` bytes are well-formed UTF-8 (no overlong forms, no surrogates, nothing above
 * U+10FFFF). On failure `*error_offset` (if not NULL) is the offset of the first bad byte. */
LYR_RT_API bool lyr_utf8_valid(const void *bytes, int64_t len, int64_t *error_offset);

LYR_RT_API LyrStr *lyr_str_concat(const LyrStr *a, const LyrStr *b);

LYR_RT_API bool lyr_str_eq(const LyrStr *a, const LyrStr *b);

/* <0, 0, >0 in byte order, which is code point order for UTF-8. */
LYR_RT_API int64_t lyr_str_cmp(const LyrStr *a, const LyrStr *b);

/* The bytes from..to as a string of its own: out of 0 ≤ from ≤ to ≤ len, or off a
 * character's boundary, a panic (LYR-RT0003). */
LYR_RT_API LyrStr *lyr_str_slice(const LyrStr *s, int64_t from, int64_t to);

/* A view of a string's bytes: [low, high) of a string or of a view, checked as
 * a view's bounds are and on character boundaries — neither bound may fall on a byte that
 * continues a character; both panics are LYR-RT0003. What `mkslice.chars` is in C. */
LYR_RT_API LYR_NORETURN void lyr_panic_char_boundary(int64_t low, int64_t high);

static inline void lyr_check_char_range(const uint8_t *bytes, int64_t low, int64_t high, int64_t length) {
    LYR_CHECK_RANGE(low, high, length);
    if (LYR_UNLIKELY((low < length && (bytes[low] & 0xC0) == 0x80) || (high < length && (bytes[high] & 0xC0) == 0x80)))
        lyr_panic_char_boundary(low, high);
}

#define LYR_CHECK_CHAR_RANGE(bytes, low, high, length)                                              \
    lyr_check_char_range((const uint8_t *)(bytes), (int64_t)(low), (int64_t)(high), (int64_t)(length))

/* std.core's view natives, over a view's pointer and length — the emitter lays a view
 * out as { ptr, len }. Equal bytes; byte order, then the length (-1, 0, 1); the character that
 * begins at a byte, outside the bytes or on one that continues a character a panic (LYR-RT0003). */
LYR_RT_API bool lyr_bytes_equal(const uint8_t *a, int64_t alen, const uint8_t *b, int64_t blen);
LYR_RT_API int64_t lyr_bytes_compare(const uint8_t *a, int64_t alen, const uint8_t *b, int64_t blen);
LYR_RT_API uint32_t lyr_char_at(const uint8_t *bytes, int64_t len, int64_t at);

#define LYR_VIEW_EQ(a, b) lyr_bytes_equal((a).ptr, (a).len, (b).ptr, (b).len)
#define LYR_VIEW_BYTES(v) (v)

/* Bytes to text, over a Slice<uint8>'s pointer and length: the offset of the
 * first byte that is no well-formed UTF-8, or -1; the bytes as a string; the bytes decoded with
 * each maximal part of a sequence that is not well-formed replaced by U+FFFD. */
LYR_RT_API int64_t lyr_utf8_invalid_at(const uint8_t *bytes, int64_t len);
LYR_RT_API LyrStr *lyr_str_from_utf8_lossy(const uint8_t *bytes, int64_t len);

/* A string of the first `count` bytes of a byte array (StringBuilder's): they are UTF-8, the
 * builder wrote them; `count` past the array is a panic. */
LYR_RT_API LyrStr *lyr_str_from_byte_array(const LyrArr *bytes, int64_t count);

/* Decimal text of an integer. */
LYR_RT_API LyrStr *lyr_str_from_int(int64_t value);
LYR_RT_API LyrStr *lyr_str_from_uint(uint64_t value);
/* "true" or "false". */
LYR_RT_API LyrStr *lyr_str_from_bool(bool value);
/* The shortest decimal text that reads back as the same double, as Python and Swift
 * write it: "1.0", "0.1", "-0.0", "100.0", "1e+16", "1.5e-07", "inf", "-inf", "nan". */
LYR_RT_API LyrStr *lyr_str_from_float(double value);
/* A float32's own shortest text: "0.1", where the double it widens to reads
 * "0.10000000149011612". */
LYR_RT_API LyrStr *lyr_str_from_float32(float value);
/* The character as a string of one code point, UTF-8 encoded. The value is a Unicode scalar
 * value by the type's invariant (numeric.h checks the one conversion that could break it). */
LYR_RT_API LyrStr *lyr_str_from_char(uint32_t value);
/* A float with a precision (spec 12 §2 rule 3): form 0 fixed, 1 with an exponent, 2 the
 * same in upper case, 3 fixed with the point moved two places right (a percentage, its `%` the
 * library's) — rounded half AWAY FROM ZERO on the exact binary value, by the runtime's own decimal
 * expansion, the same on every host. `nan` (`NAN`), `inf` and `-inf` keep
 * their words. */
LYR_RT_API LyrStr *lyr_str_float_text(double value, int64_t precision, int64_t form);
/* A byte array's bulk copies, for std.core's StringBuilder: a string's bytes into `bytes` from
 * `at` on, and the first `count` bytes of one array into another — memcpy, the ranges checked as
 * an index is. */
LYR_RT_API void lyr_bytes_put(LyrArr *bytes, int64_t at, const uint8_t *from, int64_t count);
LYR_RT_API void lyr_bytes_copy(LyrArr *into, const LyrArr *from, int64_t count);

/* An integer's decimal digits into an array from `at` on — an f-string's builder:
 * how many; the room, twenty bytes, is the caller's to have reserved, else a panic. */
LYR_RT_API int64_t lyr_bytes_put_int(LyrArr *bytes, int64_t at, int64_t value);
LYR_RT_API int64_t lyr_bytes_put_uint(LyrArr *bytes, int64_t at, uint64_t value);

/* The float a text names, the nearest one: a text whose form std.core checked — sign,
 * digits, '.', exponent, `inf`, `nan` — with the '_' between digits skipped; strtod and strtof round
 * correctly. A value beyond the range is an infinity, one below it a zero or a subnormal. */
LYR_RT_API double lyr_str_to_float64(const LyrStr *text);
LYR_RT_API float lyr_str_to_float32(const LyrStr *text);

/* Whether `p`'s bytes stand in `s` at byte `at` (false where they would run past it). */
static inline bool lyr_bytes_match_at(const uint8_t *s, int64_t slen, const uint8_t *p, int64_t plen, int64_t at) {
    return at >= 0 && at <= slen - plen && (plen == 0 || memcmp(s + at, p, (size_t)plen) == 0);
}
#define LYR_VIEW_MATCHES_AT(s, p, at) lyr_bytes_match_at((s).ptr, (s).len, (p).ptr, (p).len, (int64_t)(at))

/* The same search by the Two-Way algorithm (Crochemore and Perrin): linear in the text and the pattern
 * together, whatever the two hold. In string.c. */
LYR_RT_API int64_t lyr_bytes_find_two_way(const uint8_t *s, int64_t slen, const uint8_t *p, int64_t plen, int64_t from);

/* Where `p`'s bytes first stand in `s` at or after byte `from` (a negative `from` counts as 0), or -1:
 * memchr to each place the first byte stands, memcmp for the rest there — not memcmp at every place,
 * which cost `strings` a third of its time. That is a place times the pattern's length where the first
 * byte stands everywhere (`"aaab"` in `"aaaa…"`), so the bytes it compares are counted, and past twice
 * the text the rest is Two-Way's: an ordinary search keeps memchr's speed, none grows with the product.
 * The empty pattern stands at `from` while it is in `s`. */
static inline int64_t lyr_bytes_find(const uint8_t *s, int64_t slen, const uint8_t *p, int64_t plen, int64_t from) {
    if (from < 0) from = 0;
    if (plen == 0) return from <= slen ? from : -1;
    const int64_t last = slen - plen;
    int64_t budget = 2 * slen;
    while (from <= last) {
        const uint8_t *hit = memchr(s + from, p[0], (size_t)(last - from + 1));
        if (hit == NULL) return -1;
        const int64_t at = hit - s;
        if (plen == 1 || memcmp(hit + 1, p + 1, (size_t)(plen - 1)) == 0) return at;
        budget -= plen;
        if (budget < 0) return lyr_bytes_find_two_way(s, slen, p, plen, at + 1);
        from = at + 1;
    }
    return -1;
}
#define LYR_VIEW_FIND(s, p, from) lyr_bytes_find((s).ptr, (s).len, (p).ptr, (p).len, (int64_t)(from))

/* The eight bytes of a view from byte `i` as a word, the lowest first — what a hasher's `writeUint`
 * writes byte by byte, so a text hashed a word at a time hashes as it did a byte at a time. */
#define LYR_VIEW_WORD(v, i)                                                                         \
    __extension__({                                                                                 \
        const int64_t lyr_w_ = (i);                                                                 \
        LYR_CHECK_INDEX(lyr_w_, (v).len);                                                           \
        LYR_CHECK_INDEX(lyr_w_ + 7, (v).len);                                                       \
        uint64_t lyr_word_;                                                                         \
        memcpy(&lyr_word_, (v).ptr + lyr_w_, 8);                                                    \
        LYR_LITTLE_ENDIAN_WORD(lyr_word_);                                                          \
    })
#if defined(__BYTE_ORDER__) && __BYTE_ORDER__ == __ORDER_BIG_ENDIAN__
#  define LYR_LITTLE_ENDIAN_WORD(w) __builtin_bswap64(w)
#else
#  define LYR_LITTLE_ENDIAN_WORD(w) (w)
#endif

#endif
