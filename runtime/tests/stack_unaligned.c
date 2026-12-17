/* References on a stack at any byte, not only at word boundaries.
 * An optimizing C compiler may keep part of a local aggregate in a frame at an address that is
 * not a multiple of a word: it splits the aggregate where the function reads a field apart, and the
 * rest — references included — lands as far past a word as the field was long. This test puts
 * references there by hand: N objects, each referenced only from one byte position of a buffer in
 * a frame, at every offset from one to seven past a word, on the thread's own stack and on a
 * suspended coroutine's. After a collection every object is alive and holds its value. A scan that
 * reads whole aligned words only finds none of them.
 * Prints "unaligned ok". */
#include "lyr/lyr.h"
#include "check.h"
#include "conservative.h"

#include <string.h>

enum { N = 70, STRIDE = 16 };

typedef struct Box { LyrObj header; int64_t value; } Box;
static const LyrDesc box_desc = { .size = sizeof(Box), .name = "test.Box" };
static const LyrDesc coroutine_desc = { .size = 0, .flags = LYR_DESC_CORO, .name = "test.Coroutine" };

static int deaths;
static void count_death(void *context) { (void)context; deaths++; }

/* Where reference i lies in a buffer: one to seven bytes past a word, never on one. */
static size_t offset_of(int i) { return (size_t)i * STRIDE + 1 + (size_t)(i % 7); }

/* The buffer's only copies: the boxes are made here, and this frame is gone before the collection. */
NOINLINE static void stash(unsigned char *area, int64_t first) {
    for (int i = 0; i < N; i++) {
        Box *box = lyr_alloc(&box_desc);
        box->value = first + i;
        (void)lyr_weak_new(box, count_death, NULL);
        memcpy(area + offset_of(i), &box, sizeof box);
    }
}

NOINLINE static void check_all(const unsigned char *area, int64_t first) {
    for (int i = 0; i < N; i++) {
        Box *box;
        memcpy(&box, area + offset_of(i), sizeof box);
        CHECK(box->header.desc == &box_desc);
        CHECK(box->value == first + i);
    }
}

static void holder_body(void *arg) {
    (void)arg;
    _Alignas(16) unsigned char area[N * STRIDE + STRIDE];
    stash(area, 1000);
    wipe_stack();
    lyr_coro_yield();  /* the references live in this suspended frame alone */
    check_all(area, 1000);
}

static int64_t program(void) {
    _Alignas(16) unsigned char area[N * STRIDE + STRIDE];
    stash(area, 0);

    LyrCoro *holder = lyr_coro_new(&coroutine_desc, holder_body, NULL, 0);
    lyr_coro_resume(holder);

    wipe_stack();
    lyr_gc_collect();
    lyr_gc_collect();
    CHECK(deaths == 0);
    check_all(area, 0);

    lyr_coro_resume(holder);
    CHECK(lyr_coro_status(holder) == LYR_CORO_DONE);

    lyr_println(lyr_str_from_cstr("unaligned ok"));
    return 0;
}

int main(int argc, char **argv) { return lyr_run_main(argc, argv, program); }
