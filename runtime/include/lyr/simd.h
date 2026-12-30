/* std.simd's operations on vectors.
 *
 * A vector is never a C vector type where it lives: it is a struct around an inline array, `.v`,
 * with the array's size and alignment, so how it is passed to a function does not depend on the
 * instruction set the two sides were compiled for. A mask has the same shape: an element's bits
 * are all set or all clear (of a floating-point element, "all set" is a NaN).
 *
 * Each macro takes such structs by value, computes in the C compiler's vector types, and gives a
 * struct back; memcpy goes in and out, so nothing assumes an alignment. The number of elements
 * is a constant taken from the array's size. A macro whose result has another shape than its
 * arguments takes a value of the result's type as its first argument, which it only reads for
 * the type. Names ending in _F take floating-point elements, in _I integers; the others both. */
#ifndef LYR_SIMD_H
#define LYR_SIMD_H

#include <stdint.h>
#include "lyr/numeric.h"
#include "lyr/panic.h"

/* An element's type, the number of elements, and a vector of as many of another type. */
#define LYR_VEC_ELEM_(a) LYR_VALUE_TYPE_((a).v[0])
#define LYR_VEC_LANES_(a) (sizeof((a).v) / sizeof((a).v[0]))
#define LYR_VEC_OF_(T, n) __typeof__(T __attribute__((vector_size(sizeof(T) * (n)))))

/* The unsigned integer of an element's width: what the bit operations compute in. */
#define LYR_VEC_UINT_(E)                                                                            \
    __typeof__(_Generic((E)0, int8_t: (uint8_t)0, uint8_t: (uint8_t)0, int16_t: (uint16_t)0,        \
                        uint16_t: (uint16_t)0, int32_t: (uint32_t)0, uint32_t: (uint32_t)0,         \
                        int64_t: (uint64_t)0, uint64_t: (uint64_t)0, float: (uint32_t)0,            \
                        double: (uint64_t)0))
/* The integer of twice an element's width, of its signedness; of 64 bits, the element itself,
 * which no path computes with. */
#define LYR_VEC_WIDE_(E)                                                                            \
    __typeof__(_Generic((E)0, int8_t: (int16_t)0, uint8_t: (uint16_t)0, int16_t: (int32_t)0,        \
                        uint16_t: (uint32_t)0, int32_t: (int64_t)0, uint32_t: (uint64_t)0,          \
                        default: (E)0))

/* Declares lyr_E_, lyr_N_ and the vector types of one operand's shape. */
#define LYR_VEC_SHAPE_(a)                                                                           \
    typedef LYR_VEC_ELEM_(a) lyr_E_ __attribute__((unused));                                        \
    enum { lyr_N_ = LYR_VEC_LANES_(a) };                                                            \
    typedef LYR_VEC_OF_(lyr_E_, lyr_N_) lyr_V_ __attribute__((unused));                             \
    typedef LYR_VEC_UINT_(lyr_E_) lyr_U_ __attribute__((unused));                                   \
    typedef LYR_VEC_OF_(lyr_U_, lyr_N_) lyr_VU_ __attribute__((unused))
#define LYR_VEC_IN_(V, name, from)                                                                  \
    V name;                                                                                         \
    __builtin_memcpy(&name, (from).v, sizeof name)
#define LYR_VEC_OUT_(out, from)                                                                     \
    do {                                                                                            \
        __typeof__(from) lyr_o_ = (from);                                                           \
        _Static_assert(sizeof lyr_o_ == sizeof((out).v), "a vector of another size");               \
        __builtin_memcpy((out).v, &lyr_o_, sizeof lyr_o_);                                          \
    } while (0)

/* One operation on whole vectors: `expr` names lyr_x_ and lyr_y_ in the vector type V. */
#define LYR_VEC_BINARY_(V, a, b, expr)                                                              \
    __extension__({                                                                                 \
        LYR_VEC_SHAPE_(a);                                                                          \
        LYR_VALUE_TYPE_(a) lyr_a_ = (a), lyr_b_ = (b), lyr_r_;                                      \
        LYR_VEC_IN_(V, lyr_x_, lyr_a_);                                                             \
        LYR_VEC_IN_(V, lyr_y_, lyr_b_);                                                             \
        LYR_VEC_OUT_(lyr_r_, expr);                                                                 \
        lyr_r_;                                                                                     \
    })
#define LYR_VEC_UNARY_(V, a, expr)                                                                  \
    __extension__({                                                                                 \
        LYR_VEC_SHAPE_(a);                                                                          \
        LYR_VALUE_TYPE_(a) lyr_a_ = (a), lyr_r_;                                                    \
        LYR_VEC_IN_(V, lyr_x_, lyr_a_);                                                             \
        LYR_VEC_OUT_(lyr_r_, expr);                                                                 \
        lyr_r_;                                                                                     \
    })
/* One operation per element: `expr` names the element's index lyr_i_ and the values lyr_a_,
 * lyr_b_ of the structs themselves. */
#define LYR_VEC_EACH_(a, b, expr)                                                                   \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_a_ = (a), lyr_b_ = (b), lyr_r_;                                      \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_a_); lyr_i_++)                        \
            lyr_r_.v[lyr_i_] = (expr);                                                              \
        lyr_r_;                                                                                     \
    })

/* --- Making one -------------------------------------------------------------------------------- */

