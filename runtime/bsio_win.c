// System services for Windows. The contract is in bsio.h, sockets are in bsio_net.c, and POSIX is in bsio.c.
//
// Files and processes are kernel handles. An end of a child's pipe is a pointer with its lowest bit set, which no
// socket has, so that `bsio_close_socket` can tell them apart. Paths go in with either separator and come out with `/`.
#ifdef _WIN32
#include "bsio_inner.h"
#include <bcrypt.h>
#include <stdio.h>
#include <userenv.h>
#include <winioctl.h>

int64_t bsio_failure(int e) {
    int k = IO_OTHER;
    switch (e) {
        case ERROR_FILE_NOT_FOUND: case ERROR_PATH_NOT_FOUND: case ERROR_INVALID_DRIVE: case ERROR_BAD_NETPATH: case ERROR_BAD_NET_NAME: k = IO_NOT_FOUND; break;
        case ERROR_ACCESS_DENIED: case ERROR_WRITE_PROTECT: case ERROR_PRIVILEGE_NOT_HELD: case ERROR_CANT_ACCESS_FILE: case ERROR_ELEVATION_REQUIRED: case WSAEACCES: k = IO_DENIED; break;
        case ERROR_FILE_EXISTS: case ERROR_ALREADY_EXISTS: k = IO_EXISTS; break;
        case ERROR_DIRECTORY: k = IO_NOT_DIR; break;
        case ERROR_DIR_NOT_EMPTY: k = IO_NOT_EMPTY; break;
        case ERROR_INVALID_NAME: case ERROR_INVALID_PARAMETER: case ERROR_FILENAME_EXCED_RANGE: case ERROR_BAD_PATHNAME: case ERROR_NEGATIVE_SEEK: case ERROR_CANT_RESOLVE_FILENAME:
        case ERROR_NO_UNICODE_TRANSLATION: case WSAEINVAL: case WSAEMSGSIZE: case WSAEFAULT: k = IO_INVALID; break;
        case WSAETIMEDOUT: case ERROR_SEM_TIMEOUT: case WAIT_TIMEOUT: k = IO_TIMEOUT; break;
        case WSAECONNREFUSED: k = IO_REFUSED; break;
        case WSAECONNRESET: case WSAECONNABORTED: case WSAENETRESET: k = IO_RESET; break;
        case WSAEADDRINUSE: k = IO_IN_USE; break;
        case WSAEHOSTUNREACH: case WSAENETUNREACH: case WSAENETDOWN: case WSAEADDRNOTAVAIL: k = IO_UNREACHABLE; break;
        case ERROR_CALL_NOT_IMPLEMENTED: case ERROR_NOT_SUPPORTED: case ERROR_INVALID_FUNCTION: case ERROR_NOT_SAME_DEVICE: case WSAEAFNOSUPPORT: case WSAEOPNOTSUPP: case WSAEPROTONOSUPPORT: k = IO_UNSUPPORTED; break;
        case ERROR_BROKEN_PIPE: case ERROR_NO_DATA: case ERROR_PIPE_NOT_CONNECTED: case WSAESHUTDOWN: k = IO_BROKEN_PIPE; break;
        case ERROR_DISK_FULL: case ERROR_HANDLE_DISK_FULL: case ERROR_DISK_QUOTA_EXCEEDED: case ERROR_FILE_TOO_LARGE: k = IO_FULL; break;
        case ERROR_INVALID_HANDLE: case WSAENOTCONN: case WSAENOTSOCK: k = IO_CLOSED; break;
        case ERROR_SHARING_VIOLATION: case ERROR_LOCK_VIOLATION: case ERROR_BUSY: case ERROR_USER_MAPPED_FILE: k = IO_BUSY; break;
        case ERROR_CANCELLED: case ERROR_OPERATION_ABORTED: k = IO_CANCELLED; break;
    }
    return IO_FAIL(k, e);
}
static int64_t last(void) { return bsio_failure((int)GetLastError()); }

static void set_wide(bs_str* out, const wchar_t* w, int64_t n) {
    int64_t len;
    char* p = bs_from_wide(w, n, &len);
    set_str(out, p, len);
    free(p);
}
static void set_path(bs_str* out, wchar_t* w) {
    if (!wcsncmp(w, L"\\\\?\\UNC\\", 8)) { w += 6; *w = L'\\'; }
    else if (!wcsncmp(w, L"\\\\?\\", 4) || !wcsncmp(w, L"\\??\\", 4)) w += 4;
    for (wchar_t* q = w; *q; q++) if (*q == L'\\') *q = L'/';
    set_wide(out, w, -1);
}
bs_str bsio_error_text(int32_t code) {
    bs_str s = { (char*)"", 0, 0 };
    if (!code) return s;
    wchar_t w[512];
    DWORD n = FormatMessageW(FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS | FORMAT_MESSAGE_MAX_WIDTH_MASK, 0, (DWORD)code, 0, w, 512, 0);
    while (n && (w[n - 1] == L' ' || w[n - 1] == L'.' || w[n - 1] == L'\r' || w[n - 1] == L'\n')) n--;
    if (!n) n = (DWORD)swprintf(w, 512, L"system error %d", (int)code);
    set_wide(&s, w, n);
    return s;
}

static void* room(size_t n) { void* p = malloc(n); if (!p) bs_fail("out of memory"); return p; }
static wchar_t* wide(bs_str s) { return s.len && memchr(s.p, 0, (size_t)s.len) ? 0 : bs_to_wide(s.p, s.len); }
// A path for the W functions, to be freed. Long ones need the prefix that turns off the limit of 260, and with it an absolute path.
static wchar_t* wpath(bs_str s) {
    wchar_t* w = wide(s);
    if (!w) return 0;
    for (wchar_t* q = w; *q; q++) if (*q == L'/') *q = L'\\';
    if (wcslen(w) < 240 || !wcsncmp(w, L"\\\\?\\", 4)) return w;
    DWORD n = GetFullPathNameW(w, 0, 0, 0);
    wchar_t* full = room(((size_t)n + 8) * sizeof *full);
    bool share = w[0] == L'\\' && w[1] == L'\\';
    wcscpy(full, share ? L"\\\\?\\UN" : L"\\\\?\\");
    wchar_t* at = full + wcslen(full);
    GetFullPathNameW(w, n, at, 0);
    if (share) at[0] = L'C';  // \\server\share becomes \\?\UNC\server\share
    free(w);
    return full;
}
#define PATH(name, s) if (!(s).len) return IO_FAIL(IO_NOT_FOUND, E_MISSING); wchar_t* name = wpath(s); if (!name) return IO_FAIL(IO_INVALID, E_INVALID)
static bool is_dir(const wchar_t* p);
// The last failure, about this path. The system says only that a directory in it was not found, also when that name is a file.
static int64_t last_at(const wchar_t* p) {
    DWORD e = GetLastError(), a = INVALID_FILE_ATTRIBUTES;
    if (e != ERROR_PATH_NOT_FOUND) return bsio_failure((int)e);
    wchar_t* q = room((wcslen(p) + 1) * sizeof *q);
    wcscpy(q, p);
    for (wchar_t* cut; a == INVALID_FILE_ATTRIBUTES && (cut = wcsrchr(q, L'\\')) && cut > q;) { *cut = 0; a = GetFileAttributesW(q); }
    free(q);
    return bsio_failure(a != INVALID_FILE_ATTRIBUTES && !(a & FILE_ATTRIBUTE_DIRECTORY) ? ERROR_DIRECTORY : (int)e);
}
static bool is_dir(const wchar_t* p) { DWORD a = GetFileAttributesW(p); return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_DIRECTORY); }

