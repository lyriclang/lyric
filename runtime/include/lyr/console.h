/* The console's two buffered streams: the standard output (1)
 * and the standard error (2), 8 KiB each under a lock of their own. The output holds a line at a
 * time where it is a terminal or a host's writer takes it, a block otherwise — decided
 * at its first put; the error always a line. std.io puts and, where a flush
 * is due, decides where it runs: on the I/O pool where a scheduler runs, on the thread otherwise.
 * Every end of the program flushes both: the runtime's stop, a panic's report, an error that
 * leaves main.
 *
 * The buffers are the runtime's, not the library's: only the runtime sees every end. lyr_print,
 * lyr_println and lyr_write_* (lyr/init.h) stay a host's unbuffered way to the same streams. */
#ifndef LYR_CONSOLE_H
#define LYR_CONSOLE_H

#include "lyr/export.h"
#include "lyr/types.h"

#include <stdint.h>

/* BrokenPipe, as std.io's IoErrorKind counts it from 1 (lyr/fs.h). */
#define LYR_IO_BROKEN_PIPE 13

/* As much of `n` bytes as fits into the stream's buffer: how many | 1 << 32 where a flush is due —
 * the buffer full, or a newline taken in a stream held a line at a time. */
LYR_RT_API int64_t lyr_console_put(int64_t stream, const uint8_t *from, int64_t n);

/* What the stream holds, written: 0, or a failure as lyr/fs.h writes one — a pipe nobody reads is
 * BrokenPipe. What could not be written is dropped. */
LYR_RT_API int64_t lyr_console_flush(int64_t stream);

/* Both streams written, failures dropped — at every end of the program. With `waiting` 0 a stream
 * another thread holds is left as it is (a panic must not wait on a write that blocks). */
LYR_RT_API void lyr_console_flush_all(int waiting);

/* Both streams written at the runtime's stop — print's last flush, so a standard output nobody
 * reads ends the program as lyr_console_gone does. */
LYR_RT_API void lyr_console_finish(void);

/* A print's flush found nobody reading the standard output: the
 * program ends quietly of SIGPIPE, as the signal would have ended it — the standard error written
 * first. Only where the runtime owns the process's signals; a host decides itself, and Windows,
 * without the signal, goes on as Go goes on there. A Writer of stdout() throws BrokenPipe still. */
LYR_RT_API void lyr_console_gone(void);

/* At most `n` bytes of the standard input into `into`: how many, 0 at its end, or a
 * failure as lyr/fs.h writes one. A Windows console is read as UTF-16 and given as UTF-8 — at
 * most n / 3 characters a read, so they fit; half a surrogate pair waits for the next read. */
LYR_RT_API int64_t lyr_console_read(uint8_t *into, int64_t n);

/* Whether the standard stream (0 in, 1 out, 2 err) is a terminal (std.term): 1 or 0. */
LYR_RT_API int64_t lyr_console_is_terminal(int64_t stream);

/* The terminal of the standard output (1) or error (2): columns << 16 | rows, or -1 where it is
 * none. */
LYR_RT_API int64_t lyr_console_size(int64_t stream);

/* Enters raw mode on the standard input: 0, or a failure as lyr/fs.h writes one (Unsupported
 * when the standard input is not a terminal). */
LYR_RT_API int64_t lyr_term_raw_enter(void);

/* Leaves raw mode on the standard input, restoring the saved settings idempotently. */
LYR_RT_API void lyr_term_raw_leave(void);

/* Async-signal-safe restore of terminal settings from a panic or signal handler. */
LYR_RT_API void lyr_term_emergency_restore(void);

/* Enables or disables tracked VT input modes (bit 1: bracketed paste, bit 2: SGR mouse). */
LYR_RT_API void lyr_term_set_vt_mode(int64_t bit, int64_t on);

/* Reads available bytes from the standard input into `buf` with `timeout_ms` (< 0 waits
 * without bound, 0 polls): byte count >= 0 (0 on timeout, EAGAIN or pending resize), -1 on
 * end of input, < -1 on failure. */
LYR_RT_API int64_t lyr_term_read_bytes(LyrArr *buf, int64_t timeout_ms);

/* Checks whether a terminal resize occurred: returns 1 and writes *cols and *rows if so, 0
 * otherwise. */
LYR_RT_API int64_t lyr_term_take_resize(int64_t *cols, int64_t *rows);

/* Returns (cols << 16) | rows if a terminal resize occurred, or -1 otherwise. */
LYR_RT_API int64_t lyr_term_poll_resize(void);

#endif
