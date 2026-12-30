/* Stages 2 and 3 of the collector contract (gc.h): the runtime's
 * own collector — non-moving, Immix blocks and lines, a precise heap and conservative stacks.
 *
 * The heap is one reservation of address space, taken by chunks of 4 MiB. A chunk holds
 * either Immix blocks of 32 KiB, each of 128 lines of 256 bytes, or large objects, page by
 * page; an object larger than half a chunk takes chunks of its own. Beside the heap, addressed in
 * parallel, lie the side tables: a byte per line (the epoch of the collection that found it live)
 * and one for its card (stage 3), a bit per 16-byte granule for where an object starts, and one
 * for its mark.
 *
 * A thread allocates by bumping through a buffer of its own — a run of free lines (gc.h). The
 * start bits are not written as an object is made: a buffer is parsed once, header by header,
 * when the thread leaves it, and every thread's buffer when a collection begins; the same pass
 * counts what the thread allocated.
 *
 * A collection stops the world, marks from the roots — every stack conservatively, the
 * module globals, the roots and ranges registered — through the heap precisely, by the
 * descriptors' maps, and leaves the rest to the allocators: a block is looked at again only when
 * one takes it, line by line. Large objects without a mark are freed in the pause.
 *
 * The world stops at safepoints: compiled code polls at loop back-edges and function entries,
 * and the runtime's blocking calls are safe regions. A thread stopped either way has its registers
 * on its stack and its stack scanned from where it stopped. No signal is involved.
 *
 * Most collections are young (sticky mark bits): they clear no mark — what is marked is old —,
 * mark from the roots and from the old objects on the lines whose card a store dirtied (gc.h's
 * barrier) — a coroutine's among them, whose card a switch into it or out of it marks: its stack
 * has no barrier of its own —, and descend into no marked object.
 * What survives is old from then on, where it lies. A full collection clears the marks and marks
 * the whole heap; it comes when the old heap doubled since the last one, when the heap has no
 * room, and when the program asks. */
#if defined(__linux__) && !defined(_GNU_SOURCE)
#  define _GNU_SOURCE  /* pthread_getattr_np */
#endif

#include "lyr/gc.h"
#include "lyr/panic.h"
#include "lyr/time.h"
#include "internal.h"

/* Under ASan every allocation takes the slow path (gc.h), memory the heap does not hand out
 * is poisoned — free lines and blocks, the pages of a large object that died — and a run is made
 * accessible as it is handed out: a stale pointer into freed memory is ASan's to report. The
 * collector's own reads of the heap are not instrumented: a conservative word may point into what
 * died. */
#if defined(__has_feature)
#  if __has_feature(address_sanitizer)
#    include <sanitizer/asan_interface.h>
#    define POISON(at, bytes) ASAN_POISON_MEMORY_REGION((const void *)(at), (bytes))
#    define UNPOISON(at, bytes) ASAN_UNPOISON_MEMORY_REGION((const void *)(at), (bytes))
#  endif
#endif
#ifndef POISON
#  define POISON(at, bytes) ((void)(at), (void)(bytes))
#  define UNPOISON(at, bytes) ((void)(at), (void)(bytes))
#endif

#include <errno.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#else
#  include <pthread.h>
#  include <sched.h>
#  include <signal.h>
#  include <sys/mman.h>
#  include <unistd.h>
#endif

/* --- geometry ---------------------------------------------------------------------------------- */

enum {
    GRANULE = LYR_GC_GRANULE,
    LINE = 256,
    BLOCK = 32 * 1024,
    CHUNK = 4 * 1024 * 1024,
    LINES_PER_BLOCK = BLOCK / LINE,
    BLOCKS_PER_CHUNK = CHUNK / BLOCK,
    /* the side tables of one chunk: a byte per line, a bit per granule */
    LINE_BYTES_PER_CHUNK = CHUNK / LINE,
    BIT_BYTES_PER_CHUNK = CHUNK / GRANULE / 8,
    /* large objects are laid out by pages of their own */
    PAGE = 4096,
    PAGES_PER_CHUNK = CHUNK / PAGE,
    /* an object up to this size bumps through the lines; above it, it is a large object */
    MEDIUM_MAX = 8 * 1024,
};

/* The reservation: as much address space as the system grants, from 256 GiB down to 4 GiB. It is
 * address space only — memory is committed a chunk at a time, and used as the heap grows. */
#define RESERVE_MAX ((uintptr_t)256 << 30)
#define RESERVE_MIN ((uintptr_t)4 << 30)

/* A collection comes after this much allocation at least, and after as much as lived through the
 * last one otherwise (the form of Go's GOGC = 100) — but after no more than YOUNG_MAX: a young
 * collection marks what survived since the last one, and its pause grows with that (the 99th
 * percentile is to stay under 10 ms). The old heap's growth paces the full collections. */
#define MIN_BUDGET ((size_t)4 << 20)
#define YOUNG_MAX ((size_t)8 << 20)
/* A full collection marks side by side when it expects at least this much alive: below it the
 * marking takes some milliseconds, and waking the helpers costs more than they share (measured: lru,
 * about 100 MiB alive, its longest pause 14.5 ms alone and 17–20 ms side by side; cache's full
 * collections from 438 MiB on are where sharing pays). */
#define SHARE_MIN ((size_t)128 << 20)
/* A full collection also after this many times as much allocation since the last full one as lived
 * through it, and FULL_MIN at least: a program whose old objects die while it
 * promotes little never doubles its old heap, and the doubling alone never collects it fully — its
 * dead stayed resident and nothing went back to the system. The marking stays a fraction of the
 * allocation, as in Go's GOGC; no clock, so the same program collects the same way every run.
 * FULL_MIN keeps a small heap from collecting fully every few young collections: at 64 MiB
 * binarytrees (a few MiB alive) lost 5–15 % and 2 ms of its longest pause; at 256 MiB it keeps
 * both and holds 50 MiB where it held 60. */
#define FULL_AFTER 4
#define FULL_MIN ((size_t)256 << 20)

#define NO_BLOCK UINT32_MAX

/* --- the system's memory ----------------------------------------------------------------------- */

/* `wish`: where the reservation would best lie, or NULL. The system may put it elsewhere. */
static void *os_reserve(size_t bytes, void *wish) {
#ifdef _WIN32
    (void)wish;
    return VirtualAlloc(NULL, bytes, MEM_RESERVE, PAGE_NOACCESS);
#else
    void *at = mmap(wish, bytes, PROT_NONE, MAP_PRIVATE | MAP_ANON | MAP_NORESERVE, -1, 0);
    return at == MAP_FAILED ? NULL : at;
#endif
}

static void os_release(void *at, size_t bytes) {
#ifdef _WIN32
    (void)bytes;
    VirtualFree(at, 0, MEM_RELEASE);
#else
    munmap(at, bytes);
#endif
}

static bool os_commit(void *at, size_t bytes) {
#ifdef _WIN32
    return VirtualAlloc(at, bytes, MEM_COMMIT, PAGE_READWRITE) != NULL;
#else
    return mprotect(at, bytes, PROT_READ | PROT_WRITE) == 0;
#endif
}

/* Memory the heap holds and does not use, given back to the system: its pages leave the
 * process's resident set, the address space stays. Windows decommits, and the memory is committed
 * again before it is handed out (os_commit, which commits what is committed already at no cost);
 * Linux drops the pages, macOS maps fresh ones over them. What it holds afterwards is zeroed when
 * it is handed out again, as any reused memory is. */
static void os_discard(void *at, size_t bytes) {
#if defined(_WIN32)
    VirtualFree(at, bytes, MEM_DECOMMIT);
#elif defined(__APPLE__)
    /* Darwin's advice frees lazily and the resident set keeps the pages: mapped over, they go now */
    mmap(at, bytes, PROT_READ | PROT_WRITE, MAP_FIXED | MAP_PRIVATE | MAP_ANON, -1, 0);
#else
    madvise(at, bytes, MADV_DONTNEED);
#endif
}

/* A stack is read at every byte, so two numbers side by side are read as one word too, the upper
 * half of the first below the lower half of the second: a small number n behind another one reads
 * as the address n * 4 GiB. The heap therefore begins at no multiple of 4 GiB, or such a pair in a
 * frame kept its first object alive, with all it holds. Every system can put it there: macOS,
 * left to choose, puts a reservation of this size at 112 * 4 GiB exactly, in every process;
 * Windows chooses by process, and about one process in a thousand began its heap there; Linux
 * chooses by process as well. So reserve_aligned steps over such a start, and macOS is asked for
 * an address whose upper and lower halves no count or size is likely to have.
 * A multiple of 4 GiB further inside the reservation is not stepped over: an object that lies on
 * one, in a heap grown that far, can be kept by such a pair. */
#if defined(__APPLE__)
#  define HEAP_WISH ((void *)(uintptr_t)0x5b3d5a400000)
#else
#  define HEAP_WISH NULL
#endif

/* The heap's reservation: `bytes` aligned to `align` (a power of two), beginning at no multiple of
 * 4 GiB. Reserved two `align` larger, the rest given back where the system lets it (POSIX), or
 * kept (Windows, which releases a reservation only whole). */
static uintptr_t reserve_aligned(size_t bytes, size_t align) {
    void *raw = os_reserve(bytes + 2 * align, HEAP_WISH);
    if (raw == NULL && HEAP_WISH != NULL) raw = os_reserve(bytes + 2 * align, NULL);
    if (raw == NULL) return 0;
    uintptr_t start = ((uintptr_t)raw + align - 1) & ~(uintptr_t)(align - 1);
    if ((uint32_t)start == 0) start += align;
#ifndef _WIN32
    size_t before = start - (uintptr_t)raw, after = 2 * align - before;
    if (before) munmap(raw, before);
    if (after) munmap((void *)(start + bytes), after);
#endif
    return start;
}

/* --- the heap and its side tables ---------------------------------------------------------------- */

typedef enum ChunkKind { CHUNK_UNUSED, CHUNK_BLOCKS, CHUNK_LARGE, CHUNK_HUGE } ChunkKind;

/* A block is free (no live line, on the free list), in use (a thread's buffer bumps through it),
 * full (looked at since the last collection, no run left for anyone), recyclable (on that list,
 * with runs of free lines), or unswept (not looked at since the last collection). */
typedef enum BlockState { BLOCK_FREE, BLOCK_IN_USE, BLOCK_FULL, BLOCK_RECYCLABLE, BLOCK_UNSWEPT } BlockState;

typedef struct Block {
    uint8_t state;
    uint8_t fresh;      /* never handed out since it was committed: its memory is zero already */
    uint8_t discarded;  /* free, its memory given back: committed again when it is taken */
    uint8_t young;      /* a run of it handed out since the last collection: it may hold young objects */
} Block;

typedef struct Chunk {
    uint8_t kind;
    uint8_t committed;
    uint8_t used;           /* taken once: its memory is no longer the zero the system committed */
    uint8_t discarded;      /* unused or all free, its memory given back: committed again when taken */
    uint8_t young;          /* CHUNK_LARGE, CHUNK_HUGE: an object made in it since the last collection */
    Block *blocks;          /* CHUNK_BLOCKS */
    uint16_t *pages;        /* CHUNK_LARGE: per page 0 when free, else 1 + the page its object starts on */
    uint32_t fresh_from;    /* CHUNK_LARGE: the pages from here on were never handed out */
    uint32_t free_pages;    /* CHUNK_LARGE */
    uintptr_t huge;         /* CHUNK_HUGE: the start of the object the chunk belongs to */
    size_t huge_bytes;      /* CHUNK_HUGE, on the object's first chunk: the bytes it took */
} Chunk;

static uintptr_t heap_base, heap_span;
static uint8_t *line_marks;   /* a byte per line: the epoch of the collection that last found it live */
static uint8_t *start_bits;   /* a bit per granule: an object starts there */
static uint8_t *mark_bits;    /* a bit per granule: the object starting there is marked */
static Chunk *chunks;
static size_t chunk_count;    /* chunks in the reservation */
static size_t chunks_taken;   /* the chunks below were taken once */

/* The barrier's copy of the reservation, and the cards: a byte per line, set by every store of a
 * reference into the line since the last collection (gc.h, P8). */
uintptr_t lyr_gc_heap_base, lyr_gc_heap_span;
uint8_t *lyr_gc_cards;

/* The epoch a line mark is compared against: a line is live when its mark is the current one. A
 * collection begins a new one, so that no line has to be unmarked. */
static uint8_t epoch = 1;

/* The bytes in use — blocks not free and pages of large objects — against the heap limit. */
static size_t bytes_in_use;
static size_t heap_limit;

/* The pace: bytes handed to allocators since the last collection, against the budget —
 * counted as runs are handed out, by every thread. The generations: what the last full
 * collection found alive, and what the young ones marked since — the old heap is their sum, the
 * budget grows with it, and a full collection comes when it doubled. */
static atomic_size_t since_collection;
static size_t budget = MIN_BUDGET;
static atomic_size_t collections, full_collections, young_collections;
static size_t live_full, promoted;
static size_t since_full;  /* bytes handed out since the last full collection (208) */

static inline size_t granule_of(uintptr_t at) { return (at - heap_base) / GRANULE; }
static inline size_t line_of(uintptr_t at) { return (at - heap_base) / LINE; }
static inline uintptr_t block_address(uint32_t block) { return heap_base + (uintptr_t)block * BLOCK; }
static inline Block *block_info(uint32_t block) {
    return &chunks[block / BLOCKS_PER_CHUNK].blocks[block % BLOCKS_PER_CHUNK];
}
static inline bool in_heap(uintptr_t at) { return at - heap_base < heap_span; }

static inline bool bit(const uint8_t *bits, size_t g) { return (bits[g >> 3] >> (g & 7)) & 1; }
static inline void set_bit(uint8_t *bits, size_t g) { bits[g >> 3] |= (uint8_t)(1u << (g & 7)); }
static inline void clear_bit(uint8_t *bits, size_t g) { bits[g >> 3] &= (uint8_t)~(1u << (g & 7)); }

static inline void set_start(uintptr_t at) { set_bit(start_bits, granule_of(at)); }

