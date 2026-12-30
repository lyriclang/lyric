/* lyr/simd.h against a scalar reference: every operation, element by element, over random and
 * edge values, for each element type and each length from 1 to 64.
 *
 * Without an argument: compares, prints "simd ok" and exits 0. Every other argument panics with
 * exit 101 and this first line:
 *   add      panic [LYR-RT0002]: arithmetic overflow in '+'    (int8, one element of 16)
 *   sub      panic [LYR-RT0002]: arithmetic overflow in '-'    (uint32)
 *   mul      panic [LYR-RT0002]: arithmetic overflow in '*'    (int16)
 *   mul64    panic [LYR-RT0002]: arithmetic overflow in '*'    (int64)
 *   sum      panic [LYR-RT0002]: arithmetic overflow in '+'    (int8 reduction)
 *   product  panic [LYR-RT0002]: arithmetic overflow in '*'    (int32 reduction)
 *   div0     panic [LYR-RT0001]: division by zero              (the last element)
 *   divmin   panic [LYR-RT0002]: arithmetic overflow in '/'
 *   load     panic [LYR-RT0003]                                (at + lanes past the length)
 *   store    panic [LYR-RT0003]
 *   partial  panic [LYR-RT0003]                                (at past the length)
 *   shuffle  panic [LYR-RT0003]: index 4 out of bounds for length 4
 *   storepartial  panic [LYR-RT0003]                          (a set element past the length)
 *   shift    the scalar shift's panic, count 16 on int16
 *   shifts   the same, count -1 on int32 */
#include "lyr/lyr.h"
#include "lyr/simd.h"
#include "check.h"

#include <math.h>
#include <string.h>

/* The comparisons of all element types in one translation unit take an optimizing C compiler many
 * minutes, so a build may take one part: SIMD_PART 0 is the panics alone, 1 to 10 the comparisons
 * of one element type, 11 every pair of the 8-bit types and the conversions. Without it: all. */
#ifndef SIMD_PART
#  define SIMD_PART (-1)
#endif
#define HAS(part) (SIMD_PART == -1 || SIMD_PART == (part))

#define SHAPE(T, tag, n) typedef struct { T v[n]; } tag##x##n
#define SHAPES(T, tag)                                                                              \
    SHAPE(T, tag, 1); SHAPE(T, tag, 2); SHAPE(T, tag, 4); SHAPE(T, tag, 8);                         \
    SHAPE(T, tag, 16); SHAPE(T, tag, 32); SHAPE(T, tag, 64)
SHAPES(int8_t, i8);
SHAPES(int16_t, i16);
SHAPES(int32_t, i32);
SHAPES(int64_t, i64);
SHAPES(uint8_t, u8);
SHAPES(uint16_t, u16);
SHAPES(uint32_t, u32);
SHAPES(uint64_t, u64);
SHAPES(float, f32);
SHAPES(double, f64);

/* --- The panics, with the runtime's own handlers ------------------------------------------------ */

static volatile int64_t zero = 0, one = 1;

