// Byte arrays and UTF-8, for every platform.
#include "bsio.h"

static void range(int64_t at, int64_t n, int64_t len) { if (at < 0 || n < 0 || at > len - n) bs_index_fail(at < 0 ? at : at + n, len); }

void bsio_copy_bytes(bsio_bytes from, int32_t i, bsio_bytes* to, int32_t j, int32_t n) {
    range(i, n, from.len);
    range(j, n, to->len);
    if (n) memmove(to->p + j, from.p + i, (size_t)n);
}
void bsio_move_bytes(bsio_bytes* b, int32_t from, int32_t to, int32_t n) {
    range(from, n, b->len);
    range(to, n, b->len);
    if (n) memmove(b->p + to, b->p + from, (size_t)n);
}
void bsio_fill_bytes(bsio_bytes* b, int32_t start, int32_t n, uint8_t v) { range(start, n, b->len); if (n) memset(b->p + start, v, (size_t)n); }
bool bsio_same_bytes(bsio_bytes a, bsio_bytes b) { return a.len == b.len && (!a.len || !memcmp(a.p, b.p, (size_t)a.len)); }
bsio_bytes bsio_utf8_view(bs_str s) { return (bsio_bytes){ (uint8_t*)s.p, s.len }; }
bs_str bsio_utf8_string(bsio_bytes b, int32_t start, int32_t n) { range(start, n, b.len); return bs_string_new((char*)b.p + start, n); }
bs_str bsio_utf8_look(bsio_bytes b, int32_t start, int32_t n) { range(start, n, b.len); return (bs_str){ n ? (char*)b.p + start : "", n, 0 }; }
bool bsio_utf8_valid(bsio_bytes b) {
    for (int64_t i = 0; i < b.len;) {
        uint8_t c = b.p[i];
        if (c < 0x80) { i++; continue; }
        int n = c >= 0xc2 && c < 0xe0 ? 1 : c >= 0xe0 && c < 0xf0 ? 2 : c >= 0xf0 && c < 0xf5 ? 3 : 0;
        if (!n || i + n >= b.len) return false;
        uint8_t d = b.p[i + 1];
        if ((c == 0xe0 && d < 0xa0) || (c == 0xed && d > 0x9f) || (c == 0xf0 && d < 0x90) || (c == 0xf4 && d > 0x8f)) return false;
        for (int k = 1; k <= n; k++) if ((b.p[i + k] & 0xc0) != 0x80) return false;
        i += n + 1;
    }
    return true;
}

uint64_t bsio_random_u64(void) { uint64_t v; bsio_random((bsio_bytes){ (uint8_t*)&v, 8 }); return v; }
int32_t bsio_argument_count(void) { return (int32_t)bs_arg_count(); }
bs_str bsio_argument(int32_t i) {
    int64_t n = bs_arg_count();
    bs_str* all = bs_args(), r = {0};
    for (int64_t k = 0; k < n; k++) if (k == i) r = bs_str_take(&all[k]); else bs_str_drop(&all[k]);
    bs_free(all);
    return r;
}

// ---- certificate authorities of the system ----

#if defined __APPLE__ || defined _WIN32
typedef struct { uint8_t* p; int64_t len, cap; } pack;
static void pack_add(pack* k, const uint8_t* p, uint32_t n) {
    if (k->len + 4 + n > k->cap) {
        k->cap = (k->len + 4 + n) * 2;
        uint8_t* q = bs_alloc_raw(k->cap);
        if (k->len) memcpy(q, k->p, (size_t)k->len);
        bs_free(k->p);
        k->p = q;
    }
    uint8_t head[4] = { (uint8_t)(n >> 24), (uint8_t)(n >> 16), (uint8_t)(n >> 8), (uint8_t)n };
    memcpy(k->p + k->len, head, 4);
    memcpy(k->p + k->len + 4, p, n);
    k->len += 4 + n;
}
#endif

#ifdef __APPLE__
// Security.framework is opened by name, so that programs that never ask do not link it.
#include <dlfcn.h>
static void collect(pack* k) {
    void* security = dlopen("/System/Library/Frameworks/Security.framework/Security", RTLD_LAZY);
    void* core = dlopen("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", RTLD_LAZY);
    if (!security || !core) return;
    int32_t (*anchors)(const void**) = dlsym(security, "SecTrustCopyAnchorCertificates");
    const void* (*data_of)(const void*) = dlsym(security, "SecCertificateCopyData");
    long (*count)(const void*) = dlsym(core, "CFArrayGetCount");
    const void* (*at)(const void*, long) = dlsym(core, "CFArrayGetValueAtIndex");
    const uint8_t* (*bytes)(const void*) = dlsym(core, "CFDataGetBytePtr");
    long (*length)(const void*) = dlsym(core, "CFDataGetLength");
    void (*release)(const void*) = dlsym(core, "CFRelease");
    const void* all = NULL;
    if (!anchors || !data_of || !count || !at || !bytes || !length || !release || anchors(&all) || !all) return;
    for (long i = 0; i < count(all); i++) {
        const void* d = data_of(at(all, i));
        if (d) { pack_add(k, bytes(d), (uint32_t)length(d)); release(d); }
    }
    release(all);
}
#elif defined _WIN32
#include <windows.h>
#include <wincrypt.h>
static void collect(pack* k) {
    HMODULE lib = LoadLibraryExW(L"crypt32.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!lib) return;
    HCERTSTORE (WINAPI *open)(HCRYPTPROV_LEGACY, LPCWSTR) = (void*)GetProcAddress(lib, "CertOpenSystemStoreW");
    PCCERT_CONTEXT (WINAPI *next)(HCERTSTORE, PCCERT_CONTEXT) = (void*)GetProcAddress(lib, "CertEnumCertificatesInStore");
    BOOL (WINAPI *close)(HCERTSTORE, DWORD) = (void*)GetProcAddress(lib, "CertCloseStore");
    HCERTSTORE store = open && next && close ? open(0, L"ROOT") : NULL;
    if (!store) return;
    for (PCCERT_CONTEXT c = NULL; (c = next(store, c));) if (c->dwCertEncodingType & X509_ASN_ENCODING) pack_add(k, c->pbCertEncoded, c->cbCertEncoded);
    close(store, 0);
}
#endif
bsio_bytes bsio_system_certificates(void) {
#if defined __APPLE__ || defined _WIN32
    pack k = {0};
    collect(&k);
    if (k.len) return (bsio_bytes){ k.p, k.len };
#endif
    return (bsio_bytes){ bs_array(0, 1), 0 };
}
