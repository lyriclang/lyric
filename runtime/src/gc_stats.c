/* The collector's numbers: every pause, the collections young and full, the heap and what lives
 * in it — for bench/gc, and for hosts once the header is public. One recorder for either
 * collector: the own one records a pause from the stop's request to the restart, Boehm's from its
 * world's stop to its start.
 *
 * The pauses are counted in a histogram of a fixed size, so that a program that runs for weeks
 * does not grow with them. A pause under 32 ns has a bucket of its own, and every power of two
 * above is divided into 32 buckets of one width. The percentiles are the middle of the bucket
 * that holds the pause at their rank, never above the longest: within 1/64 (1.6 %) of that pause.
 * The count, the total, the maximum and the log2 histogram are exact. */
#include "lyr/gc.h"
#include "lyr/init.h"
#include "internal.h"

#include <stdatomic.h>
#include <stdio.h>
#include <string.h>

enum {
    SUB_BITS = 5,
    SUB = 1 << SUB_BITS,
    BUCKETS = (64 - SUB_BITS + 1) * SUB, /* the small ones, then 2^5 up to 2^63 */
};

static atomic_flag guard = ATOMIC_FLAG_INIT;
static uint64_t histogram[BUCKETS];
static uint64_t pause_count, young_count;
static uint64_t pause_total, pause_max;

static void take_guard(void) {
    while (atomic_flag_test_and_set_explicit(&guard, memory_order_acquire)) {}
}

static void give_guard(void) { atomic_flag_clear_explicit(&guard, memory_order_release); }

static size_t bucket_of(uint64_t ns) {
    if (ns < SUB) return (size_t)ns;
    unsigned power = 63 - (unsigned)__builtin_clzll(ns);
    return (size_t)(power - SUB_BITS + 1) * SUB + (size_t)((ns >> (power - SUB_BITS)) & (SUB - 1));
}

/* The shortest pause of a bucket, and how many lengths it holds. */
static uint64_t bucket_start(size_t bucket, uint64_t *width) {
    if (bucket < SUB) {
        *width = 1;
        return bucket;
    }
    unsigned shift = (unsigned)(bucket / SUB) - 1;
    *width = (uint64_t)1 << shift;
    return (uint64_t)(SUB + bucket % SUB) << shift;
}

void lyr_gc_record_pause(uint64_t ns, int young) {
    take_guard();
    histogram[bucket_of(ns)]++;
    pause_count++;
    young_count += young != 0;
    pause_total += ns;
    if (ns > pause_max) pause_max = ns;
    give_guard();
}

/* The pause at a rank, counted from 0 in ascending order; the guard is held. */
static uint64_t pause_at(uint64_t rank) {
    uint64_t seen = 0;
    for (size_t i = 0; i < BUCKETS; i++) {
        seen += histogram[i];
        if (seen > rank) {
            uint64_t width, start = bucket_start(i, &width);
            uint64_t middle = start + width / 2;
            return middle < pause_max ? middle : pause_max;
        }
    }
    return pause_max;
}

void lyr_gc_stats(LyrGcStats *out) {
    memset(out, 0, sizeof *out);
    take_guard();
    out->collections = pause_count;
    out->young = young_count;
    out->full = pause_count - young_count;
    out->pause_total_ns = pause_total;
    out->pause_max_ns = pause_max;
    if (pause_count > 0) {
        out->pause_p50_ns = pause_at((pause_count - 1) / 2);
        out->pause_p99_ns = pause_at((pause_count - 1) * 99 / 100);
    }
    for (size_t i = 0; i < BUCKETS; i++) {
        if (histogram[i] == 0) continue;
        uint64_t width, start = bucket_start(i, &width);
        size_t power = 63 - (size_t)__builtin_clzll(start | 1); /* a bucket lies within one */
        if (power < sizeof out->pause_log2 / sizeof out->pause_log2[0]) out->pause_log2[power] += histogram[i];
    }
    give_guard();
    out->heap_bytes = lyr_gc_heap_size();
    out->live_bytes = lyr_gc_live_bytes();
}