static int64_t program(void) {
    const char *which = lyr_argv()[1];
    int64_t at = zero;
    if (strcmp(which, "add") == 0) {
        i8x16 a = {0}, b = {0};
        a.v[11] = 127;
        b.v[11] = (int8_t)one;
        a = LYR_VEC_ADD_I(a, b);
        return a.v[0];
    }
    if (strcmp(which, "sub") == 0) {
        u32x8 a = {0}, b = {0};
        b.v[5] = (uint32_t)one;
        a = LYR_VEC_SUB_I(a, b);
        return a.v[0];
    }
    if (strcmp(which, "mul") == 0) {
        i16x8 a = {0}, b = {0};
        a.v[7] = (int16_t)(200 * one);
        b.v[7] = 200;
        a = LYR_VEC_MUL_I(a, b);
        return a.v[0];
    }
    if (strcmp(which, "mul64") == 0) {
        i64x4 a = {0}, b = {0};
        a.v[2] = INT64_MAX * one;
        b.v[2] = 2;
        a = LYR_VEC_MUL_I(a, b);
        return a.v[0];
    }
    if (strcmp(which, "sum") == 0) {
        i8x4 a = {{100, 20, 8, (int8_t)(0 * one)}};
        return LYR_VEC_SUM_I(a);
    }
    if (strcmp(which, "product") == 0) {
        i32x4 a = {{65536, (int32_t)(65536 * one), 1, 1}};
        return LYR_VEC_PRODUCT_I(a);
    }
    if (strcmp(which, "div0") == 0) {
        i32x8 a = {0}, b = {{1, 1, 1, 1, 1, 1, 1, (int32_t)zero}};
        a = LYR_VEC_DIV_I(a, b);
        return a.v[0];
    }
    if (strcmp(which, "divmin") == 0) {
        i32x4 a = {{1, INT32_MIN, 1, 1}}, b = {{1, (int32_t)(-one), 1, 1}};
        a = LYR_VEC_DIV_I(a, b);
        return a.v[0];
    }
    if (strcmp(which, "shift") == 0) {
        i16x4 a = {{1, 2, 3, 4}};
        a = LYR_VEC_SHL_I(a, 16 * one);
        return a.v[0];
    }
    if (strcmp(which, "shifts") == 0) {
        i32x4 a = {{1, 2, 3, 4}}, by = {{0, 31, (int32_t)(-one), 2}};
        a = LYR_VEC_SHR_EACH_I(a, by);
        return a.v[0];
    }
    float data[10] = {0};
    f32x4 v = {0};
    if (strcmp(which, "load") == 0) {
        v = LYR_VEC_LOAD(v, data, at + 7, 10);
        return (int64_t)v.v[0];
    }
    if (strcmp(which, "store") == 0) {
        LYR_VEC_STORE(v, data, at - 1, 10);
        return (int64_t)data[0];
    }
    if (strcmp(which, "partial") == 0) {
        v = LYR_VEC_LOAD_PARTIAL(v, data, at + 11, 10);
        return (int64_t)v.v[0];
    }
    if (strcmp(which, "storepartial") == 0) {
        f32x4 all = LYR_VEC_PARTIAL_MASK(v, at, 10);
        LYR_VEC_STORE_PARTIAL(v, data, at + 8, 10, all);
        return (int64_t)data[0];
    }
    if (strcmp(which, "shuffle") == 0) {
        i32x4 a = {0};
        i64x4 from = {{0, 1, 4 * one, 3}};
        a = LYR_VEC_SHUFFLE(a, from);
        return a.v[0];
    }
    fprintf(stderr, "unknown argument %s\n", which);
    return 2;
}

/* --- The comparison --------------------------------------------------------------------------- */

/* From here on a failed check counts instead of ending the program, so the detection itself can
 * be compared: each macro above names these functions where it is used. */
static int overflows;
#define lyr_panic_overflow(op) ((void)(op), overflows++)

static uint64_t state = UINT64_C(0x9E3779B97F4A7C15);
static uint64_t next(void) {
    state ^= state << 13;
    state ^= state >> 7;
    state ^= state << 17;
    return state;
}

/* Half of the integers drawn are the values at the edges. */
#define DRAW_INT(T, max, min)                                                                       \
    static T draw_##T(void) {                                                                       \
        const uint64_t r = next();                                                                  \
        switch (r % 14) {                                                                           \
        case 0: return (T)0;                                                                        \
        case 1: return (T)1;                                                                        \
        case 2: return (T)-1;                                                                       \
        case 3: return (T)(max);                                                                    \
        case 4: return (T)(min);                                                                    \
        case 5: return (T)((max) - 1);                                                              \
        case 6: return (T)((min) + 1);                                                              \
        default: return (T)(r >> (8 + r % 50));                                                     \
        }                                                                                           \
    }
DRAW_INT(int8_t, INT8_MAX, INT8_MIN)
DRAW_INT(int16_t, INT16_MAX, INT16_MIN)
DRAW_INT(int32_t, INT32_MAX, INT32_MIN)
DRAW_INT(int64_t, INT64_MAX, INT64_MIN)
DRAW_INT(uint8_t, UINT8_MAX, 0)
DRAW_INT(uint16_t, UINT16_MAX, 0)
DRAW_INT(uint32_t, UINT32_MAX, 0)
DRAW_INT(uint64_t, UINT64_MAX, 0)