#define LYR_VEC_SPLAT(like, x)                                                                      \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(like) lyr_r_;                                                               \
        LYR_VEC_ELEM_(like) lyr_s_ = (x);                                                           \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_r_); lyr_i_++) lyr_r_.v[lyr_i_] = lyr_s_; \
        lyr_r_;                                                                                     \
    })
#define LYR_VEC_IOTA(like)                                                                          \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(like) lyr_r_;                                                               \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_r_); lyr_i_++)                        \
            lyr_r_.v[lyr_i_] = (LYR_VEC_ELEM_(like))lyr_i_;                                         \
        lyr_r_;                                                                                     \
    })

/* --- Floating-point arithmetic ----------------------------------------------------------------- */

#define LYR_VEC_ADD_F(a, b) LYR_VEC_BINARY_(lyr_V_, a, b, lyr_x_ + lyr_y_)
#define LYR_VEC_SUB_F(a, b) LYR_VEC_BINARY_(lyr_V_, a, b, lyr_x_ - lyr_y_)
#define LYR_VEC_MUL_F(a, b) LYR_VEC_BINARY_(lyr_V_, a, b, lyr_x_ * lyr_y_)
#define LYR_VEC_DIV_F(a, b) LYR_VEC_BINARY_(lyr_V_, a, b, lyr_x_ / lyr_y_)
#define LYR_VEC_NEG_F(a) LYR_VEC_UNARY_(lyr_V_, a, -lyr_x_)
#define LYR_VEC_REM_F(a, b)                                                                         \
    LYR_VEC_EACH_(a, b, _Generic(lyr_a_.v[0], float: __builtin_fmodf, double: __builtin_fmod)(lyr_a_.v[lyr_i_], lyr_b_.v[lyr_i_]))

/* The bits of the quiet NaN, of the sign and of the exponent's all-ones. */
#define LYR_VEC_NAN_(U) ((U)(sizeof(U) == 4 ? UINT64_C(0x7FC00000) : UINT64_C(0x7FF8000000000000)))
#define LYR_VEC_SIGN_(U) ((U)((uint64_t)1 << (sizeof(U) * 8 - 1)))
#define LYR_VEC_INF_(U) ((U)(sizeof(U) == 4 ? UINT64_C(0x7F800000) : UINT64_C(0x7FF0000000000000)))
/* All ones where an element is a NaN: a test on the bits, which no assumption about NaN takes
 * away. */
#define LYR_VEC_IS_NAN_(ux) ((lyr_VU_)(((ux) & (lyr_U_)~LYR_VEC_SIGN_(lyr_U_)) > LYR_VEC_INF_(lyr_U_)))
#define LYR_VEC_PICK_(mask, x, y) (((mask) & (x)) | (~(mask) & (y)))

/* As the scalar min and max: the quiet NaN where either side is NaN; of -0.0 and 0.0, the one
 * with the sign is the lesser. */
#define LYR_VEC_EXTREME_(a, b, better, join)                                                        \
    LYR_VEC_BINARY_(lyr_V_, a, b, __extension__({                                                   \
        lyr_VU_ lyr_ux_ = (lyr_VU_)lyr_x_, lyr_uy_ = (lyr_VU_)lyr_y_;                              \
        lyr_VU_ lyr_first_ = (lyr_VU_)(lyr_x_ better lyr_y_);                                       \
        lyr_VU_ lyr_second_ = (lyr_VU_)(lyr_y_ better lyr_x_);                                      \
        lyr_VU_ lyr_nan_ = LYR_VEC_IS_NAN_(lyr_ux_) | LYR_VEC_IS_NAN_(lyr_uy_);                    \
        lyr_VU_ lyr_m_ = LYR_VEC_PICK_(lyr_second_, lyr_uy_, lyr_ux_ join lyr_uy_);                 \
        lyr_m_ = LYR_VEC_PICK_(lyr_first_, lyr_ux_, lyr_m_);                                        \
        (lyr_V_)((lyr_nan_ & LYR_VEC_NAN_(lyr_U_)) | (~lyr_nan_ & lyr_m_));                         \
    }))
#define LYR_VEC_MIN_F(a, b) LYR_VEC_EXTREME_(a, b, <, |)
#define LYR_VEC_MAX_F(a, b) LYR_VEC_EXTREME_(a, b, >, &)

/* A magnitude; a NaN stays as it is, its sign with it. */
#define LYR_VEC_ABS_F(a)                                                                            \
    LYR_VEC_UNARY_(lyr_V_, a, __extension__({                                                       \
        lyr_VU_ lyr_ux_ = (lyr_VU_)lyr_x_;                                                          \
        (lyr_V_)(lyr_ux_ & (LYR_VEC_IS_NAN_(lyr_ux_) | (lyr_U_)~LYR_VEC_SIGN_(lyr_U_)));            \
    }))

/* The square root and the roundings. A NaN stays one; which bits it has is the target's choice,
 * as with the scalar operations. */
#define LYR_VEC_SQRT_F(a) LYR_VEC_UNARY_(lyr_V_, a, __builtin_elementwise_sqrt(lyr_x_))
#define LYR_VEC_FLOOR_F(a) LYR_VEC_UNARY_(lyr_V_, a, __builtin_elementwise_floor(lyr_x_))
#define LYR_VEC_CEIL_F(a) LYR_VEC_UNARY_(lyr_V_, a, __builtin_elementwise_ceil(lyr_x_))
#define LYR_VEC_ROUND_F(a) LYR_VEC_UNARY_(lyr_V_, a, __builtin_elementwise_round(lyr_x_))
#define LYR_VEC_TRUNC_F(a) LYR_VEC_UNARY_(lyr_V_, a, __builtin_elementwise_trunc(lyr_x_))