int64_t bsio_wait(int64_t fd, int32_t events, int64_t deadline) {
    int r = bs_wait_fd((int32_t)fd, events == WAIT_READ ? POLLIN : events == WAIT_WRITE ? POLLOUT : 0, deadline);
    return r == 0 ? 0 : r < 0 ? last() : r == 1 ? IO_FAIL(IO_TIMEOUT, WSAETIMEDOUT) : IO_FAIL(IO_CANCELLED, ERROR_CANCELLED);
}
static int64_t wait_object(HANDLE h, int64_t deadline) { return bsio_wait((int64_t)(intptr_t)h, 0, deadline); }

// ---- clock ----

#define EPOCH 116444736000000000ll  // 1970 in units of 100 ns since 1601
static int64_t ticks(FILETIME t) { return ((int64_t)t.dwHighDateTime << 32 | t.dwLowDateTime) - EPOCH; }
static FILETIME filetime(int64_t t) { t += EPOCH; return (FILETIME){ (DWORD)t, (DWORD)(t >> 32) }; }
static int64_t split(int64_t t, int32_t* nanos) {
    int64_t s = t / 10000000, r = t % 10000000;
    if (r < 0) { s--; r += 10000000; }
    *nanos = (int32_t)r * 100;
    return s;
}
int64_t bsio_wall(int32_t* nanos) { FILETIME t; GetSystemTimePreciseAsFileTime(&t); return split(ticks(t), nanos); }
int32_t bsio_utc_offset(int64_t at) {
    if (at < -11644473600ll || at > 900000000000ll) return 0;
    FILETIME u = filetime(at * 10000000), l;
    SYSTEMTIME us, ls;
    if (!FileTimeToSystemTime(&u, &us) || !SystemTimeToTzSpecificLocalTime(0, &us, &ls) || !SystemTimeToFileTime(&ls, &l)) return 0;
    return (int32_t)(ticks(l) / 10000000 - at);
}

// ---- randomness ----

void bsio_random(bsio_bytes b) {
    for (int64_t at = 0; at < b.len;) {
        ULONG n = b.len - at > (1 << 30) ? 1 << 30 : (ULONG)(b.len - at);
        if (BCryptGenRandom(0, b.p + at, n, BCRYPT_USE_SYSTEM_PREFERRED_RNG) < 0) bs_fail("the system has no source of randomness");
        at += n;
    }
}

// ---- environment ----

bool bsio_env_get(bs_str name, bs_str* value) {
    if (!name.len || memchr(name.p, '=', (size_t)name.len)) return false;
    wchar_t* n = wide(name);
    if (!n) return false;
    bool found = false;
    wchar_t* v = 0;
    // The variable may grow between the two calls.
    for (DWORD size = 256;;) {
        v = room(size * sizeof *v);
        SetLastError(0);
        DWORD got = GetEnvironmentVariableW(n, v, size);
        if (got < size) { found = got || !GetLastError(); if (found) set_wide(value, v, got); break; }
        size = got + 1;
        free(v);
    }
    free(v); free(n);
    return found;
}
bool bsio_env_at(int32_t i, bs_str* name) {
    wchar_t* all = GetEnvironmentStringsW();
    if (!all) return false;
    bool found = false;
    int32_t k = 0;
    for (wchar_t* e = all; *e && !found; e += wcslen(e) + 1) {
        wchar_t* q = wcschr(e, L'=');
        if (!q || q == e) continue; // `=C:=C:\dir` holds the current directory of a drive
        if (k++ == i) { set_wide(name, e, q - e); found = true; }
    }
    FreeEnvironmentStringsW(all);
    return found;
}
int64_t bsio_current_directory(bs_str* out) {
    DWORD n = GetCurrentDirectoryW(0, 0);
    wchar_t* w = room(((size_t)n + 1) * sizeof *w);
    int64_t r = n && GetCurrentDirectoryW(n, w) < n ? 0 : last();
    if (r == 0) set_path(out, w);
    free(w);
    return r;
}
int32_t bsio_processor_count(void) {
    DWORD_PTR ours, all;
    int n = 0;
    if (GetActiveProcessorGroupCount() == 1 && GetProcessAffinityMask(GetCurrentProcess(), &ours, &all)) for (; ours; ours &= ours - 1) n++;
    return n ? n : (int32_t)GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);
}
int64_t bsio_executable(bs_str* out) {
    for (DWORD size = 512;; size *= 2) {
        wchar_t* w = room(size * sizeof *w);
        DWORD n = GetModuleFileNameW(0, w, size);
        int64_t r = n ? 0 : last();
        bool whole = n < size;
        if (r == 0 && whole) set_path(out, w);
        free(w);
        if (r || whole) return r;
    }
}
int64_t bsio_process_id(void) { return GetCurrentProcessId(); }
int32_t bsio_platform(void) { return 2; }
int64_t bsio_host_name(bs_str* out) {
    wchar_t w[256];
    DWORD n = 256;
    if (!GetComputerNameExW(ComputerNameDnsHostname, w, &n)) return last();
    set_wide(out, w, n);
    return 0;
}
int64_t bsio_user(bs_str* name, bs_str* home) {
    wchar_t w[1024];
    DWORD n = 1024;
    if (!GetUserNameW(w, &n)) return last();
    set_wide(name, w, -1);
    HANDLE token;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return last();
    n = 1024;
    int64_t r = GetUserProfileDirectoryW(token, w, &n) ? 0 : last();
    CloseHandle(token);
    if (r == 0) set_path(home, w);
    return r;
}

// ---- files ----

#define H(fd) ((HANDLE)(intptr_t)(fd))
#define SHARE_ALL (FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)

static HANDLE open_entry(const wchar_t* p, DWORD access, bool follow) {
    return CreateFileW(p, access, SHARE_ALL, 0, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | (follow ? 0 : FILE_FLAG_OPEN_REPARSE_POINT), 0);
}
// Names that stand for something else; other reparse points (files kept in the cloud) act as ordinary files.
static bool is_link(DWORD tag) { return tag == IO_REPARSE_TAG_SYMLINK || tag == IO_REPARSE_TAG_MOUNT_POINT; }
static int64_t stat_handle(HANDLE h, bsio_stat_t* out) {
    if (GetFileType(h) != FILE_TYPE_DISK) { *out = (bsio_stat_t){ .kind = 3, .mode = 0666 }; return 0; }
    BY_HANDLE_FILE_INFORMATION i;
    FILE_ATTRIBUTE_TAG_INFO t = {0};
    if (!GetFileInformationByHandle(h, &i)) return last();
    if (i.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) GetFileInformationByHandleEx(h, FileAttributeTagInfo, &t, sizeof t);
    bool dir = i.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY;
    out->size = (int64_t)i.nFileSizeHigh << 32 | i.nFileSizeLow;
    out->mtime_s = split(ticks(i.ftLastWriteTime), &out->mtime_ns);
    out->kind = is_link(t.ReparseTag) ? 2 : dir ? 1 : 0;
    out->mode = dir ? 0777 : i.dwFileAttributes & FILE_ATTRIBUTE_READONLY ? 0444 : 0666;
    return 0;
}

