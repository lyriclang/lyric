/* Panics: a programming error ends the process with a message, a
 * backtrace and exit code 101. Not an exception, not catchable except at a task boundary. */
#ifndef LYR_PANIC_H
#define LYR_PANIC_H

#include "lyr/export.h"

#include <stdint.h>

/* The runtime's panic codes (the diagnostics catalogue has each). */
#define LYR_RT_DIVISION_BY_ZERO "LYR-RT0001"
#define LYR_RT_OVERFLOW         "LYR-RT0002"
#define LYR_RT_INDEX            "LYR-RT0003"
#define LYR_RT_NULL_UNWRAP      "LYR-RT0004"
#define LYR_RT_OUT_OF_MEMORY    "LYR-RT0005"
#define LYR_RT_STACK_OVERFLOW   "LYR-RT0006"
#define LYR_RT_ARGUMENT         "LYR-RT0007"  /* a precondition from the program text: negative length, … */
#define LYR_RT_PANIC            "LYR-RT0008"  /* the program called panic(message) */
#define LYR_RT_CHAR             "LYR-RT0009"  /* `as char` of a value that is no Unicode scalar value */
#define LYR_RT_FORCED_TRY       "LYR-RT0010"  /* `try!` on an error */
#define LYR_RT_ASSERT           "LYR-RT0011"  /* `assert(condition, message)` with a false condition */
#define LYR_RT_UNREACHABLE      "LYR-RT0012"  /* `unreachable(message)` reached */
#define LYR_RT_TODO             "LYR-RT0013"  /* `todo(message)` reached */
#define LYR_RT_COROUTINE        "LYR-RT0014"  /* a coroutine resumed while it runs, after it ended or on another
                                                 thread; a yield with none running */
#define LYR_RT_SYSTEM           "LYR-RT0015"  /* the system refused the runtime what it needs to go on: a poller, random bytes */
#define LYR_RT_WALKED           "LYR-RT0016"  /* a collection changed while it was walked */
#define LYR_RT_FLOOR            "LYR-RT0017"  /* control reached code the compiler holds unreachable: a bug in the compiler */
#define LYR_RT_DEADLOCK         "LYR-RT0018"  /* every task of a thread waits, and nothing can wake one */
#define LYR_RT_POISONED         "LYR-RT0019"  /* a lock a task panicked while holding, acquired again */
#define LYR_RT_INVARIANT        "LYR-RT0020"  /* the runtime found its own invariant broken: a bug in the runtime or the compiler */
#define LYR_RT_FOREIGN_HANDLE   "LYR-RT0023"  /* a GcHandle that holds another class's object, or none */
#define LYR_RT_FOREIGN_THREAD   "LYR-RT0022"  /* C called a Lyric function on a thread Lyric does not run */
#define LYR_RT_FOREIGN_ENUM     "LYR-RT0021"  /* C returned an integer no variant of a `@Layout` enum stands for */

#if defined(__GNUC__) || defined(__clang__)
#  define LYR_NORETURN __attribute__((noreturn, cold, noinline))
#  define LYR_NOINLINE __attribute__((noinline))
/* the hints '@AlwaysInline' and '@Cold' write on a function, beside '@NoInline''s above */
#  define LYR_ALWAYS_INLINE __attribute__((always_inline))
#  define LYR_COLD __attribute__((cold))
#  define LYR_PRINTF(f, a) __attribute__((format(printf, f, a)))
#  define LYR_UNLIKELY(x) __builtin_expect(!!(x), 0)
#else
#  define LYR_NORETURN _Noreturn
#  define LYR_NOINLINE
#  define LYR_ALWAYS_INLINE
#  define LYR_COLD
#  define LYR_PRINTF(f, a)
#  define LYR_UNLIKELY(x) (x)
#endif

/* A variable the compiler made — a temporary, its storage, a loop's hidden counter — carries no
 * debug information: a debugger shows the program's names only, and tracking where each of
 * thousands of temporaries lives is what made an optimized large function take most of its compile
 * time in the debug-info passes. gcc knows no such attribute. */
#if defined(__clang__)
#  define LYR_NODEBUG __attribute__((nodebug))
#else
#  define LYR_NODEBUG
#endif