#define DRAW_FLOAT(T, U, ...)                                                                       \
    static T draw_##T(void) {                                                                       \
        static const U edge[] = {__VA_ARGS__};                                                      \
        const uint64_t r = next();                                                                  \
        U bits = (r & 1) ? edge[(r >> 1) % (sizeof edge / sizeof edge[0])] : (U)next();              \
        T x;                                                                                        \
        memcpy(&x, &bits, sizeof x);                                                                \
        if ((r & 2) && !(r & 1)) x = (T)((int64_t)(next() % 4001) - 2000) / (T)8;                   \
        return x;                                                                                   \
    }
/* 0, -0, 1, -1, 0.5, -0.5, 2.5, -2.5, inf, -inf, a quiet NaN, a negative one, a signalling one
 * with a payload, the smallest subnormal, its negative, the largest finite value, 2^23 + 0.5's
 * neighbourhood. */
DRAW_FLOAT(float, uint32_t, 0x00000000, 0x80000000, 0x3F800000, 0xBF800000, 0x3F000000, 0xBF000000,
           0x40200000, 0xC0200000, 0x7F800000, 0xFF800000, 0x7FC00000, 0xFFC00000, 0x7F800123,
           0x00000001, 0x80000001, 0x7F7FFFFF, 0x4B000001, 0x3EFFFFFF)
DRAW_FLOAT(double, uint64_t, 0x0000000000000000, 0x8000000000000000, 0x3FF0000000000000,
           0xBFF0000000000000, 0x3FE0000000000000, 0xBFE0000000000000, 0x4004000000000000,
           0xC004000000000000, 0x7FF0000000000000, 0xFFF0000000000000, 0x7FF8000000000000,
           0xFFF8000000000000, 0x7FF0000000000123, 0x0000000000000001, 0x8000000000000001,
           0x7FEFFFFFFFFFFFFF, 0x4330000000000001, 0x3FDFFFFFFFFFFFFF)

#define FILL(T, a)                                                                                  \
    for (int i = 0; i < (int)LYR_VEC_LANES_(a); i++) (a).v[i] = draw_##T()
#define SAME_BITS(x, y) (memcmp(&(x), &(y), sizeof(x)) == 0)
/* For + - * / and what is built of them, which NaN comes out is the processor's choice. */
#define SAME_NUMBER(x, y) (SAME_BITS(x, y) || ((x) != (x) && (y) != (y)))
#define ALL_SET(x) (memcmp(&(x), &ones, sizeof(x)) == 0)
#define ALL_CLEAR(x) (memcmp(&(x), &zeros, sizeof(x)) == 0)
#define EACH(a) for (int i = 0; i < (int)LYR_VEC_LANES_(a); i++)

