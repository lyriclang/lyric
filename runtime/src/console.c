/* The console's two buffered streams (lyr/console.h). */
#if defined(__APPLE__) && !defined(_DARWIN_C_SOURCE)
#  define _DARWIN_C_SOURCE 1
#endif
#if !defined(_WIN32) && !defined(_POSIX_C_SOURCE)
#  define _POSIX_C_SOURCE 200809L
#endif

#include "lyr/console.h"
#include "lyr/fs.h"
#include "lyr/init.h"
#include "internal.h"
#include "lyr/gc.h"
#include "lyr/time.h"

#include <limits.h>
#include <stdatomic.h>
#include <stddef.h>
#include <string.h>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
typedef SRWLOCK ConsoleLock;
#  define CONSOLE_LOCK_INIT SRWLOCK_INIT
#  define console_take(l) AcquireSRWLockExclusive(l)
#  define console_try(l) TryAcquireSRWLockExclusive(l)
#  define console_unlock(l) ReleaseSRWLockExclusive(l)
#else
#  include <errno.h>
#  include <poll.h>
#  include <pthread.h>
#  include <signal.h>
#  include <sys/ioctl.h>
#  include <termios.h>
#  include <unistd.h>
typedef pthread_mutex_t ConsoleLock;
#  define CONSOLE_LOCK_INIT PTHREAD_MUTEX_INITIALIZER
#  define console_take(l) pthread_mutex_lock(l)
#  define console_try(l) (pthread_mutex_trylock(l) == 0)
#  define console_unlock(l) pthread_mutex_unlock(l)
#endif

/* A stream's lock, waited for in a safe region when another thread holds it: the holder may be
 * blocked in a write the collector does not wait for. */
static void console_lock(ConsoleLock *l) {
    if (console_try(l)) return;
    LYR_GC_ENTER_SAFE();
    console_take(l);
    LYR_GC_LEAVE_SAFE();
}

#define CONSOLE_ROOM 8192

enum { UNDECIDED, BY_LINE, BY_BLOCK };

typedef struct {
    ConsoleLock lock;
    int mode;
    size_t used;
    uint8_t held[CONSOLE_ROOM];
} Stream;

static Stream streams[2] = { { CONSOLE_LOCK_INIT, UNDECIDED, 0, { 0 } }, { CONSOLE_LOCK_INIT, UNDECIDED, 0, { 0 } } };

static Stream *stream_of(int64_t stream) { return &streams[stream == 2 ? 1 : 0]; }

/* The standard error always a line at a time: a diagnostic in a
 * log or a CI job comes out when it is written, not 8 KiB later. */
static int a_line_at_a_time(int fd) {
    if (fd == 2 || lyr_stream_hooked(fd)) return 1;
#if defined(_WIN32)
    DWORD mode;
    return GetConsoleMode(GetStdHandle(fd == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE), &mode) != 0;
#else
    return isatty(fd);
#endif
}

static int64_t failure(int64_t kind, int64_t raw) {
    return -((kind << 32) | (raw & 0xFFFFFFFF));
}

#if defined(_WIN32)
/* A Windows console takes ECMA-48's sequences once virtual-terminal processing is on
 * (std.term): set when the stream's mode is first decided, so the same bytes mean the same there. */
