/* The panic path: message, backtrace, hook, exit 101. */
#include "internal.h"
#include "lyr/gc.h"
#include "lyr/console.h"
#include "lyr/init.h"
#include "lyr/numeric.h"
#include "lyr/string.h"
#include "lyr/types.h"

#include <stdarg.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#else
#  include <unistd.h>
#endif

static _Atomic(LyrPanicHook) hook;
static _Atomic(void *) hook_context;

void lyr_set_panic_hook(LyrPanicHook given, void *context) {
    atomic_store(&hook_context, context);
    atomic_store(&hook, given);
}

/* One report per process. The first panicking thread writes it and ends the process; a second
 * thread waits for that end instead of interleaving its report; the same thread panicking again —
 * in the hook, or in the trace itself — ends at once with what it has. */
static atomic_int panicking;
static _Thread_local int this_thread_panicking;

static char report[32 * 1024];
static char message_copy[1024];

LYR_NORETURN static void lyr_panic_wait(void) {
    LYR_GC_ENTER_SAFE();  /* for good: the process ends around it */
    for (;;) {
#ifdef _WIN32
        Sleep(1000);
#else
        pause();
#endif
    }
}

#ifdef _WIN32
static wchar_t window_text[8 * 1024];
static wchar_t window_title[MAX_PATH];

/* A window program started from the desktop or a console has no stream to write to. */
static int reaches_nobody(void) {
    const char *image = (const char *)GetModuleHandleW(NULL);
    const IMAGE_DOS_HEADER *dos = (const IMAGE_DOS_HEADER *)image;
    const IMAGE_NT_HEADERS *headers = (const IMAGE_NT_HEADERS *)(image + dos->e_lfanew);
    if (headers->OptionalHeader.Subsystem != IMAGE_SUBSYSTEM_WINDOWS_GUI) return 0;
    HANDLE stream = GetStdHandle(STD_ERROR_HANDLE);
    return stream == NULL || stream == INVALID_HANDLE_VALUE || GetFileType(stream) == FILE_TYPE_UNKNOWN;
}

/* user32 is loaded only here: no program depends on it for this. */
static DWORD WINAPI show_window(LPVOID unused) {
    (void)unused;
    HMODULE user32 = LoadLibraryW(L"user32.dll");
    if (user32 == NULL) return 0;
    typedef int(WINAPI * MessageBoxFn)(HWND, LPCWSTR, LPCWSTR, UINT);
    MessageBoxFn box = (MessageBoxFn)(void *)GetProcAddress(user32, "MessageBoxW");
    if (box) box(NULL, window_text, window_title, MB_OK | MB_ICONERROR | MB_SETFOREGROUND);
    return 0;
}

void lyr_panic_window(const char *text, size_t len) {
    /* a program's own main only: a host, and what it links the library into, is not asked for */
    if (!lyr_process_args() || atomic_load(&hook) || !reaches_nobody()) return;
    /* the window stays small: the report's first lines */
    size_t shown = 0;
    for (int lines = 0; shown < len && lines < 25; shown++)
        if (text[shown] == '\n') lines++;
    int wide = MultiByteToWideChar(CP_UTF8, 0, text, (int)shown, window_text,
                                   (int)(sizeof window_text / sizeof *window_text) - 1);
    window_text[wide > 0 ? wide : 0] = 0;
    wchar_t path[MAX_PATH];
    DWORD got = GetModuleFileNameW(NULL, path, MAX_PATH);
    const wchar_t *name = path;
    for (DWORD i = 0; i < got && i < MAX_PATH; i++)
        if (path[i] == L'\\') name = path + i + 1;
    lstrcpynW(window_title, got > 0 && got < MAX_PATH ? name : L"panic", MAX_PATH);
    /* a thread of its own: the panicking one pumps no messages into the program's windows */
    HANDLE thread = CreateThread(NULL, 0, show_window, NULL, 0, NULL);
    if (thread == NULL) return;
    LYR_GC_ENTER_SAFE();
    WaitForSingleObject(thread, INFINITE);
    LYR_GC_LEAVE_SAFE();
    CloseHandle(thread);
}
#else
void lyr_panic_window(const char *text, size_t len) { (void)text; (void)len; }
#endif