/* a * b + c with one rounding per element. Of a NaN result, which bits it has is the processor's
 * choice, as with + and *: making them one value would sit inside every loop that sums with fma,
 * and there it costs more than the operation itself. */
#if defined(__FMA__) || defined(__aarch64__)
#  define LYR_VEC_FMA_F(a, b, c)                                                                    \
    __extension__({                                                                                 \
        LYR_VEC_SHAPE_(a);                                                                          \
        LYR_VALUE_TYPE_(a) lyr_a_ = (a), lyr_b_ = (b), lyr_c_ = (c), lyr_r_;                        \
        LYR_VEC_IN_(lyr_V_, lyr_x_, lyr_a_);                                                        \
        LYR_VEC_IN_(lyr_V_, lyr_y_, lyr_b_);                                                        \
        LYR_VEC_IN_(lyr_V_, lyr_z_, lyr_c_);                                                        \
        LYR_VEC_OUT_(lyr_r_, __builtin_elementwise_fma(lyr_x_, lyr_y_, lyr_z_));                    \
        lyr_r_;                                                                                     \
    })
#else
#  define LYR_VEC_FMA_F(a, b, c)                                                                    \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_a_ = (a), lyr_b_ = (b), lyr_c_ = (c), lyr_r_;                        \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_a_); lyr_i_++)                        \
            lyr_r_.v[lyr_i_] = LYR_FLOAT_FMA(lyr_a_.v[lyr_i_], lyr_b_.v[lyr_i_], lyr_c_.v[lyr_i_]); \
        lyr_r_;                                                                                     \
    })
#endif

/* --- Integer arithmetic ------------------------------------------------------------------------ */

/* Wrapping: unsigned, where C defines it. */
#define LYR_VEC_ADD_WRAP_I(a, b) LYR_VEC_BINARY_(lyr_VU_, a, b, lyr_x_ + lyr_y_)
#define LYR_VEC_SUB_WRAP_I(a, b) LYR_VEC_BINARY_(lyr_VU_, a, b, lyr_x_ - lyr_y_)
#define LYR_VEC_MUL_WRAP_I(a, b) LYR_VEC_BINARY_(lyr_VU_, a, b, lyr_x_ * lyr_y_)

/* Checked: the whole vector is computed, the elements that overflowed are gathered in a second
 * one, and one test follows. Signed addition overflows where the result's sign differs from
 * both operands', subtraction where the operands' signs differ and the result's differs from
 * the first's; unsigned where the result went past the first operand. */
#define LYR_VEC_CHECKED_(a, b, op, name, signed_test, unsigned_test)                                \
    LYR_VEC_BINARY_(lyr_VU_, a, b, __extension__({                                                  \
        lyr_VU_ lyr_s_ = lyr_x_ op lyr_y_;                                                          \
        lyr_VU_ lyr_bad_ = (lyr_E_)-1 < (lyr_E_)0                                                   \
                               ? (lyr_VU_)((signed_test) >> (sizeof(lyr_U_) * 8 - 1))               \
                               : (lyr_VU_)(unsigned_test);                                          \
        if (LYR_UNLIKELY(__builtin_reduce_or(lyr_bad_))) lyr_panic_overflow(name);                  \
        lyr_s_;                                                                                     \
    }))
#define LYR_VEC_ADD_I(a, b)                                                                         \
    LYR_VEC_CHECKED_(a, b, +, "+", (lyr_x_ ^ lyr_s_) & (lyr_y_ ^ lyr_s_), lyr_s_ < lyr_x_)
#define LYR_VEC_SUB_I(a, b)                                                                         \
    LYR_VEC_CHECKED_(a, b, -, "-", (lyr_x_ ^ lyr_y_) & (lyr_x_ ^ lyr_s_), lyr_x_ < lyr_y_)

/* The negation is the difference from zero, and overflows where the element is its type's smallest. */
#define LYR_VEC_NEG_I(a) LYR_VEC_SUB_I(((__typeof__(a)){0}), a)
#define LYR_VEC_NEG_WRAP_I(a) LYR_VEC_SUB_WRAP_I(((__typeof__(a)){0}), a)

/* The product in twice the width, compared with the narrow product widened again; 64-bit
 * elements have no wider vector and are tested one by one. */
#define LYR_VEC_MUL_I(a, b)                                                                         \
    __extension__({                                                                                 \
        LYR_VEC_SHAPE_(a);                                                                          \
        typedef LYR_VEC_WIDE_(lyr_E_) lyr_W_;                                                       \
        typedef LYR_VEC_OF_(lyr_W_, lyr_N_) lyr_VW_;                                                \
        LYR_VALUE_TYPE_(a) lyr_a_ = (a), lyr_b_ = (b), lyr_r_;                                      \
        if (sizeof(lyr_E_) < 8) {                                                                   \
            LYR_VEC_IN_(lyr_V_, lyr_x_, lyr_a_);                                                    \
            LYR_VEC_IN_(lyr_V_, lyr_y_, lyr_b_);                                                    \
            lyr_VW_ lyr_p_ = __builtin_convertvector(lyr_x_, lyr_VW_) *                             \
                             __builtin_convertvector(lyr_y_, lyr_VW_);                              \
            lyr_V_ lyr_n_ = __builtin_convertvector(lyr_p_, lyr_V_);                                \
            __typeof__(lyr_p_ != lyr_p_) lyr_bad_ = lyr_p_ != __builtin_convertvector(lyr_n_, lyr_VW_); \
            if (LYR_UNLIKELY(__builtin_reduce_or(lyr_bad_))) lyr_panic_overflow("*");               \
            LYR_VEC_OUT_(lyr_r_, lyr_n_);                                                           \
        } else {                                                                                    \
            int lyr_bad_ = 0;                                                                       \
            for (int lyr_i_ = 0; lyr_i_ < lyr_N_; lyr_i_++)                                         \
                lyr_bad_ |= __builtin_mul_overflow(lyr_a_.v[lyr_i_], lyr_b_.v[lyr_i_], &lyr_r_.v[lyr_i_]); \
            if (LYR_UNLIKELY(lyr_bad_)) lyr_panic_overflow("*");                                    \
        }                                                                                           \
        lyr_r_;                                                                                     \
    })

