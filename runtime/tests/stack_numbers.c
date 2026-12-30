/* Numbers in a frame keep nothing alive.
 * A stack is read at every byte, so two numbers side by side are read as one word as well: a small
 * number n behind another small one gives the address n * 4 GiB. This test lets the heap's first
 * object go, which lies where the heap begins, and collects from a frame that holds every n up to
 * the end of a process's addresses. A heap that began at a multiple of 4 GiB would keep the object,
 * so it begins at none, wherever the system puts the reservation.
 * Prints "stack numbers ok". */
#include "lyr/lyr.h"
#include "check.h"
#include "conservative.h"

enum { BYTES = 1024 * 1024, NUMBERS = 32 * 1024 };

static const LyrDesc bytes_desc = { .size = (uint32_t)offsetof(LyrArr, data), .flags = LYR_DESC_ARRAY,
                                    .elem_size = 1, .name = "test.Bytes" };

static int deaths;
static void count_death(void *context) { (void)context; deaths++; }

NOINLINE static void make_first(void) {
    LyrArr *first = lyr_alloc_array(&bytes_desc, BYTES);
    (void)lyr_weak_new(first, count_death, NULL);
}

NOINLINE static void collect_beside_numbers(void) {
    volatile int64_t frame[2 * NUMBERS];
    for (int64_t n = 0; n < NUMBERS; n++) {
        frame[2 * n] = 5;
        frame[2 * n + 1] = n;
    }
    lyr_gc_collect();
    lyr_gc_collect();
    CHECK(frame[2 * NUMBERS - 1] == NUMBERS - 1);  /* the frame lived through both */
}

static int64_t program(void) {
    make_first();
    wipe_stack();
    collect_beside_numbers();
    CHECK(deaths == 1);
#ifndef LYR_GC_BOEHM
    /* no multiple of 4 GiB, whatever a frame holds; read only now: the base is the first object's
     * address, and a copy of it left in a register before the collections would keep the object */
    CHECK((uint32_t)lyr_gc_heap_base != 0);
#endif
    lyr_println(lyr_str_from_cstr("stack numbers ok"));
    return 0;
}

int main(int argc, char **argv) { return lyr_run_main(argc, argv, program); }