/* The start bits of [from, to), both line-aligned: two bytes a line. */
static void clear_starts(uintptr_t from, uintptr_t to) {
    memset(start_bits + granule_of(from) / 8, 0, (to - from) / GRANULE / 8);
}

/* One lock for what threads share: the free blocks, the chunks, the large objects, the lists of
 * roots and weak references, the registry of threads; a collection holds it throughout. A
 * thread's own buffer needs none. */
#ifdef _WIN32
static SRWLOCK heap_lock = SRWLOCK_INIT;
static void lock(void) { AcquireSRWLockExclusive(&heap_lock); }
static void unlock(void) { ReleaseSRWLockExclusive(&heap_lock); }
#else
static pthread_mutex_t heap_lock = PTHREAD_MUTEX_INITIALIZER;
static void lock(void) { pthread_mutex_lock(&heap_lock); }
static void unlock(void) { pthread_mutex_unlock(&heap_lock); }
#endif

static size_t heap_in_use(void) {
    lock();
    size_t bytes = bytes_in_use;
    unlock();
    return bytes;
}

LYR_NORETURN static void exhausted(size_t asked) {
    lyr_panic(LYR_RT_OUT_OF_MEMORY, "out of memory allocating %zu bytes (heap %zu bytes)", asked, heap_in_use());
}

/* Under the lock: room for `bytes` more within the heap limit. */
static bool within_limit(size_t bytes) {
    return heap_limit == 0 || (bytes <= heap_limit && bytes_in_use <= heap_limit - bytes);
}

/* Under the lock: chunk `c` committed with its side tables. */
static bool commit_chunk(size_t c) {
    Chunk *chunk = &chunks[c];
    if (chunk->committed) return true;
    if (!os_commit((void *)(heap_base + c * CHUNK), CHUNK)) return false;
    if (!os_commit(line_marks + c * LINE_BYTES_PER_CHUNK, LINE_BYTES_PER_CHUNK)) return false;
    if (!os_commit(lyr_gc_cards + c * LINE_BYTES_PER_CHUNK, LINE_BYTES_PER_CHUNK)) return false;
    if (!os_commit(start_bits + c * BIT_BYTES_PER_CHUNK, BIT_BYTES_PER_CHUNK)) return false;
    if (!os_commit(mark_bits + c * BIT_BYTES_PER_CHUNK, BIT_BYTES_PER_CHUNK)) return false;
    chunk->committed = 1;
    return true;
}

/* Under the lock: chunk `c`'s memory committed again where it was given back. */
static bool recommit(size_t c) {
    if (!chunks[c].discarded) return true;
    if (!os_commit((void *)(heap_base + c * CHUNK), CHUNK)) return false;
    chunks[c].discarded = 0;
    return true;
}

/* Under the lock: a chunk of `kind`, committed; -1 when the reservation is used up or the system
 * refuses the memory. */
static ptrdiff_t take_chunk(ChunkKind kind) {
    size_t c = 0;
    while (c < chunks_taken && chunks[c].kind != CHUNK_UNUSED) c++;
    if (c == chunks_taken) {
        if (chunks_taken == chunk_count) return -1;
        chunks_taken++;
    }
    Chunk *chunk = &chunks[c];
    if (!commit_chunk(c)) return -1;
    /* a chunk a huge object held and left is taken again: what it hands out is zeroed, not fresh */
    uint8_t fresh = !chunk->used;
    chunk->used = 1;
    if (!recommit(c)) return -1;
    if (kind == CHUNK_BLOCKS && chunk->blocks == NULL) {
        chunk->blocks = calloc(BLOCKS_PER_CHUNK, sizeof(Block));
        if (chunk->blocks == NULL) return -1;
    }
    if (kind == CHUNK_LARGE && chunk->pages == NULL) {
        chunk->pages = calloc(PAGES_PER_CHUNK, sizeof(uint16_t));
        if (chunk->pages == NULL) return -1;
    }
    chunk->kind = (uint8_t)kind;
    if (kind == CHUNK_BLOCKS) {
        for (size_t b = 0; b < BLOCKS_PER_CHUNK; b++) chunk->blocks[b] = (Block){ BLOCK_FREE, fresh };
    } else if (kind == CHUNK_LARGE) {
        memset(chunk->pages, 0, PAGES_PER_CHUNK * sizeof(uint16_t));
        chunk->fresh_from = fresh ? 0 : PAGES_PER_CHUNK;
        chunk->free_pages = PAGES_PER_CHUNK;
    }
    return (ptrdiff_t)c;
}

/* --- the objects -------------------------------------------------------------------------------- */

/* The bytes of the object at `at`, rounded to granules: its descriptor's size, or for an array, a
 * string or a coroutine what the header and the length say. */
LYR_NO_SANITIZE static size_t object_bytes(const LyrObj *object) {
    const LyrDesc *desc = object->desc;
    size_t bytes;
    if (desc->flags & LYR_DESC_ARRAY) bytes = offsetof(LyrArr, data) + (size_t)((const LyrArr *)object)->len * desc->elem_size;
    else if (desc->flags & LYR_DESC_STRING) bytes = offsetof(LyrStr, bytes) + (size_t)((const LyrStr *)object)->len + 1;
    else if (desc->flags & LYR_DESC_CORO) bytes = sizeof(LyrCoro);
    else bytes = desc->size;
    return LYR_GC_ROUND(bytes);
}

/* The granule of the nearest start at or below granule `g`, not below `first`; -1 when there is
 * none. The table read a word at a time: a block's starts are 32 words. */
static ptrdiff_t start_at_or_below(size_t g, size_t first) {
    const uint64_t *words = (const uint64_t *)(const void *)start_bits;
    size_t w = g >> 6;
    uint64_t bits = words[w] & (~(uint64_t)0 >> (63 - (g & 63)));
    while (bits == 0) {
        if (w <= first >> 6) return -1;
        bits = words[--w];
    }
    size_t found = w * 64 + 63 - (size_t)__builtin_clzll(bits);
    return found < first ? -1 : (ptrdiff_t)found;
}

/* The start of the object `at` points into — its start or any byte inside it (views) —
 * or 0 when `at` points into no object of the heap: outside it (a static object, a number), into
 * a free block, or past the end of the object before it. A conservative word and a reference of a
 * map are asked alike. A word on a start is that object, its header unread: most references are,
 * and a young collection meets an old object, marked already, at every other one — the
 * header is a cache miss the mark bit spares. */
LYR_NO_SANITIZE static uintptr_t object_of(uintptr_t at) {
    if (!in_heap(at)) return 0;
    size_t c = (at - heap_base) / CHUNK;
    if (c >= chunks_taken) return 0;
    const Chunk *chunk = &chunks[c];
    uintptr_t start;
    switch (chunk->kind) {
    case CHUNK_BLOCKS: {
        uint32_t block = (uint32_t)((at - heap_base) / BLOCK);
        if (block_info(block)->state == BLOCK_FREE) return 0;
        if (at % GRANULE == 0 && bit(start_bits, granule_of(at))) return at;
        ptrdiff_t found = start_at_or_below(granule_of(at), granule_of(block_address(block)));
        if (found < 0) return 0;
        start = heap_base + (uintptr_t)found * GRANULE;
        break;
    }
    case CHUNK_LARGE: {
        uint16_t owner = chunk->pages[((at - heap_base) % CHUNK) / PAGE];
        if (owner == 0) return 0;
        start = heap_base + c * CHUNK + (uintptr_t)(owner - 1) * PAGE;
        if (!bit(start_bits, granule_of(start))) return 0;
        break;
    }
    case CHUNK_HUGE:
        start = chunk->huge;
        if (!bit(start_bits, granule_of(start))) return 0;
        break;
    default:
        return 0;
    }
    if (at == start) return start;
    return at - start < object_bytes((const LyrObj *)start) ? start : 0;
}

/* --- free blocks -------------------------------------------------------------------------------- */

typedef struct BlockStack {
    uint32_t *items;
    size_t count, capacity;
} BlockStack;

static BlockStack free_blocks, recyclable_blocks;

static bool push_block(BlockStack *stack, uint32_t block) {
    if (stack->count == stack->capacity) {
        size_t capacity = stack->capacity ? stack->capacity * 2 : 1024;
        uint32_t *grown = realloc(stack->items, capacity * sizeof *grown);
        if (grown == NULL) return false;
        stack->items = grown;
        stack->capacity = capacity;
    }
    stack->items[stack->count++] = block;
    return true;
}

/* The blocks the sweep has yet to look at since the last collection, in address order. */
static size_t sweep_cursor, sweep_end;

/* Under the lock: the next unswept block looked at — free, recyclable or full by its line marks;
 * a free one is no longer in use. NO_BLOCK when none is left. */
static uint32_t sweep_one(void) {
    while (sweep_cursor < sweep_end) {
        uint32_t block = (uint32_t)sweep_cursor++;
        Chunk *chunk = &chunks[block / BLOCKS_PER_CHUNK];
        if (chunk->kind != CHUNK_BLOCKS) {
            sweep_cursor = (block / BLOCKS_PER_CHUNK + 1) * (size_t)BLOCKS_PER_CHUNK;
            continue;
        }
        Block *info = &chunk->blocks[block % BLOCKS_PER_CHUNK];
        if (info->state != BLOCK_UNSWEPT) continue;
        const uint8_t *marks = line_marks + line_of(block_address(block));
        size_t live = 0;
        for (size_t l = 0; l < LINES_PER_BLOCK; l++) live += marks[l] == epoch;
        if (live == 0) {
            info->state = BLOCK_FREE;
            bytes_in_use -= BLOCK;
            POISON(block_address(block), BLOCK);
        } else {
            info->state = live == LINES_PER_BLOCK ? BLOCK_FULL : BLOCK_RECYCLABLE;
            /* What died keeps no start. Its head may lie on a line that stays, beside something
             * alive, and its tail on lines handed out again: a stale word on its start would mark
             * an object whose fields are another's now — and a coroutine's fields say where to read. */
            uint8_t *starts = start_bits + granule_of(block_address(block)) / 8;
            const uint8_t *marked = mark_bits + granule_of(block_address(block)) / 8;
            for (size_t b = 0; b < BLOCK / GRANULE / 8; b++) starts[b] &= marked[b];
            for (size_t l = 0; l < LINES_PER_BLOCK; l++) {
                if (marks[l] != epoch) POISON(block_address(block) + l * LINE, LINE);
            }
        }
        return block;
    }
    return NO_BLOCK;
}

/* What a collection is asked for: the budget is spent — a young one, unless the old heap doubled
 * since the last full one —; the heap has no room — a full one before LYR-RT0005 —; or
 * the program asks (lyr_gc_collect, lyr_gc_collect_young). */
typedef enum Need { PACED, FULL, YOUNG } Need;

static void collect(Need need);

/* A block for a thread's buffer: a recyclable one (for small objects, which fit its runs), a free
 * one, a new chunk's — and when the budget is spent a collection first, and when the heap limit is
 * reached a full one. NO_BLOCK when even that leaves none. */
static uint32_t take_block(bool small) {
    bool paced = false, full = false;
    lock();
    for (;;) {
        if (atomic_load_explicit(&since_collection, memory_order_relaxed) >= budget && !paced && !full) {
            unlock();
            collect(PACED);
            lock();
            paced = true;
            continue;
        }
        uint32_t block = NO_BLOCK;
        if (small && recyclable_blocks.count > 0) block = recyclable_blocks.items[--recyclable_blocks.count];
        while (block == NO_BLOCK) {
            uint32_t swept = sweep_one();
            if (swept == NO_BLOCK) break;
            Block *info = block_info(swept);
            if (info->state == BLOCK_FREE) {
                if (!push_block(&free_blocks, swept)) break;
            } else if (info->state == BLOCK_RECYCLABLE) {
                if (small) block = swept;
                else if (!push_block(&recyclable_blocks, swept)) break;
            }
        }
        if (block == NO_BLOCK && free_blocks.count > 0) {
            block = free_blocks.items[--free_blocks.count];
            Block *info = block_info(block);
            if (info->discarded) {
                if (!os_commit((void *)block_address(block), BLOCK)) {
                    free_blocks.count++;
                    break;
                }
                info->discarded = 0;
            }
            bytes_in_use += BLOCK;
        }
        if (block == NO_BLOCK && within_limit(BLOCK)) {
            ptrdiff_t c = take_chunk(CHUNK_BLOCKS);
            if (c >= 0) {
                /* the lowest block first: the heap grows upward */
                for (size_t b = BLOCKS_PER_CHUNK; b-- > 1;) push_block(&free_blocks, (uint32_t)((size_t)c * BLOCKS_PER_CHUNK + b));
                block = (uint32_t)((size_t)c * BLOCKS_PER_CHUNK);
                bytes_in_use += BLOCK;
            }
        }
        if (block != NO_BLOCK) {
            block_info(block)->state = BLOCK_IN_USE;
            unlock();
            return block;
        }
        if (full) break;
        unlock();
        collect(FULL);
        lock();
        full = true;
    }
    unlock();
    return NO_BLOCK;
}

/* --- the threads -------------------------------------------------------------------------------- */

/* A buffer a thread bumps through: a run of free lines of its block. The small one's bounds live in
 * lyr_mutator while the thread runs Lyric code (the fast path reads them there); the medium one —
 * Immix's overflow block, for an object of more than a line that does not fit where the small one
 * stands — only here. */
typedef struct Buffer {
    uintptr_t cursor, limit;
    uintptr_t parsed;   /* the objects below were parsed: their start bits set, counted */
    uint32_t block;     /* the block it bumps through, or NO_BLOCK */
    uint32_t line;      /* where the search for the block's next run goes on */
} Buffer;

/* Where a thread stands for a collection: running compiled code (it must be stopped), in a safe
 * region (blocked in the system: stopped already), or parked at a safepoint. */
enum { RUNNING, SAFE, PARKED };