/* Division and remainder: every divisor is tested for zero first, then each element as the
 * scalar operator does. */
#define LYR_VEC_DIVIDE_(a, b, checked)                                                              \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_n_ = (a), lyr_d_ = (b), lyr_q_;                                      \
        int lyr_zero_ = 0;                                                                          \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_n_); lyr_i_++)                        \
            lyr_zero_ |= lyr_d_.v[lyr_i_] == 0;                                                     \
        if (LYR_UNLIKELY(lyr_zero_)) lyr_panic_division_by_zero();                                  \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_n_); lyr_i_++)                        \
            lyr_q_.v[lyr_i_] = checked(lyr_n_.v[lyr_i_], lyr_d_.v[lyr_i_]);                         \
        lyr_q_;                                                                                     \
    })
#define LYR_VEC_DIV_I(a, b) LYR_VEC_DIVIDE_(a, b, LYR_CHECKED_DIV)
#define LYR_VEC_REM_I(a, b) LYR_VEC_DIVIDE_(a, b, LYR_CHECKED_REM)

#define LYR_VEC_MIN_I(a, b)                                                                         \
    LYR_VEC_BINARY_(lyr_V_, a, b, __extension__({                                                   \
        lyr_VU_ lyr_m_ = (lyr_VU_)(lyr_x_ < lyr_y_);                                                \
        (lyr_V_)LYR_VEC_PICK_(lyr_m_, (lyr_VU_)lyr_x_, (lyr_VU_)lyr_y_);                            \
    }))
#define LYR_VEC_MAX_I(a, b)                                                                         \
    LYR_VEC_BINARY_(lyr_V_, a, b, __extension__({                                                   \
        lyr_VU_ lyr_m_ = (lyr_VU_)(lyr_x_ > lyr_y_);                                                \
        (lyr_V_)LYR_VEC_PICK_(lyr_m_, (lyr_VU_)lyr_x_, (lyr_VU_)lyr_y_);                            \
    }))

/* --- Bits: integer vectors and masks ----------------------------------------------------------- */

#define LYR_VEC_AND(a, b) LYR_VEC_BINARY_(lyr_VU_, a, b, lyr_x_ & lyr_y_)
#define LYR_VEC_OR(a, b) LYR_VEC_BINARY_(lyr_VU_, a, b, lyr_x_ | lyr_y_)
#define LYR_VEC_XOR(a, b) LYR_VEC_BINARY_(lyr_VU_, a, b, lyr_x_ ^ lyr_y_)
#define LYR_VEC_NOT(a) LYR_VEC_UNARY_(lyr_VU_, a, ~lyr_x_)

/* Shifts, as the scalar operators: a negative count, or one of the element's width or more,
 * panics; a right shift of a signed element is arithmetic. The count is one integer for all
 * elements, of any type, or a vector of them; either way one test comes before the shift. A left
 * shift computes in unsigned arithmetic. */
#define LYR_VEC_SHIFT_(V, a, count, op)                                                             \
    __extension__({                                                                                 \
        LYR_VEC_SHAPE_(a);                                                                          \
        LYR_VALUE_TYPE_(a) lyr_a_ = (a), lyr_r_;                                                    \
        __typeof__(count) lyr_by_ = (count);                                                        \
        const int lyr_bits_ = (int)sizeof(lyr_E_) * 8;                                              \
        if (LYR_UNLIKELY((uint64_t)lyr_by_ >= (uint64_t)lyr_bits_))                                 \
            lyr_panic_shift((int64_t)lyr_by_, lyr_bits_);                                           \
        LYR_VEC_IN_(V, lyr_x_, lyr_a_);                                                             \
        LYR_VEC_OUT_(lyr_r_, lyr_x_ op (int)lyr_by_);                                               \
        lyr_r_;                                                                                     \
    })
#define LYR_VEC_SHL_I(a, count) LYR_VEC_SHIFT_(lyr_VU_, a, count, <<)
#define LYR_VEC_SHR_I(a, count) LYR_VEC_SHIFT_(lyr_V_, a, count, >>)

