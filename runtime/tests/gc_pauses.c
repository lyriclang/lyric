/* The pauses are kept in a histogram of a fixed size (gc_stats.c): two million of them cost no
 * memory, the count, the young ones, the total, the maximum and the log2 histogram are exact, and
 * the 50th and the 99th percentile are within 1/64 of the pause at their rank, never above the
 * maximum. A reset empties the histogram too. Prints "pauses ok". */
#include "lyr/lyr.h"
#include "check.h"
#include "../src/internal.h"

#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#  include <psapi.h>
#elif defined(__APPLE__)
#  include <mach/mach.h>
#else
#  include <unistd.h>
#endif

static size_t resident(void) {
#if defined(_WIN32)
    PROCESS_MEMORY_COUNTERS counters;
    if (!K32GetProcessMemoryInfo(GetCurrentProcess(), &counters, sizeof counters)) return 0;
    return counters.WorkingSetSize;
#elif defined(__APPLE__)
    task_vm_info_data_t info;
    mach_msg_type_number_t count = TASK_VM_INFO_COUNT;
    if (task_info(mach_task_self(), TASK_VM_INFO, (task_info_t)&info, &count) != KERN_SUCCESS) return 0;
    return (size_t)info.phys_footprint;
#else
    FILE *statm = fopen("/proc/self/statm", "r");
    if (statm == NULL) return 0;
    unsigned long size = 0, pages = 0;
    int read = fscanf(statm, "%lu %lu", &size, &pages);
    fclose(statm);
    return read == 2 ? pages * (size_t)sysconf(_SC_PAGESIZE) : 0;
#endif
}

enum { SAMPLES = 2000000 };

/* a fixed sequence: xorshift */
static uint64_t next(uint64_t *state) {
    *state ^= *state << 13;
    *state ^= *state >> 7;
    *state ^= *state << 17;
    return *state;
}

static int ascending(const void *a, const void *b) {
    uint64_t x = *(const uint64_t *)a, y = *(const uint64_t *)b;
    return x < y ? -1 : x > y;
}

static int within(uint64_t got, uint64_t exact) {
    uint64_t off = got > exact ? got - exact : exact - got;
    return off <= exact / 64;
}

static int64_t program(void) {
    /* pauses from nanoseconds to a second, every octave as often: written before the first
     * measure, so that the samples themselves do not count as growth */
    uint64_t *samples = malloc(SAMPLES * sizeof *samples);
    CHECK(samples != NULL);
    uint64_t state = 0x9E3779B97F4A7C15u, total = 0, max = 0, young = 0;
    for (size_t i = 0; i < SAMPLES; i++) {
        unsigned octave = (unsigned)(next(&state) % 30);
        samples[i] = ((uint64_t)1 << octave) + next(&state) % ((uint64_t)1 << octave);
        total += samples[i];
        if (samples[i] > max) max = samples[i];
        young += i % 3 == 0;
    }

    CHECK(lyr_gc_stat(LYR_GC_STAT_RESET) == 0);
    size_t before = resident();
    CHECK(before > 0);
    for (size_t i = 0; i < SAMPLES; i++) lyr_gc_record_pause(samples[i], i % 3 == 0);
    size_t after = resident();
    CHECK(after < before + (4u << 20)); /* eight bytes a pause would be 15 MiB */

    LyrGcStats stats;
    lyr_gc_stats(&stats);
    CHECK(stats.collections == SAMPLES);
    CHECK(stats.young == young);
    CHECK(stats.full == SAMPLES - young);
    CHECK(stats.pause_total_ns == total);
    CHECK(stats.pause_max_ns == max);

    uint64_t log2[sizeof stats.pause_log2 / sizeof stats.pause_log2[0]] = {0};
    for (size_t i = 0; i < SAMPLES; i++) log2[63 - __builtin_clzll(samples[i] | 1)]++;
    CHECK(memcmp(log2, stats.pause_log2, sizeof log2) == 0);

    qsort(samples, SAMPLES, sizeof *samples, ascending);
    CHECK(within(stats.pause_p50_ns, samples[(SAMPLES - 1) / 2]));
    CHECK(within(stats.pause_p99_ns, samples[(SAMPLES - 1) * (size_t)99 / 100]));
    free(samples);

    /* a reset leaves no pause behind; small ones are exact */
    CHECK(lyr_gc_stat(LYR_GC_STAT_RESET) == 0);
    lyr_gc_stats(&stats);
    CHECK(stats.collections == 0 && stats.pause_p50_ns == 0 && stats.pause_p99_ns == 0);
    for (size_t i = 0; i < sizeof log2 / sizeof log2[0]; i++) CHECK(stats.pause_log2[i] == 0);
    lyr_gc_record_pause(0, 1);
    lyr_gc_record_pause(31, 1);
    lyr_gc_record_pause(63, 0);
    lyr_gc_stats(&stats);
    CHECK(stats.pause_p50_ns == 31 && stats.pause_p99_ns == 31 && stats.pause_max_ns == 63);

    /* a percentile is never above the maximum */
    CHECK(lyr_gc_stat(LYR_GC_STAT_RESET) == 0);
    lyr_gc_record_pause(1u << 20, 0);
    lyr_gc_stats(&stats);
    CHECK(stats.pause_p50_ns == 1u << 20 && stats.pause_p99_ns == 1u << 20);

    /* beyond the 48 powers of two of pause_log2 a pause still counts and ranks */
    CHECK(lyr_gc_stat(LYR_GC_STAT_RESET) == 0);
    lyr_gc_record_pause((uint64_t)1 << 50, 0);
    lyr_gc_record_pause(UINT64_MAX / 2, 0);
    lyr_gc_stats(&stats);
    CHECK(stats.collections == 2);
    CHECK(within(stats.pause_p50_ns, (uint64_t)1 << 50));
    for (size_t i = 0; i < sizeof log2 / sizeof log2[0]; i++) CHECK(stats.pause_log2[i] == 0);

    lyr_println(lyr_str_from_cstr("pauses ok"));
    return 0;
}

int main(int argc, char **argv) { return lyr_run_main(argc, argv, program); }