// modes: 0 read, 1 create or replace, 2 create new, 3 append, 4 read and write
int64_t bsio_open(bs_str path, int32_t mode) {
    static const DWORD access[] = { GENERIC_READ, GENERIC_WRITE, GENERIC_READ | GENERIC_WRITE, FILE_GENERIC_WRITE & ~FILE_WRITE_DATA, GENERIC_READ | GENERIC_WRITE };
    static const DWORD how[] = { OPEN_EXISTING, OPEN_ALWAYS, CREATE_NEW, OPEN_ALWAYS, OPEN_ALWAYS };
    PATH(p, path);
    HANDLE h = CreateFileW(p, access[mode], SHARE_ALL, 0, how[mode], FILE_ATTRIBUTE_NORMAL, 0);
    int64_t r = h == INVALID_HANDLE_VALUE ? last_at(p) : (int64_t)(intptr_t)h;
    if (r == IO_FAIL(IO_DENIED, ERROR_ACCESS_DENIED) && is_dir(p)) r = mode == 2 ? IO_FAIL(IO_EXISTS, ERROR_FILE_EXISTS) : IO_FAIL(IO_IS_DIR, ERROR_ACCESS_DENIED);
    free(p);
    // Devices such as NUL cannot be cut.
    if (r >= 0 && mode == 1 && GetFileType(h) == FILE_TYPE_DISK && !SetEndOfFile(h)) { r = last(); CloseHandle(h); }
    return r;
}
int64_t bsio_standard(int32_t which) { return (int64_t)(intptr_t)GetStdHandle(which == 0 ? STD_INPUT_HANDLE : which == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE); }
int64_t bsio_close(int64_t fd) { return CloseHandle(H(fd)) ? 0 : last(); }

int64_t bsio_read(int64_t fd, bsio_bytes* b, int64_t off, int64_t n) {
    SLICE(*b, off, n);
    DWORD got = 0;
    bs_block_enter();
    int64_t r = ReadFile(H(fd), b->p + off, n > (1 << 30) ? 1 << 30 : (DWORD)n, &got, 0) ? 0 : last();
    bs_block_exit();
    return r == 0 || r == IO_FAIL(IO_BROKEN_PIPE, ERROR_BROKEN_PIPE) || r == IO_FAIL(IO_OTHER, ERROR_HANDLE_EOF) ? got : r;
}
int64_t bsio_write(int64_t fd, bsio_bytes b, int64_t off, int64_t n) {
    SLICE(b, off, n);
    int64_t done = 0, r = 0;
    bs_block_enter();
    while (done < n && r == 0) {
        DWORD put = 0;
        if (!WriteFile(H(fd), b.p + off + done, n - done > (1 << 30) ? 1 << 30 : (DWORD)(n - done), &put, 0)) r = last();
        done += put;
    }
    bs_block_exit();
    return r ? r : done;
}
int64_t bsio_seek(int64_t fd, int64_t offset, int32_t origin) {
    LARGE_INTEGER to = { .QuadPart = offset }, at;
    return SetFilePointerEx(H(fd), to, &at, origin == 0 ? FILE_BEGIN : origin == 1 ? FILE_CURRENT : FILE_END) ? at.QuadPart : last();
}
int64_t bsio_truncate(int64_t fd, int64_t length) {
    FILE_END_OF_FILE_INFO i = { { .QuadPart = length } };
    return SetFileInformationByHandle(H(fd), FileEndOfFileInfo, &i, sizeof i) ? 0 : last();
}
int64_t bsio_sync(int64_t fd) { return FlushFileBuffers(H(fd)) ? 0 : last(); }
int64_t bsio_fstat(int64_t fd, bsio_stat_t* out) { return stat_handle(H(fd), out); }

// Locks here stop reads and writes of the locked bytes, so the lock is one byte that no file reaches: only other locks see it.
#define LOCK_AT { .Offset = 0xfffffffe, .OffsetHigh = 0x7fffffff }
int64_t bsio_unlock(int64_t fd) {
    OVERLAPPED at = LOCK_AT;
    return UnlockFileEx(H(fd), 0, 1, 0, &at) || GetLastError() == ERROR_NOT_LOCKED ? 0 : last();
}
int64_t bsio_lock(int64_t fd, bool exclusive, bool wait) {
    // Asking again on the same handle changes the kind of lock, as flock does.
    bsio_unlock(fd);
    for (int64_t pause = 1000000;; pause = pause < 50000000 ? pause * 2 : pause) {
        OVERLAPPED at = LOCK_AT;
        if (LockFileEx(H(fd), LOCKFILE_FAIL_IMMEDIATELY | (exclusive ? LOCKFILE_EXCLUSIVE_LOCK : 0), 0, 1, 0, &at)) return 1;
        DWORD e = GetLastError();
        if (e != ERROR_LOCK_VIOLATION && e != ERROR_IO_PENDING) return bsio_failure((int)e);
        if (!wait) return 0;
        if (!bs_sleep(pause)) return IO_FAIL(IO_CANCELLED, ERROR_CANCELLED);
    }
}

int64_t bsio_stat(bs_str path, bool follow, bsio_stat_t* out) {
    PATH(p, path);
    HANDLE h = open_entry(p, FILE_READ_ATTRIBUTES, follow);
    int64_t r = h == INVALID_HANDLE_VALUE ? last_at(p) : stat_handle(h, out);
    if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
    free(p);
    return r;
}
int64_t bsio_mkdir(bs_str path) { PATH(p, path); int64_t r = CreateDirectoryW(p, 0) ? 0 : last_at(p); free(p); return r; }
int64_t bsio_rmdir(bs_str path) { PATH(p, path); int64_t r = RemoveDirectoryW(p) ? 0 : last_at(p); free(p); return r; }