/* The panic names the first count that is out of range, found on the way out. */
#define LYR_VEC_SHIFT_EACH_(V, a, counts, op)                                                       \
    __extension__({                                                                                 \
        LYR_VEC_SHAPE_(a);                                                                          \
        LYR_VALUE_TYPE_(a) lyr_a_ = (a), lyr_c_ = (counts), lyr_r_;                                 \
        const int lyr_bits_ = (int)sizeof(lyr_E_) * 8;                                              \
        LYR_VEC_IN_(lyr_VU_, lyr_n_, lyr_c_);                                                       \
        lyr_VU_ lyr_bad_ = (lyr_VU_)(lyr_n_ >= (lyr_U_)lyr_bits_);                                  \
        if (LYR_UNLIKELY(__builtin_reduce_or(lyr_bad_))) {                                          \
            int lyr_i_ = 0;                                                                         \
            while (lyr_i_ < lyr_N_ - 1 && (uint64_t)lyr_c_.v[lyr_i_] < (uint64_t)lyr_bits_) lyr_i_++; \
            lyr_panic_shift((int64_t)lyr_c_.v[lyr_i_], lyr_bits_);                                  \
        }                                                                                           \
        LYR_VEC_IN_(V, lyr_x_, lyr_a_);                                                             \
        LYR_VEC_OUT_(lyr_r_, lyr_x_ op (V)lyr_n_);                                                  \
        lyr_r_;                                                                                     \
    })
#define LYR_VEC_SHL_EACH_I(a, counts) LYR_VEC_SHIFT_EACH_(lyr_VU_, a, counts, <<)
#define LYR_VEC_SHR_EACH_I(a, counts) LYR_VEC_SHIFT_EACH_(lyr_V_, a, counts, >>)

/* --- Comparing and choosing -------------------------------------------------------------------- */

#define LYR_VEC_EQ(a, b) LYR_VEC_BINARY_(lyr_V_, a, b, lyr_x_ == lyr_y_)
#define LYR_VEC_NE(a, b) LYR_VEC_BINARY_(lyr_V_, a, b, lyr_x_ != lyr_y_)
#define LYR_VEC_LT(a, b) LYR_VEC_BINARY_(lyr_V_, a, b, lyr_x_ < lyr_y_)
#define LYR_VEC_LE(a, b) LYR_VEC_BINARY_(lyr_V_, a, b, lyr_x_ <= lyr_y_)
#define LYR_VEC_GT(a, b) LYR_VEC_BINARY_(lyr_V_, a, b, lyr_x_ > lyr_y_)
#define LYR_VEC_GE(a, b) LYR_VEC_BINARY_(lyr_V_, a, b, lyr_x_ >= lyr_y_)

/* a where the mask is set, b elsewhere. */
#define LYR_VEC_SELECT(mask, a, b)                                                                  \
    __extension__({                                                                                 \
        LYR_VEC_SHAPE_(a);                                                                          \
        LYR_VALUE_TYPE_(a) lyr_c_ = (mask), lyr_a_ = (a), lyr_b_ = (b), lyr_r_;                     \
        LYR_VEC_IN_(lyr_VU_, lyr_m_, lyr_c_);                                                       \
        LYR_VEC_IN_(lyr_VU_, lyr_x_, lyr_a_);                                                       \
        LYR_VEC_IN_(lyr_VU_, lyr_y_, lyr_b_);                                                       \
        LYR_VEC_OUT_(lyr_r_, LYR_VEC_PICK_(lyr_m_, lyr_x_, lyr_y_));                                \
        lyr_r_;                                                                                     \
    })

#define LYR_VEC_REDUCE_BITS_(mask, builtin)                                                         \
    __extension__({                                                                                 \
        LYR_VEC_SHAPE_(mask);                                                                       \
        LYR_VALUE_TYPE_(mask) lyr_c_ = (mask);                                                      \
        LYR_VEC_IN_(lyr_VU_, lyr_m_, lyr_c_);                                                       \
        builtin(lyr_m_);                                                                            \
    })
#define LYR_VEC_ANY(mask) (LYR_VEC_REDUCE_BITS_(mask, __builtin_reduce_or) != 0)
#define LYR_VEC_ALL(mask) (LYR_VEC_REDUCE_BITS_(mask, __builtin_reduce_and) != 0)
/* The number of set elements, and the index of the first one (-1 where none is). */
#define LYR_VEC_COUNT(mask)                                                                         \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(mask) lyr_c_ = (mask);                                                      \
        int64_t lyr_count_ = 0;                                                                     \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_c_); lyr_i_++) {                      \
            uint8_t lyr_first_;                                                                     \
            __builtin_memcpy(&lyr_first_, &lyr_c_.v[lyr_i_], 1);                                    \
            lyr_count_ += lyr_first_ & 1;                                                           \
        }                                                                                           \
        lyr_count_;                                                                                 \
    })
#define LYR_VEC_FIRST(mask)                                                                         \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(mask) lyr_c_ = (mask);                                                      \
        int64_t lyr_at_ = -1;                                                                       \
        for (int lyr_i_ = (int)LYR_VEC_LANES_(lyr_c_) - 1; lyr_i_ >= 0; lyr_i_--) {                 \
            uint8_t lyr_first_;                                                                     \
            __builtin_memcpy(&lyr_first_, &lyr_c_.v[lyr_i_], 1);                                    \
            if (lyr_first_ & 1) lyr_at_ = lyr_i_;                                                   \
        }                                                                                           \
        lyr_at_;                                                                                    \
    })

/* --- Reductions -------------------------------------------------------------------------------- */

/* Neighbours are combined, level by level, until one value is left: element 0 with 1, 2 with 3,
 * then the pairs' results in the same way. The order is part of the language, so that a
 * floating-point sum has the same bits everywhere. */
