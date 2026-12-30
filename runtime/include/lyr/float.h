/*
 * lyr/float.h — what '@Float' and the profile's 'fastMath' let a float operation do.
 *
 * Every unit is compiled exact. An operation that is permitted more says so with the pragmas
 * below, in a block of its own, so that the permission is that operation's alone.
 *
 * The compiler may rewrite, along with such an operation, the arithmetic that produced its
 * operands: 3 / (x * 7) became (3 / 7) / x although the multiplication was exact. An operand that
 * another function, or memory, gave is therefore handed through LYR_FX: an exclusive-or with a
 * zero the compiler cannot know keeps every bit and ends what it can see of the value's past.
 *
 * A compiler other than clang computes every operation exactly, which a permission allows.
 */
#ifndef LYR_FLOAT_H
#define LYR_FLOAT_H

#include "lyr/simd.h"
#include <stdint.h>

#ifdef __clang__

#define LYR_FP_REASSOCIATE _Pragma("clang fp reassociate(on)")
#define LYR_FP_FUSE _Pragma("clang fp contract(fast)")
#define LYR_FP_RECIPROCAL _Pragma("clang fp reciprocal(on)")

/* The zero, once at the head of a function that hands a value through LYR_FX. */
#define LYR_FP_BARRIER \
    LYR_NODEBUG uint64_t lyr_fz = 0; \
    __asm__("" : "+r"(lyr_fz));

static inline __attribute__((always_inline)) float lyr_fx_f32(float x, uint64_t zero) {
    uint32_t bits;
    __builtin_memcpy(&bits, &x, sizeof bits);
    bits ^= (uint32_t)zero;
    __builtin_memcpy(&x, &bits, sizeof x);
    return x;
}

static inline __attribute__((always_inline)) double lyr_fx_f64(double x, uint64_t zero) {
    uint64_t bits;
    __builtin_memcpy(&bits, &x, sizeof bits);
    bits ^= zero;
    __builtin_memcpy(&x, &bits, sizeof x);
    return x;
}

#define LYR_FX(x) _Generic((x), float: lyr_fx_f32, double: lyr_fx_f64)((x), lyr_fz)

/* The same, lane by lane, for a vector. */
#define LYR_FX_VEC(a)                                                                               \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_w_ = (a);                                                            \
        for (int lyr_j_ = 0; lyr_j_ < (int)LYR_VEC_LANES_(lyr_w_); lyr_j_++)                        \
            lyr_w_.v[lyr_j_] = LYR_FX(lyr_w_.v[lyr_j_]);                                            \
        lyr_w_;                                                                                     \
    })

#else

#define LYR_FP_REASSOCIATE
#define LYR_FP_FUSE
#define LYR_FP_RECIPROCAL
#define LYR_FP_BARRIER
#define LYR_FX(x) (x)
#define LYR_FX_VEC(a) (a)

#endif

#endif