static void enable_vt(int fd) {
    HANDLE h = GetStdHandle(fd == 2 ? STD_ERROR_HANDLE : STD_OUTPUT_HANDLE);
    DWORD mode;
    if (GetConsoleMode(h, &mode) && !(mode & ENABLE_VIRTUAL_TERMINAL_PROCESSING)) {
        SetConsoleMode(h, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
    }
}
#endif

int64_t lyr_console_is_terminal(int64_t stream) {
#if defined(_WIN32)
    DWORD mode;
    HANDLE h = GetStdHandle(stream == 0 ? STD_INPUT_HANDLE : stream == 2 ? STD_ERROR_HANDLE : STD_OUTPUT_HANDLE);
    return GetConsoleMode(h, &mode) != 0;
#else
    return isatty((int)stream) ? 1 : 0;
#endif
}

int64_t lyr_console_size(int64_t stream) {
#if defined(_WIN32)
    CONSOLE_SCREEN_BUFFER_INFO info;
    HANDLE h = GetStdHandle(stream == 2 ? STD_ERROR_HANDLE : STD_OUTPUT_HANDLE);
    if (!GetConsoleScreenBufferInfo(h, &info)) return -1;
    int64_t cols = (int64_t)info.srWindow.Right - info.srWindow.Left + 1;
    int64_t rows = (int64_t)info.srWindow.Bottom - info.srWindow.Top + 1;
    return (cols << 16) | rows;
#else
    struct winsize ws;
    if (ioctl((int)stream, TIOCGWINSZ, &ws) != 0) return -1;
    return ((int64_t)ws.ws_col << 16) | (int64_t)ws.ws_row;
#endif
}

/* `len` bytes to the stream: through a host's writer where one takes it, else to the system. */
static int64_t write_out(int fd, const uint8_t *bytes, size_t len) {
    if (lyr_stream_hooked(fd)) {
        if (fd == 2) lyr_write_stderr(bytes, len);
        else lyr_write_stdout(bytes, len);
        return 0;
    }
    LYR_GC_ENTER_SAFE();
    int64_t result = 0;
#if defined(_WIN32)
    HANDLE handle = GetStdHandle(fd == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE);
    while (len > 0) {
        DWORD chunk = len > 0x40000000u ? 0x40000000u : (DWORD)len, written = 0;
        if (!WriteFile(handle, bytes, chunk, &written, NULL)) {
            DWORD error = GetLastError();
            result = failure(error == ERROR_BROKEN_PIPE || error == ERROR_NO_DATA ? LYR_IO_BROKEN_PIPE : 0, (int64_t)error);
            break;
        }
        if (written == 0) {
            result = failure(0, 0);
            break;
        }
        bytes += written;
        len -= written;
    }
#else
    while (len > 0) {
        ssize_t written = write(fd, bytes, len);
        if (written < 0) {
            if (errno == EINTR) continue;
            result = failure(errno == EPIPE ? LYR_IO_BROKEN_PIPE : 0, errno);
            break;
        }
        bytes += written;
        len -= (size_t)written;
    }
#endif
    LYR_GC_LEAVE_SAFE();
    return result;
}

int64_t lyr_console_put(int64_t stream, const uint8_t *from, int64_t n) {
    Stream *s = stream_of(stream);
    console_lock(&s->lock);
    if (s->mode == UNDECIDED) {
        s->mode = a_line_at_a_time((int)stream) ? BY_LINE : BY_BLOCK;
#if defined(_WIN32)
        enable_vt((int)stream);
#endif
    }
    size_t room = CONSOLE_ROOM - s->used;
    size_t taken = n < 0 ? 0 : (size_t)n < room ? (size_t)n : room;
    memcpy(s->held + s->used, from, taken);
    s->used += taken;
    int due = s->used == CONSOLE_ROOM || (s->mode == BY_LINE && taken > 0 && memchr(from, '\n', taken) != NULL);
    console_unlock(&s->lock);
    return (int64_t)taken | ((int64_t)due << 32);
}

int64_t lyr_console_flush(int64_t stream) {
    Stream *s = stream_of(stream);
    console_lock(&s->lock);
    int64_t result = s->used > 0 ? write_out(stream == 2 ? 2 : 1, s->held, s->used) : 0;
    s->used = 0;
    console_unlock(&s->lock);
    return result;
}

void lyr_console_flush_all(int waiting) {
    for (int fd = 1; fd <= 2; fd++) {
        Stream *s = stream_of(fd);
        if (waiting) console_lock(&s->lock);
        else if (!console_try(&s->lock)) continue;
        if (s->used > 0) (void)write_out(fd, s->held, s->used);
        s->used = 0;
        console_unlock(&s->lock);
    }
}

void lyr_console_finish(void) {
    int64_t out = lyr_console_flush(1);
    (void)lyr_console_flush(2);
    if (out < 0 && (-out) >> 32 == LYR_IO_BROKEN_PIPE) lyr_console_gone();
}

void lyr_console_gone(void) {
#if !defined(_WIN32)
    if (!lyr_signals_allowed()) return;
    (void)lyr_console_flush(2);
    signal(SIGPIPE, SIG_DFL);
    raise(SIGPIPE);
    _exit(128 + SIGPIPE);
#endif
}

#if defined(_WIN32)
/* A console's characters as UTF-8: at most n / 3 UTF-16 units a read — each becomes at
 * most three bytes, a pair four —, a high surrogate at the end held for the next read; one reader
 * at a time. */
static ConsoleLock reading = CONSOLE_LOCK_INIT;
static wchar_t held_unit;

static int64_t read_console(HANDLE in, uint8_t *into, int64_t n) {
    wchar_t units[1024];
    int64_t room = n / 3 < 1023 ? n / 3 : 1023;
    if (room < 2) return failure(LYR_IO_INVALID_INPUT, 0);
    console_lock(&reading);
    LYR_GC_ENTER_SAFE();
    int have = 0;
    if (held_unit) {
        units[have++] = held_unit;
        held_unit = 0;
    }
    for (;;) {
        DWORD got = 0;
        if (!ReadConsoleW(in, units + have, (DWORD)(room - have), &got, NULL)) {
            DWORD error = GetLastError();
            LYR_GC_LEAVE_SAFE();
            console_unlock(&reading);
            return failure(0, (int64_t)error);
        }
        have += (int)got;
        if (got == 0 || !IS_HIGH_SURROGATE(units[have - 1])) break;
        /* half a pair: alone, read on for its other half; after others, keep it for the next */
        if (have == 1) continue;
        held_unit = units[--have];
        break;
    }
    LYR_GC_LEAVE_SAFE();
    int bytes = have == 0 ? 0 : WideCharToMultiByte(CP_UTF8, 0, units, have, (char *)into, (int)n, NULL, NULL);
    console_unlock(&reading);
    return bytes;
}
#endif

int64_t lyr_console_read(uint8_t *into, int64_t n) {
#if defined(_WIN32)
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    DWORD mode;
    if (GetConsoleMode(in, &mode)) return read_console(in, into, n);
    DWORD want = n > 0x40000000 ? 0x40000000 : (DWORD)n, got = 0;
    LYR_GC_ENTER_SAFE();
    BOOL read_ok = ReadFile(in, into, want, &got, NULL);
    LYR_GC_LEAVE_SAFE();
    if (!read_ok) {
        DWORD error = GetLastError();
        if (error == ERROR_BROKEN_PIPE || error == ERROR_HANDLE_EOF) return 0;
        return failure(0, (int64_t)error);
    }
    return (int64_t)got;
#else
    ssize_t got;
    LYR_GC_ENTER_SAFE();
    do {
        got = read(0, into, (size_t)n);
    } while (got < 0 && errno == EINTR);
    LYR_GC_LEAVE_SAFE();
    if (got < 0) return failure(0, errno);
    return (int64_t)got;
#endif
}

/* ---------------------------------------------------------------------------------------------
 * Raw terminal mode, non-blocking input polling, resize detection, and signal-safe restore.
 * --------------------------------------------------------------------------------------------- */

enum {
    TERM_INACTIVE = 0,
    TERM_ACTIVE = 1,
    TERM_TRANSITION = 2,
    TERM_VT_PASTE = 1,
    TERM_VT_MOUSE = 2,
};

static atomic_int raw_state;
static atomic_int raw_vt_modes;
static int raw_stdout_tty;
static int last_term_cols;
static int last_term_rows;

#if defined(_WIN32)
static volatile long lyr_winch_seen;
static DWORD saved_in_mode;
static DWORD saved_out_mode;
static int saved_out_valid;
static wchar_t raw_pending_surrogate;
#else
static volatile sig_atomic_t lyr_winch_seen;
static struct termios saved_termios;
static struct sigaction saved_winch;
static int saved_winch_ok;

static void on_term_winch(int sig) {
    (void)sig;
    lyr_winch_seen = 1;
}

static void write_all_safe(int fd, const char *bytes, size_t len) {
    while (len > 0) {
        ssize_t n = write(fd, bytes, len);
        if (n > 0) {
            bytes += n;
            len -= (size_t)n;
        } else if (n < 0 && errno == EINTR) {
            continue;
        } else {
            break;
        }
    }
}
#endif

static int64_t term_failure(int64_t kind, int64_t raw) {
    int64_t v = failure(kind, raw);
    /* -1 is reserved for EOF by lyr_term_read_bytes; map code 1 without a kind to > 15. */
    if (v >= -1) v = failure(16, raw);
    return v;
}

/* Async-signal-safe VT sequence cleanup when leaving raw mode or restoring after a fault. */
static void restore_vt_safe(void) {
    int modes = atomic_exchange(&raw_vt_modes, 0);
    if (!raw_stdout_tty || modes == 0) return;
    static const char mouse_off[] = "\x1b[?1006l\x1b[?1002l\x1b[?1000l";
    static const char paste_off[] = "\x1b[?2004l";
#if defined(_WIN32)
    HANDLE out = GetStdHandle(STD_OUTPUT_HANDLE);
    DWORD written = 0;
    if (modes & TERM_VT_MOUSE) WriteFile(out, mouse_off, (DWORD)(sizeof mouse_off - 1), &written, NULL);
    if (modes & TERM_VT_PASTE) WriteFile(out, paste_off, (DWORD)(sizeof paste_off - 1), &written, NULL);
#else
    if (modes & TERM_VT_MOUSE) write_all_safe(STDOUT_FILENO, mouse_off, sizeof mouse_off - 1);
    if (modes & TERM_VT_PASTE) write_all_safe(STDOUT_FILENO, paste_off, sizeof paste_off - 1);
#endif
}

int64_t lyr_term_raw_enter(void) {
    int expected = TERM_INACTIVE;
    if (!atomic_compare_exchange_strong(&raw_state, &expected, TERM_TRANSITION)) {
        return failure(LYR_IO_ALREADY_EXISTS, 0);
    }
#if defined(_WIN32)
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    if (!GetConsoleMode(in, &saved_in_mode)) {
        DWORD err = GetLastError();
        atomic_store(&raw_state, TERM_INACTIVE);
        return failure(LYR_IO_UNSUPPORTED, (int64_t)err);
    }
    DWORD raw_in = (saved_in_mode & ~(DWORD)(ENABLE_ECHO_INPUT | ENABLE_LINE_INPUT | ENABLE_PROCESSED_INPUT))
                 | ENABLE_VIRTUAL_TERMINAL_INPUT | ENABLE_WINDOW_INPUT;
    if (!SetConsoleMode(in, raw_in)) {
        DWORD err = GetLastError();
        atomic_store(&raw_state, TERM_INACTIVE);
        return failure(0, (int64_t)err);
    }
    HANDLE out = GetStdHandle(STD_OUTPUT_HANDLE);
    saved_out_valid = GetConsoleMode(out, &saved_out_mode) ? 1 : 0;
    if (saved_out_valid && !(saved_out_mode & ENABLE_VIRTUAL_TERMINAL_PROCESSING)) {
        SetConsoleMode(out, saved_out_mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
    }
    raw_stdout_tty = saved_out_valid;
    raw_pending_surrogate = 0;
    lyr_winch_seen = 0;
    last_term_cols = 0;
    last_term_rows = 0;
    CONSOLE_SCREEN_BUFFER_INFO info;
    if (GetConsoleScreenBufferInfo(out, &info)) {
        last_term_cols = (int)(info.srWindow.Right - info.srWindow.Left + 1);
        last_term_rows = (int)(info.srWindow.Bottom - info.srWindow.Top + 1);
    }
#else
    if (!isatty(STDIN_FILENO)) {
        int err = errno ? errno : ENOTTY;
        atomic_store(&raw_state, TERM_INACTIVE);
        return failure(LYR_IO_UNSUPPORTED, err);
    }
    if (tcgetattr(STDIN_FILENO, &saved_termios) != 0) {
        int err = errno;
        atomic_store(&raw_state, TERM_INACTIVE);
        return failure(err == ENOTTY ? LYR_IO_UNSUPPORTED : 0, err);
    }
    struct termios raw = saved_termios;
    raw.c_iflag &= ~(tcflag_t)(IGNBRK | BRKINT | PARMRK | ISTRIP | INLCR | IGNCR | ICRNL | IXON);
    raw.c_oflag &= ~(tcflag_t)(OPOST);
    raw.c_lflag &= ~(tcflag_t)(ECHO | ECHONL | ICANON | ISIG | IEXTEN);
    raw.c_cflag &= ~(tcflag_t)(CSIZE | PARENB);
    raw.c_cflag |= CS8;
    raw.c_cc[VMIN] = 1;
    raw.c_cc[VTIME] = 0;
    if (tcsetattr(STDIN_FILENO, TCSANOW, &raw) != 0) {
        int err = errno;
        atomic_store(&raw_state, TERM_INACTIVE);
        return failure(0, err);
    }
    raw_stdout_tty = isatty(STDOUT_FILENO) ? 1 : 0;
    lyr_winch_seen = 0;
    last_term_cols = 0;
    last_term_rows = 0;
    struct winsize ws;
    if (ioctl(STDIN_FILENO, TIOCGWINSZ, &ws) == 0 || ioctl(STDOUT_FILENO, TIOCGWINSZ, &ws) == 0) {
        last_term_cols = (int)ws.ws_col;
        last_term_rows = (int)ws.ws_row;
    }
    saved_winch_ok = 0;
    struct sigaction sa;
    memset(&sa, 0, sizeof sa);
    sa.sa_handler = on_term_winch;
    sigemptyset(&sa.sa_mask);
    sa.sa_flags = 0;
    if (sigaction(SIGWINCH, &sa, &saved_winch) == 0) {
        saved_winch_ok = 1;
    }
#endif
    atomic_store(&raw_vt_modes, 0);
    atomic_store(&raw_state, TERM_ACTIVE);
    return 0;
}

void lyr_term_raw_leave(void) {
    int expected = TERM_ACTIVE;
    if (!atomic_compare_exchange_strong(&raw_state, &expected, TERM_TRANSITION)) return;
    restore_vt_safe();
#if defined(_WIN32)
    SetConsoleMode(GetStdHandle(STD_INPUT_HANDLE), saved_in_mode);
    if (saved_out_valid) SetConsoleMode(GetStdHandle(STD_OUTPUT_HANDLE), saved_out_mode);
    raw_pending_surrogate = 0;
#else
    tcsetattr(STDIN_FILENO, TCSANOW, &saved_termios);
    if (saved_winch_ok) {
        sigaction(SIGWINCH, &saved_winch, NULL);
        saved_winch_ok = 0;
    }
#endif
    atomic_store(&raw_state, TERM_INACTIVE);
}

void lyr_term_emergency_restore(void) {
    if (atomic_exchange(&raw_state, TERM_INACTIVE) != TERM_ACTIVE) return;
    restore_vt_safe();
#if defined(_WIN32)
    SetConsoleMode(GetStdHandle(STD_INPUT_HANDLE), saved_in_mode);
    if (saved_out_valid) SetConsoleMode(GetStdHandle(STD_OUTPUT_HANDLE), saved_out_mode);
#else
    tcsetattr(STDIN_FILENO, TCSANOW, &saved_termios);
#endif
}

void lyr_term_set_vt_mode(int64_t bit, int64_t on) {
    if (atomic_load(&raw_state) != TERM_ACTIVE) return;
    int flag = bit == 1 ? TERM_VT_PASTE : bit == 2 ? TERM_VT_MOUSE : 0;
    if (flag == 0) return;
    if (on) {
        int prev = atomic_fetch_or(&raw_vt_modes, flag);
        if ((prev & flag) || !raw_stdout_tty) return;
        (void)lyr_console_flush(1);
        static const char paste_on[] = "\x1b[?2004h";
        static const char mouse_on[] = "\x1b[?1000h\x1b[?1002h\x1b[?1006h";
        const char *seq = flag == TERM_VT_PASTE ? paste_on : mouse_on;
        size_t len = flag == TERM_VT_PASTE ? sizeof paste_on - 1 : sizeof mouse_on - 1;
#if defined(_WIN32)
        DWORD written = 0;
        WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), seq, (DWORD)len, &written, NULL);
#else
        write_all_safe(STDOUT_FILENO, seq, len);
#endif
    } else {
        int prev = atomic_fetch_and(&raw_vt_modes, ~flag);
        if (!(prev & flag) || !raw_stdout_tty) return;
        (void)lyr_console_flush(1);
        static const char paste_off[] = "\x1b[?2004l";
        static const char mouse_off[] = "\x1b[?1006l\x1b[?1002l\x1b[?1000l";
        const char *seq = flag == TERM_VT_PASTE ? paste_off : mouse_off;
        size_t len = flag == TERM_VT_PASTE ? sizeof paste_off - 1 : sizeof mouse_off - 1;
#if defined(_WIN32)
        DWORD written = 0;
        WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), seq, (DWORD)len, &written, NULL);