typedef struct Thread {
    struct Thread *next, *prev;
    LyrMutator *mutator;   /* the thread's lyr_mutator */
    Buffer small, medium;
    bool in_slow_path;     /* the buffers here are the thread's truth, not lyr_mutator */
    uint64_t allocations, allocated_bytes;
    LyrStackCtx *own;      /* coro.c's record of the thread's own stack */
    LyrStackCtx *running;  /* the stack the thread runs on: its own, or a coroutine's */
    void *stack_base;      /* the cold end of its own stack */
    atomic_int state;
    uintptr_t stop_sp;     /* SAFE or PARKED: where its frames begin */
    uintptr_t *saved;      /* SAFE: the frames of the region's entry, copied — the callers' registers */
    size_t saved_words, saved_capacity;
    uintptr_t stack_limit; /* its own bound for the prologue's check, put back after a stop */
} Thread;

static _Thread_local Thread *self;
static Thread *threads;   /* under registry_lock */

/* The thread that has stopped the world: a region it enters during the collection (a warning
 * written by a coroutine's hook) is no region — it would wait for its own restart. */
static _Thread_local bool collecting_here;

/* The locks around a collection, taken in this order: one collection at a time (a mutator waits
 * for it in a safe region); the registry of threads, fixed from the stop to the restart; the heap,
 * once the world stands (a thread blocked on it is not stopped and would never park). */
#ifdef _WIN32
static SRWLOCK collect_lock = SRWLOCK_INIT, registry_lock = SRWLOCK_INIT, stop_lock = SRWLOCK_INIT;
static CONDITION_VARIABLE restarted = CONDITION_VARIABLE_INIT;
static void take(SRWLOCK *l) { AcquireSRWLockExclusive(l); }
static void give(SRWLOCK *l) { ReleaseSRWLockExclusive(l); }
static void wait_restart(void) { SleepConditionVariableSRW(&restarted, &stop_lock, INFINITE, 0); }
static void signal_restart(void) { WakeAllConditionVariable(&restarted); }
typedef SRWLOCK Lock;
typedef CONDITION_VARIABLE Cond;
#define LOCK_INIT SRWLOCK_INIT
#define COND_INIT CONDITION_VARIABLE_INIT
static void wait_on(Cond *c, Lock *l) { SleepConditionVariableSRW(c, l, INFINITE, 0); }
static void wake_all(Cond *c) { WakeAllConditionVariable(c); }
#else
static pthread_mutex_t collect_lock = PTHREAD_MUTEX_INITIALIZER, registry_lock = PTHREAD_MUTEX_INITIALIZER,
                       stop_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t restarted = PTHREAD_COND_INITIALIZER;
static void take(pthread_mutex_t *l) { pthread_mutex_lock(l); }
static void give(pthread_mutex_t *l) { pthread_mutex_unlock(l); }
static void wait_restart(void) { pthread_cond_wait(&restarted, &stop_lock); }
static void signal_restart(void) { pthread_cond_broadcast(&restarted); }
typedef pthread_mutex_t Lock;
typedef pthread_cond_t Cond;
#define LOCK_INIT PTHREAD_MUTEX_INITIALIZER
#define COND_INIT PTHREAD_COND_INITIALIZER
static void wait_on(Cond *c, Lock *l) { pthread_cond_wait(c, l); }
static void wake_all(Cond *c) { pthread_cond_broadcast(c); }
#endif

int lyr_gc_stop_requested;

/* Waits until no stop is asked for. */
static void wait_for_restart(void) {
    take(&stop_lock);
    while (__atomic_load_n(&lyr_gc_stop_requested, __ATOMIC_SEQ_CST)) wait_restart();
    give(&stop_lock);
}

/* A thread stopped (SAFE or PARKED) running again: its state set first, the flag read after —
 * the collector sets the flag first and reads the state after, so one of the two sees the other.
 * When a stop is asked for meanwhile, the thread goes back to `stopped` and waits for its end. */
static void resume_running(Thread *t, int stopped) {
    for (;;) {
        atomic_store_explicit(&t->state, RUNNING, memory_order_seq_cst);
        if (!__atomic_load_n(&lyr_gc_stop_requested, __ATOMIC_SEQ_CST)) return;
        atomic_store_explicit(&t->state, stopped, memory_order_seq_cst);
        wait_for_restart();
    }
}

static Thread *current(void) {
    Thread *t = self;
    if (LYR_UNLIKELY(t == NULL)) lyr_panic(LYR_RT_INVARIANT, "a thread allocates without being attached to the collector");
    return t;
}

/* The objects made in `buffer` since its last parse: their start bits, and the thread's count. An
 * object whose descriptor gives it no size cannot be stepped over: a descriptor that lies (an
 * array's without LYR_DESC_ARRAY) is reported, not walked into. */
static void parse(Thread *t, Buffer *buffer) {
    uintptr_t at = buffer->parsed;
    while (at < buffer->cursor) {
        size_t bytes = object_bytes((const LyrObj *)at);
        if (LYR_UNLIKELY(bytes == 0)) {
            lyr_panic(LYR_RT_INVARIANT, "an object of %s has no size: its descriptor does not say what it is",
                      ((const LyrObj *)at)->desc->name);
        }
        set_start(at);
        t->allocations++;
        t->allocated_bytes += bytes;
        at += bytes;
    }
    buffer->parsed = at;
}

static void sync_in(Thread *t) {
    if (t->in_slow_path) return;
    t->small.cursor = t->mutator->cursor;
    t->small.limit = t->mutator->limit;
}

static void sync_out(Thread *t) {
    if (t->in_slow_path) return;
    t->mutator->cursor = t->small.cursor;
    t->mutator->limit = t->small.limit;
}

/* Hands out [from, to) of `buffer`'s block: zeroed (unless the block is fresh), its stale start
 * bits cleared. */
static void hand_out(Buffer *buffer, uintptr_t from, uintptr_t to) {
    Block *block = block_info(buffer->block);
    block->young = 1;
    UNPOISON(from, to - from);
    if (!block->fresh) {
        clear_starts(from, to);
        memset((void *)from, 0, to - from);
    }
    buffer->cursor = buffer->parsed = from;
    buffer->limit = to;
    atomic_fetch_add_explicit(&since_collection, to - from, memory_order_relaxed);
}

/* `buffer`'s block given up: full until the next collection looks at it again. */
static void retire(Buffer *buffer) {
    if (buffer->block != NO_BLOCK) {
        Block *block = block_info(buffer->block);
        block->state = BLOCK_FULL;
        block->fresh = 0;
    }
    *buffer = (Buffer){ 0, 0, 0, NO_BLOCK, 0 };
}

/* The block's next run of free lines of at least `bytes`, from where the search stands; false
 * when the block has none left — it is given up then. */
static bool next_run(Buffer *buffer, size_t bytes) {
    if (buffer->block == NO_BLOCK) return false;
    uintptr_t base = block_address(buffer->block);
    const uint8_t *marks = line_marks + line_of(base);
    uint32_t line = buffer->line;
    while (line < LINES_PER_BLOCK) {
        while (line < LINES_PER_BLOCK && marks[line] == epoch) line++;
        uint32_t first = line;
        while (line < LINES_PER_BLOCK && marks[line] != epoch) line++;
        if (line > first && (size_t)(line - first) * LINE >= bytes) {
            buffer->line = line;
            hand_out(buffer, base + (uintptr_t)first * LINE, base + (uintptr_t)line * LINE);
            return true;
        }
    }
    lock();
    retire(buffer);
    unlock();
    return false;
}

/* `buffer` refilled with a run of at least `bytes`: the rest of its block, else a block taken. */
static bool refill(Thread *t, Buffer *buffer, size_t bytes, bool small) {
    parse(t, buffer);
    if (next_run(buffer, bytes)) return true;
    for (;;) {
        uint32_t block = take_block(small);
        if (block == NO_BLOCK) return false;
        /* a collection on the way retired the buffers: this one starts afresh either way */
        buffer->block = block;
        buffer->line = 0;
        if (next_run(buffer, bytes)) return true;
    }
}

static void *bump(Buffer *buffer, size_t rounded) {
    uintptr_t at = buffer->cursor;
    buffer->cursor = at + rounded;
    return (void *)at;
}

/* --- large objects ---------------------------------------------------------------------------- */

/* Under the lock: `pages` free pages in a row in a large-object chunk, first fit; a chunk taken
 * when none has them. 0 when there is no room. */
static uintptr_t take_pages(size_t pages, bool *fresh) {
    for (size_t pass = 0; pass < 2; pass++) {
        for (size_t c = 0; c < chunks_taken; c++) {
            Chunk *chunk = &chunks[c];
            if (chunk->kind != CHUNK_LARGE || chunk->free_pages < pages) continue;
            if (!recommit(c)) return 0;
            size_t run = 0;
            for (size_t p = 0; p < PAGES_PER_CHUNK; p++) {
                run = chunk->pages[p] == 0 ? run + 1 : 0;
                if (run < pages) continue;
                size_t first = p + 1 - pages;
                for (size_t q = first; q <= p; q++) chunk->pages[q] = (uint16_t)(first + 1);
                chunk->free_pages -= (uint32_t)pages;
                *fresh = first >= chunk->fresh_from;
                if (p + 1 > chunk->fresh_from) chunk->fresh_from = (uint32_t)(p + 1);
                return heap_base + c * CHUNK + first * PAGE;
            }
        }
        if (pass == 0 && take_chunk(CHUNK_LARGE) < 0) return 0;
    }
    return 0;
}

/* Under the lock: chunks of their own for an object of more than half a chunk, `count` in a row;
 * `fresh` when none of them was taken before. */
static uintptr_t take_huge(size_t count, size_t bytes, bool *fresh) {
    size_t run = 0;
    for (size_t c = 0; c < chunk_count; c++) {
        bool unused = c >= chunks_taken || chunks[c].kind == CHUNK_UNUSED;
        run = unused ? run + 1 : 0;
        if (run < count) continue;
        size_t first = c + 1 - count;
        uintptr_t start = heap_base + first * CHUNK;
        *fresh = true;
        for (size_t d = first; d <= c; d++) {
            if (!commit_chunk(d) || !recommit(d)) return 0;
            if (chunks[d].used) *fresh = false;
            chunks[d].used = 1;
            chunks[d].kind = CHUNK_HUGE;
            chunks[d].huge = start;
        }
        chunks[first].huge_bytes = bytes;
        if (c + 1 > chunks_taken) chunks_taken = c + 1;
        return start;
    }
    return 0;
}

static void *allocate_large(Thread *t, size_t rounded, size_t asked) {
    size_t pages = (rounded + PAGE - 1) / PAGE;
    size_t bytes = pages * PAGE;
    bool fresh = true, paced = false, full = false;
    uintptr_t at = 0;
    lock();
    for (;;) {
        if (atomic_load_explicit(&since_collection, memory_order_relaxed) >= budget && !paced && !full) {
            unlock();
            collect(PACED);
            lock();
            paced = true;
        }
        if (within_limit(bytes)) {
            at = pages > PAGES_PER_CHUNK / 2 ? take_huge((bytes + CHUNK - 1) / CHUNK, bytes, &fresh) : take_pages(pages, &fresh);
            if (at != 0) {
                set_start(at);
                for (size_t c = (at - heap_base) / CHUNK, last = (at + bytes - 1 - heap_base) / CHUNK; c <= last; c++) chunks[c].young = 1;
                bytes_in_use += bytes;
                atomic_fetch_add_explicit(&since_collection, bytes, memory_order_relaxed);
                break;
            }
        }
        if (full) break;
        unlock();
        collect(FULL);
        lock();
        full = true;
    }
    unlock();
    if (at == 0) exhausted(asked);
    UNPOISON(at, bytes);
    if (!fresh) memset((void *)at, 0, rounded);
    t->allocations++;
    t->allocated_bytes += rounded;
    return (void *)at;
}

/* --- callbacks of what died --------------------------------------------------------------------- */

/* A weak reference whose object died, waiting for its callback (the Cleaner form): run on
 * the allocating thread at its next allocation or explicit collection, never in the pause. */
typedef struct Pending {
    struct Pending *next;
    LyrWeakCallback on_death;
    void *context;
    struct LyrWeak *weak;   /* the record, while it lives: freeing it cancels the callback */
} Pending;

/* A record in malloc memory, in a list the collection walks after marking: one whose object is
 * unmarked is cleared, and its callback queued. */
struct LyrWeak {
    void *object;
    LyrWeakCallback on_death;
    void *context;
    Pending *pending;   /* its callback, queued and not yet run */
    struct LyrWeak *next, *prev;
};

static Pending *pending;
static atomic_int callbacks_pending;
static _Thread_local bool draining;

static void run_callbacks(void) {
    if (draining) return;
    draining = true;
    for (;;) {
        lock();
        Pending *next = pending;
        if (next != NULL) {
            pending = next->next;
            if (next->weak != NULL) next->weak->pending = NULL;
        }
        if (pending == NULL) atomic_store_explicit(&callbacks_pending, 0, memory_order_relaxed);
        unlock();
        if (next == NULL) break;
        if (next->on_death != NULL) next->on_death(next->context);
        free(next);
    }
    draining = false;
}

/* --- the slow paths ----------------------------------------------------------------------------- */

static void *allocate(size_t asked) {
    size_t rounded = LYR_GC_ROUND(asked);
    Thread *t = current();
    if (LYR_UNLIKELY(atomic_load_explicit(&callbacks_pending, memory_order_relaxed))) run_callbacks();
    if (rounded > MEDIUM_MAX) return allocate_large(t, rounded, asked);
    sync_in(t);
    t->in_slow_path = true;
    void *at;
    if (rounded <= t->small.limit - t->small.cursor) {
        at = bump(&t->small, rounded);  /* the fast path's own case, under ASan */
    } else if (rounded > LINE) {
        /* Immix's overflow: an object of more than a line that does not fit where the small buffer
         * stands goes to a buffer of its own instead of giving up the small one's run */
        if (rounded > t->medium.limit - t->medium.cursor && !refill(t, &t->medium, rounded, false)) {
            t->in_slow_path = false;
            exhausted(asked);
        }
        at = bump(&t->medium, rounded);
    } else {
        if (!refill(t, &t->small, rounded, true)) {
            t->in_slow_path = false;
            exhausted(asked);
        }
        at = bump(&t->small, rounded);
    }
    t->in_slow_path = false;
    sync_out(t);
    return at;
}