/* The report and the end: the frames given, or those of where the panic stands. */
LYR_NORETURN static void report_and_end(const char *code, const char *message, const LyrFault *fault, int in_handler,
                                        const char *trace) {
    lyr_term_emergency_restore();
    if (this_thread_panicking) {
        char line[1200];
        int n = snprintf(line, sizeof line, "panic while panicking [%s]: %s\n", code, message);
        if (n > 0) lyr_write_stderr(line, (size_t)n < sizeof line ? (size_t)n : sizeof line - 1);
        _Exit(101);
    }
    this_thread_panicking = 1;
    if (atomic_exchange(&panicking, 1)) lyr_panic_wait();
    /* what the program wrote before, ahead of the report; a stream another thread holds is
     * left, and none in a signal handler, where no lock is to be taken */
    if (!in_handler) lyr_console_flush_all(0);

    snprintf(message_copy, sizeof message_copy, "%s", message);
    int n = snprintf(report, sizeof report, "panic [%s]: %s\n", code, message_copy);
    size_t header = n < 0 ? 0 : (size_t)n < sizeof report ? (size_t)n : sizeof report - 1;
    size_t frames;
    if (trace != NULL) {
        int m = snprintf(report + header, sizeof report - header, "%s", trace);
        frames = m < 0 ? 0 : (size_t)m < sizeof report - header ? (size_t)m : sizeof report - header - 1;
    } else {
        frames = lyr_trace_format(report + header, sizeof report - header, fault);
    }
    lyr_write_stderr(report, header + frames);

    LyrPanicHook given = atomic_load(&hook);
    if (given) {
        LyrPanicInfo info = { code, message_copy, report + header };
        given(&info, atomic_load(&hook_context));
    }
    lyr_panic_window(report, header + frames);
    /* exit runs the C library's handlers (flushing a C host's stdio); from a signal handler only
     * _Exit is safe. */
    if (in_handler) _Exit(101);
    exit(101);
}

void lyr_panic_report(const char *code, const char *message, const LyrFault *fault, int in_handler) {
    report_and_end(code, message, fault, in_handler, NULL);
}

void lyr_panic(const char *code, const char *format, ...) {
    char message[1024];
    va_list args;
    va_start(args, format);
    vsnprintf(message, sizeof message, format, args);
    va_end(args);
    /* A panic leaves the coroutine it happens in, and its resumer takes it from there. Out
     * of memory is the process's: allocating the report would only fail again. */
    if (strcmp(code, LYR_RT_OUT_OF_MEMORY) != 0) lyr_coro_panic_leave(code, message, NULL);
    lyr_panic_report(code, message, NULL, 0);
}

void lyr_panic_again(const char *code, const char *message, const char *trace) {
    lyr_coro_panic_leave(code, message, trace);
    report_and_end(code, message, NULL, 0, trace);
}

void lyr_panic_index(int64_t index, int64_t length) {
    lyr_panic(LYR_RT_INDEX, "index %lld out of bounds for length %lld", (long long)index, (long long)length);
}

void lyr_panic_range(int64_t low, int64_t high, int64_t length) {
    lyr_panic(LYR_RT_INDEX, "range %lld..%lld out of bounds for length %lld", (long long)low, (long long)high,
              (long long)length);
}

void lyr_panic_overflow(const char *operation) {
    lyr_panic(LYR_RT_OVERFLOW, "arithmetic overflow in '%s'", operation);
}

void lyr_panic_division_by_zero(void) {
    lyr_panic(LYR_RT_DIVISION_BY_ZERO, "division by zero");
}

void lyr_panic_null(void) {
    lyr_panic(LYR_RT_NULL_UNWRAP, "unwrapped a null value");
}

void lyr_panic_shift(int64_t count, int bits) {
    lyr_panic(LYR_RT_OVERFLOW, "shift by %lld exceeds the width of %d bits", (long long)count, bits);
}

void lyr_panic_char(uint32_t value) {
    lyr_panic(LYR_RT_CHAR, "0x%X is not a Unicode scalar value", (unsigned)value);
}

void lyr_panic_message(const LyrStr *message) {
    lyr_panic(LYR_RT_PANIC, "%.*s", (int)(message->len < 1000 ? message->len : 1000), message->bytes);
}

/* The word first, then what the program adds — nothing where it adds nothing. */
static int shown(const LyrStr *text, int most) { return (int)(text->len < most ? text->len : most); }

void lyr_panic_assert(const LyrStr *written, const LyrStr *message) {
    int w = shown(written, 400), m = shown(message, 1000);
    lyr_panic(LYR_RT_ASSERT, "assertion failed%s%.*s%s%.*s", w ? ": " : "", w, written->bytes, m ? ": " : "", m,
              message->bytes);
}

void lyr_panic_unreachable(const LyrStr *message) {
    int m = shown(message, 1000);
    lyr_panic(LYR_RT_UNREACHABLE, "unreachable%s%.*s", m ? ": " : "", m, message->bytes);
}

void lyr_panic_todo(const LyrStr *message) {
    int m = shown(message, 1000);
    lyr_panic(LYR_RT_TODO, "not implemented%s%.*s", m ? ": " : "", m, message->bytes);
}

void lyr_panic_walked(const LyrStr *what) {
    lyr_panic(LYR_RT_WALKED, "%.*s: changed while it was walked", shown(what, 100), what->bytes);
}

void lyr_panic_deadlock(void) {
    lyr_panic(LYR_RT_DEADLOCK, "deadlock: every task waits, and nothing can wake one");
}

void lyr_panic_poisoned(const LyrStr *code, const LyrStr *message) {
    lyr_panic(LYR_RT_POISONED, "lock poisoned by a panic: %.*s: %.*s", shown(code, 100), code->bytes,
              shown(message, 1000), message->bytes);
}

void lyr_panic_floor(void) {
    lyr_panic(LYR_RT_FLOOR, "control reached code the compiler holds unreachable");
}