/* std.gc's GcNumbers (stdlib5/std/gc.lyr), field for field. */
typedef struct {
    int64_t collections, young, full;
    int64_t pause_total_ns, pause_max_ns, pause_p50_ns, pause_p99_ns;
    int64_t heap_bytes, live_bytes;
} LyrGcNumbers;

/* The numbers std.gc's stats() gives: the counts and the pauses are read in one go, under the
 * guard a pause is recorded with. Collects nothing and allocates nothing. */
LYR_RT_API LyrGcNumbers lyr_gc_numbers(void) {
    LyrGcStats stats;
    lyr_gc_stats(&stats);
    return (LyrGcNumbers){
        (int64_t)stats.collections, (int64_t)stats.young, (int64_t)stats.full,
        (int64_t)stats.pause_total_ns, (int64_t)stats.pause_max_ns,
        (int64_t)stats.pause_p50_ns, (int64_t)stats.pause_p99_ns,
        (int64_t)stats.heap_bytes, (int64_t)stats.live_bytes,
    };
}

/* The types the unclosed objects not said yet are of. A program with more of them at once than
 * the table holds gets the rest counted in one line. */
enum { UNCLOSED = 32 };
static struct { const char *type; size_t count; } unclosed[UNCLOSED];
static size_t unclosed_types, unclosed_more;
static atomic_int unclosed_pending;

void lyr_gc_note_unclosed(const char *type) {
    take_guard();
    size_t i = 0;
    while (i < unclosed_types && strcmp(unclosed[i].type, type) != 0) i++;
    if (i < unclosed_types) unclosed[i].count++;
    else if (i < UNCLOSED) {
        unclosed[i].type = type;
        unclosed[i].count = 1;
        unclosed_types++;
    } else unclosed_more++;
    atomic_store_explicit(&unclosed_pending, 1, memory_order_relaxed);
    give_guard();
}

static void say(size_t count, const char *type) {
    char line[512];
    int n = count == 1
        ? snprintf(line, sizeof line, "warning: an object of %s was collected without close()\n", type)
        : snprintf(line, sizeof line, "warning: %zu objects of %s were collected without close()\n", count, type);
    if (n > 0) lyr_write_stderr(line, (size_t)n < sizeof line ? (size_t)n : sizeof line - 1);
}

void lyr_gc_say_unclosed(void) {
    if (!atomic_load_explicit(&unclosed_pending, memory_order_relaxed)) return;
    for (;;) {
        take_guard();
        if (unclosed_types == 0) {
            size_t more = unclosed_more;
            unclosed_more = 0;
            atomic_store_explicit(&unclosed_pending, 0, memory_order_relaxed);
            give_guard();
            if (more > 0) say(more, "other types");
            return;
        }
        unclosed_types--;
        const char *type = unclosed[unclosed_types].type;
        size_t count = unclosed[unclosed_types].count;
        give_guard();
        say(count, type);
    }
}

int64_t lyr_gc_stat(int64_t which) {
    if (which == LYR_GC_STAT_RESET) {
        take_guard();
        memset(histogram, 0, sizeof histogram);
        pause_count = young_count = 0;
        pause_total = pause_max = 0;
        give_guard();
        return 0;
    }
    LyrGcStats stats;
    lyr_gc_stats(&stats);
    switch (which) {
    case LYR_GC_STAT_COLLECTIONS: return (int64_t)stats.collections;
    case LYR_GC_STAT_YOUNG: return (int64_t)stats.young;
    case LYR_GC_STAT_FULL: return (int64_t)stats.full;
    case LYR_GC_STAT_PAUSE_TOTAL_NS: return (int64_t)stats.pause_total_ns;
    case LYR_GC_STAT_PAUSE_MAX_NS: return (int64_t)stats.pause_max_ns;
    case LYR_GC_STAT_PAUSE_P50_NS: return (int64_t)stats.pause_p50_ns;
    case LYR_GC_STAT_PAUSE_P99_NS: return (int64_t)stats.pause_p99_ns;
    case LYR_GC_STAT_HEAP_BYTES: return (int64_t)stats.heap_bytes;
    case LYR_GC_STAT_LIVE_BYTES: return (int64_t)stats.live_bytes;
    default: return -1;
    }
}
