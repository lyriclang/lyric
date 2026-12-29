/* The number tower's operations that are not a plain C operator:
 * shifts that panic on a count the type cannot take, the wrap operators, a float to an integer
 * that saturates, and the check behind `uint32 as char`. Everything here is a macro or a
 * `static inline` so a site costs a compare and a never-taken branch, as the checked arithmetic
 * in panic.h does. */
#ifndef LYR_NUMERIC_H
#define LYR_NUMERIC_H

#include <stdint.h>
#include "lyr/panic.h"

/* A shift by a negative count or by the width of the type or more panics (no silent
 * masking, which is what the hardware would do). Bits shifted out are gone — that is a shift,
 * not an overflow. `T` is the operand type, `U` its unsigned twin, `bits` its width: a left
 * shift computes in unsigned arithmetic, where C defines what a signed shift into the sign bit
 * leaves undefined; a right shift of a signed value is arithmetic on every compiler this
 * toolchain drives. A negative count is a huge unsigned one, so one compare covers both.
 *
 * The count is an integer of ANY type (lyric-spec 03 §1.6 rule 2) and is checked in its own:
 * converted to `T` first, 300 on an 8-bit operand was 44 and passed. Widened to 64 bits it
 * keeps its sign, so the one compare still covers a negative count. */
LYR_RT_API LYR_NORETURN void lyr_panic_shift(int64_t count, int bits);
#define LYR_CHECKED_SHL(T, U, bits, a, b)                                                           \
    __extension__({                                                                                 \
        T lyr_a_ = (a);                                                                             \
        __typeof__(b) lyr_b_ = (b);                                                                 \
        if (LYR_UNLIKELY((uint64_t)lyr_b_ >= (bits))) lyr_panic_shift((int64_t)lyr_b_, (bits));    \
        (T)(U)((uint64_t)(U)lyr_a_ << (unsigned)lyr_b_);                                            \
    })
#define LYR_CHECKED_SHR(T, U, bits, a, b)                                                           \
    __extension__({                                                                                 \
        T lyr_a_ = (a);                                                                             \
        __typeof__(b) lyr_b_ = (b);                                                                 \
        if (LYR_UNLIKELY((uint64_t)lyr_b_ >= (bits))) lyr_panic_shift((int64_t)lyr_b_, (bits));    \
        (T)(lyr_a_ >> (unsigned)lyr_b_);                                                            \
    })

/* `+%` `-%` `*%`: two's-complement wrap at the type's width. The arithmetic is done in
 * uint64_t, where C defines the wrap, and the result reduced to the width by the conversion —
 * which C defines for the unsigned twin, and clang and gcc define as the same reduction for the
 * signed type. In 64 bits also so that a narrow multiplication never promotes to a signed int
 * and overflows there (uint16 * uint16 is an int product in C). */
#define LYR_WRAP_ADD(T, U, a, b) ((T)(U)((uint64_t)(U)(a) + (uint64_t)(U)(b)))
#define LYR_WRAP_SUB(T, U, a, b) ((T)(U)((uint64_t)(U)(a) - (uint64_t)(U)(b)))
#define LYR_WRAP_MUL(T, U, a, b) ((T)(U)((uint64_t)(U)(a) * (uint64_t)(U)(b)))

/* std.core's number natives: whether + - * leave the operand type, and
 * the result wrapped to it — what the builtin stores either way, the `+%` of a builtin —, the bit
 * counts, the rotation. One macro each serves every integer type, through the operand's own type
 * and width; the operand's bits are taken zero-extended (a negative narrow value would
 * sign-extend into the upper bits). */
#define LYR_ADD_OVERFLOWS(a, b) LYR_OVERFLOWS_(__builtin_add_overflow, a, b)
#define LYR_SUB_OVERFLOWS(a, b) LYR_OVERFLOWS_(__builtin_sub_overflow, a, b)
#define LYR_MUL_OVERFLOWS(a, b) LYR_OVERFLOWS_(__builtin_mul_overflow, a, b)
#define LYR_OVERFLOWS_(builtin, a, b)                                                               \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_result_;                                                             \
        builtin((a), (b), &lyr_result_);                                                            \
    })