/* What every element type has: compare, select, masks, memory, reordering. */
#define CHECK_COMMON(T, V)                                                                          \
    do {                                                                                            \
        enum { N = LYR_VEC_LANES_(a) };                                                             \
        T ones, zeros;                                                                              \
        memset(&ones, 0xFF, sizeof ones);                                                           \
        memset(&zeros, 0, sizeof zeros);                                                            \
        V lt = LYR_VEC_LT(a, b), eq = LYR_VEC_EQ(a, b), ge = LYR_VEC_GE(a, b);                      \
        V le = LYR_VEC_LE(a, b), gt = LYR_VEC_GT(a, b), ne = LYR_VEC_NE(a, b);                      \
        int64_t count = 0, first = -1;                                                              \
        EACH(a) {                                                                                   \
            CHECK(a.v[i] < b.v[i] ? ALL_SET(lt.v[i]) : ALL_CLEAR(lt.v[i]));                         \
            CHECK(a.v[i] <= b.v[i] ? ALL_SET(le.v[i]) : ALL_CLEAR(le.v[i]));                        \
            CHECK(a.v[i] > b.v[i] ? ALL_SET(gt.v[i]) : ALL_CLEAR(gt.v[i]));                         \
            CHECK(a.v[i] >= b.v[i] ? ALL_SET(ge.v[i]) : ALL_CLEAR(ge.v[i]));                        \
            CHECK(a.v[i] == b.v[i] ? ALL_SET(eq.v[i]) : ALL_CLEAR(eq.v[i]));                        \
            CHECK(a.v[i] != b.v[i] ? ALL_SET(ne.v[i]) : ALL_CLEAR(ne.v[i]));                        \
            if (a.v[i] < b.v[i]) {                                                                  \
                count++;                                                                            \
                if (first < 0) first = i;                                                           \
            }                                                                                       \
        }                                                                                           \
        CHECK(LYR_VEC_COUNT(lt) == count);                                                          \
        CHECK(LYR_VEC_FIRST(lt) == first);                                                          \
        CHECK(LYR_VEC_ANY(lt) == (count > 0));                                                      \
        CHECK(LYR_VEC_ALL(lt) == (count == N));                                                     \
        V picked = LYR_VEC_SELECT(lt, a, b), turned = LYR_VEC_REVERSE(a);                           \
        const int64_t by = (int64_t)(next() % 301) - 150;                                           \
        V rotated = LYR_VEC_ROTATE(a, by), shuffled;                              \
        struct { int64_t v[N]; } from;                                                              \
        EACH(a) from.v[i] = (int64_t)(next() % N);                                                        \
        shuffled = LYR_VEC_SHUFFLE(a, from);                                                        \
        V splat = LYR_VEC_SPLAT(a, a.v[0]), count_up = LYR_VEC_IOTA(a);                             \
        EACH(a) {                                                                                   \
            CHECK(SAME_BITS(picked.v[i], (a.v[i] < b.v[i] ? a : b).v[i]));                          \
            CHECK(SAME_BITS(turned.v[i], a.v[N - 1 - i]));                                          \
            CHECK(SAME_BITS(rotated.v[i], a.v[(((i + by) % N) + N) % N]));                          \
            CHECK(SAME_BITS(shuffled.v[i], a.v[from.v[i]]));                                   \
            CHECK(SAME_BITS(splat.v[i], a.v[0]));                                                   \
            CHECK(count_up.v[i] == (T)i);                                                           \
        }                                                                                           \
        V low_half = LYR_VEC_INTERLEAVE_LOW(a, b), high_half = LYR_VEC_INTERLEAVE_HIGH(a, b);       \
        for (int i = 0; i < 2 * N; i++) {                                                           \
            const V *half = i < N ? &low_half : &high_half;                                         \
            CHECK(memcmp(&half->v[i % N], &(i & 1 ? &b : &a)->v[i / 2], sizeof(T)) == 0);           \
        }                                                                                           \
        /* A mask's bits come through every move and every choice unchanged. */                     \
        V m1 = LYR_VEC_REVERSE(lt), m2 = LYR_VEC_ROTATE(m1, by), m3 = LYR_VEC_SHUFFLE(m2, from);    \
        V m4 = LYR_VEC_INTERLEAVE_LOW(m3, lt), m5 = LYR_VEC_INTERLEAVE_HIGH(m3, lt);                \
        V m6 = LYR_VEC_SELECT(m4, m5, lt), m7 = LYR_VEC_AND(m6, m3), m8 = LYR_VEC_OR(m7, m4);       \
        V m9 = LYR_VEC_XOR(m8, m5), mn = LYR_VEC_NOT(m9);                                           \
        const V *moved[] = {&m1, &m2, &m3, &m4, &m5, &m6, &m7, &m8, &m9, &mn};                      \
        for (int k = 0; k < (int)(sizeof moved / sizeof moved[0]); k++)                             \
            EACH(a) CHECK(ALL_SET(moved[k]->v[i]) || ALL_CLEAR(moved[k]->v[i]));                    \
        /* Load and store at every offset, so most are unaligned. */                                \
        static T memory[3 * 64 + 8];                                                                \
        const int64_t len = N + (int64_t)(next() % 8), at = (int64_t)(next() % (len - N + 1));      \
        memset(memory, 0, sizeof memory);                                                           \
        LYR_VEC_STORE(a, memory, at, len);                                                          \
        V back = LYR_VEC_LOAD(a, memory, at, len);                                                  \
        CHECK(memcmp(back.v, a.v, sizeof a.v) == 0);                                                \
        CHECK(memcmp(memory + at, a.v, sizeof a.v) == 0);                                           \
        const int64_t rest = (int64_t)(next() % (len + 1));                                         \
        V part = LYR_VEC_LOAD_PARTIAL(a, memory, rest, len);                                        \
        V mask = LYR_VEC_PARTIAL_MASK(a, rest, len);                                                \
        EACH(a) {                                                                                   \
            const int taken = i < len - rest;                                                       \
            CHECK(taken ? ALL_SET(mask.v[i]) : ALL_CLEAR(mask.v[i]));                               \
            CHECK(taken ? SAME_BITS(part.v[i], memory[rest + i]) : ALL_CLEAR(part.v[i]));           \
        }                                                                                           \
        /* A partial store writes the set elements and nothing else: the rest after loadPartial,    \
         * and any mask a comparison gives. */                                                      \
        static T target[3 * 64 + 8];                                                                \
        const int64_t to = (int64_t)(next() % (len - N + 1));                                       \
        const V *masks[] = {&mask, &lt};                                                            \
        const int64_t places[] = {rest, to};                                                        \
        for (int k = 0; k < 2; k++) {                                                               \
            memset(target, 0x5A, sizeof target);                                                    \
            LYR_VEC_STORE_PARTIAL(a, target, places[k], len, *masks[k]);                            \
            for (int64_t p = 0; p < (int64_t)(sizeof target / sizeof target[0]); p++) {             \
                const int64_t lane = p - places[k];                                                 \
                T untouched;                                                                        \
                memset(&untouched, 0x5A, sizeof untouched);                                         \
                const int written = lane >= 0 && lane < N && ALL_SET(masks[k]->v[lane]);            \
                CHECK(memcmp(&target[p], written ? &a.v[lane] : &untouched, sizeof(T)) == 0);       \
            }                                                                                       \
        }                                                                                           \
    } while (0)

