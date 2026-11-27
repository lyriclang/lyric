/* std.ffi's Library: a shared library loaded while the program runs, and the addresses of its
 * symbols — dlopen and dlsym, LoadLibraryW and GetProcAddress. A file of its own: a program that
 * loads none links no loader. */
#if !defined(_WIN32) && !defined(_GNU_SOURCE)
#  define _GNU_SOURCE
#endif

#include "lyr/ffi.h"
#include "lyr/gc.h"
#include "lyr/panic.h"
#include "lyr/string.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#else
#  include <dlfcn.h>
#  ifdef __linux__
#    include <elf.h>
#    include <link.h>
#  endif
#endif

/* Why the thread's last open failed, as the system says it. */
static _Thread_local char last_error[512];

#ifdef _WIN32
static void keep_system_error(DWORD code) {
    DWORD n = FormatMessageA(FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS, NULL, code, 0, last_error,
                             sizeof last_error, NULL);
    while (n > 0 && (last_error[n - 1] == '\n' || last_error[n - 1] == '\r' || last_error[n - 1] == ' ')) n--;
    last_error[n] = '\0';
    if (n == 0) snprintf(last_error, sizeof last_error, "error %lu", (unsigned long)code);
}
#endif

static uint64_t library_open_impl(const LyrStr *path, int resident) {
    last_error[0] = '\0';
#ifdef _WIN32
    int wide = MultiByteToWideChar(CP_UTF8, 0, (const char *)path->bytes, (int)path->len, NULL, 0);
    wchar_t *name = malloc(((size_t)wide + 1) * sizeof(wchar_t));
    if (name == NULL) lyr_panic(LYR_RT_OUT_OF_MEMORY, "out of memory opening a library");
    MultiByteToWideChar(CP_UTF8, 0, (const char *)path->bytes, (int)path->len, name, wide);
    name[wide] = L'\0';
    LYR_GC_ENTER_SAFE();
    HMODULE handle = LoadLibraryW(name);
    DWORD code = handle == NULL ? GetLastError() : 0;
    if (handle != NULL && resident) {
        HMODULE pinned = NULL;
        (void)GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                                 (LPCWSTR)handle, &pinned);
    }
    LYR_GC_LEAVE_SAFE();
    free(name);
    if (handle == NULL) keep_system_error(code);
    return (uint64_t)(uintptr_t)handle;
#else
    int flags = RTLD_NOW | RTLD_LOCAL;
#  ifdef RTLD_NODELETE
    if (resident) flags |= RTLD_NODELETE;
#  endif
    LYR_GC_ENTER_SAFE();
    void *handle = dlopen((const char *)path->bytes, flags);
    if (handle != NULL && resident) {
#  ifndef RTLD_NODELETE
        /* Bump refcount to keep the DSO resident when RTLD_NODELETE is unavailable. */
        (void)dlopen((const char *)path->bytes, RTLD_NOW | RTLD_LOCAL);
#  endif
    }
    LYR_GC_LEAVE_SAFE();
    if (handle == NULL) {
        const char *why = dlerror();
        snprintf(last_error, sizeof last_error, "%s", why != NULL ? why : "the loader refused it");
    }
    return (uint64_t)(uintptr_t)handle;
#endif
}

uint64_t lyr_ffi_library_open(const LyrStr *path) { return library_open_impl(path, 0); }

uint64_t lyr_ffi_library_open_resident(const LyrStr *path) { return library_open_impl(path, 1); }

LyrStr *lyr_ffi_library_error(void) { return lyr_str_from_cstr(last_error); }

uint64_t lyr_ffi_library_symbol(uint64_t handle, const LyrStr *name) {
#ifdef _WIN32
    return (uint64_t)(uintptr_t)GetProcAddress((HMODULE)(uintptr_t)handle, (const char *)name->bytes);
#else
    return (uint64_t)(uintptr_t)dlsym((void *)(uintptr_t)handle, (const char *)name->bytes);
#endif
}

void lyr_ffi_library_close(uint64_t handle) {
#ifdef _WIN32
    FreeLibrary((HMODULE)(uintptr_t)handle);
#else
    dlclose((void *)(uintptr_t)handle);
#endif
}

#ifdef __linux__
typedef struct PhdrRangeCtx {
    ElfW(Addr) addr;
    uintptr_t start;
    uintptr_t end;
} PhdrRangeCtx;

static int find_phdr_range(struct dl_phdr_info *info, size_t size, void *data) {
    (void)size;
    PhdrRangeCtx *ctx = data;
    if (info->dlpi_addr != ctx->addr) return 0;
    uintptr_t lo = UINTPTR_MAX, hi = 0;
    for (ElfW(Half) i = 0; i < info->dlpi_phnum; i++) {
        if (info->dlpi_phdr[i].p_type != PT_LOAD) continue;
        uintptr_t seg_start = (uintptr_t)info->dlpi_addr + (uintptr_t)info->dlpi_phdr[i].p_vaddr;
        uintptr_t seg_end = seg_start + (uintptr_t)info->dlpi_phdr[i].p_memsz;
        if (seg_start < lo) lo = seg_start;
        if (seg_end > hi) hi = seg_end;
    }
    if (hi > lo) {
        ctx->start = lo;
        ctx->end = hi;
        return 1;
    }
    return 0;
}
#endif

