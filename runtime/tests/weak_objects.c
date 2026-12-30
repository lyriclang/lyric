/* std.gc's weak objects (lyr/gc.h), read by several threads while collections clear them.
 * Expected: every target something roots is there for every reader, one that nothing holds is
 * read whole or as null, and in the end most of those are null. Prints "weak objects ok". */
#include "lyr/lyr.h"
#include "check.h"

#ifdef _WIN32
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#else
#  include <pthread.h>
#endif

enum { THREADS = 4, OBJECTS = 1000, PASSES = 2000, ROUNDS = 20 };

typedef struct Box { LyrObj header; int64_t value; } Box;
static const LyrDesc box_desc = { .size = sizeof(Box), .name = "test.Box" };

/* As the compiler lays out a Weak<T>: the target behind the header, not named as a reference. */
typedef struct Weak { LyrObj header; Box *target; } Weak;
static const LyrDesc weak_desc = { .size = sizeof(Weak), .name = "test.Weak" };

static const uint64_t element_refs[] = { 1u };
static const LyrDesc refs_desc = { .size = (uint32_t)offsetof(LyrArr, data), .flags = LYR_DESC_ARRAY | LYR_DESC_HAS_REFS,
                                   .elem_size = sizeof(void *), .refmap_words = 1, .refmap = element_refs,
                                   .name = "test.Ref[]" };

static LyrRoot *weaks_root, *strong_root;

/* every second target rooted, the others held by nobody */
static __attribute__((noinline)) void fill(void) {
    LyrArr *weaks = lyr_root_get(weaks_root), *strong = lyr_root_get(strong_root);
    for (int i = 0; i < OBJECTS; i++) {
        Box *box = lyr_alloc(&box_desc);
        box->value = i;
        if (i % 2 == 0) LYR_WRITE_BARRIER(strong, &LYR_ARR_DATA(strong, Box *)[i], box);
        Weak *weak = lyr_alloc(&weak_desc);
        weak->target = box;
        lyr_gc_watch_weak(weak);
        LYR_WRITE_BARRIER(weaks, &LYR_ARR_DATA(weaks, Weak *)[i], weak);
    }
}

static void read_all(void) {
    CHECK(lyr_thread_attach() == 0);
    for (int pass = 0; pass < PASSES; pass++) {
        LYR_SAFEPOINT();
        LyrArr *weaks = lyr_root_get(weaks_root);
        for (int i = 0; i < OBJECTS; i++) {
            Box *box = lyr_gc_weak_target(LYR_ARR_DATA(weaks, Weak *)[i]);
            if (i % 2 == 0) CHECK(box != NULL);
            if (box != NULL) CHECK(box->value == i);
        }
    }
    lyr_thread_detach();
}

#ifdef _WIN32
static DWORD WINAPI entry(LPVOID argument) { (void)argument; read_all(); return 0; }
#else
static void *entry(void *argument) { (void)argument; read_all(); return NULL; }
#endif

static int64_t program(void) {
    weaks_root = lyr_root_new(lyr_alloc_array(&refs_desc, OBJECTS));
    strong_root = lyr_root_new(lyr_alloc_array(&refs_desc, OBJECTS));
    fill();
#ifdef _WIN32
    HANDLE handles[THREADS];
    for (int i = 0; i < THREADS; i++) {
        handles[i] = CreateThread(NULL, 0, entry, NULL, 0, NULL);
        CHECK(handles[i] != NULL);
    }
#else
    pthread_t threads[THREADS];
    for (int i = 0; i < THREADS; i++) CHECK(pthread_create(&threads[i], NULL, entry, NULL) == 0);
#endif
    for (int round = 0; round < ROUNDS; round++) {
        if (round % 4 == 0) lyr_gc_collect();
        else lyr_gc_collect_young();
    }
    LYR_GC_ENTER_SAFE();
#ifdef _WIN32
    WaitForMultipleObjects(THREADS, handles, TRUE, INFINITE);
#else
    for (int i = 0; i < THREADS; i++) CHECK(pthread_join(threads[i], NULL) == 0);
#endif
    LYR_GC_LEAVE_SAFE();
#ifdef _WIN32
    for (int i = 0; i < THREADS; i++) CloseHandle(handles[i]);
#endif

    lyr_gc_collect();
    LyrArr *weaks = lyr_root_get(weaks_root);
    int gone = 0;
    for (int i = 1; i < OBJECTS; i += 2) gone += lyr_gc_weak_target(LYR_ARR_DATA(weaks, Weak *)[i]) == NULL;
    CHECK(gone > OBJECTS / 4);
    lyr_root_free(weaks_root);
    lyr_root_free(strong_root);
    lyr_println(lyr_str_from_cstr("weak objects ok"));
    return 0;
}

int main(int argc, char **argv) { return lyr_run_main(argc, argv, program); }