/* Pairwise, written as halves rather than as levels: the same tree for a power of two. */
#define HALVES(T, name, combine)                                                                    \
    static T name(const T *x, int n) {                                                              \
        if (n == 1) return x[0];                                                                    \
        const T left = name(x, n / 2), right = name(x + n / 2, n / 2);                              \
        return combine;                                                                             \
    }
HALVES(float, sum_float, left + right)
HALVES(float, product_float, left * right)
HALVES(float, min_float, LYR_FLOAT_MIN(left, right))
HALVES(float, max_float, LYR_FLOAT_MAX(left, right))
HALVES(double, sum_double, left + right)
HALVES(double, product_double, left * right)
HALVES(double, min_double, LYR_FLOAT_MIN(left, right))
HALVES(double, max_double, LYR_FLOAT_MAX(left, right))

#define CHECK_FLOAT(T, V)                                                                           \
    static void check_##V(void) {                                                                   \
        for (int round = 0; round < 300; round++) {                                                 \
            V a, b, c;                                                                              \
            FILL(T, a); FILL(T, b); FILL(T, c);                                                     \
            if (round % 4 == 0) EACH(a) if (next() & 1) b.v[i] = a.v[i];                            \
            CHECK_COMMON(T, V);                                                                     \
            V add = LYR_VEC_ADD_F(a, b), sub = LYR_VEC_SUB_F(a, b), mul = LYR_VEC_MUL_F(a, b);      \
            V div = LYR_VEC_DIV_F(a, b), rem = LYR_VEC_REM_F(a, b), neg = LYR_VEC_NEG_F(a);         \
            V min = LYR_VEC_MIN_F(a, b), max = LYR_VEC_MAX_F(a, b), abs = LYR_VEC_ABS_F(a);         \
            V root = LYR_VEC_SQRT_F(a), down = LYR_VEC_FLOOR_F(a), up = LYR_VEC_CEIL_F(a);          \
            V near = LYR_VEC_ROUND_F(a), cut = LYR_VEC_TRUNC_F(a), fused = LYR_VEC_FMA_F(a, b, c);  \
            EACH(a) {                                                                               \
                const T x = a.v[i], y = b.v[i], z = c.v[i];                                         \
                T r;                                                                                \
                r = x + y; CHECK(SAME_NUMBER(add.v[i], r));                                         \
                r = x - y; CHECK(SAME_NUMBER(sub.v[i], r));                                         \
                r = x * y; CHECK(SAME_NUMBER(mul.v[i], r));                                         \
                r = x / y; CHECK(SAME_NUMBER(div.v[i], r));                                         \
                r = (T)fmod(x, y); CHECK(SAME_NUMBER(rem.v[i], r));                                 \
                r = -x; CHECK(SAME_BITS(neg.v[i], r));                                              \
                r = LYR_FLOAT_MIN(x, y); CHECK(SAME_BITS(min.v[i], r));                             \
                r = LYR_FLOAT_MAX(x, y); CHECK(SAME_BITS(max.v[i], r));                             \
                r = LYR_FLOAT_ABS(x); CHECK(SAME_BITS(abs.v[i], r));                                \
                r = LYR_FLOAT_SQRT(x); CHECK(SAME_NUMBER(root.v[i], r));                              \
                r = LYR_FLOAT_FLOOR(x); CHECK(SAME_NUMBER(down.v[i], r));                             \
                r = LYR_FLOAT_CEIL(x); CHECK(SAME_NUMBER(up.v[i], r));                                \
                r = LYR_FLOAT_ROUND(x); CHECK(SAME_NUMBER(near.v[i], r));                             \
                r = LYR_FLOAT_TRUNC(x); CHECK(SAME_NUMBER(cut.v[i], r));                              \
                r = LYR_FLOAT_FMA(x, y, z); CHECK(SAME_NUMBER(fused.v[i], r));                        \
            }                                                                                       \
            enum { N = LYR_VEC_LANES_(a) };                                                         \
            T got, want;                                                                            \
            got = LYR_VEC_SUM_F(a); want = sum_##T(a.v, N); CHECK(SAME_NUMBER(got, want));          \
            got = LYR_VEC_PRODUCT_F(a); want = product_##T(a.v, N); CHECK(SAME_NUMBER(got, want));  \
            got = LYR_VEC_MIN_ELEMENT_F(a); want = min_##T(a.v, N); CHECK(SAME_NUMBER(got, want));  \
            got = LYR_VEC_MAX_ELEMENT_F(a); want = max_##T(a.v, N); CHECK(SAME_NUMBER(got, want));  \
        }                                                                                           \
    }