void *lyr_gc_alloc_slow(const LyrDesc *desc, size_t bytes) {
    LyrObj *object = allocate(bytes);
    object->desc = desc;
    return object;
}

LyrArr *lyr_gc_alloc_array_slow(const LyrDesc *desc, int64_t count) {
    if (LYR_UNLIKELY(count < 0)) {
        lyr_panic(LYR_RT_ARGUMENT, "array length %lld is negative", (long long)count);
    }
    size_t fixed = offsetof(LyrArr, data);
    if (LYR_UNLIKELY(desc->elem_size != 0 && (uint64_t)count > (SIZE_MAX / 2 - fixed) / desc->elem_size)) {
        lyr_panic(LYR_RT_OUT_OF_MEMORY, "an array of %lld elements of %u bytes does not fit in memory",
                  (long long)count, desc->elem_size);
    }
    LyrArr *array = allocate(fixed + (size_t)count * desc->elem_size);
    array->header.desc = desc;
    array->len = count;
    return array;
}

LyrStr *lyr_gc_alloc_string_slow(int64_t len) {
    if (LYR_UNLIKELY(len < 0)) {
        lyr_panic(LYR_RT_ARGUMENT, "string length %lld is negative", (long long)len);
    }
    size_t fixed = offsetof(LyrStr, bytes) + 1;
    if (LYR_UNLIKELY((uint64_t)len > SIZE_MAX / 2 - fixed)) {
        lyr_panic(LYR_RT_OUT_OF_MEMORY, "a string of %lld bytes does not fit in memory", (long long)len);
    }
    LyrStr *string = allocate(fixed + (size_t)len);
    string->header.desc = &lyr_desc_string;
    string->len = len;
    return string;
}

/* --- roots ------------------------------------------------------------------------------------- */

/* A root lives in malloc memory, in a list the collection reads. */
struct LyrRoot {
    void *object;
    struct LyrRoot *next, *prev;
};

static LyrRoot *roots;

LyrRoot *lyr_root_new(void *object) {
    LyrRoot *root = malloc(sizeof *root);
    if (LYR_UNLIKELY(root == NULL)) lyr_panic(LYR_RT_OUT_OF_MEMORY, "out of memory allocating a root");
    root->object = object;
    root->prev = NULL;
    lock();
    root->next = roots;
    if (roots) roots->prev = root;
    roots = root;
    unlock();
    return root;
}

void *lyr_root_get(const LyrRoot *root) { return root->object; }
void lyr_root_set(LyrRoot *root, void *object) { root->object = object; }

void lyr_root_free(LyrRoot *root) {
    lock();
    if (root->prev) root->prev->next = root->next;
    else roots = root->next;
    if (root->next) root->next->prev = root->prev;
    unlock();
    free(root);
}

/* Ranges scanned conservatively besides the stacks. */
typedef struct Range { uintptr_t low, high; } Range;
static Range *ranges;
static size_t range_count, range_capacity;

void lyr_register_stack(void *low, void *high) {
    lock();
    if (range_count == range_capacity) {
        size_t capacity = range_capacity ? range_capacity * 2 : 16;
        Range *grown = realloc(ranges, capacity * sizeof *grown);
        if (grown == NULL) {
            unlock();
            lyr_panic(LYR_RT_OUT_OF_MEMORY, "out of memory registering a range");
        }
        ranges = grown;
        range_capacity = capacity;
    }
    ranges[range_count++] = (Range){ (uintptr_t)low, (uintptr_t)high };
    unlock();
}

void lyr_unregister_stack(void *low, void *high) {
    lock();
    for (size_t i = 0; i < range_count; i++) {
        if (ranges[i].low == (uintptr_t)low && ranges[i].high == (uintptr_t)high) {
            ranges[i] = ranges[--range_count];
            break;
        }
    }
    unlock();
}

/* The program's module globals: the emitted table of their reference words. */
typedef struct Globals { void **const *slots; size_t count; } Globals;
static Globals *globals;
static size_t globals_count;
static void **const *ignored_global_slots;
static size_t ignored_global_count;

void lyr_gc_add_globals(void **const *slots, size_t count) {
    lock();
    Globals *grown = realloc(globals, (globals_count + 1) * sizeof *grown);
    if (grown == NULL) {
        unlock();
        lyr_panic(LYR_RT_OUT_OF_MEMORY, "out of memory registering the globals");
    }
    globals = grown;
    globals[globals_count++] = (Globals){ slots, count };
    unlock();
}

void lyr_gc_remove_globals(void **const *slots, size_t count) {
    lock();
    for (size_t i = 0; i < globals_count; i++) {
        if (globals[i].slots == slots && globals[i].count == count) {
            globals[i] = globals[--globals_count];
            break;
        }
    }
    unlock();
}

/* --- weak references ------------------------------------------------------------------------- */

static LyrWeak *weaks;

LyrWeak *lyr_weak_new(void *object, LyrWeakCallback on_death, void *context) {
    LyrWeak *weak = malloc(sizeof *weak);
    if (LYR_UNLIKELY(weak == NULL)) lyr_panic(LYR_RT_OUT_OF_MEMORY, "out of memory allocating a weak reference");
    weak->object = object;
    weak->on_death = on_death;
    weak->context = context;
    weak->pending = NULL;
    weak->prev = NULL;
    lock();
    weak->next = weaks;
    if (weaks) weaks->prev = weak;
    weaks = weak;
    unlock();
    return weak;
}

void *lyr_weak_get(const LyrWeak *weak) {
    /* the collection clears it with the world stopped: no thread reads it meanwhile */
    return weak->object;
}

void lyr_weak_free(LyrWeak *weak) {
    lock();
    if (weak->pending != NULL) {
        weak->pending->on_death = NULL;  /* died, its callback not run yet: it will not */
        weak->pending->weak = NULL;
    }
    if (weak->prev) weak->prev->next = weak->next;
    else weaks = weak->next;
    if (weak->next) weak->next->prev = weak->prev;
    unlock();
    free(weak);
}

/* --- weak objects ------------------------------------------------------------------------------ */

/* std.gc's Weak<T> objects, their addresses in malloc memory, which the marking does not read. A
 * weak object is as young as its target or younger, so one that lived through a collection holds
 * a target that is old, or none: a young collection looks at the new ones alone. */
typedef struct Addresses {
    uintptr_t *at;
    size_t count, capacity;
} Addresses;

static Addresses young_weaks, old_weaks;
static atomic_uint_fast64_t weaks_examined;

static bool append(Addresses *list, uintptr_t address) {
    if (list->count == list->capacity) {
        size_t capacity = list->capacity ? list->capacity * 2 : 64;
        uintptr_t *grown = realloc(list->at, capacity * sizeof *grown);
        if (grown == NULL) return false;
        list->at = grown;
        list->capacity = capacity;
    }
    list->at[list->count++] = address;
    return true;
}

void lyr_gc_watch_weak(void *weak) {
    lock();
    bool kept = append(&young_weaks, (uintptr_t)weak);
    unlock();
    if (!kept) lyr_panic(LYR_RT_OUT_OF_MEMORY, "out of memory allocating a weak reference");
}

/* The collector clears the field with the world stopped, and a thread stops only at its polls
 * and blocking calls: a value read is on the stack of the thread that read it, or was read as
 * null. */
void *lyr_gc_weak_target(const void *weak) { return ((void *const *)weak)[1]; }

uint64_t lyr_gc_weaks_examined(void) { return atomic_load(&weaks_examined); }

/* --- objects to be closed ----------------------------------------------------------------------- */

/* The objects watched until they are closed (the debug profile's warning): a hash set of their
 * addresses, in malloc memory. 0: a free slot; 1: one whose object left. */
static uintptr_t *open_set;
static size_t open_slots, open_used, open_objects;

static size_t slot_of(uintptr_t address, size_t slots) {
    return (size_t)((address / GRANULE) * UINT64_C(0x9E3779B97F4A7C15) >> 16) & (slots - 1);
}

/* Under the lock: room for one more, the gone slots dropped. */
static bool open_room(void) {
    if ((open_used + 1) * 4 < open_slots * 3) return true;
    size_t slots = open_slots ? open_slots : 64;
    while ((open_objects + 1) * 2 >= slots) slots *= 2;
    uintptr_t *fresh = calloc(slots, sizeof *fresh);
    if (fresh == NULL) return false;
    for (size_t i = 0; i < open_slots; i++) {
        if (open_set[i] <= 1) continue;
        size_t s = slot_of(open_set[i], slots);
        while (fresh[s] != 0) s = (s + 1) & (slots - 1);
        fresh[s] = open_set[i];
    }
    free(open_set);
    open_set = fresh;
    open_slots = slots;
    open_used = open_objects;
    return true;
}

void lyr_gc_watch_close(void *object) {
    lock();
    if (open_room()) {  /* no memory: this one goes unwatched */
        size_t s = slot_of((uintptr_t)object, open_slots);
        while (open_set[s] > 1) s = (s + 1) & (open_slots - 1);
        if (open_set[s] == 0) open_used++;
        open_set[s] = (uintptr_t)object;
        open_objects++;
    }
    unlock();
}

void lyr_gc_closed(void *object) {
    lock();
    if (open_slots != 0) {
        for (size_t s = slot_of((uintptr_t)object, open_slots); open_set[s] != 0; s = (s + 1) & (open_slots - 1)) {
            if (open_set[s] != (uintptr_t)object) continue;
            open_set[s] = 1;
            open_objects--;
            break;
        }
    }
    unlock();
}

/* --- coroutines --------------------------------------------------------------------------------- */

/* The descriptor a coroutine is made with; lyr_coro_new puts its type's in place, which says
 * LYR_DESC_CORO as well. */
static const LyrDesc coro_desc = { .size = sizeof(LyrCoro), .flags = LYR_DESC_CORO, .name = "coroutine" };

LyrCoro *lyr_gc_alloc_coro(void) {
    return lyr_alloc(&coro_desc);
}

/* The coroutines whose death releases their stack (lyr_coro_abandoned): a list through the
 * coroutines themselves, which the marking does not follow. */
static LyrCoro *watched;

void lyr_gc_watch_coro(LyrCoro *co) {
    lock();
    if (!co->gc_watched) {
        co->gc_watched = 1;
        co->gc_prev = NULL;
        co->gc_next = watched;
        if (watched) watched->gc_prev = co;
        watched = co;
    }
    unlock();
}

static void unwatch(LyrCoro *co) {
    if (!co->gc_watched) return;
    if (co->gc_prev) co->gc_prev->gc_next = co->gc_next;
    else watched = co->gc_next;
    if (co->gc_next) co->gc_next->gc_prev = co->gc_prev;
    co->gc_next = co->gc_prev = NULL;
    co->gc_watched = 0;
}

void lyr_gc_unwatch_coro(LyrCoro *co) {
    lock();
    unwatch(co);
    unlock();
}

void *lyr_gc_thread_stack(void **base) {
    Thread *t = current();
    *base = t->stack_base;
    return t;
}

void lyr_gc_add_thread_stack(LyrStackCtx *own) {
    Thread *t = current();
    t->own = own;
    t->running = own;
}

void lyr_gc_remove_thread_stack(LyrStackCtx *own) {
    Thread *t = self;
    if (t != NULL && t->own == own) t->own = t->running = NULL;
}

/* A coroutine's stack changes only while it runs, and has no barrier: the switch is its barrier.
 * The card of the line the coroutine object starts on, marked for the one a switch leaves and the
 * one it enters — a young collection reads the coroutine whole from there, its stack too. */
static void ran(const Thread *t, const LyrStackCtx *ctx) {
    if (ctx == NULL || ctx == t->own) return;
    lyr_gc_card((const char *)ctx - offsetof(LyrCoro, ctx));
}

/* No collection stops a thread inside a switch — the world stops at safepoints, and a switch
 * has none — so a switch only says where the thread runs now, and marks what it changes. */
void lyr_gc_switch_begin(void *gc_handle, const LyrStackCtx *to) {
    Thread *t = gc_handle;
    ran(t, t->running);
    ran(t, to);
    t->running = (LyrStackCtx *)to;
}

void lyr_gc_switch_end(void) {}

/* --- marking --------------------------------------------------------------------------------- */

/* A marker: the stack it works off and the bytes it found alive. The collecting thread marks
 * with its own, each helper with one of its own; `marker` is the calling thread's. */
typedef struct Marker {
    uintptr_t *stack;
    size_t top, capacity;
    size_t live;
} Marker;

static Marker collector_marker;
static _Thread_local Marker *marker;
static size_t live_bytes;

static void push(uintptr_t object) {
    Marker *m = marker;
    if (m->top == m->capacity) {
        size_t capacity = m->capacity ? m->capacity * 2 : 4096;
        uintptr_t *grown = realloc(m->stack, capacity * sizeof *grown);
        if (grown == NULL) lyr_panic(LYR_RT_OUT_OF_MEMORY, "out of memory marking the heap");
        m->stack = grown;
        m->capacity = capacity;
    }
    m->stack[m->top++] = object;
}

/* The object starting at `start` marked and pushed; nothing when it was marked already. Its header
 * is not read here — where it is found, it is a cache miss —, but when the stack gives it back
 * (drain), fetched ahead by then. Markers mark side by side: the bit is set in one atomic step,
 * and only the marker that set it pushes the object; a marker alone sets it plainly. (With the
 * locked step everywhere and sharing from 32 MiB, binarytrees' longest pause was 11 ms against
 * 8–9 before markers shared; plainly alone and sharing from SHARE_MIN, 8–9 again — which of the
 * two did it, the measurement does not separate.) */
static int markers_running;  /* defined with the marking side by side, below */

LYR_NO_SANITIZE static void mark_object(uintptr_t start) {
    size_t g = granule_of(start);
    uint8_t *byte = &mark_bits[g >> 3], mask = (uint8_t)(1u << (g & 7));
    if (__atomic_load_n(byte, __ATOMIC_RELAXED) & mask) return;
    if (markers_running > 1) {
        if (__atomic_fetch_or(byte, mask, __ATOMIC_RELAXED) & mask) return;
    } else {
        *byte |= mask;
    }
    push(start);
}