#else
        write_all_safe(STDOUT_FILENO, seq, len);
#endif
    }
}

int64_t lyr_term_take_resize(int64_t *cols, int64_t *rows) {
#if defined(_WIN32)
    int saw = (int)InterlockedExchange(&lyr_winch_seen, 0);
    CONSOLE_SCREEN_BUFFER_INFO info;
    if (!GetConsoleScreenBufferInfo(GetStdHandle(STD_OUTPUT_HANDLE), &info)) return 0;
    int c = (int)(info.srWindow.Right - info.srWindow.Left + 1);
    int r = (int)(info.srWindow.Bottom - info.srWindow.Top + 1);
#else
    int saw = lyr_winch_seen ? 1 : 0;
    lyr_winch_seen = 0;
    struct winsize ws;
    if (ioctl(STDIN_FILENO, TIOCGWINSZ, &ws) != 0 && ioctl(STDOUT_FILENO, TIOCGWINSZ, &ws) != 0) return 0;
    int c = (int)ws.ws_col;
    int r = (int)ws.ws_row;
#endif
    if (!saw && c == last_term_cols && r == last_term_rows) return 0;
    last_term_cols = c;
    last_term_rows = r;
    if (cols != NULL) *cols = (int64_t)c;
    if (rows != NULL) *rows = (int64_t)r;
    return 1;
}