/* One checked operation: the elements are computed and the panic comes exactly where the scalar
 * operator would have panicked in some element. */
#define CHECK_OP(T, V, macro, builtin)                                                              \
    do {                                                                                            \
        V x_ = a, y_ = b;                                                                           \
        if (next() & 1) EACH(x_) { /* mostly small, so that whole vectors stay in range */          \
            x_.v[i] = (T)(next() % 8);                                                              \
            y_.v[i] = (T)(next() % 4);                                                              \
            if (i == (int)(next() % LYR_VEC_LANES_(x_))) x_.v[i] = a.v[i];                          \
        }                                                                                           \
        int want = 0;                                                                               \
        V expected;                                                                                 \
        EACH(x_) want |= builtin(x_.v[i], y_.v[i], &expected.v[i]);                                 \
        overflows = 0;                                                                              \
        V got = macro(x_, y_);                                                                      \
        CHECK((overflows != 0) == want);                                                            \
        CHECK(memcmp(got.v, expected.v, sizeof got.v) == 0);                                        \
    } while (0)

#define CHECK_INT(T, V)                                                                             \
    static void check_##V(void) {                                                                   \
        for (int round = 0; round < 300; round++) {                                                 \
            V a, b;                                                                                 \
            FILL(T, a); FILL(T, b);                                                                 \
            if (round % 4 == 0) EACH(a) if (next() & 1) b.v[i] = a.v[i];                            \
            CHECK_COMMON(T, V);                                                                     \
            CHECK_OP(T, V, LYR_VEC_ADD_I, __builtin_add_overflow);                                  \
            CHECK_OP(T, V, LYR_VEC_SUB_I, __builtin_sub_overflow);                                  \
            CHECK_OP(T, V, LYR_VEC_MUL_I, __builtin_mul_overflow);                                  \
            const int width = (int)sizeof(T) * 8;                                                   \
            const int amount = (int)(next() % width);                                               \
            V counts;                                                                               \
            EACH(counts) counts.v[i] = (T)(next() % width);                                         \
            V left = LYR_VEC_SHL_I(a, amount), right = LYR_VEC_SHR_I(a, amount);                    \
            V lefts = LYR_VEC_SHL_EACH_I(a, counts), rights = LYR_VEC_SHR_EACH_I(a, counts);        \
            EACH(a) {                                                                               \
                const T x = a.v[i], n = counts.v[i];                                                \
                CHECK(left.v[i] == (T)((uint64_t)x << amount));                                     \
                CHECK(right.v[i] == (T)(x >> amount));                                              \
                CHECK(lefts.v[i] == (T)((uint64_t)x << (int)n));                                    \
                CHECK(rights.v[i] == (T)(x >> (int)n));                                             \
            }                                                                                       \
            V add = LYR_VEC_ADD_WRAP_I(a, b), sub = LYR_VEC_SUB_WRAP_I(a, b);                       \
            V mul = LYR_VEC_MUL_WRAP_I(a, b), min = LYR_VEC_MIN_I(a, b), max = LYR_VEC_MAX_I(a, b); \
            V both = LYR_VEC_AND(a, b), either = LYR_VEC_OR(a, b), differ = LYR_VEC_XOR(a, b);      \
            V flipped = LYR_VEC_NOT(a), d = b;                                                      \
            EACH(d) if (d.v[i] == 0 || d.v[i] == (T)-1) d.v[i] = 3;                                 \
            V quotient = LYR_VEC_DIV_I(a, d), remainder = LYR_VEC_REM_I(a, d);                      \
            T and_ = a.v[0], or_ = a.v[0], xor_ = a.v[0], low = a.v[0], high = a.v[0];              \
            uint64_t sum = 0, product = 1;                                                          \
            __int128 exact = 0;                                                                     \
            EACH(a) {                                                                               \
                const T x = a.v[i], y = b.v[i];                                                     \
                CHECK(add.v[i] == (T)((uint64_t)x + (uint64_t)y));                                  \
                CHECK(sub.v[i] == (T)((uint64_t)x - (uint64_t)y));                                  \
                CHECK(mul.v[i] == (T)((uint64_t)x * (uint64_t)y));                                  \
                CHECK(min.v[i] == (x < y ? x : y));                                                 \
                CHECK(max.v[i] == (x > y ? x : y));                                                 \
                CHECK(both.v[i] == (T)(x & y));                                                     \
                CHECK(either.v[i] == (T)(x | y));                                                   \
                CHECK(differ.v[i] == (T)(x ^ y));                                                   \
                CHECK(flipped.v[i] == (T)~x);                                                       \
                CHECK(quotient.v[i] == (T)(x / d.v[i]));                                            \
                CHECK(remainder.v[i] == (T)(x % d.v[i]));                                           \
                if (i > 0) {                                                                        \
                    and_ &= x; or_ |= x; xor_ ^= x;                                                 \
                    if (x < low) low = x;                                                           \
                    if (x > high) high = x;                                                         \
                }                                                                                   \
                sum += (uint64_t)x;                                                                 \
                product *= (uint64_t)x;                                                             \
                exact += x;                                                                         \
            }                                                                                       \
            CHECK(LYR_VEC_AND_ELEMENTS(a) == and_);                                                 \
            CHECK(LYR_VEC_OR_ELEMENTS(a) == or_);                                                   \
            CHECK(LYR_VEC_XOR_ELEMENTS(a) == xor_);                                                 \
            CHECK(LYR_VEC_MIN_ELEMENT_I(a) == low);                                                 \
            CHECK(LYR_VEC_MAX_ELEMENT_I(a) == high);                                                \
            CHECK(LYR_VEC_SUM_WRAP_I(a) == (T)sum);                                                 \
            CHECK(LYR_VEC_PRODUCT_WRAP_I(a) == (T)product);                                         \
            /* uint64 elements sum to less than 2^70, which the signed reference holds. */         \
            overflows = 0;                                                                          \
            const T total = LYR_VEC_SUM_I(a);                                                       \
            CHECK((overflows != 0) == ((__int128)(T)exact != exact));                               \
            CHECK(total == (T)exact);                                                               \
        }                                                                                           \
    }