#define LYR_VEC_TREE_(a, combine)                                                                   \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_t_ = (a);                                                            \
        for (int lyr_w_ = (int)LYR_VEC_LANES_(lyr_t_) / 2; lyr_w_ > 0; lyr_w_ /= 2)                 \
            for (int lyr_i_ = 0; lyr_i_ < lyr_w_; lyr_i_++)                                         \
                lyr_t_.v[lyr_i_] = combine(lyr_t_.v[2 * lyr_i_], lyr_t_.v[2 * lyr_i_ + 1]);         \
        lyr_t_.v[0];                                                                                \
    })
#define LYR_VEC_PLUS_(x, y) ((x) + (y))
#define LYR_VEC_TIMES_(x, y) ((x) * (y))
/* A NaN result is the quiet NaN: which operand's bits a sum keeps is the processor's choice. */
#define LYR_VEC_FOLD_F_(a, combine)                                                                 \
    __extension__({                                                                                 \
        LYR_VEC_ELEM_(a) lyr_s_ = LYR_VEC_TREE_(a, combine);                                        \
        _Generic(lyr_s_, float: lyr_nan_f32, double: lyr_nan_f64)(lyr_s_)                           \
            ? (LYR_VEC_ELEM_(a))__builtin_nan("")                                                   \
            : lyr_s_;                                                                               \
    })
#define LYR_VEC_SUM_F(a) LYR_VEC_FOLD_F_(a, LYR_VEC_PLUS_)
#define LYR_VEC_PRODUCT_F(a) LYR_VEC_FOLD_F_(a, LYR_VEC_TIMES_)
#define LYR_VEC_MIN_ELEMENT_F(a) LYR_VEC_TREE_(a, LYR_FLOAT_MIN)
#define LYR_VEC_MAX_ELEMENT_F(a) LYR_VEC_TREE_(a, LYR_FLOAT_MAX)

#define LYR_VEC_LESSER_(x, y) ((y) < (x) ? (y) : (x))
#define LYR_VEC_GREATER_(x, y) ((y) > (x) ? (y) : (x))
#define LYR_VEC_BITAND_(x, y) ((x) & (y))
#define LYR_VEC_BITOR_(x, y) ((x) | (y))
#define LYR_VEC_BITXOR_(x, y) ((x) ^ (y))
#define LYR_VEC_MIN_ELEMENT_I(a) LYR_VEC_TREE_(a, LYR_VEC_LESSER_)
#define LYR_VEC_MAX_ELEMENT_I(a) LYR_VEC_TREE_(a, LYR_VEC_GREATER_)
#define LYR_VEC_AND_ELEMENTS(a) LYR_VEC_TREE_(a, LYR_VEC_BITAND_)
#define LYR_VEC_OR_ELEMENTS(a) LYR_VEC_TREE_(a, LYR_VEC_BITOR_)
#define LYR_VEC_XOR_ELEMENTS(a) LYR_VEC_TREE_(a, LYR_VEC_BITXOR_)

/* The exact sum, then one test that it fits the element: whether it panics does not depend on
 * the order. 128 bits hold 64 elements of 64 bits. */
#define LYR_VEC_SUM_I(a)                                                                            \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_c_ = (a);                                                            \
        typedef LYR_VEC_ELEM_(a) lyr_E_;                                                            \
        __typeof__(_Generic((lyr_E_)0, int64_t: (__int128)0, uint64_t: (unsigned __int128)0,        \
                            default: (int64_t)0)) lyr_s_ = 0;                                       \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_c_); lyr_i_++) lyr_s_ += lyr_c_.v[lyr_i_]; \
        lyr_E_ lyr_r_;                                                                              \
        if (LYR_UNLIKELY(__builtin_add_overflow(lyr_s_, 0, &lyr_r_))) lyr_panic_overflow("+");      \
        lyr_r_;                                                                                     \
    })
#define LYR_VEC_PRODUCT_I(a) LYR_VEC_TREE_(a, LYR_CHECKED_MUL)
#define LYR_VEC_PRODUCT_WRAP_I(a)                                                                   \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_c_ = (a);                                                            \
        uint64_t lyr_p_ = 1;                                                                        \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_c_); lyr_i_++) lyr_p_ *= (uint64_t)lyr_c_.v[lyr_i_]; \
        (LYR_VEC_ELEM_(a))lyr_p_;                                                                   \
    })
#define LYR_VEC_SUM_WRAP_I(a)                                                                       \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_c_ = (a);                                                            \
        uint64_t lyr_s_ = 0;                                                                        \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_c_); lyr_i_++) lyr_s_ += (uint64_t)lyr_c_.v[lyr_i_]; \
        (LYR_VEC_ELEM_(a))lyr_s_;                                                                   \
    })

/* --- Reordering -------------------------------------------------------------------------------- */

/* Elements are moved as bytes, never as values of their type: a mask's elements are bit patterns,
 * which in a floating-point type happen to be a NaN. */
#define LYR_VEC_MOVE_(to, from) __builtin_memcpy(&(to), &(from), sizeof(to))

#define LYR_VEC_REVERSE(a)                                                                          \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_c_ = (a), lyr_r_;                                                    \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_c_); lyr_i_++)                        \
            LYR_VEC_MOVE_(lyr_r_.v[lyr_i_], lyr_c_.v[(int)LYR_VEC_LANES_(lyr_c_) - 1 - lyr_i_]);   \
        lyr_r_;                                                                                     \
    })
/* The two vectors taken in turns, a0 b0 a1 b1 and so on: its first half and its second. */
#define LYR_VEC_INTERLEAVE_(a, b, start)                                                            \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_a_ = (a), lyr_b_ = (b), lyr_r_;                                      \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_a_); lyr_i_++) {                      \
            const int lyr_k_ = (start) + lyr_i_;                                                    \
            LYR_VEC_MOVE_(lyr_r_.v[lyr_i_], (lyr_k_ & 1 ? &lyr_b_ : &lyr_a_)->v[lyr_k_ / 2]);      \
        }                                                                                           \
        lyr_r_;                                                                                     \
    })