// Newer systems can free the name at once even while the file is open somewhere, as POSIX does (information classes 21 and 22).
static bool posix_delete(const wchar_t* p) {
    HANDLE h = open_entry(p, DELETE, false);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD flags = 0x1 | 0x2 | 0x10; // delete, POSIX semantics, read-only too
    bool ok = SetFileInformationByHandle(h, (FILE_INFO_BY_HANDLE_CLASS)21, &flags, sizeof flags);
    CloseHandle(h);
    return ok;
}
int64_t bsio_unlink(bs_str path) {
    PATH(p, path);
    DWORD a = GetFileAttributesW(p);
    int64_t r = 0;
    if (a == INVALID_FILE_ATTRIBUTES) r = last_at(p);
    else if ((a & FILE_ATTRIBUTE_DIRECTORY) && !(a & FILE_ATTRIBUTE_REPARSE_POINT)) r = IO_FAIL(IO_IS_DIR, ERROR_ACCESS_DENIED);
    else if (!posix_delete(p)) {
        if (a & FILE_ATTRIBUTE_READONLY) SetFileAttributesW(p, a & ~(DWORD)FILE_ATTRIBUTE_READONLY);
        // The name would stay until the last user closes the file, so it goes under another one.
        wchar_t* aside = room((wcslen(p) + 32) * sizeof *aside);
        swprintf(aside, wcslen(p) + 32, L"%ls.%016llx.deleted", p, (unsigned long long)bsio_random_u64());
        bool moved = MoveFileExW(p, aside, 0);
        const wchar_t* now = moved ? aside : p;
        bool gone = a & FILE_ATTRIBUTE_DIRECTORY ? RemoveDirectoryW(now) : DeleteFileW(now);
        if (!gone) r = last();
        if (!gone && moved) MoveFileExW(aside, p, 0);
        free(aside);
        if (!gone) {
            if (a & FILE_ATTRIBUTE_READONLY) SetFileAttributesW(p, a);
        }
    }
    free(p);
    return r;
}
// Windows keeps one bit of the mode: whether a file can be written.
int64_t bsio_chmod(bs_str path, int32_t mode) {
    PATH(p, path);
    DWORD a = GetFileAttributesW(p);
    int64_t r = 0;
    if (a == INVALID_FILE_ATTRIBUTES) r = last_at(p);
    else if (!(a & FILE_ATTRIBUTE_DIRECTORY)) {
        a = mode & 0200 ? a & ~(DWORD)FILE_ATTRIBUTE_READONLY : a | FILE_ATTRIBUTE_READONLY;
        if (!SetFileAttributesW(p, a ? a : FILE_ATTRIBUTE_NORMAL)) r = last();
    }
    free(p);
    return r;
}
int64_t bsio_set_modified(bs_str path, int64_t seconds, int32_t nanos) {
    if (seconds < -11644473600ll || seconds > 900000000000ll) return IO_FAIL(IO_INVALID, ERROR_INVALID_PARAMETER);
    PATH(p, path);
    HANDLE h = open_entry(p, FILE_WRITE_ATTRIBUTES, true);
    FILETIME t = filetime(seconds * 10000000 + nanos / 100);
    int64_t r = h != INVALID_HANDLE_VALUE && SetFileTime(h, 0, 0, &t) ? 0 : last_at(p);
    if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
    free(p);
    return r;
}
static bool same_file(const wchar_t* a, const wchar_t* b) {
    HANDLE x = open_entry(a, 0, true), y = open_entry(b, 0, true);
    BY_HANDLE_FILE_INFORMATION i, j;
    bool same = x != INVALID_HANDLE_VALUE && y != INVALID_HANDLE_VALUE && GetFileInformationByHandle(x, &i) && GetFileInformationByHandle(y, &j)
        && i.dwVolumeSerialNumber == j.dwVolumeSerialNumber && i.nFileIndexHigh == j.nFileIndexHigh && i.nFileIndexLow == j.nFileIndexLow;
    if (x != INVALID_HANDLE_VALUE) CloseHandle(x);
    if (y != INVALID_HANDLE_VALUE) CloseHandle(y);
    return same;
}
static bool posix_rename(const wchar_t* from, const wchar_t* to) {
    HANDLE h = open_entry(from, DELETE | SYNCHRONIZE, false);
    if (h == INVALID_HANDLE_VALUE) return false;
    wchar_t full[32768];
    DWORD n = GetFullPathNameW(to, 32768, full, 0);
    size_t size = sizeof(FILE_RENAME_INFO) + (n + 1) * sizeof(wchar_t);
    FILE_RENAME_INFO* i = n && n < 32768 ? calloc(1, size) : 0;
    bool ok = false;
    if (i) {
        *(DWORD*)i = 0x1 | 0x2 | 0x40; // replace, POSIX semantics, read-only too
        i->FileNameLength = n * sizeof(wchar_t);
        memcpy(i->FileName, full, i->FileNameLength);
        ok = SetFileInformationByHandle(h, (FILE_INFO_BY_HANDLE_CLASS)22, i, (DWORD)size);
        free(i);
    }
    CloseHandle(h);
    return ok;
}
static bool inside(const wchar_t* dir, const wchar_t* p) {
    DWORD n = GetFullPathNameW(dir, 0, 0, 0), m = GetFullPathNameW(p, 0, 0, 0);
    wchar_t *a = room((n + 1) * sizeof *a), *b = room((m + 1) * sizeof *b);
    n = GetFullPathNameW(dir, n, a, 0);
    m = GetFullPathNameW(p, m, b, 0);
    bool yes = m > n && b[n] == L'\\' && CompareStringOrdinal(a, (int)n, b, (int)n, TRUE) == CSTR_EQUAL;
    free(a); free(b);
    return yes;
}
int64_t bsio_rename(bs_str from, bs_str to) {
    PATH(a, from);
    wchar_t* b = to.len ? wpath(to) : 0;
    int64_t r = 0;
    DWORD y = b ? GetFileAttributesW(b) : INVALID_FILE_ATTRIBUTES, x = GetFileAttributesW(a);
    if (!b) r = to.len ? IO_FAIL(IO_INVALID, E_INVALID) : IO_FAIL(IO_NOT_FOUND, E_MISSING);
    else if (x == INVALID_FILE_ATTRIBUTES) r = last_at(a);
    else if (y != INVALID_FILE_ATTRIBUTES && ((x | y) & FILE_ATTRIBUTE_DIRECTORY) && !same_file(a, b)) {
        // A directory replaces only an empty directory, and nothing else replaces a directory.
        if (!(x & FILE_ATTRIBUTE_DIRECTORY)) r = IO_FAIL(IO_IS_DIR, ERROR_ACCESS_DENIED);
        else if (!(y & FILE_ATTRIBUTE_DIRECTORY)) r = IO_FAIL(IO_NOT_DIR, ERROR_DIRECTORY);
        else if (!RemoveDirectoryW(b)) r = last();
    }
    if (r == 0 && (x & FILE_ATTRIBUTE_DIRECTORY) && inside(a, b)) r = IO_FAIL(IO_INVALID, ERROR_INVALID_PARAMETER);
    if (r == 0 && !posix_rename(a, b) && !MoveFileExW(a, b, MOVEFILE_REPLACE_EXISTING)) r = last_at(b);
    free(a); free(b);
    return r;
}
int64_t bsio_symlink(bs_str target, bs_str path) {
    PATH(p, path);
    wchar_t* t = target.len ? wide(target) : 0;
    if (!t) { free(p); return target.len ? IO_FAIL(IO_INVALID, E_INVALID) : IO_FAIL(IO_NOT_FOUND, E_MISSING); }
    for (wchar_t* q = t; *q; q++) if (*q == L'/') *q = L'\\';
    // Links to directories are another kind. A relative target starts from where the link is.
    size_t base = 0;
    if (t[0] != L'\\' && !(t[0] && t[1] == L':')) for (size_t i = 0; p[i]; i++) if (p[i] == L'\\') base = i + 1;
    wchar_t* whole = room((base + wcslen(t) + 1) * sizeof *whole);
    memcpy(whole, p, base * sizeof *whole);
    wcscpy(whole + base, t);
    DWORD flags = is_dir(whole) ? SYMBOLIC_LINK_FLAG_DIRECTORY : 0;
    // The second flag lets a user without privileges do it in developer mode; systems that do not know it refuse the call.
    int64_t r = 0;
    if (!CreateSymbolicLinkW(p, t, flags | 0x2)) {
        r = last_at(p);
        if (r == IO_FAIL(IO_INVALID, ERROR_INVALID_PARAMETER)) r = CreateSymbolicLinkW(p, t, flags) ? 0 : last_at(p);
    }
    // Wine says yes and does nothing.
    if (r == 0 && GetFileAttributesW(p) == INVALID_FILE_ATTRIBUTES && GetLastError() == ERROR_FILE_NOT_FOUND) r = IO_FAIL(IO_UNSUPPORTED, ERROR_NOT_SUPPORTED);
    free(whole); free(t); free(p);
    return r;
}
int64_t bsio_copy(bs_str from, bs_str to) {
    PATH(a, from);
    wchar_t* b = to.len ? wpath(to) : 0;
    int64_t r = 0;
    bs_block_enter();
    if (!b) r = to.len ? IO_FAIL(IO_INVALID, E_INVALID) : IO_FAIL(IO_NOT_FOUND, E_MISSING);
    else if (is_dir(a) || is_dir(b)) r = IO_FAIL(IO_IS_DIR, ERROR_ACCESS_DENIED);
    else if (same_file(a, b)) r = IO_FAIL(IO_INVALID, ERROR_INVALID_PARAMETER);
    else if (!CopyFileW(a, b, FALSE)) { DWORD e = GetLastError(); r = last_at(a); if (r == bsio_failure((int)e)) { SetLastError(e); r = last_at(b); } }
    bs_block_exit();
    free(a); free(b);
    return r;
}
// REPARSE_DATA_BUFFER is only in the driver kit.
typedef struct { ULONG tag; USHORT size, reserved, name_at, name_size, print_at, print_size; union { struct { ULONG flags; wchar_t text[1]; } link; wchar_t mount[1]; }; } reparse;
int64_t bsio_readlink(bs_str path, bs_str* out) {
    PATH(p, path);
    HANDLE h = open_entry(p, 0, false);
    int64_t r = h == INVALID_HANDLE_VALUE ? last_at(p) : 0;
    free(p);
    if (r) return r;
    union { reparse r; char bytes[MAXIMUM_REPARSE_DATA_BUFFER_SIZE]; } b;
    DWORD n;
    if (!DeviceIoControl(h, FSCTL_GET_REPARSE_POINT, 0, 0, &b, sizeof b, &n, 0)) r = GetLastError() == ERROR_NOT_A_REPARSE_POINT ? IO_FAIL(IO_INVALID, ERROR_NOT_A_REPARSE_POINT) : last();
    else if (!is_link(b.r.tag)) r = IO_FAIL(IO_INVALID, ERROR_NOT_A_REPARSE_POINT);
    CloseHandle(h);
    if (r) return r;
    wchar_t* text = b.r.tag == IO_REPARSE_TAG_SYMLINK ? b.r.link.text : b.r.mount;
    bool print = b.r.print_size > 0;
    size_t at = (print ? b.r.print_at : b.r.name_at) / sizeof(wchar_t), len = (print ? b.r.print_size : b.r.name_size) / sizeof(wchar_t);
    wchar_t* w = room((len + 1) * sizeof *w);
    memcpy(w, text + at, len * sizeof *w);
    w[len] = 0;
    set_path(out, w);
    free(w);
    return 0;
}
int64_t bsio_real_path(bs_str path, bs_str* out) {
    PATH(p, path);
    HANDLE h = open_entry(p, 0, true);
    int64_t r = h == INVALID_HANDLE_VALUE ? last_at(p) : 0;
    free(p);
    if (r) return r;
    DWORD n = GetFinalPathNameByHandleW(h, 0, 0, FILE_NAME_NORMALIZED);
    wchar_t* w = room(((size_t)n + 1) * sizeof *w);
    r = n && GetFinalPathNameByHandleW(h, w, n + 1, FILE_NAME_NORMALIZED) ? 0 : last();
    CloseHandle(h);
    if (r == 0) set_path(out, w);
    free(w);
    return r;
}