/* A young collection under way: what a block or chunk holds that nobody handed out since the
 * last collection is old — marked, or dead since then —, and a word into it needs no more look. */
static bool young_only;

/* A word that may be a reference: the object it points into marked. In a young collection a word
 * into a block or chunk without young objects is answered by that alone: the blocks' records
 * are a small table, where the mark bits are the heap's one hundred and twenty-eighth — a young
 * collection meets old objects at most references a dirty line holds. A word on a marked start is
 * answered by the mark bit, without the start bits. Within the chunks taken: their side tables are
 * committed, the reservation's others not. */
static inline LYR_NO_SANITIZE void mark_word(uintptr_t value) {
    uintptr_t off = value - heap_base;
    if (off >= chunks_taken * (uintptr_t)CHUNK) return;
    if (young_only) {
        const Chunk *chunk = &chunks[off / CHUNK];
        if (!(chunk->kind == CHUNK_BLOCKS ? chunk->blocks[(off % CHUNK) / BLOCK].young : chunk->young)) return;
    }
    if (value % GRANULE == 0 && bit(mark_bits, off / GRANULE)) return;
    uintptr_t start = object_of(value);
    if (start != 0) mark_object(start);
}

/* Every pointer-aligned word of [low, high), conservatively: a registered range, an object without
 * a map. Not instrumented — a range may hold redzones. */
static LYR_NO_SANITIZE void scan_range(uintptr_t low, uintptr_t high) {
    low = (low + sizeof(uintptr_t) - 1) & ~(uintptr_t)(sizeof(uintptr_t) - 1);
    for (uintptr_t at = low; at + sizeof(uintptr_t) <= high; at += sizeof(uintptr_t)) {
        mark_word(*(const uintptr_t *)at);
    }
}

/* A stack, or a copy of one: the word at every byte of [low, high), not at every eighth. What a C
 * compiler keeps in a frame need not lie where the source put it: an optimizer splits a local
 * aggregate at the fields a function reads apart and moves the rest as one piece, aligned only as
 * well as the offset it starts at — a tag's four bytes read alone leave the payload behind them at
 * an address four past a word, a flag's one byte one past. The heap keeps the layouts its
 * descriptors name, and a range the layout its owner gave it; only the frames are the compiler's.
 * A load at any byte is one instruction on the targets the runtime is built for; said through the
 * type rather than memcpy, so that no library call, instrumented or not, reads a frame's redzone. */
typedef uintptr_t unaligned_word __attribute__((aligned(1), may_alias));
static LYR_NO_SANITIZE void scan_stack(uintptr_t low, uintptr_t high) {
    for (uintptr_t at = low; at + sizeof(uintptr_t) <= high; at++) {
        mark_word(*(const unaligned_word *)at);
    }
}

/* The words of `object` its map names: by element for an array, by word for the rest. */
LYR_NO_SANITIZE static void trace_map(uintptr_t start, const LyrDesc *desc) {
    if (desc->refmap_words == 0) return;
    if (desc->flags & LYR_DESC_ARRAY) {
        const LyrArr *array = (const LyrArr *)start;
        size_t words = desc->elem_size / sizeof(uintptr_t);
        if (words > desc->refmap_words * 64) words = desc->refmap_words * 64;
        for (int64_t i = 0; i < array->len; i++) {
            const uintptr_t *element = (const uintptr_t *)(const void *)(array->data + (size_t)i * desc->elem_size);
            for (size_t w = 0; w < words; w++) {
                if ((desc->refmap[w / 64] >> (w % 64)) & 1) mark_word(element[w]);
            }
        }
    } else {
        const uintptr_t *words = (const uintptr_t *)start;
        size_t count = desc->size / sizeof(uintptr_t);
        if (count > desc->refmap_words * 64) count = desc->refmap_words * 64;
        for (size_t w = 1; w < count; w++) {
            if ((desc->refmap[w / 64] >> (w % 64)) & 1) mark_word(words[w]);
        }
    }
}

/* A coroutine: what it keeps alive by its fields, and, while its stack is mapped and stopped,
 * every word of that stack from the saved stack pointer up, conservatively — what a suspended
 * coroutine's frames hold lives as long as the coroutine. */
LYR_NO_SANITIZE static void trace_coro(const LyrCoro *co) {
    if (co->status == 0) return;
    mark_word((uintptr_t)co->arg);
    mark_word((uintptr_t)co->resumer_coro);
    mark_word((uintptr_t)co->error);
    mark_word((uintptr_t)co->parked_top);
    mark_word((uintptr_t)co->panic_code);
    mark_word((uintptr_t)co->panic_message);
    mark_word((uintptr_t)co->panic_trace);
    if (co->mapping != NULL && !co->ctx.on_cpu && co->ctx.sp != NULL) {
        scan_stack((uintptr_t)co->ctx.sp, (uintptr_t)co->ctx.base);
    }
}

/* The references of the marked object at `start` that lie in [low, high) — a dirty card's line: the
 * words its map names there, every word of a conservative one there. A coroutine whole from the
 * line it starts on, where a switch marks the card — its stack read once —, its fields from any. */
LYR_NO_SANITIZE static void trace_within(uintptr_t start, uintptr_t low, uintptr_t high) {
    const LyrObj *object = (const LyrObj *)start;
    const LyrDesc *desc = object->desc;
    if (desc->flags & LYR_DESC_CORO) {
        const LyrCoro *co = (const LyrCoro *)object;
        if (start >= low) {
            trace_coro(co);
        } else if (co->status != 0) {
            mark_word((uintptr_t)co->arg);
            mark_word((uintptr_t)co->resumer_coro);
            mark_word((uintptr_t)co->error);
            mark_word((uintptr_t)co->parked_top);
            mark_word((uintptr_t)co->panic_code);
            mark_word((uintptr_t)co->panic_message);
            mark_word((uintptr_t)co->panic_trace);
        }
        return;
    }
    uintptr_t end = start + object_bytes(object);
    if (low < start + sizeof(LyrObj)) low = start + sizeof(LyrObj);
    if (high > end) high = end;
    if (low >= high) return;
    if (desc->flags & LYR_DESC_CONSERVATIVE) {
        scan_range(low, high);
        return;
    }
    if (!(desc->flags & LYR_DESC_HAS_REFS) || desc->refmap_words == 0) return;
    if (desc->flags & LYR_DESC_ARRAY) {
        const LyrArr *array = (const LyrArr *)start;
        uintptr_t data = (uintptr_t)array->data;
        size_t size = desc->elem_size, words = size / sizeof(uintptr_t);
        if (words > desc->refmap_words * 64) words = desc->refmap_words * 64;
        if (words == 0 || high <= data) return;
        size_t first = low > data ? (low - data) / size : 0;
        size_t last = (high - data + size - 1) / size;
        if (last > (size_t)array->len) last = (size_t)array->len;
        for (size_t i = first; i < last; i++) {
            const uintptr_t *element = (const uintptr_t *)(data + i * size);
            for (size_t w = 0; w < words; w++) {
                uintptr_t at = (uintptr_t)&element[w];
                if (at < low || at >= high) continue;
                if ((desc->refmap[w / 64] >> (w % 64)) & 1) mark_word(element[w]);
            }
        }
    } else {
        const uintptr_t *words = (const uintptr_t *)start;
        size_t count = desc->size / sizeof(uintptr_t);
        if (count > desc->refmap_words * 64) count = desc->refmap_words * 64;
        size_t first = (low - start) / sizeof(uintptr_t);
        size_t last = (high - start + sizeof(uintptr_t) - 1) / sizeof(uintptr_t);
        if (last > count) last = count;
        for (size_t w = first; w < last; w++) {
            if ((desc->refmap[w / 64] >> (w % 64)) & 1) mark_word(words[w]);
        }
    }
}

/* A dirty card: the old objects on its line read there — the one reaching into it from below,
 * the ones starting on it. An unmarked one is young: the marking reaches it, or it died. */
LYR_NO_SANITIZE static void scan_card(size_t line) {
    uintptr_t low = heap_base + line * LINE, high = low + LINE;
    size_t c = (low - heap_base) / CHUNK;
    const Chunk *chunk = &chunks[c];
    uintptr_t start;
    switch (chunk->kind) {
    case CHUNK_BLOCKS: {
        uint32_t block = (uint32_t)((low - heap_base) / BLOCK);
        if (block_info(block)->state == BLOCK_FREE) return;
        /* a line the last collection found nothing alive on holds only what was made since: young,
         * the marking's to reach — an old object marks every line it covers */
        if (line_marks[line] != epoch) return;
        size_t g = granule_of(low);
        ptrdiff_t below = start_at_or_below(g, granule_of(block_address(block)));
        if (below >= 0 && (size_t)below < g && bit(mark_bits, (size_t)below)) {
            start = heap_base + (uintptr_t)below * GRANULE;
            if (start + object_bytes((const LyrObj *)start) > low) trace_within(start, low, high);
        }
        for (size_t s = g; s < g + LINE / GRANULE; s++) {
            if (bit(start_bits, s) && bit(mark_bits, s)) trace_within(heap_base + s * GRANULE, low, high);
        }
        return;
    }
    case CHUNK_LARGE: {
        uint16_t owner = chunk->pages[((low - heap_base) % CHUNK) / PAGE];
        if (owner == 0) return;
        start = heap_base + c * CHUNK + (uintptr_t)(owner - 1) * PAGE;
        break;
    }
    case CHUNK_HUGE:
        start = chunk->huge;
        break;
    default:
        return;
    }
    size_t g = granule_of(start);
    if (bit(start_bits, g) && bit(mark_bits, g)) trace_within(start, low, high);
}

/* A young collection's roots in the heap: every dirty card, the table read eight cards at a time
 * and cleared as it is read. */
LYR_NO_SANITIZE static void scan_cards(void) {
    for (size_t c = 0; c < chunks_taken; c++) {
        if (!chunks[c].committed || chunks[c].kind == CHUNK_UNUSED) continue;
        uint8_t *cards = lyr_gc_cards + c * LINE_BYTES_PER_CHUNK;
        for (size_t w = 0; w < LINE_BYTES_PER_CHUNK; w += 8) {
            uint64_t eight;
            memcpy(&eight, cards + w, sizeof eight);
            if (eight == 0) continue;
            memset(cards + w, 0, sizeof eight);
            for (size_t b = 0; b < 8; b++) {
                if (((const uint8_t *)&eight)[b]) scan_card(c * LINE_BYTES_PER_CHUNK + w + b);
            }
        }
    }
}

/* After a full collection, which needs no card: every card clean. */
static void clear_cards(void) {
    for (size_t c = 0; c < chunks_taken; c++) {
        if (chunks[c].committed) memset(lyr_gc_cards + c * LINE_BYTES_PER_CHUNK, 0, LINE_BYTES_PER_CHUNK);
    }
}

/* A marked object taken from the stack: its lines live in this epoch, its bytes counted, its
 * references followed. */
LYR_NO_SANITIZE static void scan_object(uintptr_t start) {
    const LyrObj *object = (const LyrObj *)start;
    const LyrDesc *desc = object->desc;
    size_t bytes = object_bytes(object);
    marker->live += bytes;
    if (chunks[(start - heap_base) / CHUNK].kind == CHUNK_BLOCKS) {
        size_t first = line_of(start), last = line_of(start + bytes - 1);
        for (size_t l = first; l <= last; l++) __atomic_store_n(&line_marks[l], epoch, __ATOMIC_RELAXED);
    }
    if (desc->flags & LYR_DESC_CORO) {
        trace_coro((const LyrCoro *)object);
    } else if (desc->flags & LYR_DESC_CONSERVATIVE) {
        scan_range(start + sizeof(LyrObj), start + bytes);
    } else if (desc->flags & LYR_DESC_HAS_REFS) {
        trace_map(start, desc);
    }
}

/* --- marking side by side ---------------------------------------------------------------------- */

/* The collecting thread and helper threads — one fewer than the machine's processors, at most
 * MARKERS - 1 — work off the marking together once the roots are pushed. A marker whose stack grows
 * while another waits gives a packet of PACKET objects to a shared pool; a marker whose stack runs
 * empty takes one; the marking ends when every marker waits and the pool is empty. The helpers sleep
 * between collections and run no program code. */
enum { PACKET = 256, MARKERS = 8 };

typedef struct Packet {
    struct Packet *next;
    uintptr_t items[PACKET];
} Packet;

static Lock pool_lock = LOCK_INIT;
static Cond pool_changed = COND_INIT, phase_begun = COND_INIT, helper_done = COND_INIT;
static Packet *full_packets, *spare_packets;
/* markers_waiting is written under pool_lock and read without it by a busy marker (drain): its
 * writes are atomic, the reads under the lock plain. */
static int markers_running = 1, markers_waiting, helpers, helpers_done;
static bool marking_over;
static unsigned phase;
static size_t helpers_live;

static void give_packet(Marker *m) {
    take(&pool_lock);
    Packet *p = spare_packets;
    if (p != NULL) spare_packets = p->next;
    give(&pool_lock);
    if (p == NULL && (p = malloc(sizeof *p)) == NULL) return;
    m->top -= PACKET;
    memcpy(p->items, &m->stack[m->top], sizeof p->items);
    take(&pool_lock);
    p->next = full_packets;
    full_packets = p;
    wake_all(&pool_changed);
    give(&pool_lock);
}

/* A packet for an empty marker; false when the marking is over. */
static bool take_packet(Marker *m) {
    take(&pool_lock);
    __atomic_store_n(&markers_waiting, markers_waiting + 1, __ATOMIC_RELAXED);
    for (;;) {
        Packet *p = full_packets;
        if (p != NULL) {
            full_packets = p->next;
            __atomic_store_n(&markers_waiting, markers_waiting - 1, __ATOMIC_RELAXED);
            give(&pool_lock);
            for (size_t i = 0; i < PACKET; i++) push(p->items[i]);
            take(&pool_lock);
            p->next = spare_packets;
            spare_packets = p;
            give(&pool_lock);
            return true;
        }
        if (!marking_over && markers_waiting == markers_running) {
            marking_over = true;
            wake_all(&pool_changed);
        }
        if (marking_over) {
            give(&pool_lock);
            return false;
        }
        wait_on(&pool_changed, &pool_lock);
    }
    (void)m;
}

