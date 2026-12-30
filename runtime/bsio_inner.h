// Shared by the files that implement bsio.h.
#pragma once
#include "bsio.h"
#include "bswin.h"
#include <errno.h>

#ifdef _WIN32
#define E_MISSING ERROR_FILE_NOT_FOUND
#define E_INVALID ERROR_INVALID_NAME
#else
#define E_MISSING ENOENT
#define E_INVALID EINVAL
#endif

int64_t bsio_failure(int code); // from the system's error number: errno, or GetLastError on Windows

// NUL-terminated copy of a B# string for one system call. Text with a NUL inside never reaches the system.
#define CSTR(name, s) if (!(s).len) return IO_FAIL(IO_NOT_FOUND, E_MISSING); char name##_b[512]; char* name = cstr(s, name##_b, sizeof name##_b); if (!name) return IO_FAIL(IO_INVALID, E_INVALID)
#define CFREE(name) do { if (name != name##_b) free(name); } while (0)
static inline char* cstr(bs_str s, char* b, size_t room) {
    if (s.len && memchr(s.p, 0, (size_t)s.len)) return 0;
    char* p = (size_t)s.len < room ? b : malloc((size_t)s.len + 1);
    if (!p) bs_fail("out of memory");
    if (s.len) memcpy(p, s.p, (size_t)s.len);
    p[s.len] = 0;
    return p;
}
static inline void set_str(bs_str* out, const char* p, int64_t len) { bs_str_drop(out); *out = bs_string_new(p, len); }

#define SLICE(b, off, n) if ((off) < 0 || (n) < 0 || (off) > (b).len - (n)) bs_index_fail((off) + (n), (b).len)