typedef struct { HANDLE h; bool first; WIN32_FIND_DATAW d; } listing;
int64_t bsio_dir_open(bs_str path) {
    PATH(p, path);
    DWORD a = GetFileAttributesW(p);
    int64_t r = a == INVALID_FILE_ATTRIBUTES ? last_at(p) : a & FILE_ATTRIBUTE_DIRECTORY ? 0 : IO_FAIL(IO_NOT_DIR, ERROR_DIRECTORY);
    if (r == 0) {
        size_t n = wcslen(p);
        p = realloc(p, (n + 3) * sizeof *p);
        if (!p) bs_fail("out of memory");
        wcscpy(p + n, n && (p[n - 1] == L'\\' || p[n - 1] == L':') ? L"*" : L"\\*");
        listing* l = room(sizeof *l);
        l->first = true;
        l->h = FindFirstFileExW(p, FindExInfoBasic, &l->d, FindExSearchNameMatch, 0, FIND_FIRST_EX_LARGE_FETCH);
        // The root of an empty disk has not even `.`.
        if (l->h == INVALID_HANDLE_VALUE && GetLastError() != ERROR_FILE_NOT_FOUND) { r = last(); free(l); } else r = (int64_t)(intptr_t)l;
    }
    free(p);
    return r;
}
// 1 with the next entry, 0 at the end.
int64_t bsio_dir_next(int64_t dir, bs_str* name, int32_t* kind) {
    listing* l = (listing*)(intptr_t)dir;
    if (l->h == INVALID_HANDLE_VALUE) return 0;
    for (;;) {
        if (!l->first && !FindNextFileW(l->h, &l->d)) return GetLastError() == ERROR_NO_MORE_FILES ? 0 : last();
        l->first = false;
        if (!wcscmp(l->d.cFileName, L".") || !wcscmp(l->d.cFileName, L"..")) continue;
        set_wide(name, l->d.cFileName, -1);
        DWORD a = l->d.dwFileAttributes;
        *kind = a & FILE_ATTRIBUTE_REPARSE_POINT && is_link(l->d.dwReserved0) ? 2 : a & FILE_ATTRIBUTE_DIRECTORY ? 1 : 0;
        return 1;
    }
}
void bsio_dir_close(int64_t dir) { listing* l = (listing*)(intptr_t)dir; if (l->h != INVALID_HANDLE_VALUE) FindClose(l->h); free(l); }