#define LYR_ADD_WRAPPING(a, b) LYR_WRAPPING_(__builtin_add_overflow, a, b)
#define LYR_SUB_WRAPPING(a, b) LYR_WRAPPING_(__builtin_sub_overflow, a, b)
#define LYR_MUL_WRAPPING(a, b) LYR_WRAPPING_(__builtin_mul_overflow, a, b)
#define LYR_WRAPPING_(builtin, a, b)                                                                \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_result_;                                                             \
        (void)builtin((a), (b), &lyr_result_);                                                      \
        lyr_result_;                                                                                \
    })
/* `v as U` where U is a type parameter's: the operand converted to the type of `like`,
 * which is not evaluated — std.core reads a digit into the integer type it parses. */
#define LYR_CONVERT(v, like) ((LYR_VALUE_TYPE_(like))(v))

/* A float's bits: a `float` its 64, a `float32` its 32 in the low ones — and back, from the
 * low 32 for a `float32`. */
#define LYR_FLOAT_BITS(x)                                                                           \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(x) lyr_f_ = (x);                                                            \
        uint64_t lyr_b_ = 0;                                                                        \
        if (sizeof(lyr_f_) == 4) {                                                                  \
            uint32_t lyr_n_;                                                                        \
            __builtin_memcpy(&lyr_n_, &lyr_f_, 4);                                                  \
            lyr_b_ = lyr_n_;                                                                        \
        } else {                                                                                    \
            __builtin_memcpy(&lyr_b_, &lyr_f_, 8);                                                  \
        }                                                                                           \
        lyr_b_;                                                                                     \
    })
#define LYR_FLOAT_FROM_BITS(bits, like)                                                             \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(like) lyr_f_;                                                               \
        uint64_t lyr_b_ = (bits);                                                                   \
        if (sizeof(lyr_f_) == 4) {                                                                  \
            uint32_t lyr_n_ = (uint32_t)lyr_b_;                                                     \
            __builtin_memcpy(&lyr_f_, &lyr_n_, 4);                                                  \
        } else {                                                                                    \
            __builtin_memcpy(&lyr_f_, &lyr_b_, 8);                                                  \
        }                                                                                           \
        lyr_f_;                                                                                     \
    })
/* IEEE 754 totalOrder as an unsigned key: a positive value's bits with the sign set, a negative
 * one's flipped whole — so -NaN < -inf < ... < -0.0 < 0.0 < ... < inf < NaN compares as the keys do. */
#define LYR_TOTAL_ORDER_KEY(x)                                                                      \
    __extension__({                                                                                 \
        uint64_t lyr_k_ = LYR_FLOAT_BITS(x);                                                        \
        const uint64_t lyr_sign_ = sizeof(x) == 4 ? UINT64_C(0x80000000) : UINT64_C(0x8000000000000000); \
        const uint64_t lyr_all_ = sizeof(x) == 4 ? UINT64_C(0xFFFFFFFF) : UINT64_MAX;              \
        (lyr_k_ & lyr_sign_) ? (~lyr_k_ & lyr_all_) : (lyr_k_ | lyr_sign_);                         \
    })
#define LYR_WIDTH_(x) ((int64_t)(sizeof(x) * 8))
#define LYR_MASK_(x) (sizeof(x) == 8 ? UINT64_MAX : ((UINT64_C(1) << (sizeof(x) * 8)) - 1))
#define LYR_BITS_(x) ((uint64_t)(x) & LYR_MASK_(x))
#define LYR_CLZ(x)                                                                                  \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(x) lyr_x_ = (x);                                                            \
        lyr_x_ == 0 ? LYR_WIDTH_(lyr_x_)                                                            \
                    : (int64_t)__builtin_clzll(LYR_BITS_(lyr_x_)) - (64 - LYR_WIDTH_(lyr_x_));     \
    })
#define LYR_CTZ(x)                                                                                  \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(x) lyr_x_ = (x);                                                            \
        lyr_x_ == 0 ? LYR_WIDTH_(lyr_x_) : (int64_t)__builtin_ctzll(LYR_BITS_(lyr_x_));             \
    })
#define LYR_POPCOUNT(x) ((int64_t)__builtin_popcountll(LYR_BITS_(x)))
/* A rotation by any count, taken modulo the width; a negative one turns the other way. */
#define LYR_ROTL(x, n)                                                                              \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(x) lyr_x_ = (x);                                                            \
        const int64_t lyr_w_ = LYR_WIDTH_(lyr_x_);                                                  \
        const int64_t lyr_s_ = (((int64_t)(n) % lyr_w_) + lyr_w_) % lyr_w_;                        \
        const uint64_t lyr_b_ = LYR_BITS_(lyr_x_);                                                  \
        lyr_s_ == 0 ? lyr_x_                                                                        \
                    : (LYR_VALUE_TYPE_(x))(((lyr_b_ << lyr_s_) | (lyr_b_ >> (lyr_w_ - lyr_s_)))     \
                                           & LYR_MASK_(lyr_x_));                                    \
    })