#define LYR_VEC_INTERLEAVE_LOW(a, b) LYR_VEC_INTERLEAVE_(a, b, 0)
#define LYR_VEC_INTERLEAVE_HIGH(a, b) LYR_VEC_INTERLEAVE_(a, b, (int)LYR_VEC_LANES_(a))
/* Element i takes element i + n, modulo the length; n may be negative. */
#define LYR_VEC_ROTATE(a, n)                                                                        \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_c_ = (a), lyr_r_;                                                    \
        const uint64_t lyr_by_ = (uint64_t)(int64_t)(n);                                            \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_c_); lyr_i_++)                        \
            LYR_VEC_MOVE_(lyr_r_.v[lyr_i_], lyr_c_.v[(lyr_by_ + (uint64_t)lyr_i_) & (LYR_VEC_LANES_(lyr_c_) - 1)]); \
        lyr_r_;                                                                                     \
    })
/* Element i takes element `from.v[i]`, which must be an index into a. The elements are taken out
 * of a vector value and put into one, in its unsigned twin: from constant indices the C compiler
 * then makes the processor's permutation. */
#define LYR_VEC_SHUFFLE(a, from)                                                                    \
    __extension__({                                                                                 \
        LYR_VEC_SHAPE_(a);                                                                          \
        LYR_VALUE_TYPE_(a) lyr_c_ = (a), lyr_r_;                                                    \
        LYR_VALUE_TYPE_(from) lyr_f_ = (from);                                                      \
        LYR_VEC_IN_(lyr_VU_, lyr_x_, lyr_c_);                                                       \
        lyr_VU_ lyr_y_ = {0};                                                                       \
        for (int lyr_i_ = 0; lyr_i_ < lyr_N_; lyr_i_++) {                                           \
            LYR_CHECK_INDEX(lyr_f_.v[lyr_i_], lyr_N_);                                              \
            lyr_y_[lyr_i_] = lyr_x_[lyr_f_.v[lyr_i_]];                                              \
        }                                                                                           \
        LYR_VEC_OUT_(lyr_r_, lyr_y_);                                                               \
        lyr_r_;                                                                                     \
    })

/* --- Converting -------------------------------------------------------------------------------- */

/* Values, element by element, as the scalar `as` converts them: any to any, except a
 * floating-point number to an integer, which saturates. */
#define LYR_VEC_CAST(like, a)                                                                       \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_c_ = (a);                                                            \
        LYR_VALUE_TYPE_(like) lyr_r_;                                                               \
        _Static_assert(LYR_VEC_LANES_(lyr_r_) == LYR_VEC_LANES_(lyr_c_), "another length");         \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_c_); lyr_i_++)                        \
            lyr_r_.v[lyr_i_] = (LYR_VEC_ELEM_(like))lyr_c_.v[lyr_i_];                               \
        lyr_r_;                                                                                     \
    })
#define LYR_VEC_CAST_F_TO_I(like, a)                                                                \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_c_ = (a);                                                            \
        LYR_VALUE_TYPE_(like) lyr_r_;                                                               \
        _Static_assert(LYR_VEC_LANES_(lyr_r_) == LYR_VEC_LANES_(lyr_c_), "another length");         \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_c_); lyr_i_++)                        \
            lyr_r_.v[lyr_i_] = _Generic(lyr_r_.v[0], int8_t: lyr_f64_to_i8, int16_t: lyr_f64_to_i16, \
                int32_t: lyr_f64_to_i32, int64_t: lyr_f64_to_i64, uint8_t: lyr_f64_to_u8,           \
                uint16_t: lyr_f64_to_u16, uint32_t: lyr_f64_to_u32,                                 \
                uint64_t: lyr_f64_to_u64)((double)lyr_c_.v[lyr_i_]);                                \
        lyr_r_;                                                                                     \
    })
/* Bits: the same bytes read as another element type of the same width. */
#define LYR_VEC_BITCAST(like, a)                                                                    \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_c_ = (a);                                                            \
        LYR_VALUE_TYPE_(like) lyr_r_;                                                               \
        _Static_assert(sizeof lyr_r_ == sizeof lyr_c_, "another size");                             \
        __builtin_memcpy(&lyr_r_, &lyr_c_, sizeof lyr_r_);                                          \
        lyr_r_;                                                                                     \
    })

/* --- Memory ------------------------------------------------------------------------------------ */

/* `data` is a pointer to `len` elements; `at` the first one taken. No alignment is assumed. */
#define LYR_VEC_LOAD_UNCHECKED(like, data, at)                                                      \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(like) lyr_r_;                                                               \
        __builtin_memcpy(lyr_r_.v, (data) + (at), sizeof lyr_r_.v);                                 \
        lyr_r_;                                                                                     \
    })
#define LYR_VEC_STORE_UNCHECKED(a, data, at)                                                        \
    do {                                                                                            \
        LYR_VALUE_TYPE_(a) lyr_s_ = (a);                                                            \
        __builtin_memcpy((data) + (at), lyr_s_.v, sizeof lyr_s_.v);                                 \
    } while (0)