/* Writes `panic [code]: message` and the backtrace of the calling thread to the configured error
 * writer, calls the hook, and exits with 101. A panic on one thread ends the whole process. */
LYR_RT_API LYR_NORETURN LYR_PRINTF(2, 3) void lyr_panic(const char *code, const char *format, ...);

/* What a host learns about a panic (`Runtime.onPanic`). The strings live until the process
 * ends, which is right after the hook returns. */
typedef struct LyrPanicInfo {
    const char *code;
    const char *message;
    const char *backtrace;  /* the frames as printed, one "    at …" line each; may be empty */
} LyrPanicInfo;

/* Called once, after the report is written, on the panicking thread — to log or flush. It cannot
 * prevent the end: when it returns the process exits with 101. A panic inside the hook ends the
 * process at once. NULL removes it. */
typedef void (*LyrPanicHook)(const LyrPanicInfo *info, void *context);
LYR_RT_API void lyr_set_panic_hook(LyrPanicHook hook, void *context);

/* The checks emitted code performs: a compare and a branch that is never taken, and a
 * call without a format string, so a check stays small at every one of its many sites. */
LYR_RT_API LYR_NORETURN void lyr_panic_index(int64_t index, int64_t length);
LYR_RT_API LYR_NORETURN void lyr_panic_overflow(const char *operation);
LYR_RT_API LYR_NORETURN void lyr_panic_division_by_zero(void);
LYR_RT_API LYR_NORETURN void lyr_panic_null(void);
/* `panic(message)` from the program: the message as written, code RT0008. */
struct LyrStr;
LYR_RT_API LYR_NORETURN void lyr_panic_message(const struct LyrStr *message);
/* The catalogue's other three, each under its own code: its WORD first — "assertion
 * failed", "unreachable", "not implemented" —, then the program's message where it gave one; an
 * assertion names its condition as it was written, between the two. */
LYR_RT_API LYR_NORETURN void lyr_panic_assert(const struct LyrStr *written, const struct LyrStr *message);
LYR_RT_API LYR_NORETURN void lyr_panic_unreachable(const struct LyrStr *message);
LYR_RT_API LYR_NORETURN void lyr_panic_todo(const struct LyrStr *message);
/* A collection changed while it was walked: "List: changed while it was walked". */
LYR_RT_API LYR_NORETURN void lyr_panic_walked(const struct LyrStr *what);
/* A wait nothing can end: the scheduler's, raised in the waiting task. */
LYR_RT_API LYR_NORETURN void lyr_panic_deadlock(void);
/* An acquire on a poisoned lock: the first panic's code and message. */
LYR_RT_API LYR_NORETURN void lyr_panic_poisoned(const struct LyrStr *code, const struct LyrStr *message);

/* Where the compiler knows control cannot arrive — behind a call that does not return, behind a
 * match that covers every case. That knowledge is the compiler's, and a compiler can be wrong: if
 * control does arrive, the debug profile says so with a panic and a trace (RT0017), and the release
 * profile stops at once with the processor's trap, which the runtime reports as a crash. In no
 * profile is the place undefined behaviour, which would let the C compiler assume anything about
 * the code that leads there — and delete it. */
LYR_RT_API LYR_NORETURN void lyr_panic_floor(void);
#ifdef NDEBUG
#  define LYR_UNREACHABLE() __builtin_trap()
#else
#  define LYR_UNREACHABLE() lyr_panic_floor()
#endif

/* `assert(condition, message)`: the check at the call, so the trace starts in the program's own
 * frame; the message is the argument as evaluated, before the check, and `written` the text of
 * the condition, which the compiler passes. */
#define LYR_ASSERT(condition, message, written)                                                     \
    do {                                                                                            \
        if (LYR_UNLIKELY(!(condition))) lyr_panic_assert(written, message);                         \
    } while (0)

/* A view's bounds: 0 <= low <= high <= length, or a panic with the same code as an index. */
LYR_RT_API LYR_NORETURN void lyr_panic_range(int64_t low, int64_t high, int64_t length);