static int library_image_range(uint64_t handle, uintptr_t *out_start, uintptr_t *out_end) {
    *out_start = 0;
    *out_end = 0;
#ifdef _WIN32
    uintptr_t base = (uintptr_t)handle;
    const IMAGE_DOS_HEADER *dos = (const IMAGE_DOS_HEADER *)base;
    if (dos == NULL || dos->e_magic != IMAGE_DOS_SIGNATURE) return 0;
    const IMAGE_NT_HEADERS *nt = (const IMAGE_NT_HEADERS *)(base + (uintptr_t)dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return 0;
    *out_start = base;
    *out_end = base + (uintptr_t)nt->OptionalHeader.SizeOfImage;
    return 1;
#elif defined(__linux__)
    struct link_map *lm = NULL;
    if (dlinfo((void *)(uintptr_t)handle, RTLD_DI_LINKMAP, &lm) != 0 || lm == NULL) return 0;
    PhdrRangeCtx ctx = { lm->l_addr, 0, 0 };
    dl_iterate_phdr(find_phdr_range, &ctx);
    if (ctx.end > ctx.start) {
        *out_start = ctx.start;
        *out_end = ctx.end;
        return 1;
    }
    return 0;
#else
    (void)handle;
    return 0;
#endif
}

int64_t lyr_ffi_library_try_unload(uint64_t handle) {
    last_error[0] = '\0';
    uintptr_t img_start = 0, img_end = 0;
    if (!library_image_range(handle, &img_start, &img_end)) return 2;

    typedef LyrModule *(*GetModuleFn)(void);
    GetModuleFn get_mod = NULL;
#ifdef _WIN32
    get_mod = (GetModuleFn)(uintptr_t)GetProcAddress((HMODULE)(uintptr_t)handle, "lyr_get_module");
#else
    get_mod = (GetModuleFn)dlsym((void *)(uintptr_t)handle, "lyr_get_module");
#endif
    LyrModule *mod = get_mod != NULL ? get_mod() : NULL;
    void **const *ignore_slots = mod != NULL ? mod->global_slots : NULL;
    size_t ignore_count = mod != NULL ? mod->global_count : 0;

    const char *sample_descs[1] = { NULL };
    size_t refs = lyr_gc_count_refs_in_range(img_start, img_end, ignore_slots, ignore_count, sample_descs, 1);
    if (refs > 0) {
        if (sample_descs[0] != NULL && sample_descs[0][0] != '\0') {
            snprintf(last_error, sizeof last_error, "%zu live reference(s) (e.g. %s)", refs, sample_descs[0]);
        } else {
            snprintf(last_error, sizeof last_error, "%zu live reference(s) into library image", refs);
        }
        return 1;
    }

    if (mod != NULL) lyr_module_stop(mod);
    lyr_ffi_library_close(handle);
    return 0;
}

int64_t lyr_ffi_library_check_abi(uint64_t handle, const LyrStr *iface_name, uint64_t expected_hash) {
    last_error[0] = '\0';
    typedef LyrModule *(*GetModuleFn)(void);
    GetModuleFn get_mod = NULL;
#ifdef _WIN32
    get_mod = (GetModuleFn)(uintptr_t)GetProcAddress((HMODULE)(uintptr_t)handle, "lyr_get_module");
#else
    get_mod = (GetModuleFn)dlsym((void *)(uintptr_t)handle, "lyr_get_module");
#endif
    if (get_mod == NULL) {
        snprintf(last_error, sizeof last_error, "library exports no Lyric module metadata");
        return 1;
    }
    LyrModule *mod = get_mod();
    if (mod == NULL || mod->abi_version != LYR_ABI_VERSION) {
        unsigned lib_ver = mod != NULL ? (unsigned)mod->abi_version : 0u;
        snprintf(last_error, sizeof last_error, "ABI version mismatch: host v%u, library v%u",
                 (unsigned)LYR_ABI_VERSION, lib_ver);
        return 2;
    }
    if (iface_name != NULL && iface_name->len > 0) {
        size_t want_len = (size_t)iface_name->len;
        const char *want = (const char *)iface_name->bytes;
        for (size_t i = 0; i < mod->iface_count; i++) {
            const char *name = mod->ifaces[i].name;
            if (name != NULL && strlen(name) == want_len && memcmp(name, want, want_len) == 0) {
                if (mod->ifaces[i].abi_hash != expected_hash) {
                    snprintf(last_error, sizeof last_error,
                             "interface '%.*s' ABI mismatch: host 0x%016llx, library 0x%016llx",
                             (int)want_len, want, (unsigned long long)expected_hash,
                             (unsigned long long)mod->ifaces[i].abi_hash);
                    return 4;
                }
                return 0;
            }
        }
        snprintf(last_error, sizeof last_error, "library does not export interface '%.*s'", (int)want_len, want);
        return 3;
    }
    return 0;
}