/* std.core's floating-point operations, one macro each for both widths. They are C builtins, so
 * the C compiler puts the processor's instruction in place where it has one.
 *
 * The roundings and the square root compute a float32 by way of double, which is exact for all of
 * them; the C compiler narrows the pair of conversions to the single-precision instruction. */
/* '__builtin_sqrt' keeps a call of the C library for the sake of errno, which nothing here reads;
 * the elementwise builtin is the instruction alone. A compiler without it takes the former. */
#if __has_builtin(__builtin_elementwise_sqrt)
#  define LYR_SQRT_(x) __builtin_elementwise_sqrt(x)
#else
#  define LYR_SQRT_(x) __builtin_sqrt(x)
#endif
#define LYR_FLOAT_SQRT(x) ((LYR_VALUE_TYPE_(x))LYR_SQRT_((double)(x)))
#define LYR_FLOAT_FLOOR(x) ((LYR_VALUE_TYPE_(x))__builtin_floor((double)(x)))
#define LYR_FLOAT_CEIL(x) ((LYR_VALUE_TYPE_(x))__builtin_ceil((double)(x)))
#define LYR_FLOAT_ROUND(x) ((LYR_VALUE_TYPE_(x))__builtin_round((double)(x)))
#define LYR_FLOAT_TRUNC(x) ((LYR_VALUE_TYPE_(x))__builtin_trunc((double)(x)))

/* The NaN tests are on the bits, so that no assumption about NaN can take them away. */
static inline __attribute__((always_inline)) int lyr_nan_f64(double x) {
    uint64_t b;
    __builtin_memcpy(&b, &x, 8);
    return (b << 1) > UINT64_C(0xFFE0000000000000);
}
static inline __attribute__((always_inline)) int lyr_nan_f32(float x) {
    uint32_t b;
    __builtin_memcpy(&b, &x, 4);
    return (b << 1) > UINT32_C(0xFF000000);
}

/* A magnitude; a NaN stays as it is, its sign with it. */
static inline __attribute__((always_inline)) double lyr_abs_f64(double x) {
    return lyr_nan_f64(x) ? x : __builtin_fabs(x);
}
static inline __attribute__((always_inline)) float lyr_abs_f32(float x) {
    return lyr_nan_f32(x) ? x : __builtin_fabsf(x);
}
#define LYR_FLOAT_ABS(x) _Generic((x), float: lyr_abs_f32, double: lyr_abs_f64)(x)

/* The lesser and the greater, the same in either order: the quiet NaN where either side is NaN;
 * of two equal values — which differ in their bits only as -0.0 and 0.0 do — the one with the
 * sign (the lesser) or without it (the greater). */
#define LYR_EXTREME_(name, T, U, nan, is_nan, better, join)                                        \
    static inline __attribute__((always_inline)) T name(T a, T b) {                                \
        if (is_nan(a) || is_nan(b)) return nan;                                                    \
        if (a better b) return a;                                                                  \
        if (b better a) return b;                                                                  \
        U x, y;                                                                                    \
        __builtin_memcpy(&x, &a, sizeof x);                                                        \
        __builtin_memcpy(&y, &b, sizeof y);                                                        \
        x = x join y;                                                                              \
        __builtin_memcpy(&a, &x, sizeof a);                                                        \
        return a;                                                                                  \
    }
LYR_EXTREME_(lyr_min_f64, double, uint64_t, __builtin_nan(""), lyr_nan_f64, <, |)
LYR_EXTREME_(lyr_max_f64, double, uint64_t, __builtin_nan(""), lyr_nan_f64, >, &)
LYR_EXTREME_(lyr_min_f32, float, uint32_t, __builtin_nanf(""), lyr_nan_f32, <, |)
LYR_EXTREME_(lyr_max_f32, float, uint32_t, __builtin_nanf(""), lyr_nan_f32, >, &)
#undef LYR_EXTREME_
#define LYR_FLOAT_MIN(a, b) _Generic((a), float: lyr_min_f32, double: lyr_min_f64)((a), (b))
#define LYR_FLOAT_MAX(a, b) _Generic((a), float: lyr_max_f32, double: lyr_max_f64)((a), (b))