/* The stack worked off through a ring of AHEAD objects (Boehm's prefetch buffer): each is
 * fetched as it leaves the stack and scanned AHEAD objects later, its header in the cache by then.
 * While markers mark side by side, a stack grown past two packets while one of them waits gives one
 * away; a marker alone keeps its work — a packet given in a young collection would wait in the pool
 * unscanned, its objects' lines read free, and the next full collection would scan what lay there
 * by then. */
enum { AHEAD = 8 };

LYR_NO_SANITIZE static void drain(void) {
    Marker *m = marker;
    for (;;) {
        uintptr_t ring[AHEAD];
        size_t head = 0, held = 0;
        for (;;) {
            while (held < AHEAD && m->top > 0) {
                uintptr_t next = m->stack[--m->top];
                __builtin_prefetch((const void *)next);
                ring[(head + held++) % AHEAD] = next;
            }
            if (held == 0) break;
            uintptr_t start = ring[head];
            head = (head + 1) % AHEAD;
            held--;
            scan_object(start);
            if (markers_running > 1 && m->top > 2 * PACKET && __atomic_load_n(&markers_waiting, __ATOMIC_RELAXED) > 0) {
                give_packet(m);
            }
        }
        if (markers_running == 1 || !take_packet(m)) return;
    }
}

static void helper_loop(void) {
    Marker own = { 0 };
    marker = &own;
    unsigned seen = 0;
    for (;;) {
        take(&pool_lock);
        while (phase == seen) wait_on(&phase_begun, &pool_lock);
        seen = phase;
        give(&pool_lock);
        own.live = 0;
        drain();
        take(&pool_lock);
        helpers_live += own.live;
        helpers_done++;
        wake_all(&helper_done);
        give(&pool_lock);
    }
}

#ifdef _WIN32
static DWORD WINAPI helper_main(LPVOID unused) {
    (void)unused;
    helper_loop();
    return 0;
}
#else
static void *helper_main(void *unused) {
    (void)unused;
    /* no signal of the program's is a helper's to take */
    sigset_t all;
    sigfillset(&all);
    pthread_sigmask(SIG_BLOCK, &all, NULL);
    helper_loop();
    return NULL;
}
#endif

/* Once, at the first collection: the helpers, one fewer than the processors, at most MARKERS - 1. */
static void start_helpers(void) {
    static bool started;
    if (started) return;
    started = true;
#ifdef _WIN32
    SYSTEM_INFO info;
    GetSystemInfo(&info);
    long processors = (long)info.dwNumberOfProcessors;
#else
    long processors = sysconf(_SC_NPROCESSORS_ONLN);
#endif
    int wanted = processors > MARKERS ? MARKERS - 1 : (int)processors - 1;
    for (int i = 0; i < wanted; i++) {
#ifdef _WIN32
        HANDLE thread = CreateThread(NULL, 0, helper_main, NULL, 0, NULL);
        if (thread == NULL) break;
        CloseHandle(thread);
#else
        pthread_t thread;
        pthread_attr_t attr;
        pthread_attr_init(&attr);
        pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
        int failed = pthread_create(&thread, &attr, helper_main, NULL);
        pthread_attr_destroy(&attr);
        if (failed) break;
#endif
        helpers++;
    }
}

/* The marking from the pushed roots on — by every marker in a full collection over SHARE_MIN, by the
 * collecting thread alone otherwise. A young collection's work is bounded (YOUNG_MAX): sharing it
 * measured no better (cache's young pauses at the 90th percentile 10.0 ms side by side, 10.9 alone,
 * within the runs' noise) and woke the helpers 369 times. The bytes found alive summed. */
static void mark_side_by_side(void) {
    start_helpers();
    bool shared = helpers > 0 && !young_only && live_full + promoted >= SHARE_MIN;
    if (shared) {
        take(&pool_lock);
        markers_running = helpers + 1;
        __atomic_store_n(&markers_waiting, 0, __ATOMIC_RELAXED);
        helpers_done = 0;
        helpers_live = 0;
        marking_over = false;
        phase++;
        wake_all(&phase_begun);
        give(&pool_lock);
    }
    drain();
    if (shared) {
        take(&pool_lock);
        while (helpers_done < helpers) wait_on(&helper_done, &pool_lock);
        markers_running = 1;
        __atomic_store_n(&markers_waiting, 0, __ATOMIC_RELAXED);
        collector_marker.live += helpers_live;
        give(&pool_lock);
    }
}

/* A stopped thread's stacks: the one it runs on from where it stopped, the copy of a safe region's
 * entry, and its own stack when a coroutine runs on it. */
static void scan_stopped_thread(Thread *t) {
    uintptr_t base = (uintptr_t)(t->running != NULL ? t->running->base : t->stack_base);
    scan_stack(t->stop_sp, base);
    if (atomic_load_explicit(&t->state, memory_order_acquire) == SAFE && t->saved_words > 0) {
        scan_stack((uintptr_t)t->saved, (uintptr_t)(t->saved + t->saved_words));
    }
    if (t->own != NULL && t->running != t->own && !t->own->on_cpu && t->own->sp != NULL) {
        scan_stack((uintptr_t)t->own->sp, (uintptr_t)t->own->base);
    }
}

/* The stack the calling thread runs on, from here up — its registers spilled first, so a reference
 * held only in one is on the stack too —, and its own stack when a coroutine runs on it. */
static LYR_NOINLINE LYR_NO_SANITIZE void scan_from_here(Thread *t) {
    volatile uintptr_t anchor = 0;
    uintptr_t base = (uintptr_t)(t->running != NULL ? t->running->base : t->stack_base);
    scan_stack((uintptr_t)&anchor, base);
    (void)anchor;
}

static LYR_NOINLINE void scan_this_thread(Thread *t) {
    __builtin_unwind_init();
    scan_from_here(t);
    __asm__ volatile("" ::: "memory");  /* no tail call: the spilled registers stay in this frame */
    if (t->own != NULL && t->running != t->own && !t->own->on_cpu && t->own->sp != NULL) {
        scan_stack((uintptr_t)t->own->sp, (uintptr_t)t->own->base);
    }
}

static void mark_roots(Thread *t) {
    scan_this_thread(t);
    for (Thread *other = threads; other != NULL; other = other->next) {
        if (other != t) scan_stopped_thread(other);
    }
    for (size_t i = 0; i < globals_count; i++) {
        if (ignored_global_slots != NULL && globals[i].slots == ignored_global_slots &&
            globals[i].count == ignored_global_count) continue;
        for (size_t j = 0; j < globals[i].count; j++) mark_word((uintptr_t)*globals[i].slots[j]);
    }
    for (LyrRoot *root = roots; root != NULL; root = root->next) mark_word((uintptr_t)root->object);
    for (size_t i = 0; i < range_count; i++) scan_range(ranges[i].low, ranges[i].high);
    mark_side_by_side();
}

#ifdef LYR_GC_VERIFY
/* The check the tests build in: a word of a marked object that its map does not name
 * and that points at the start of an unmarked object is a reference the map left out — the
 * object would be freed under a live pointer. Reported with the type and the word. */
LYR_NO_SANITIZE static void verify_object(uintptr_t start) {
    const LyrObj *object = (const LyrObj *)start;
    const LyrDesc *desc = object->desc;
    if (desc->flags & (LYR_DESC_CORO | LYR_DESC_CONSERVATIVE | LYR_DESC_STRING)) return;
    size_t bytes = object_bytes(object);
    size_t first = desc->flags & LYR_DESC_ARRAY ? offsetof(LyrArr, data) : sizeof(LyrObj);
    for (size_t at = first; at + sizeof(uintptr_t) <= bytes; at += sizeof(uintptr_t)) {
        size_t w;
        if (desc->flags & LYR_DESC_ARRAY) {
            if (desc->elem_size < sizeof(uintptr_t)) break;
            w = ((at - first) % desc->elem_size) / sizeof(uintptr_t);
        } else {
            w = at / sizeof(uintptr_t);
        }
        if (w < desc->refmap_words * 64 && ((desc->refmap[w / 64] >> (w % 64)) & 1)) continue;
        uintptr_t value = *(const uintptr_t *)(start + at);
        if (!in_heap(value) || value % GRANULE != 0) continue;
        uintptr_t target = object_of(value);
        if (target == value && !bit(mark_bits, granule_of(target))) {
            lyr_panic(LYR_RT_INVARIANT, "the map of %s does not name its word at offset %zu, which points at an unmarked %s",
                      desc->name, at, ((const LyrObj *)target)->desc->name);
        }
    }
}

/* The other check the tests build in: the heap as the last collection left it, copied, and
 * at the next collection every reference of an object that collection left marked compared with
 * its copy. One that changed, on a line whose card is clean, to a young object is a store without
 * its barrier — the young object would die under it. (A reference that changed to an old object,
 * or to null, needs no card; a dead object a stale stack word kept may hold anything, but it
 * changes nothing.) */
static uintptr_t *snapshot;
static size_t snapshot_chunks;

LYR_NO_SANITIZE static void take_snapshot(void) {
    if (chunks_taken > snapshot_chunks) {
        free(snapshot);
        snapshot = malloc(chunks_taken * (size_t)CHUNK);
        snapshot_chunks = snapshot != NULL ? chunks_taken : 0;
    }
    for (size_t c = 0; c < snapshot_chunks; c++) {
        if (!chunks[c].committed || chunks[c].kind == CHUNK_UNUSED || chunks[c].discarded) continue;
        for (size_t b = 0; b < BLOCKS_PER_CHUNK; b++) {
            /* a block given back is no memory to read on Windows */
            if (chunks[c].kind == CHUNK_BLOCKS && chunks[c].blocks[b].discarded) continue;
            const uintptr_t *from = (const uintptr_t *)(heap_base + c * CHUNK + b * BLOCK);
            uintptr_t *into = snapshot + (c * CHUNK + b * BLOCK) / sizeof(uintptr_t);
            for (size_t w = 0; w < BLOCK / sizeof(uintptr_t); w++) into[w] = from[w];
        }
    }
}

LYR_NO_SANITIZE static void check_store(const char *name, uintptr_t start, size_t offset) {
    uintptr_t at = start + offset;
    size_t c = (at - heap_base) / CHUNK;
    if (c >= snapshot_chunks) return;
    uintptr_t now = *(const uintptr_t *)at, then = snapshot[(at - heap_base) / sizeof(uintptr_t)];
    if (now == then || lyr_gc_cards[line_of(at)]) return;
    uintptr_t target = object_of(now);
    if (target == 0 || bit(mark_bits, granule_of(target))) return;
    lyr_panic(LYR_RT_INVARIANT, "%s holds at offset %zu a young %s, stored without its barrier: its card is clean",
              name, offset, ((const LyrObj *)target)->desc->name);
}

LYR_NO_SANITIZE static void check_stores(uintptr_t start) {
    const LyrObj *object = (const LyrObj *)start;
    const LyrDesc *desc = object->desc;
    if (desc->flags & LYR_DESC_CORO) {
        static const size_t fields[] = {
            offsetof(LyrCoro, arg), offsetof(LyrCoro, resumer_coro), offsetof(LyrCoro, error),
            offsetof(LyrCoro, parked_top), offsetof(LyrCoro, panic_code), offsetof(LyrCoro, panic_message),
            offsetof(LyrCoro, panic_trace),
        };
        for (size_t i = 0; i < sizeof fields / sizeof fields[0]; i++) check_store(desc->name, start, fields[i]);
        return;
    }
    if (!(desc->flags & LYR_DESC_HAS_REFS) || desc->refmap_words == 0) return;
    if (desc->flags & LYR_DESC_ARRAY) {
        const LyrArr *array = (const LyrArr *)start;
        size_t size = desc->elem_size, words = size / sizeof(uintptr_t);
        if (words > desc->refmap_words * 64) words = desc->refmap_words * 64;
        for (int64_t i = 0; i < array->len; i++) {
            for (size_t w = 0; w < words; w++) {
                if ((desc->refmap[w / 64] >> (w % 64)) & 1) {
                    check_store(desc->name, start, offsetof(LyrArr, data) + (size_t)i * size + w * sizeof(uintptr_t));
                }
            }
        }
    } else {
        size_t count = desc->size / sizeof(uintptr_t);
        if (count > desc->refmap_words * 64) count = desc->refmap_words * 64;
        for (size_t w = 1; w < count; w++) {
            if ((desc->refmap[w / 64] >> (w % 64)) & 1) check_store(desc->name, start, w * sizeof(uintptr_t));
        }
    }
}

/* Before a collection marks: every object the last one left marked, its stores checked. */
static void verify_barriers(void) {
    for (size_t c = 0; c < chunks_taken && c < snapshot_chunks; c++) {
        Chunk *chunk = &chunks[c];
        if (chunk->kind == CHUNK_UNUSED) continue;
        uintptr_t base = heap_base + c * CHUNK;
        if (chunk->kind == CHUNK_HUGE) {
            if (chunk->huge == base && bit(mark_bits, granule_of(base))) check_stores(base);
            continue;
        }
        for (size_t g = 0; g < CHUNK / GRANULE; g++) {
            uintptr_t at = base + g * GRANULE;
            size_t global = granule_of(at);
            if (chunk->kind == CHUNK_BLOCKS && block_info((uint32_t)((at - heap_base) / BLOCK))->state == BLOCK_FREE) continue;
            if (bit(start_bits, global) && bit(mark_bits, global)) check_stores(at);
        }
    }
}

