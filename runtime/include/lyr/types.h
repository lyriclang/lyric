/* The object model: every heap object starts with one word, a pointer to
 * its type descriptor; the descriptor is static and says how big the object is and which of
 * its words are references. Strings and arrays carry their length after the header.
 * Type identity is the descriptor's address. */
#ifndef LYR_TYPES_H
#define LYR_TYPES_H

#include "lyr/export.h"

#include <stddef.h>
#include <stdint.h>
#include <stdbool.h>
#include <string.h>

/* LyrDesc.flags */
enum {
    LYR_DESC_HAS_REFS = 1u << 0, /* some word of the object (or of an array element) is a reference */
    LYR_DESC_ARRAY    = 1u << 1, /* length-prefixed: size is the fixed part, elem_size the element */
    LYR_DESC_STRING   = 1u << 2, /* the string layout below */
    LYR_DESC_CONSERVATIVE = 1u << 3, /* the refmap does not tell all: some word is a reference only in
                                        some states of the object — a union under a tag. A
                                        collector that reads the map scans this object as it scans a
                                        stack, word by word; nothing moves, so that is sound */
    LYR_DESC_CORO     = 1u << 4, /* a coroutine object (lyr/coro.h): the runtime's layout whatever
                                    the size says, its stack traced with it. Every
                                    descriptor lyr_coro_new is given says so */
};

/* The tag of an absent `?Enum`: the optional is the enum itself, with a tag no variant has. */
#define LYR_ENUM_NONE UINT32_MAX

/* One word of an enum whose payloads hold references, passed on whole. The payloads of its
 * variants overlay the same words: where one variant keeps a reference, another keeps a narrow
 * field. An optimizer that sees both splits the word at the narrow field's edge and may carry the
 * reference as two halves in two places — and no scan of a stack finds half a pointer. Through
 * this the words of such an enum are only ever read and written whole; it emits no instruction. */
#define LYR_WORD(w) __asm__("" : "+r"(w))

typedef struct LyrDesc {
    uint32_t size;               /* bytes of a fixed object, header included; for arrays/strings the fixed part */
    uint32_t flags;
    uint32_t elem_size;          /* arrays: bytes per element */
    uint32_t refmap_words;       /* 64-bit words in refmap */
    const uint64_t *refmap;      /* bit i set: pointer-sized word i is a reference — for a fixed object,
                                    word i of the object (word 0 is the header; its bit stays clear);
                                    for an array, word i of one element */
    const char *name;            /* "module.Type", for backtraces, debuggers and Debug */
    const void *itables;         /* the type's conformances, a NULL-terminated LyrItable[] */
    const void *type_text;       /* a static LyrStr, the type as 'qualifiedTypeName' writes it; set
                                    where the program asks 'typeIdOf' of an interface value */
} LyrDesc;

/* One conformance of a concrete type: the interface's identity — the address of its
 * name, one object per interface and program — and the type's table for it. */
typedef struct LyrItable {
    const void *iface;
    const void *vt;
} LyrItable;

/* `x is Display` on an interface value, and the table a downcast to an interface takes: the
 * conformance list is short and read rarely, a linear search is the whole machinery.
 * Fast-path pointer comparison first; fallback string comparison handles shared libraries with
 * independent interface ID definitions cleanly. */
static inline const void *lyr_iface_find(const LyrDesc *desc, const void *iface) {
    const LyrItable *t = (const LyrItable *)desc->itables;
    if (t == NULL) return NULL;
    for (; t->iface != NULL; t++) {
        if (t->iface == iface || strcmp((const char *)t->iface, (const char *)iface) == 0) return t->vt;
    }
    return NULL;
}

/* The header every heap object starts with. */
typedef struct LyrObj {
    const LyrDesc *desc;
} LyrObj;

/* An interface value: the data — an object, or the box a value was copied into at the
 * transition — and the table of the concrete type's implementations, which begins with that
 * type's descriptor. Two words, passed and copied by value; the data word is a reference. */
typedef struct LyrIface {
    void *data;
    const void *vt;
} LyrIface;

/* A string: immutable UTF-8, length in bytes, NUL-terminated so it crosses to C as a
 * `const char *` without a copy. */
typedef struct LyrStr {
    LyrObj header;
    int64_t len;
    char bytes[];                /* len bytes, then '\0' */
} LyrStr;

/* An array: fixed length, elements inline and contiguous, aligned for any scalar or struct. */
typedef struct LyrArr {
    LyrObj header;
    int64_t len;
    _Alignas(16) unsigned char data[];
} LyrArr;

#define LYR_ARR_DATA(array, T) ((T *)(array)->data)

/* The descriptors the runtime owns; the compiler emits one per user type. */
LYR_RT_API extern const LyrDesc lyr_desc_string;

/* A string literal as a static object: `static const LyrStaticStr(sizeof("hi")) s = LYR_STR_INIT("hi");`
 * then `(LyrStr *)&s`. Static objects are never collected and never written.
 * Under LYR_USING_RUNTIME_SHARED, use a file-local static descriptor so PE-COFF dllimport relocations
 * are not needed in static const initializers; all runtime checks inspect LYR_DESC_STRING flags. */
#define LyrStaticStr(capacity) struct { LyrObj header; int64_t len; char bytes[capacity]; }
#ifdef LYR_USING_RUNTIME_SHARED
static const LyrDesc lyr_local_desc_string = {
    (uint32_t)offsetof(LyrStr, bytes), LYR_DESC_STRING, 0, 0, NULL, "std.core.string", NULL
};
#  define LYR_STR_INIT(literal) { { &lyr_local_desc_string }, (int64_t)(sizeof(literal) - 1), literal }
#else
#  define LYR_STR_INIT(literal) { { &lyr_desc_string }, (int64_t)(sizeof(literal) - 1), literal }
#endif

#endif