/* a * b + c with one rounding: the processor's instruction where the target has it, else the
 * runtime's software form (third_party/musl-math). A NaN result is the quiet NaN, so that the
 * bits do not depend on which of the two computed it. */
#if defined(__FMA__) || defined(__aarch64__)
#  define LYR_FMA_F64_(a, b, c) __builtin_fma((a), (b), (c))
#  define LYR_FMA_F32_(a, b, c) __builtin_fmaf((a), (b), (c))
#else
double lyr_fma(double x, double y, double z);
float lyr_fmaf(float x, float y, float z);
#  define LYR_FMA_F64_(a, b, c) lyr_fma((a), (b), (c))
#  define LYR_FMA_F32_(a, b, c) lyr_fmaf((a), (b), (c))
#endif
static inline __attribute__((always_inline)) double lyr_fma_f64(double a, double b, double c) {
    double r = LYR_FMA_F64_(a, b, c);
    return lyr_nan_f64(r) ? __builtin_nan("") : r;
}
static inline __attribute__((always_inline)) float lyr_fma_f32(float a, float b, float c) {
    float r = LYR_FMA_F32_(a, b, c);
    return lyr_nan_f32(r) ? __builtin_nanf("") : r;
}
#define LYR_FLOAT_FMA(a, b, c) _Generic((a), float: lyr_fma_f32, double: lyr_fma_f64)((a), (b), (c))

/* A float to an integer: toward zero; beyond the range, the nearest bound;
 * NaN gives 0. C leaves an out-of-range conversion undefined, so the bounds are tested first,
 * on the double, against the first value OUTSIDE the range in each direction — those are exact
 * doubles for every width, except that -2^63 - 1 is not, and -2^63 itself is INT64_MIN. A
 * float32 source converts to double first, exactly. */
#define LYR_SATURATE_(name, T, low, high, min, max)                                                 \
    static inline T name(double x) {                                                                \
        if (x != x) return 0;                                                                       \
        if (x >= (high)) return (max);                                                              \
        if (x <= (low)) return (min);                                                               \
        return (T)x;                                                                                \
    }
LYR_SATURATE_(lyr_f64_to_i8, int8_t, -129.0, 128.0, INT8_MIN, INT8_MAX)
LYR_SATURATE_(lyr_f64_to_i16, int16_t, -32769.0, 32768.0, INT16_MIN, INT16_MAX)
LYR_SATURATE_(lyr_f64_to_i32, int32_t, -2147483649.0, 2147483648.0, INT32_MIN, INT32_MAX)
LYR_SATURATE_(lyr_f64_to_i64, int64_t, -9223372036854775808.0, 9223372036854775808.0, INT64_MIN, INT64_MAX)
LYR_SATURATE_(lyr_f64_to_u8, uint8_t, -1.0, 256.0, 0, UINT8_MAX)
LYR_SATURATE_(lyr_f64_to_u16, uint16_t, -1.0, 65536.0, 0, UINT16_MAX)
LYR_SATURATE_(lyr_f64_to_u32, uint32_t, -1.0, 4294967296.0, 0, UINT32_MAX)
LYR_SATURATE_(lyr_f64_to_u64, uint64_t, -1.0, 18446744073709551616.0, 0, UINT64_MAX)
#undef LYR_SATURATE_

/* `uint32 as char`: a char is a Unicode scalar value, so a surrogate or a value above
 * U+10FFFF is refused at the conversion, with RT0009 — the one place a char can come from a
 * number, and therefore the one place the invariant is checked. A macro, as the checked
 * arithmetic is, so the panic's trace starts at the program's line and not in a helper. */
LYR_RT_API LYR_NORETURN void lyr_panic_char(uint32_t value);
#define LYR_CHAR_FROM_U32(v)                                                                            __extension__({                                                                                         uint32_t lyr_c_ = (v);                                                                              if (LYR_UNLIKELY(lyr_c_ > 0x10FFFF || (lyr_c_ >= 0xD800 && lyr_c_ <= 0xDFFF)))                          lyr_panic_char(lyr_c_);                                                                         lyr_c_;                                                                                         })

#endif