// ---- pipes ----

// Our end of a pipe with a child. Reads and writes are overlapped, so that a deadline or a cancellation can stop them.
typedef struct { HANDLE h; OVERLAPPED o; bool busy; } pipe_end;
#define PIPE(fd) ((pipe_end*)(intptr_t)((fd) & ~1ll))

static void pipe_close(pipe_end* p) {
    if (p->busy) { DWORD n; CancelIoEx(p->h, &p->o); GetOverlappedResult(p->h, &p->o, &n, TRUE); }
    CloseHandle(p->h);
    CloseHandle(p->o.hEvent);
    free(p);
}
void bsio_close_socket(int64_t s) { if (s & 1) pipe_close(PIPE(s)); else closesocket((SOCKET)s); }

// A pipe whose end for the child is inheritable and whose own end is overlapped. Only named pipes can be.
static int64_t pipe_new(bool child_reads, int64_t* ours, HANDLE* theirs) {
    static _Atomic long serial;
    wchar_t name[96];
    swprintf(name, 96, L"\\\\.\\pipe\\bsharp-%lu-%ld-%llx", GetCurrentProcessId(), ++serial, (unsigned long long)bsio_random_u64());
    HANDLE h = CreateNamedPipeW(name, (child_reads ? PIPE_ACCESS_OUTBOUND : PIPE_ACCESS_INBOUND) | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, 1 << 16, 1 << 16, 0, 0);
    if (h == INVALID_HANDLE_VALUE) return last();
    SECURITY_ATTRIBUTES inherit = { sizeof inherit, 0, TRUE };
    *theirs = CreateFileW(name, child_reads ? GENERIC_READ | FILE_WRITE_ATTRIBUTES : GENERIC_WRITE | FILE_READ_ATTRIBUTES, 0, &inherit, OPEN_EXISTING, 0, 0);
    pipe_end* p = calloc(1, sizeof *p);
    if (!p) bs_fail("out of memory");
    p->h = h;
    p->o.hEvent = CreateEventW(0, TRUE, FALSE, 0);
    if (*theirs == INVALID_HANDLE_VALUE || !p->o.hEvent) { int64_t r = last(); pipe_close(p); return r; }
    *ours = (int64_t)(intptr_t)p | 1;
    return 0;
}
// Starts a read or a write: 0 under way or finished, otherwise a failure.
static int64_t pipe_start(pipe_end* p, bool write, void* b, int64_t n) {
    DWORD size = n > (1 << 20) ? 1 << 20 : (DWORD)n;
    ResetEvent(p->o.hEvent);
    if (!(write ? WriteFile(p->h, b, size, 0, &p->o) : ReadFile(p->h, b, size, 0, &p->o)) && GetLastError() != ERROR_IO_PENDING) return last();
    p->busy = true;
    return 0;
}
// Result of what `pipe_start` started; waits for it.
static int64_t pipe_end_of(pipe_end* p) {
    DWORD n = 0;
    bool ok = GetOverlappedResult(p->h, &p->o, &n, TRUE);
    p->busy = false;
    return ok ? n : last();
}
static int64_t transfer(pipe_end* p, bool write, void* b, int64_t n, int64_t deadline) {
    int64_t r = pipe_start(p, write, b, n);
    if (r) return r;
    int64_t w = wait_object(p->o.hEvent, deadline);
    if (!w) return pipe_end_of(p);
    CancelIoEx(p->h, &p->o);
    r = pipe_end_of(p);
    return r > 0 ? r : w; // it may have finished meanwhile, and those bytes count
}
static bool ended(int64_t r) { return r == IO_FAIL(IO_BROKEN_PIPE, ERROR_BROKEN_PIPE); }
int64_t bsio_pipe_read(int64_t fd, bsio_bytes* b, int64_t off, int64_t n, int64_t deadline) {
    SLICE(*b, off, n);
    // A write of nothing at the other side shows up as a read of nothing, which is not the end.
    for (;;) {
        int64_t r = transfer(PIPE(fd), false, b->p + off, n, deadline);
        if (r || !n) return ended(r) ? 0 : r;
    }
}
int64_t bsio_pipe_write(int64_t fd, bsio_bytes b, int64_t off, int64_t n, int64_t deadline) {
    SLICE(b, off, n);
    int64_t done = 0;
    while (done < n) {
        int64_t r = transfer(PIPE(fd), true, b.p + off + done, n - done, deadline);
        if (r < 0) return r;
        done += r;
    }
    return done;
}

// ---- processes ----

// Children that were not collected. The handle keeps the number from being used again.
typedef struct child { struct child* next; DWORD pid; HANDLE h; int sig; } child;
static child* s_children;
static SRWLOCK s_children_lock = SRWLOCK_INIT;
static child* find(int64_t pid) {
    AcquireSRWLockShared(&s_children_lock);
    child* c = s_children;
    while (c && c->pid != pid) c = c->next;
    ReleaseSRWLockShared(&s_children_lock);
    return c;
}
static void forget(child* c) {
    AcquireSRWLockExclusive(&s_children_lock);
    child** at = &s_children;
    while (*at != c) at = &(*at)->next;
    *at = c->next;
    ReleaseSRWLockExclusive(&s_children_lock);
    CloseHandle(c->h);
    free(c);
}

typedef struct { wchar_t* p; size_t len, cap; } text;
static void add(text* t, const wchar_t* w, size_t n) {
    if (t->len + n + 1 > t->cap) {
        t->cap = (t->len + n + 1) * 2;
        t->p = realloc(t->p, t->cap * sizeof *t->p);
        if (!t->p) bs_fail("out of memory");
    }
    memcpy(t->p + t->len, w, n * sizeof *w);
    t->len += n;
    t->p[t->len] = 0;
}
// The quoting that CommandLineToArgvW and the C runtime undo.
static void add_argument(text* t, const wchar_t* w) {
    if (t->len) add(t, L" ", 1);
    if (*w && !wcspbrk(w, L" \t\n\v\"")) { add(t, w, wcslen(w)); return; }
    add(t, L"\"", 1);
    for (;; w++) {
        size_t slashes = 0;
        while (*w == L'\\') { w++; slashes++; }
        // Backslashes are special only before a quote, the closing one included.
        for (size_t i = 0; i < (!*w ? slashes * 2 : *w == L'"' ? slashes * 2 + 1 : slashes); i++) add(t, L"\\", 1);
        if (!*w) break;
        add(t, w, 1);
    }
    add(t, L"\"", 1);
}

