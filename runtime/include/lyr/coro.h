/* Stackful coroutines: asymmetric and cooperative, each on a stack of its
 * own. The runtime gives the primitives only — create, resume, yield, status, the running
 * coroutine; generators are the compiler's, schedulers, tasks and channels Lyric's.
 * A coroutine runs on the thread that first resumed it, and only there. */
#ifndef LYR_CORO_H
#define LYR_CORO_H

#include "lyr/types.h"

#include <stddef.h>

typedef struct LyrCoro LyrCoro;
struct LyrErr;

typedef enum LyrCoroStatus {
    LYR_CORO_SUSPENDED = 1,  /* not started, or stopped at a yield: a resume runs it */
    LYR_CORO_RUNNING = 2,    /* running, or waiting for a coroutine it resumed */
    LYR_CORO_DONE = 3,       /* its body returned */
    LYR_CORO_PARKED = 4,     /* a coroutine of its chain parked: a resume continues that one */
    LYR_CORO_PANICKED = 5,   /* its body panicked: it left its stack, keeping the report */
} LyrCoroStatus;

/* A coroutine's body, run on the coroutine's stack at its first resume; returning ends it. */
typedef void (*LyrCoroBody)(void *arg);

/* The default stack reservation: 256 KiB in the release profile, 2 MiB in the others
 * (spec 13 rule 2). Unoptimized frames are about four times an optimized
 * one's: a JSON document of 512 levels took about 1.9 KiB a level at -O0 and overflowed 256 KiB at
 * 140, where the limit the library promises is 512 in every task. The reservation is address
 * space; pages are committed as they are reached. Only release defines NDEBUG (Target.cs). */
#ifdef NDEBUG
enum { LYR_CORO_STACK_DEFAULT = 256 * 1024 };
#else
enum { LYR_CORO_STACK_DEFAULT = 2 * 1024 * 1024 };
#endif

/* A coroutine around `body`, not started. `desc` is its type's descriptor — the coroutine is a
 * heap object like any other; `arg` is handed to the body and kept alive by the coroutine, the
 * place compiled code keeps what crosses a yield. `stack_size` 0 is the default; the stack is
 * reserved at the first resume and committed page by page as the body reaches it. Unreachable
 * while suspended, a coroutine is collected with its stack, and nothing on that stack runs.
 * Never NULL: exhaustion panics. */
LYR_RT_API LyrCoro *lyr_coro_new(const LyrDesc *desc, LyrCoroBody body, void *arg, size_t stack_size);

/* Runs `co` until it yields or its body returns, then comes back. Resuming a coroutine that runs
 * — itself, or one a coroutine already waits for — or one that is done, or one that belongs to
 * another thread, panics (RT0014). A panic in `co` leaves it and comes out of this
 * resume: the resumer panics again, with the same report. */
LYR_RT_API void lyr_coro_resume(LyrCoro *co);

/* Stops the running coroutine and goes back to its resumer; the next resume continues after this
 * call. With no coroutine running — on a thread's own stack — it panics (RT0014). */
LYR_RT_API void lyr_coro_yield(void);

/* A yield that hands over a value: its address, valid while the coroutine stays suspended — the
 * value lives in the suspended frame — and read by the resumer through lyr_coro_transfer. NULL
 * for a yield without one. */
LYR_RT_API void lyr_coro_yield_value(void *value);

/* A yield outside a coroutine's own body (06 §10a, A8): its value meets the running coroutine's
 * yield type only at run time, so the site names its type and the coroutine its own — a mismatch
 * panics (RT0014), as does such a yield with no coroutine running. `key` is the type as Lyric
 * writes it. */
LYR_RT_API void lyr_coro_yield_dynamic(void *value, const char *key);

/* The yield type a coroutine's pulls read, as Lyric writes it: what a dynamic yield is held to.
 * Left unset, a coroutine takes what a dynamic yield hands it unchecked. */
LYR_RT_API void lyr_coro_set_yield_key(LyrCoro *co, const char *key);

/* What the coroutine's latest yield handed over; after its body returned, what the body left
 * there (lyr_coro_set_transfer) — the result, or NULL. */
LYR_RT_API void *lyr_coro_transfer(const LyrCoro *co);
LYR_RT_API void lyr_coro_set_transfer(LyrCoro *co, void *value);

/* The error a coroutine's body ended with: set by the body's caller on the coroutine's
 * stack, taken — once — by the resumer, who throws it on. A heap object the coroutine keeps
 * alive until it is taken. */
LYR_RT_API void lyr_coro_set_error(LyrCoro *co, struct LyrErr *error);
LYR_RT_API struct LyrErr *lyr_coro_take_error(LyrCoro *co);

/* Parks the running chain at the scheduler: the innermost running coroutine stops where it
 * stands, and the outermost one of its chain — the one resumed from the thread's own stack, where
 * the scheduler runs — gives control back there, PARKED, as if it had yielded. The coroutines in
 * between keep waiting for the ones they resumed: the chain stays intact. A later lyr_coro_resume
 * of the outermost one continues the innermost where it parked. Parking with no coroutine running
 * panics (RT0014), as does closing a parked coroutine (cancellation is the scheduler's). */
LYR_RT_API void lyr_coro_park(void);

/* Closes a coroutine. One that is done, or was never resumed, ends without
 * running anything. One suspended at a yield is resumed to be unwound: the yield asks
 * lyr_coro_closing(), finds it set and throws, the body's defers run on the way out, and the body
 * ends — the error it ends with is left as at any end (lyr_coro_take_error). A yield while the
 * coroutine is being closed panics, as does closing one that runs (RT0014). Done afterwards. */
LYR_RT_API void lyr_coro_close(LyrCoro *co);

/* Whether the running coroutine was resumed to be closed: what compiled code asks right after a
 * yield returns. 0 on a thread's own stack. */
LYR_RT_API int lyr_coro_closing(void);

/* Marks a coroutine whose body has cleanup — a defer or a using — that only running it to its
 * end or closing it does. Dropped while suspended, such a coroutine is reported on the error
 * stream in the debug profile (the collector's net); nothing of it runs either way. */
LYR_RT_API void lyr_coro_set_cleanup(LyrCoro *co);

LYR_RT_API LyrCoroStatus lyr_coro_status(const LyrCoro *co);
LYR_RT_API void *lyr_coro_arg(const LyrCoro *co);

/* The coroutine running on the calling thread; NULL on the thread's own stack. */
LYR_RT_API LyrCoro *lyr_coro_current(void);

/* Foreign frames: a function C calls (std.ffi's trampolines) brackets itself with these, and the
 * coroutine keeps the count of C frames on its stack. A coroutine with any is not closed — that
 * is a panic, as C's frames cannot be unwound — and not collected: its stack is kept, with one
 * warning per process. A panic in it ends the process (lyr_coro_panic_leave). On a thread's own
 * stack they do nothing. */
LYR_RT_API void lyr_coro_enter_foreign(void);
LYR_RT_API void lyr_coro_leave_foreign(void);
LYR_RT_API int lyr_coro_foreign_depth(const LyrCoro *co);

/* Coroutine stacks in use — started and not yet released. For tests and hosts. */
LYR_RT_API size_t lyr_coro_stacks(void);

#endif