#define LYR_VEC_CHECK_(at, n, len)                                                                  \
    do {                                                                                            \
        if (LYR_UNLIKELY((int64_t)(at) < 0 || (int64_t)(at) > (int64_t)(len) - (int64_t)(n)))        \
            lyr_panic_range((int64_t)(at), (int64_t)((uint64_t)(at) + (uint64_t)(n)), (int64_t)(len)); \
    } while (0)
#define LYR_VEC_LOAD(like, data, at, len)                                                           \
    __extension__({                                                                                 \
        const int64_t lyr_at_ = (at);                                                               \
        LYR_VEC_CHECK_(lyr_at_, LYR_VEC_LANES_(like), len);                                         \
        LYR_VEC_LOAD_UNCHECKED(like, data, lyr_at_);                                                \
    })
#define LYR_VEC_STORE(a, data, at, len)                                                             \
    do {                                                                                            \
        const int64_t lyr_to_ = (at);                                                               \
        LYR_VEC_CHECK_(lyr_to_, LYR_VEC_LANES_(a), len);                                            \
        LYR_VEC_STORE_UNCHECKED(a, data, lyr_to_);                                                  \
    } while (0)

/* The rest at the end: the elements from `at` on, as many as the vector holds, the others zero;
 * the mask says which were read. `at` may be `len`, where nothing is. */
#define LYR_VEC_REST_(like, at, len)                                                                \
    __extension__({                                                                                 \
        const int64_t lyr_from_ = (at), lyr_len_ = (len);                                           \
        if (LYR_UNLIKELY((uint64_t)lyr_from_ > (uint64_t)lyr_len_))                                 \
            lyr_panic_range(lyr_from_, lyr_len_, lyr_len_);                                         \
        const int64_t lyr_left_ = lyr_len_ - lyr_from_;                                             \
        lyr_left_ < (int64_t)LYR_VEC_LANES_(like) ? lyr_left_ : (int64_t)LYR_VEC_LANES_(like);      \
    })
#define LYR_VEC_LOAD_PARTIAL(like, data, at, len)                                                   \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(like) lyr_r_ = {0};                                                         \
        const int64_t lyr_take_ = LYR_VEC_REST_(like, at, len);                                     \
        if (lyr_take_ > 0)                                                                          \
            __builtin_memcpy(lyr_r_.v, (data) + (at), (size_t)lyr_take_ * sizeof lyr_r_.v[0]);      \
        lyr_r_;                                                                                     \
    })
#define LYR_VEC_PARTIAL_MASK(like, at, len)                                                         \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(like) lyr_r_ = {0};                                                         \
        const int64_t lyr_take_ = LYR_VEC_REST_(like, at, len);                                     \
        __builtin_memset(lyr_r_.v, 0xFF, (size_t)lyr_take_ * sizeof lyr_r_.v[0]);                   \
        lyr_r_;                                                                                     \
    })

/* The elements the mask has set, each to its place from `at` on; the others are not written and
 * need no place. `at` may be `len`. Every set element is tested before the first is written. */
#define LYR_VEC_STORE_PARTIAL(a, data, at, len, mask)                                               \
    do {                                                                                            \
        LYR_VALUE_TYPE_(a) lyr_s_ = (a), lyr_m_ = (mask);                                           \
        const int64_t lyr_to_ = (at), lyr_len_ = (len);                                             \
        if (LYR_UNLIKELY((uint64_t)lyr_to_ > (uint64_t)lyr_len_))                                   \
            lyr_panic_range(lyr_to_, lyr_len_, lyr_len_);                                           \
        uint8_t lyr_set_[LYR_VEC_LANES_(lyr_s_)];                                                   \
        int64_t lyr_end_ = 0;                                                                       \
        for (int lyr_i_ = 0; lyr_i_ < (int)LYR_VEC_LANES_(lyr_s_); lyr_i_++) {                      \
            __builtin_memcpy(&lyr_set_[lyr_i_], &lyr_m_.v[lyr_i_], 1);                              \
            if (lyr_set_[lyr_i_]) lyr_end_ = lyr_i_ + 1;                                            \
        }                                                                                           \
        if (LYR_UNLIKELY(lyr_end_ > lyr_len_ - lyr_to_))                                            \
            lyr_panic_range(lyr_to_, lyr_to_ + lyr_end_, lyr_len_);                                 \
        for (int lyr_i_ = 0; lyr_i_ < (int)lyr_end_; lyr_i_++)                                      \
            if (lyr_set_[lyr_i_])                                                                   \
                __builtin_memcpy((data) + lyr_to_ + lyr_i_, &lyr_s_.v[lyr_i_], sizeof lyr_s_.v[0]); \
    } while (0)

/* --- What the compiler emits ------------------------------------------------------------------- */

/* A slice of std.simd's elements is a struct of a pointer and a length. */
#define LYR_SIMD_LOAD(like, xs, at) LYR_VEC_LOAD(like, (xs).ptr, at, (xs).len)
#define LYR_SIMD_STORE(a, xs, at) LYR_VEC_STORE(a, (xs).ptr, at, (xs).len)
#define LYR_SIMD_LOAD_PARTIAL(like, xs, at) LYR_VEC_LOAD_PARTIAL(like, (xs).ptr, at, (xs).len)
#define LYR_SIMD_PARTIAL_MASK(like, xs, at) LYR_VEC_PARTIAL_MASK(like, at, (xs).len)
#define LYR_SIMD_STORE_PARTIAL(a, xs, at, mask) LYR_VEC_STORE_PARTIAL(a, (xs).ptr, at, (xs).len, mask)

#endif