#define LYR_CHECK_RANGE(low, high, length)                                                          \
    do {                                                                                            \
        if (LYR_UNLIKELY((uint64_t)(low) > (uint64_t)(high) || (uint64_t)(high) > (uint64_t)(length))) \
            lyr_panic_range((int64_t)(low), (int64_t)(high), (int64_t)(length));                    \
    } while (0)

#define LYR_CHECK_INDEX(index, length)                                                              \
    do {                                                                                            \
        if (LYR_UNLIKELY((uint64_t)(index) >= (uint64_t)(length)))                                  \
            lyr_panic_index((int64_t)(index), (int64_t)(length));                                   \
    } while (0)

/* Integer arithmetic that panics instead of wrapping, in every profile. Both operands have
 * the operation's type (the emitter converts first); the expression's value is the result.
 * Shifts, the wrap operators and the conversions are in numeric.h. */
/* The type of x's value: a comma expression converts its operand as an assignment would — no
 * qualifiers (a volatile operand gives a plain result), and unlike arithmetic, no promotion. */
#define LYR_VALUE_TYPE_(x) __typeof__(((void)0, (x)))
#define LYR_CHECKED_ADD(a, b) LYR_CHECKED_OP_(__builtin_add_overflow, "+", a, b)
#define LYR_CHECKED_SUB(a, b) LYR_CHECKED_OP_(__builtin_sub_overflow, "-", a, b)
#define LYR_CHECKED_MUL(a, b) LYR_CHECKED_OP_(__builtin_mul_overflow, "*", a, b)
#define LYR_CHECKED_OP_(builtin, op, a, b)                                                          \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_result_;                                                             \
        if (LYR_UNLIKELY(builtin((a), (b), &lyr_result_))) lyr_panic_overflow(op);                  \
        lyr_result_;                                                                                \
    })

/* Division by zero panics (RT0001); so does the one signed quotient that does not fit, MIN / -1
 * (RT0002). A type is signed when its -1 is below zero. */
#define LYR_CHECKED_DIV(a, b)                                                                       \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_a_ = (a), lyr_b_ = (b);                                              \
        if (LYR_UNLIKELY(lyr_b_ == 0)) lyr_panic_division_by_zero();                                \
        if (LYR_UNLIKELY(LYR_IS_SIGNED_(lyr_a_) && lyr_b_ == (LYR_VALUE_TYPE_(a))-1 &&              \
                         lyr_a_ == LYR_MIN_OF_(lyr_a_)))                                            \
            lyr_panic_overflow("/");                                                                \
        lyr_a_ / lyr_b_;                                                                            \
    })
/* The remainder shares both faults: a zero divisor, and MIN % -1, whose quotient does not fit
 * (C leaves it undefined; the panic keeps `%` in step with `/`, as Swift and Rust do). */
#define LYR_CHECKED_REM(a, b)                                                                       \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(a) lyr_a_ = (a), lyr_b_ = (b);                                              \
        if (LYR_UNLIKELY(lyr_b_ == 0)) lyr_panic_division_by_zero();                                \
        if (LYR_UNLIKELY(LYR_IS_SIGNED_(lyr_a_) && lyr_b_ == (LYR_VALUE_TYPE_(a))-1 &&              \
                         lyr_a_ == LYR_MIN_OF_(lyr_a_)))                                            \
            lyr_panic_overflow("%");                                                                \
        lyr_a_ % lyr_b_;                                                                            \
    })
#define LYR_IS_SIGNED_(x) ((__typeof__(x))-1 < (__typeof__(x))0)
/* The smallest value of a signed type without naming it: the sign bit alone, shifted as unsigned
 * (a signed shift into the sign bit is undefined) and converted, which clang defines as wrapping. */
#define LYR_MIN_OF_(x) ((__typeof__(x))((uint64_t)1 << (sizeof(x) * 8 - 1)))

/* `x!` on an optional reference: the reference, or a panic when it is null (RT0004). */
#define LYR_UNWRAP(p)                                                                               \
    __extension__({                                                                                 \
        LYR_VALUE_TYPE_(p) lyr_p_ = (p);                                                            \
        if (LYR_UNLIKELY(lyr_p_ == 0)) lyr_panic_null();                                            \
        lyr_p_;                                                                                     \
    })

#endif
