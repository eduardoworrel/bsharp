// System services for the base library (lib/System/IO, Net, Diagnostics). The generator declares these
// functions itself, because their names do not start with `bs_`; this header is for the C side.
#pragma once
#include "bsrt.h"

// Same bits as a B# byte[] and string[].
typedef struct { uint8_t* p; int64_t len; } bsio_bytes;
typedef struct { bs_str* p; int64_t len; } bsio_strs;

// Failures come back as -(kind << 32 | system code). Kinds follow System.IO.IoErrorKind.
enum {
    IO_OTHER = 1, IO_NOT_FOUND, IO_DENIED, IO_EXISTS, IO_NOT_DIR, IO_IS_DIR, IO_NOT_EMPTY, IO_INVALID, IO_TIMEOUT, IO_REFUSED, IO_RESET,
    IO_IN_USE, IO_UNREACHABLE, IO_HOST, IO_UNSUPPORTED, IO_BROKEN_PIPE, IO_END, IO_FULL, IO_DATA, IO_CLOSED, IO_CANCELLED, IO_BUSY, IO_SECURITY,
};
#define IO_FAIL(kind, code) (-((int64_t)(kind) << 32 | (uint32_t)(code)))

typedef struct { int64_t size, mtime_s; int32_t mtime_ns, kind, mode; } bsio_stat_t;
typedef struct { uint8_t bytes[16]; uint32_t scope; bool v6; } bsio_addr; // unused bytes are zero
typedef struct { int64_t pid, in, out, err; } bsio_child;

enum { WAIT_READ = 1, WAIT_WRITE = 2 };
// Deadlines are bs_now() values in nanoseconds; INT64_MAX means no limit.
int64_t bsio_wait(int64_t fd, int32_t events, int64_t deadline); // 0 or a failure

void bsio_random(bsio_bytes out);
uint64_t bsio_random_u64(void);