#define FOR_LENGTHS(M, T, tag)                                                                      \
    M(T, tag##x1) M(T, tag##x2) M(T, tag##x4) M(T, tag##x8)                                         \
    M(T, tag##x16) M(T, tag##x32) M(T, tag##x64)
#if HAS(1)
FOR_LENGTHS(CHECK_INT, int8_t, i8)
#endif
#if HAS(2)
FOR_LENGTHS(CHECK_INT, int16_t, i16)
#endif
#if HAS(3)
FOR_LENGTHS(CHECK_INT, int32_t, i32)
#endif
#if HAS(4)
FOR_LENGTHS(CHECK_INT, int64_t, i64)
#endif
#if HAS(5)
FOR_LENGTHS(CHECK_INT, uint8_t, u8)
#endif
#if HAS(6)
FOR_LENGTHS(CHECK_INT, uint16_t, u16)
#endif
#if HAS(7)
FOR_LENGTHS(CHECK_INT, uint32_t, u32)
#endif
#if HAS(8)
FOR_LENGTHS(CHECK_INT, uint64_t, u64)
#endif
#if HAS(9)
FOR_LENGTHS(CHECK_FLOAT, float, f32)
#endif
#if HAS(10)
FOR_LENGTHS(CHECK_FLOAT, double, f64)
#endif

/* Every pair of int8 and of uint8, sixteen at a time: the detection has no other cases. */
#define CHECK_EVERY_PAIR(T, V, low)                                                                 \
    static void every_##V(void) {                                                                   \
        for (int x = 0; x < 256; x++)                                                               \
            for (int y = 0; y < 256; y += 16) {                                                     \
                V a, b;                                                                             \
                EACH(a) {                                                                           \
                    a.v[i] = (T)(x + (low));                                                        \
                    b.v[i] = (T)(y + i + (low));                                                    \
                }                                                                                   \
                int want_add = 0, want_sub = 0, want_mul = 0;                                       \
                T scalar;                                                                           \
                EACH(a) {                                                                           \
                    want_add |= __builtin_add_overflow(a.v[i], b.v[i], &scalar);                    \
                    want_sub |= __builtin_sub_overflow(a.v[i], b.v[i], &scalar);                    \
                    want_mul |= __builtin_mul_overflow(a.v[i], b.v[i], &scalar);                    \
                }                                                                                   \
                V r;                                                                                \
                overflows = 0; r = LYR_VEC_ADD_I(a, b); CHECK((overflows != 0) == want_add);        \
                overflows = 0; r = LYR_VEC_SUB_I(a, b); CHECK((overflows != 0) == want_sub);        \
                overflows = 0; r = LYR_VEC_MUL_I(a, b); CHECK((overflows != 0) == want_mul);        \
                (void)r;                                                                            \
            }                                                                                       \
    }
#if HAS(11)
CHECK_EVERY_PAIR(int8_t, i8x16, -128)
CHECK_EVERY_PAIR(uint8_t, u8x16, 0)
#endif

#if HAS(11)
static void check_conversions(void) {
    for (int round = 0; round < 300; round++) {
        f32x8 f;
        i64x8 wide;
        FILL(float, f);
        FILL(int64_t, wide);
        i8x8 narrow = {0};
        u32x8 bits = {0};
        f64x8 d = {0};
        narrow = LYR_VEC_CAST_F_TO_I(narrow, f);
        i8x8 cut = LYR_VEC_CAST(narrow, wide);
        d = LYR_VEC_CAST(d, f);
        bits = LYR_VEC_BITCAST(bits, f);
        EACH(f) {
            CHECK(narrow.v[i] == lyr_f64_to_i8(f.v[i]));
            CHECK(cut.v[i] == (int8_t)wide.v[i]);
            double w = f.v[i];
            CHECK(SAME_NUMBER(d.v[i], w));
            CHECK(memcmp(&bits.v[i], &f.v[i], 4) == 0);
        }
    }
}
#endif

#define RUN(T, V) check_##V();
static void compare(void) {
#if HAS(1)
    FOR_LENGTHS(RUN, int8_t, i8)
#endif
#if HAS(2)
    FOR_LENGTHS(RUN, int16_t, i16)
#endif
#if HAS(3)
    FOR_LENGTHS(RUN, int32_t, i32)
#endif
#if HAS(4)
    FOR_LENGTHS(RUN, int64_t, i64)
#endif
#if HAS(5)
    FOR_LENGTHS(RUN, uint8_t, u8)
#endif
#if HAS(6)
    FOR_LENGTHS(RUN, uint16_t, u16)
#endif
#if HAS(7)
    FOR_LENGTHS(RUN, uint32_t, u32)
#endif
#if HAS(8)
    FOR_LENGTHS(RUN, uint64_t, u64)
#endif
#if HAS(9)
    FOR_LENGTHS(RUN, float, f32)
#endif
#if HAS(10)
    FOR_LENGTHS(RUN, double, f64)
#endif
#if HAS(11)
    every_i8x16();
    every_u8x16();
    check_conversions();
#endif
}

static int64_t panics(void) { return program(); }

int main(int argc, char **argv) {
    if (argc > 1) return lyr_run_main(argc, argv, panics);
    compare();
    puts("simd ok");
    return 0;
}