static bool runnable(const wchar_t* p) { DWORD a = GetFileAttributesW(p); return a != INVALID_FILE_ATTRIBUTES && !(a & FILE_ATTRIBUTE_DIRECTORY); }
static bool has_end(const wchar_t* p, const wchar_t* end) { size_t n = wcslen(p), k = wcslen(end); return n > k && !_wcsicmp(p + n - k, end); }
// `dir\name` as it is or with the endings of programs; the result is to be freed.
static wchar_t* program_at(const wchar_t* dir, size_t dir_len, const wchar_t* name) {
    static const wchar_t* const ends[] = { L"", L".exe", L".com", L".cmd", L".bat" };
    bool known = false;
    for (int i = 1; i < 5; i++) known |= has_end(name, ends[i]);
    wchar_t* p = room((dir_len + wcslen(name) + 8) * sizeof *p);
    memcpy(p, dir, dir_len * sizeof *p);
    if (dir_len && dir[dir_len - 1] != L'\\' && dir[dir_len - 1] != L'/') p[dir_len++] = L'\\';
    // An `npm` without ending beside `npm.cmd` is a shell script, so the plain name comes last.
    for (int i = known ? 0 : 1; i < (known ? 1 : 6); i++) {
        wcscpy(p + dir_len, name);
        wcscat(p, ends[i % 5]);
        if (runnable(p)) return p;
    }
    free(p);
    return 0;
}
// Unlike CreateProcess, never looks in the current directory for a plain name.
static wchar_t* program_path(const wchar_t* name, const wchar_t* cwd) {
    bool rooted = name[0] == L'\\' || name[0] == L'/' || (name[0] && name[1] == L':');
    if (rooted) return program_at(L"", 0, name);
    if (wcspbrk(name, L"\\/")) return program_at(cwd ? cwd : L"", cwd ? wcslen(cwd) : 0, name);
    DWORD n = GetEnvironmentVariableW(L"PATH", 0, 0);
    wchar_t *path = room(((size_t)n + 1) * sizeof *path), *found = 0, system[MAX_PATH];
    path[0] = 0;
    if (n) GetEnvironmentVariableW(L"PATH", path, n);
    for (wchar_t* at = path; *at && !found;) {
        size_t len = wcscspn(at, L";");
        wchar_t* dir = at;
        at += len + (at[len] == L';');
        if (len > 1 && dir[0] == L'"' && dir[len - 1] == L'"') { dir++; len -= 2; }
        if (len) found = program_at(dir, len, name);
    }
    free(path);
    return found ? found : program_at(system, GetSystemDirectoryW(system, MAX_PATH), name);
}

static int by_name(const void* a, const void* b) {
    const wchar_t *x = *(wchar_t* const*)a, *y = *(wchar_t* const*)b;
    // From the second letter, because `=C:` is a name.
    size_t n = *x ? wcscspn(x + 1, L"=") + 1 : 0, m = *y ? wcscspn(y + 1, L"=") + 1 : 0;
    return CompareStringOrdinal(x, (int)n, y, (int)m, TRUE) - CSTR_EQUAL;
}
static wchar_t* environment(bsio_strs env, bool inherit) {
    wchar_t* all = inherit ? GetEnvironmentStringsW() : 0;
    size_t count = 0, given = (size_t)env.len;
    for (wchar_t* e = all; e && *e; e += wcslen(e) + 1) count++;
    wchar_t** v = room((count + given + 1) * sizeof *v);
    size_t n = 0;
    for (size_t i = 0; i < given; i++) v[n++] = wide(env.p[i]);
    for (wchar_t* e = all; e && *e; e += wcslen(e) + 1) {
        bool replaced = false;
        for (size_t j = 0; j < given && !replaced; j++) replaced = by_name(&e, &v[j]) == 0;
        if (!replaced) v[n++] = e;
    }
    // An entry without `=` removes the variable. The system wants the block sorted.
    // Of two for the same variable, the last one counts.
    size_t kept = 0;
    for (size_t i = 0; i < given; i++) for (size_t j = i + 1; j < given; j++) if (by_name(&v[i], &v[j]) == 0) { v[i][0] = 0; break; }
    wchar_t** sorted = room((n + 1) * sizeof *sorted);
    for (size_t i = 0; i < n; i++) if (*v[i] && wcschr(v[i] + 1, L'=')) sorted[kept++] = v[i];
    qsort(sorted, kept, sizeof *sorted, by_name);
    text t = {0};
    for (size_t i = 0; i < kept; i++) add(&t, sorted[i], wcslen(sorted[i]) + 1);
    add(&t, L"\0", kept ? 1 : 2);
    for (size_t i = 0; i < given; i++) free(v[i]);
    free(sorted); free(v);
    if (all) FreeEnvironmentStringsW(all);
    return t.p;
}
static bool bad(bs_str s) { wchar_t* w = wide(s); free(w); return !w; }

