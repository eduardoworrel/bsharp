// What the Windows side of the runtime shares: system headers, UTF-16 text and thread primitives.
#pragma once
#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdlib.h>

void bs_net_start(void);  // Windows Sockets, once

// UTF-8 to NUL-terminated UTF-16 and back. The caller frees the result with `free`; null when the text is not valid.
static inline wchar_t* bs_to_wide(const char* p, int64_t n) {
    int k = n ? MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, p, (int)n, 0, 0) : 0;
    if (n && !k) return 0;
    wchar_t* w = malloc(((size_t)k + 1) * sizeof *w);
    if (!w) abort();
    if (k) MultiByteToWideChar(CP_UTF8, 0, p, (int)n, w, k);
    w[k] = 0;
    return w;
}
// `n` < 0: up to the NUL. A lone surrogate becomes U+FFFD.
static inline char* bs_from_wide(const wchar_t* w, int64_t n, int64_t* len) {
    if (n < 0) n = (int64_t)wcslen(w);
    int k = n ? WideCharToMultiByte(CP_UTF8, 0, w, (int)n, 0, 0, 0, 0) : 0;
    char* p = malloc((size_t)k + 1);
    if (!p) abort();
    if (k) WideCharToMultiByte(CP_UTF8, 0, w, (int)n, p, k, 0, 0);
    p[k] = 0;
    if (len) *len = k;
    return p;
}
#endif