static void verify(void) {
    for (size_t c = 0; c < chunks_taken; c++) {
        Chunk *chunk = &chunks[c];
        if (chunk->kind == CHUNK_UNUSED) continue;
        uintptr_t base = heap_base + c * CHUNK;
        size_t granules = CHUNK / GRANULE;
        if (chunk->kind == CHUNK_HUGE) {
            if (chunk->huge == base && bit(mark_bits, granule_of(base))) verify_object(base);
            continue;
        }
        for (size_t g = 0; g < granules; g++) {
            uintptr_t at = base + g * GRANULE;
            size_t global = granule_of(at);
            if (chunk->kind == CHUNK_BLOCKS && block_info((uint32_t)((at - heap_base) / BLOCK))->state == BLOCK_FREE) continue;
            if (bit(start_bits, global) && bit(mark_bits, global)) verify_object(at);
        }
    }
}
#endif

/* After marking: every weak reference whose object is unmarked cleared, its callback queued. */
LYR_NO_SANITIZE static void clear_dead_weaks(void) {
    for (LyrWeak *weak = weaks; weak != NULL; weak = weak->next) {
        uintptr_t start = object_of((uintptr_t)weak->object);
        if (start == 0 || bit(mark_bits, granule_of(start))) continue;
        weak->object = NULL;
        if (weak->on_death == NULL) continue;
        Pending *p = malloc(sizeof *p);
        if (p == NULL) continue;  /* no memory for the callback: it is lost, the reference cleared */
        *p = (Pending){ pending, weak->on_death, weak->context, weak };
        weak->pending = p;
        pending = p;
        atomic_store_explicit(&callbacks_pending, 1, memory_order_relaxed);
    }
}

/* After marking: whether a weak object stays watched. One that died leaves; one whose target died
 * is cleared and leaves. */
LYR_NO_SANITIZE static bool weak_stays(uintptr_t weak) {
    atomic_fetch_add_explicit(&weaks_examined, 1, memory_order_relaxed);
    if (!bit(mark_bits, granule_of(weak))) return false;
    uintptr_t *target = (uintptr_t *)weak + 1;
    if (!in_heap(*target)) return *target != 0;
    uintptr_t start = object_of(*target);
    if (start == 0 || bit(mark_bits, granule_of(start))) return true;
    *target = 0;
    return false;
}

LYR_NO_SANITIZE static void clear_weak_objects(bool full) {
    if (full) {
        size_t kept = 0;
        for (size_t i = 0; i < old_weaks.count; i++) {
            if (weak_stays(old_weaks.at[i])) old_weaks.at[kept++] = old_weaks.at[i];
        }
        old_weaks.count = kept;
    }
    for (size_t i = 0; i < young_weaks.count; i++) {
        if (weak_stays(young_weaks.at[i]) && !append(&old_weaks, young_weaks.at[i])) {
            lyr_panic(LYR_RT_OUT_OF_MEMORY, "out of memory keeping the weak references");
        }
    }
    young_weaks.count = 0;
}

/* After marking: the watched objects nothing refers to, not closed. Their headers are intact. */
LYR_NO_SANITIZE static void note_dead_open(void) {
    for (size_t i = 0; i < open_slots; i++) {
        uintptr_t object = open_set[i];
        if (object <= 1 || bit(mark_bits, granule_of(object))) continue;
        lyr_gc_note_unclosed(((const LyrObj *)object)->desc->name);
        open_set[i] = 1;
        open_objects--;
    }
}

/* After marking: every watched coroutine nobody references any more goes with its stack. Its
 * object is still intact — nothing has been reused — so the hook reads it; it allocates nothing. */
LYR_NO_SANITIZE static void release_dead_coroutines(void) {
    LyrCoro *co = watched;
    while (co != NULL) {
        LyrCoro *next = co->gc_next;
        if (!bit(mark_bits, granule_of((uintptr_t)co))) {
            unwatch(co);
            lyr_coro_abandoned(co);
        }
        co = next;
    }
}

/* After marking: the large objects without a mark freed — their pages, or their chunks. */
LYR_NO_SANITIZE static void free_dead_large(void) {
    for (size_t c = 0; c < chunks_taken; c++) {
        Chunk *chunk = &chunks[c];
        uintptr_t base = heap_base + c * CHUNK;
        if (chunk->kind == CHUNK_LARGE) {
            for (size_t p = 0; p < PAGES_PER_CHUNK;) {
                if (chunk->pages[p] != p + 1) { p++; continue; }
                uintptr_t start = base + p * PAGE;
                size_t end = p + 1;
                while (end < PAGES_PER_CHUNK && chunk->pages[end] == p + 1) end++;
                if (!bit(mark_bits, granule_of(start))) {
                    clear_bit(start_bits, granule_of(start));
                    POISON(start, (end - p) * PAGE);
                    for (size_t q = p; q < end; q++) chunk->pages[q] = 0;
                    chunk->free_pages += (uint32_t)(end - p);
                    bytes_in_use -= (end - p) * PAGE;
                }
                p = end;
            }
            /* a chunk of large objects left empty goes back whole: one call, however many died */
            if (chunk->free_pages == PAGES_PER_CHUNK && !chunk->discarded && chunk->fresh_from > 0) {
                os_discard((void *)base, CHUNK);
                chunk->discarded = 1;
            }
        } else if (chunk->kind == CHUNK_HUGE && chunk->huge == base && !bit(mark_bits, granule_of(base))) {
            clear_bit(start_bits, granule_of(base));
            POISON(base, chunk->huge_bytes);
            size_t count = (chunk->huge_bytes + CHUNK - 1) / CHUNK;
            bytes_in_use -= chunk->huge_bytes;
            for (size_t d = c; d < c + count; d++) {
                chunks[d].kind = CHUNK_UNUSED;
                chunks[d].huge = 0;
                chunks[d].discarded = 1;
            }
            os_discard((void *)base, count * CHUNK);
            chunks[c].huge_bytes = 0;
        }
    }
}

/* After a full collection, with the world running again: the blocks no allocator swept
 * yet swept now, so that every free one is known; the free ones beyond what the next cycle
 * allocates — the budget — given back to the system, the highest first, in runs; and the free
 * stack rebuilt with the lowest on top, so that allocation stays low and what was given back is
 * taken last. Under the heap's lock, outside the pause: a thread that needs a block meanwhile
 * waits for it, the others run. */
static void give_back_blocks(void) {
    for (uint32_t block; (block = sweep_one()) != NO_BLOCK;) {
        if (block_info(block)->state == BLOCK_RECYCLABLE && !push_block(&recyclable_blocks, block)) break;
    }
    size_t keep = budget / BLOCK, kept = 0;
    size_t total = chunks_taken * (size_t)BLOCKS_PER_CHUNK, run_start = 0, run_length = 0;
    for (size_t block = 0; block <= total; block++) {
        Block *info = block < total && chunks[block / BLOCKS_PER_CHUNK].kind == CHUNK_BLOCKS ? block_info((uint32_t)block) : NULL;
        bool give = info != NULL && info->state == BLOCK_FREE && !info->discarded && kept++ >= keep;
        if (give && run_length > 0 && run_start + run_length == block) {
            run_length++;
        } else {
            if (run_length > 0) os_discard((void *)block_address((uint32_t)run_start), run_length * BLOCK);
            run_start = block;
            run_length = give ? 1 : 0;
        }
        if (give) info->discarded = 1;
    }
    free_blocks.count = 0;
    for (size_t block = total; block-- > 0;) {
        if (chunks[block / BLOCKS_PER_CHUNK].kind != CHUNK_BLOCKS) continue;
        if (block_info((uint32_t)block)->state == BLOCK_FREE && !push_block(&free_blocks, (uint32_t)block)) break;
    }
}

/* Under the lock: every block of the heap not free set to be looked at again by the sweep, and
 * every block and chunk old — what they hold was found alive or dead now. */
static void unsweep_blocks(void) {
    for (size_t c = 0; c < chunks_taken; c++) {
        Chunk *chunk = &chunks[c];
        chunk->young = 0;
        if (chunk->kind != CHUNK_BLOCKS) continue;
        for (size_t b = 0; b < BLOCKS_PER_CHUNK; b++) {
            if (chunk->blocks[b].state != BLOCK_FREE) chunk->blocks[b].state = BLOCK_UNSWEPT;
            chunk->blocks[b].young = 0;
        }
    }
    recyclable_blocks.count = 0;
    sweep_cursor = 0;
    sweep_end = chunks_taken * (size_t)BLOCKS_PER_CHUNK;
}

/* A thread's buffers given up for a collection: what they made parsed, the blocks retired. Its
 * mutator record is its truth unless it stopped in the slow path. */
static void give_up_buffers(Thread *t) {
    if (!t->in_slow_path) {
        t->small.cursor = t->mutator->cursor;
        t->small.limit = t->mutator->limit;
    }
    parse(t, &t->small);
    parse(t, &t->medium);
    retire(&t->small);
    retire(&t->medium);
    if (!t->in_slow_path) t->mutator->cursor = t->mutator->limit = 0;
}

/* Every other thread asked to stop and waited for: parked at a safepoint or in a safe region. */
static void stop_the_world(Thread *t) {
    __atomic_store_n(&lyr_gc_stop_requested, 1, __ATOMIC_SEQ_CST);
    for (Thread *other = threads; other != NULL; other = other->next) {
        if (other != t) __atomic_store_n(&other->mutator->stack_limit, UINTPTR_MAX, __ATOMIC_RELAXED);
    }
    for (Thread *other = threads; other != NULL; other = other->next) {
        if (other == t) continue;
        for (unsigned spins = 0; atomic_load_explicit(&other->state, memory_order_seq_cst) == RUNNING; spins++) {
#ifdef _WIN32
            if (spins > 64) SwitchToThread();
#else
            if (spins > 64) sched_yield();
#endif
        }
    }
}

static void restart_the_world(Thread *t) {
    for (Thread *other = threads; other != NULL; other = other->next) {
        if (other != t) __atomic_store_n(&other->mutator->stack_limit, other->stack_limit, __ATOMIC_RELAXED);
    }
    take(&stop_lock);
    __atomic_store_n(&lyr_gc_stop_requested, 0, __ATOMIC_SEQ_CST);
    signal_restart();
    give(&stop_lock);
}

/* A collection with the world stopped, young or full as `need` asks and the old heap's growth
 * decides. A thread that finds one under way waits for it in a safe region and does not
 * collect again — unless it needs a full one and none ran meanwhile. */
typedef struct RangeAudit {
    uintptr_t start;
    uintptr_t end;
    void **const *ignore_slots;
    size_t ignore_count;
    const char **out_descs;
    size_t max_descs;
    size_t hits;
} RangeAudit;

static Lock audit_lock = LOCK_INIT;
static RangeAudit *active_audit;

static inline bool addr_in_range(uintptr_t addr, uintptr_t start, uintptr_t end) {
    return addr >= start && addr < end;
}

LYR_NO_SANITIZE static void audit_record(RangeAudit *audit, const char *name) {
    if (audit->out_descs != NULL && name != NULL && audit->hits < audit->max_descs) {
        audit->out_descs[audit->hits] = name;
    }
    audit->hits++;
}

LYR_NO_SANITIZE static void scan_live_refs_in_range(RangeAudit *audit) {
    const uintptr_t start = audit->start;
    const uintptr_t end = audit->end;
    for (size_t c = 0; c < chunks_taken; c++) {
        const Chunk *chunk = &chunks[c];
        if (!chunk->committed || chunk->kind == CHUNK_UNUSED) continue;
        const size_t first_granule = c * (CHUNK / GRANULE);
        const size_t words_per_chunk = BIT_BYTES_PER_CHUNK / sizeof(uint64_t);
        const uint64_t *mwords = (const uint64_t *)(const void *)(mark_bits + c * BIT_BYTES_PER_CHUNK);
        for (size_t w = 0; w < words_per_chunk; w++) {
            uint64_t bits = mwords[w];
            while (bits != 0) {
                unsigned bit_idx = (unsigned)__builtin_ctzll(bits);
                bits &= bits - 1;
                size_t g = first_granule + w * 64 + bit_idx;
                uintptr_t obj_addr = heap_base + g * GRANULE;
                const LyrObj *obj = (const LyrObj *)obj_addr;
                const LyrDesc *desc = obj->desc;
                if (desc == NULL) continue;
                if (addr_in_range((uintptr_t)desc, start, end)) {
                    audit_record(audit, desc->name);
                    continue;
                }
                if (desc->flags & LYR_DESC_CORO) {
                    const LyrCoro *co = (const LyrCoro *)obj;
                    if (addr_in_range((uintptr_t)co->body, start, end) ||
                        addr_in_range((uintptr_t)co->yield_key, start, end)) {
                        audit_record(audit, desc->name != NULL ? desc->name : "<coroutine>");
                        continue;
                    }
                    if (co->mapping != NULL && !co->ctx.on_cpu) {
                        for (uintptr_t *p = (uintptr_t *)co->ctx.sp; p < (uintptr_t *)co->ctx.base; p++) {
                            if (addr_in_range(*p, start, end)) {
                                audit_record(audit, desc->name != NULL ? desc->name : "<coroutine stack>");
                                break;
                            }
                        }
                    }
                    continue;
                }
                if (desc->flags & LYR_DESC_STRING) continue;
                if ((desc->flags & LYR_DESC_ARRAY) && desc->elem_size < sizeof(uintptr_t)) continue;
                size_t end_off = (desc->flags & LYR_DESC_ARRAY)
                    ? offsetof(LyrArr, data) + (size_t)((const LyrArr *)obj)->len * desc->elem_size
                    : desc->size;
                size_t first_off = (desc->flags & LYR_DESC_ARRAY) ? offsetof(LyrArr, data) : sizeof(LyrObj);
                for (size_t off = first_off; off + sizeof(uintptr_t) <= end_off; off += sizeof(uintptr_t)) {
                    uintptr_t word;
                    memcpy(&word, (const uint8_t *)obj + off, sizeof word);
                    if (addr_in_range(word, start, end)) {
                        audit_record(audit, desc->name);
                        break;
                    }
                }
            }
        }
    }
    for (const LyrRoot *root = roots; root != NULL; root = root->next) {
        if (addr_in_range((uintptr_t)root->object, start, end)) {
            audit_record(audit, "LyrRoot");
        }
    }
    for (size_t i = 0; i < globals_count; i++) {
        if (audit->ignore_slots != NULL && globals[i].slots == audit->ignore_slots &&
            globals[i].count == audit->ignore_count) continue;
        for (size_t j = 0; j < globals[i].count; j++) {
            if (addr_in_range((uintptr_t)*globals[i].slots[j], start, end)) {
                audit_record(audit, "global slot");
            }
        }
    }
}