// Streams: 0 inherit, 1 pipe, 2 discard, 3 (errors only) together with the output.
int64_t bsio_spawn(bs_str file, bsio_strs args, bs_str cwd, bsio_strs env, bool inherit, int32_t in, int32_t out, int32_t err, bsio_child* result) {
    *result = (bsio_child){ 0, -1, -1, -1 };
    if (!file.len || bad(file) || bad(cwd)) return IO_FAIL(IO_INVALID, E_INVALID);
    for (int64_t i = 0; i < args.len; i++) if (bad(args.p[i])) return IO_FAIL(IO_INVALID, E_INVALID);
    for (int64_t i = 0; i < env.len; i++) if (bad(env.p[i])) return IO_FAIL(IO_INVALID, E_INVALID);

    int64_t r = 0;
    wchar_t *dir = cwd.len ? wide(cwd) : 0, *name = wide(file), *path = 0;
    if (dir) {
        for (wchar_t* q = dir; *q; q++) if (*q == L'/') *q = L'\\';
        if (GetFileAttributesW(dir) == INVALID_FILE_ATTRIBUTES) r = last(); else if (!is_dir(dir)) r = IO_FAIL(IO_NOT_DIR, ERROR_DIRECTORY);
    }
    if (r == 0) {
        for (wchar_t* q = name; *q; q++) if (*q == L'/') *q = L'\\';
        path = program_path(name, dir);
        if (!path) r = IO_FAIL(IO_NOT_FOUND, ERROR_FILE_NOT_FOUND);
    }
    text line = {0};
    bool batch = path && (has_end(path, L".cmd") || has_end(path, L".bat"));
    if (r == 0) {
        add_argument(&line, batch ? path : name);
        for (int64_t i = 0; i < args.len; i++) {
            wchar_t* a = wide(args.p[i]);
            // cmd.exe reads a batch file's arguments by rules of its own, where these characters can start other commands.
            if (batch && wcspbrk(a, L"\"%!&|<>^()\r\n")) r = IO_FAIL(IO_INVALID, ERROR_INVALID_PARAMETER);
            add_argument(&line, a);
            free(a);
        }
    }

    int modes[3] = { in, out, err };
    int64_t ours[3] = { -1, -1, -1 };
    HANDLE theirs[3] = { 0 }, pass[3];
    bool own[3] = { false };
    DWORD passed = 0;
    static const DWORD std[3] = { STD_INPUT_HANDLE, STD_OUTPUT_HANDLE, STD_ERROR_HANDLE };
    SECURITY_ATTRIBUTES yes = { sizeof yes, 0, TRUE };
    for (int i = 0; i < 3 && r == 0; i++) {
        if (modes[i] == 1) { r = pipe_new(i == 0, &ours[i], &theirs[i]); own[i] = r == 0; }
        else if (modes[i] == 2) {
            theirs[i] = CreateFileW(L"NUL", i ? GENERIC_WRITE : GENERIC_READ, SHARE_ALL, &yes, OPEN_EXISTING, 0, 0);
            if (theirs[i] == INVALID_HANDLE_VALUE) r = last(); else own[i] = true;
        } else if (modes[i] == 3) theirs[i] = theirs[1];
        else {
            HANDLE h = GetStdHandle(std[i]);
            // A copy that can be inherited; a program without a console has none.
            if (h && h != INVALID_HANDLE_VALUE) own[i] = DuplicateHandle(GetCurrentProcess(), h, GetCurrentProcess(), &theirs[i], 0, TRUE, DUPLICATE_SAME_ACCESS);
            if (!own[i]) theirs[i] = 0;
        }
        if (own[i] && r == 0) pass[passed++] = theirs[i];
    }
    if (r == 0) {
        // Only these handles go to the child, whatever else is open and inheritable.
        STARTUPINFOEXW s = { .StartupInfo = { .cb = sizeof s, .dwFlags = STARTF_USESTDHANDLES, .hStdInput = theirs[0], .hStdOutput = theirs[1], .hStdError = theirs[2] } };
        SIZE_T size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, &size);
        s.lpAttributeList = room(size);
        InitializeProcThreadAttributeList(s.lpAttributeList, 1, 0, &size);
        if (passed) UpdateProcThreadAttribute(s.lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, pass, passed * sizeof *pass, 0, 0);
        wchar_t* block = environment(env, inherit);
        PROCESS_INFORMATION p;
        bs_flush();
        if (!CreateProcessW(path, line.p, 0, 0, passed > 0, CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT, block, dir, &s.StartupInfo, &p)) r = last();
        else {
            CloseHandle(p.hThread);
            child* c = room(sizeof *c);
            *c = (child){ 0, p.dwProcessId, p.hProcess, 0 };
            AcquireSRWLockExclusive(&s_children_lock);
            c->next = s_children;
            s_children = c;
            ReleaseSRWLockExclusive(&s_children_lock);
            *result = (bsio_child){ p.dwProcessId, ours[0], ours[1], ours[2] };
        }
        DeleteProcThreadAttributeList(s.lpAttributeList);
        free(s.lpAttributeList); free(block);
    }
    for (int i = 0; i < 3; i++) {
        if (own[i]) CloseHandle(theirs[i]);
        if (r && ours[i] >= 0) bsio_close_socket(ours[i]);
    }
    free(line.p); free(path); free(name); free(dir);
    return r;
}

// Exit code of the child; one ended by `bsio_kill` gives 128 + signal and its number.
int64_t bsio_wait_child(int64_t pid, int64_t deadline, int32_t* sig) {
    child* c = find(pid);
    if (!c) return IO_FAIL(IO_CLOSED, ERROR_INVALID_HANDLE);
    int64_t r = wait_object(c->h, deadline);
    if (r) return r;
    DWORD code = 0;
    if (!GetExitCodeProcess(c->h, &code)) return last();
    *sig = c->sig && code == (DWORD)(128 + c->sig) ? c->sig : 0;
    forget(c);
    // The code has 32 bits, and failures of the system use the highest; a negative result here would be an error.
    return code;
}
// Windows has no request to end that every program understands, so both ways end it at once.
int64_t bsio_kill(int64_t pid, bool force) {
    child* c = find(pid);
    if (!c) return IO_FAIL(IO_CLOSED, ERROR_INVALID_HANDLE);
    int sig = force ? 9 : 15;
    if (WaitForSingleObject(c->h, 0) == WAIT_OBJECT_0) return 0;
    c->sig = sig;
    if (TerminateProcess(c->h, (UINT)(128 + sig))) return 0;
    int64_t r = last();
    return WaitForSingleObject(c->h, 0) == WAIT_OBJECT_0 ? 0 : r;
}
void bsio_release_child(int64_t pid, bool force) {
    child* c = find(pid);
    if (!c) return;
    if (force && TerminateProcess(c->h, 128 + 9)) WaitForSingleObject(c->h, INFINITE);
    forget(c);
}

// Feeds the input and collects both outputs at the same time, so that no side waits for the other.
int64_t bsio_capture(bsio_child* c, bsio_bytes input, int64_t deadline, bsio_bytes* out, bsio_bytes* err) {
    bs_sbuf got[2] = {0};
    int64_t *fds[3] = { &c->in, &c->out, &c->err }, at = 0, result = 0;
    char* chunk = room(2 << 16);
    if (c->in >= 0 && !input.len) { bsio_close_socket(c->in); c->in = -1; }
    while (result == 0) {
        HANDLE wait[3];
        DWORD n = 0;
        for (int i = 0; i < 3; i++) {
            if (*fds[i] < 0) continue;
            pipe_end* p = PIPE(*fds[i]);
            int64_t r = 0;
            if (!p->busy) r = i ? pipe_start(p, false, chunk + ((i - 1) << 16), 1 << 16) : pipe_start(p, true, input.p + at, input.len - at);
            while (r == 0 && WaitForSingleObject(p->o.hEvent, 0) == WAIT_OBJECT_0) {
                r = pipe_end_of(p);
                if (r < 0) break;
                if (i) bs_buf_add(&got[i - 1], chunk + ((i - 1) << 16), r); else at += r;
                if (!i && at == input.len) { r = -1; break; }
                r = i ? pipe_start(p, false, chunk + ((i - 1) << 16), 1 << 16) : pipe_start(p, true, input.p + at, input.len - at);
            }
            // Its end, or the child stopped reading early; that is its choice and not an error.
            if (r < 0) { bsio_close_socket(*fds[i]); *fds[i] = -1; } else wait[n++] = p->o.hEvent;
        }
        if (!n) break;
        // One stream: wait on it. Several: together in short steps so that cancellation is seen.
        if (n == 1) { result = wait_object(wait[0], deadline); continue; }
        bs_block_enter();
        WaitForMultipleObjects(n, wait, FALSE, 50);
        bs_block_exit();
        if (bs_cancelled()) result = IO_FAIL(IO_CANCELLED, ERROR_CANCELLED);
        else if (deadline != INT64_MAX && bs_now() >= deadline) result = IO_FAIL(IO_TIMEOUT, WSAETIMEDOUT);
    }
    // What is still under way uses the memory about to be freed.
    for (int i = 0; i < 3; i++) if (*fds[i] >= 0) { bsio_close_socket(*fds[i]); *fds[i] = -1; }
    free(chunk);
    bs_free(out->p);
    bs_free(err->p);
    // A null pointer would be a null array.
    *out = (bsio_bytes){ got[0].p ? (uint8_t*)got[0].p : bs_array(0, 1), got[0].len };
    *err = (bsio_bytes){ got[1].p ? (uint8_t*)got[1].p : bs_array(0, 1), got[1].len };
    return result;
}
#endif