int64_t lyr_term_poll_resize(void) {
    int64_t cols = 0, rows = 0;
    if (!lyr_term_take_resize(&cols, &rows)) return -1;
    return (cols << 16) | (rows & 0xFFFF);
}

#if defined(_WIN32)
static int64_t win_deadline_ns(int64_t timeout_ms) {
    if (timeout_ms <= 0) return -1;
    int64_t now = lyr_clock_monotonic_ns();
    int64_t delta = timeout_ms > (INT64_MAX - now) / INT64_C(1000000)
                  ? INT64_MAX - now
                  : timeout_ms * INT64_C(1000000);
    return now + delta;
}
#endif

int64_t lyr_term_read_bytes(LyrArr *buf, int64_t timeout_ms) {
    if (buf == NULL || buf->len <= 0) return 0;
    uint8_t *ptr = LYR_ARR_DATA(buf, uint8_t);
    int64_t cap = buf->len;

#if defined(_WIN32)
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    DWORD mode = 0;
    if (GetConsoleMode(in, &mode)) {
        int64_t deadline = win_deadline_ns(timeout_ms);
        for (;;) {
            if (lyr_winch_seen) return 0;
            DWORD wait_ms = INFINITE;
            if (timeout_ms == 0) {
                wait_ms = 0;
            } else if (timeout_ms > 0) {
                int64_t left = deadline - lyr_clock_monotonic_ns();
                if (left <= 0) return 0;
                int64_t ms = left / 1000000 + (left % 1000000 != 0);
                wait_ms = ms > (int64_t)(INFINITE - 1) ? INFINITE - 1 : (DWORD)ms;
            }
            LYR_GC_ENTER_SAFE();
            DWORD w = WaitForSingleObject(in, wait_ms);
            LYR_GC_LEAVE_SAFE();
            if (w == WAIT_TIMEOUT) return 0;
            if (w == WAIT_FAILED) return term_failure(0, (int64_t)GetLastError());

            INPUT_RECORD recs[64];
            DWORD avail = 0;
            if (!PeekConsoleInputW(in, recs, 64, &avail)) return term_failure(0, (int64_t)GetLastError());
            if (avail == 0) {
                if (timeout_ms == 0) return 0;
                continue;
            }
            int64_t quarter = cap / 4;
            DWORD max_read = quarter <= 0 ? 1 : quarter > 64 ? 64 : (DWORD)quarter;
            DWORD got = 0;
            if (!ReadConsoleInputW(in, recs, max_read, &got)) return term_failure(0, (int64_t)GetLastError());
            int64_t written = 0;
            for (DWORD i = 0; i < got; i++) {
                if (recs[i].EventType == WINDOW_BUFFER_SIZE_EVENT) {
                    InterlockedExchange(&lyr_winch_seen, 1);
                } else if (recs[i].EventType == KEY_EVENT && recs[i].Event.KeyEvent.bKeyDown) {
                    WCHAR wc = recs[i].Event.KeyEvent.uChar.UnicodeChar;
                    if (wc == 0) continue;
                    wchar_t units[2];
                    int count = 0;
                    if (IS_HIGH_SURROGATE(wc)) {
                        raw_pending_surrogate = wc;
                        continue;
                    } else if (IS_LOW_SURROGATE(wc) && raw_pending_surrogate != 0) {
                        units[0] = raw_pending_surrogate;
                        units[1] = wc;
                        raw_pending_surrogate = 0;
                        count = 2;
                    } else {
                        raw_pending_surrogate = 0;
                        units[0] = wc;
                        count = 1;
                    }
                    if (cap - written < 4) break;
                    int utf8 = WideCharToMultiByte(CP_UTF8, 0, units, count, (char *)(ptr + written), (int)(cap - written), NULL, NULL);
                    if (utf8 > 0) written += utf8;
                }
            }
            if (written > 0) return written;
            if (lyr_winch_seen) return 0;
            if (timeout_ms == 0) return 0;
        }
    }
    DWORD want = cap > 0x40000000 ? 0x40000000 : (DWORD)cap;
    DWORD got = 0;
    LYR_GC_ENTER_SAFE();
    BOOL ok = ReadFile(in, ptr, want, &got, NULL);
    LYR_GC_LEAVE_SAFE();
    if (!ok) {
        DWORD err = GetLastError();
        if (err == ERROR_BROKEN_PIPE || err == ERROR_HANDLE_EOF) return -1;
        return term_failure(0, (int64_t)err);
    }
    return got == 0 ? -1 : (int64_t)got;
#else
    if (lyr_winch_seen) return 0;
    int64_t deadline = -1;
    if (timeout_ms > 0) {
        int64_t now = lyr_clock_monotonic_ns();
        int64_t delta = timeout_ms > (INT64_MAX - now) / INT64_C(1000000)
                      ? INT64_MAX - now
                      : timeout_ms * INT64_C(1000000);
        deadline = now + delta;
    }
    for (;;) {
        if (lyr_winch_seen) return 0;
        int ms = -1;
        if (timeout_ms == 0) {
            ms = 0;
        } else if (timeout_ms > 0) {
            int64_t left = deadline - lyr_clock_monotonic_ns();
            if (left <= 0) return 0;
            int64_t step = left / 1000000 + (left % 1000000 != 0);
            ms = step > INT_MAX ? INT_MAX : (int)step;
        }
        struct pollfd pfd;
        pfd.fd = STDIN_FILENO;
        pfd.events = POLLIN;
        pfd.revents = 0;
        LYR_GC_ENTER_SAFE();
        int ready = poll(&pfd, 1, ms);
        LYR_GC_LEAVE_SAFE();
        if (ready < 0) {
            if (errno == EINTR) {
                if (lyr_winch_seen || timeout_ms == 0) return 0;
                continue;
            }
            return term_failure(0, errno);
        }
        if (ready == 0) return 0;
        if (pfd.revents & POLLNVAL) return term_failure(LYR_IO_INVALID_INPUT, EBADF);
        if (pfd.revents & (POLLIN | POLLPRI)) {
            LYR_GC_ENTER_SAFE();
            ssize_t got = read(STDIN_FILENO, ptr, (size_t)cap);
            LYR_GC_LEAVE_SAFE();
            if (got > 0) return (int64_t)got;
            if (got == 0) return -1;
            if (errno == EINTR) {
                if (lyr_winch_seen || timeout_ms == 0) return 0;
                continue;
            }
            if (errno == EAGAIN || errno == EWOULDBLOCK) {
                if (timeout_ms == 0) return 0;
                continue;
            }
            if (errno == EIO) return -1;
            return term_failure(0, errno);
        }
        if (pfd.revents & (POLLHUP | POLLERR)) return -1;
    }
#endif
}