static void collect(Need need) {
    Thread *t = current();
    size_t seen = atomic_load(&collections), seen_full = atomic_load(&full_collections);
    LYR_GC_ENTER_SAFE();
    take(&collect_lock);
    resume_running(t, SAFE);  /* nobody stops the world while this thread holds the lock */
    if (active_audit == NULL &&
        (need == FULL ? atomic_load(&full_collections) != seen_full : atomic_load(&collections) != seen)) {
        give(&collect_lock);
        return;
    }
    take(&registry_lock);
    int64_t stopped_at = lyr_clock_monotonic_ns();
    stop_the_world(t);
    collecting_here = true;
    lock();
    for (Thread *other = threads; other != NULL; other = other->next) give_up_buffers(other);
#ifdef LYR_GC_VERIFY
    verify_barriers();
#endif

    size_t floor = live_full > MIN_BUDGET ? live_full : MIN_BUDGET;
    since_full += atomic_load_explicit(&since_collection, memory_order_relaxed);
    size_t full_after = FULL_AFTER * live_full > FULL_MIN ? FULL_AFTER * live_full : FULL_MIN;
    bool full = need == FULL ||
                (need == PACED && (live_full + promoted >= 2 * floor || since_full >= full_after));
    marker = &collector_marker;
    collector_marker.live = 0;
    if (full) {
        /* a new epoch: no line is live until this collection finds it so, no object old */
        if (++epoch == 0) {
            for (size_t c = 0; c < chunks_taken; c++) {
                if (chunks[c].committed) memset(line_marks + c * LINE_BYTES_PER_CHUNK, 0, LINE_BYTES_PER_CHUNK);
            }
            epoch = 1;
        }
        for (size_t c = 0; c < chunks_taken; c++) {
            if (chunks[c].committed) memset(mark_bits + c * BIT_BYTES_PER_CHUNK, 0, BIT_BYTES_PER_CHUNK);
        }
    } else {
        /* young: the marks and the epoch stay — the old lines stay live —, and the roots grow by
         * the stores into old objects and the coroutines that ran */
        young_only = true;
        scan_cards();
    }
    if (active_audit != NULL) {
        ignored_global_slots = active_audit->ignore_slots;
        ignored_global_count = active_audit->ignore_count;
    }
    mark_roots(t);
    ignored_global_slots = NULL;
    ignored_global_count = 0;
    if (active_audit != NULL) scan_live_refs_in_range(active_audit);
    young_only = false;
    live_bytes = collector_marker.live;
#ifdef LYR_GC_VERIFY
    verify();
#endif
    if (full) clear_cards();
    clear_dead_weaks();
    clear_weak_objects(full);
    note_dead_open();
    release_dead_coroutines();
    free_dead_large();
    unsweep_blocks();
    if (full) {
        live_full = live_bytes;
        promoted = 0;
        since_full = 0;
        atomic_fetch_add(&full_collections, 1);
    } else {
        promoted += live_bytes;
        atomic_fetch_add(&young_collections, 1);
    }
    atomic_store_explicit(&since_collection, 0, memory_order_relaxed);
    budget = live_full + promoted > MIN_BUDGET ? live_full + promoted : MIN_BUDGET;
    if (budget > YOUNG_MAX) budget = YOUNG_MAX;
    atomic_fetch_add(&collections, 1);
#ifdef LYR_GC_VERIFY
    take_snapshot();
#endif
    unlock();
    collecting_here = false;
    restart_the_world(t);
    lyr_gc_record_pause((uint64_t)(lyr_clock_monotonic_ns() - stopped_at), !full);
    if (full) {
        lock();
        give_back_blocks();
        unlock();
    }
    give(&registry_lock);
    give(&collect_lock);
    lyr_gc_say_unclosed();
}

/* --- safepoints and safe regions ------------------------------------------------------------- */

/* Parked: the frames above stand still, the registers lie in the frame below (park_here). */
static LYR_NOINLINE void park_with_registers_saved(Thread *t) {
    volatile uintptr_t anchor = 0;
    t->stop_sp = (uintptr_t)&anchor;
    atomic_store_explicit(&t->state, PARKED, memory_order_seq_cst);
    wait_for_restart();
    resume_running(t, PARKED);
    (void)anchor;
}

static LYR_NOINLINE void park_here(Thread *t) {
    __builtin_unwind_init();
    park_with_registers_saved(t);
    __asm__ volatile("" ::: "memory");  /* no tail call: the spilled registers stay in this frame */
}

/* A loop back-edge's poll found a stop asked for. */
void lyr_gc_safepoint_slow(void) {
    Thread *t = self;
    if (t == NULL || !__atomic_load_n(&lyr_gc_stop_requested, __ATOMIC_SEQ_CST)) return;
    park_here(t);
}

/* A function entry's check failed: a stop asked for — or, below the thread's own bound, a stack
 * overflow, the panic it is (13 §1.4 item 6). */
void lyr_gc_stack_slow(uintptr_t frame) {
    Thread *t = self;
    if (t == NULL) {
        if (frame < lyr_mutator.stack_limit) lyr_stack_overflow();
        return;
    }
    if (__atomic_load_n(&lyr_gc_stop_requested, __ATOMIC_SEQ_CST)) {
        park_here(t);
        return;
    }
    if (frame < t->stack_limit) lyr_stack_overflow();
}

/* The bound for the stack the thread runs on now (a switch, a start): the thread's own record,
 * and the one compiled code reads unless a stop is asked for — that maximum stays until the
 * restart, which puts back the record. */
void lyr_gc_stack_limit(uintptr_t limit) {
    Thread *t = self;
    if (t != NULL) t->stack_limit = limit;
    uintptr_t seen = __atomic_load_n(&lyr_mutator.stack_limit, __ATOMIC_SEQ_CST);
    while (seen != UINTPTR_MAX &&
           !__atomic_compare_exchange_n(&lyr_mutator.stack_limit, &seen, limit, false, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST)) {
    }
}

/* The region's entry frames, from here up to the caller's marker, copied: the registers of every
 * caller lie there since __builtin_unwind_init spilled them in lyr_gc_enter_safe's prologue. */
static LYR_NOINLINE LYR_NO_SANITIZE void save_entry_frames(Thread *t, uintptr_t marker) {
    volatile uintptr_t anchor = 0;
    uintptr_t low = (uintptr_t)&anchor & ~(uintptr_t)(sizeof(uintptr_t) - 1);
    size_t words = marker > low ? (marker - low) / sizeof(uintptr_t) : 0;
    if (words > t->saved_capacity) {
        uintptr_t *grown = realloc(t->saved, words * sizeof *grown);
        if (grown == NULL) lyr_panic(LYR_RT_OUT_OF_MEMORY, "out of memory entering a safe region");
        t->saved = grown;
        t->saved_capacity = words;
    }
    for (size_t i = 0; i < words; i++) t->saved[i] = ((const uintptr_t *)low)[i];
    t->saved_words = words;
    t->stop_sp = marker;
    atomic_store_explicit(&t->state, SAFE, memory_order_seq_cst);
    (void)anchor;
}

/* Entering and leaving keep errno and Windows' last error as they were: the caller reads what its
 * system call left after the region — a thread-local read clears the last error on Windows, and a
 * wait for a restart takes locks. (A poller's wait that timed out read as failed with error 0
 * there once the own collector was the default.) */
LYR_NOINLINE void lyr_gc_enter_safe(void *marker) {
    __builtin_unwind_init();
    int kept_errno = errno;
#ifdef _WIN32
    DWORD kept_error = GetLastError();
#endif
    Thread *t = self;
    if (t != NULL && !collecting_here) save_entry_frames(t, (uintptr_t)marker);
#ifdef _WIN32
    SetLastError(kept_error);
#endif
    errno = kept_errno;
    __asm__ volatile("" ::: "memory");
}

void lyr_gc_leave_safe(void) {
    int kept_errno = errno;
#ifdef _WIN32
    DWORD kept_error = GetLastError();
#endif
    Thread *t = self;
    if (t != NULL && !collecting_here) resume_running(t, SAFE);
#ifdef _WIN32
    SetLastError(kept_error);
#endif
    errno = kept_errno;
}

/* --- start ------------------------------------------------------------------------------------- */

static int initialized;

/* The cold end of the calling thread's stack. */
static void *stack_base_of_this_thread(void) {
#if defined(_WIN32)
    ULONG_PTR low = 0, high = 0;
    GetCurrentThreadStackLimits(&low, &high);
    return (void *)high;
#elif defined(__APPLE__)
    return pthread_get_stackaddr_np(pthread_self());
#else
    pthread_attr_t attr;
    void *base = NULL;
    if (pthread_getattr_np(pthread_self(), &attr) == 0) {
        void *address;
        size_t size;
        if (pthread_attr_getstack(&attr, &address, &size) == 0) base = (char *)address + size;
        pthread_attr_destroy(&attr);
    }
    return base;
#endif
}

/* The calling thread in the registry: registered stopped (SAFE), so a collection under way waits
 * for nothing of it, then running — after that collection, when there is one. */
static Thread *register_this_thread(void) {
    Thread *t = calloc(1, sizeof *t);
    if (t == NULL) return NULL;
    t->mutator = &lyr_mutator;
    t->small.block = t->medium.block = NO_BLOCK;
    t->stack_base = stack_base_of_this_thread();
    atomic_init(&t->state, SAFE);
    t->stack_limit = lyr_stack_own_limit();
    lyr_mutator.stack_limit = t->stack_limit;
    {
        volatile uintptr_t here = 0;
        t->stop_sp = (uintptr_t)&here;  /* nothing of the program on the stack yet */
    }
    self = t;
    take(&registry_lock);
    t->next = threads;
    if (threads) threads->prev = t;
    threads = t;
    give(&registry_lock);
    resume_running(t, SAFE);
    return t;
}

void lyr_gc_init(void) {
    if (initialized) return;
    for (uintptr_t span = RESERVE_MAX; span >= RESERVE_MIN && heap_base == 0; span /= 2) {
        /* the side tables: a byte a line for its mark and one for its card (stage 3), a bit
         * a granule for a start and one for a mark */
        size_t lines = span / LINE, bits = span / GRANULE / 8, tables_size = 2 * lines + 2 * bits;
        uint8_t *tables = os_reserve(tables_size, NULL);
        if (tables == NULL) continue;
        uintptr_t base = reserve_aligned(span, CHUNK);
        if (base == 0) {
            os_release(tables, tables_size);
            continue;
        }
        heap_base = base;
        heap_span = span;
        line_marks = tables;
        lyr_gc_cards = tables + lines;
        start_bits = tables + 2 * lines;
        mark_bits = start_bits + bits;
    }
    if (heap_base == 0) lyr_panic(LYR_RT_OUT_OF_MEMORY, "the system grants no address space for the heap");
    lyr_gc_heap_base = heap_base;
    lyr_gc_heap_span = heap_span;
    chunk_count = heap_span / CHUNK;
    chunks = calloc(chunk_count, sizeof(Chunk));
    if (chunks == NULL || register_this_thread() == NULL) {
        lyr_panic(LYR_RT_OUT_OF_MEMORY, "out of memory starting the collector");
    }
    initialized = 1;
}

void lyr_gc_set_heap_limit(size_t bytes) {
    lock();
    heap_limit = bytes;
    unlock();
}

/* --- threads ----------------------------------------------------------------------------------- */

int lyr_thread_attached(void) { return self != NULL; }

int lyr_thread_attach(void) {
    if (self != NULL) return 0;  /* the main thread, attached by lyr_gc_init */
    if (register_this_thread() == NULL) return -1;
    lyr_crash_thread_start();
    return 0;
}

void lyr_thread_detach(void) {
    Thread *t = self;
    if (t == NULL) return;
    sync_in(t);
    parse(t, &t->small);
    parse(t, &t->medium);
    lock();
    retire(&t->small);
    retire(&t->medium);
    unlock();
    sync_out(t);
    lyr_coro_thread_end();
    lyr_crash_thread_end();
    /* out of the registry stopped: a collection under way has it SAFE, with nothing to scan */
    LYR_GC_ENTER_SAFE();
    take(&registry_lock);
    if (t->prev) t->prev->next = t->next;
    else threads = t->next;
    if (t->next) t->next->prev = t->prev;
    give(&registry_lock);
    self = NULL;
    lyr_mutator.cursor = lyr_mutator.limit = 0;
    free(t->saved);
    free(t);
}

/* --- collection -------------------------------------------------------------------------------- */

void lyr_gc_collect(void) {
    collect(FULL);
    run_callbacks();
}

size_t lyr_gc_count_refs_in_range(uintptr_t start, uintptr_t end,
                                    void **const *ignore_slots, size_t ignore_count,
                                    const char **out_desc, size_t max_descs) {
    RangeAudit audit = { start, end, ignore_slots, ignore_count, out_desc, max_descs, 0 };
    take(&audit_lock);
    active_audit = &audit;
    collect(FULL);
    active_audit = NULL;
    give(&audit_lock);
    run_callbacks();
    return audit.hits;
}

void lyr_gc_collect_young(void) {
    collect(YOUNG);
    run_callbacks();
}

size_t lyr_gc_young_collections(void) { return atomic_load(&young_collections); }

size_t lyr_gc_live_bytes(void) {
    lock();
    size_t live = live_full + promoted;
    unlock();
    return live;
}

size_t lyr_gc_heap_size(void) { return heap_in_use(); }

size_t lyr_gc_collections(void) { return atomic_load(&collections); }

int64_t lyr_gc_thread_allocations(void) {
    Thread *t = current();
    sync_in(t);
    parse(t, &t->small);
    parse(t, &t->medium);
    return (int64_t)t->allocations;
}

int64_t lyr_gc_thread_allocated_bytes(void) {
    Thread *t = current();
    sync_in(t);
    parse(t, &t->small);
    parse(t, &t->medium);
    return (int64_t)t->allocated_bytes;
}
