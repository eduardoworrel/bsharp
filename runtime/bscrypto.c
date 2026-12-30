#include "bscrypto.h"
#include <mbedtls/asn1.h>
#include <mbedtls/asn1write.h>
#include <mbedtls/platform_time.h>
#include <mbedtls/platform_util.h>
#include <mbedtls/psa_util.h>
#include <mbedtls/threading.h>
#include <monocypher-ed25519.h>
#include <time.h>

// ---- what Mbed TLS asks of its host ----

_Thread_local crypto_rng t_rng;
_Thread_local int64_t t_clock_ms;

time_t bs_vendor_time(time_t* out) { time_t t = (time_t)(t_clock_ms / 1000); if (out) *out = t; return t; }
mbedtls_ms_time_t mbedtls_ms_time(void) { return t_clock_ms; }

psa_status_t mbedtls_psa_external_get_random(mbedtls_psa_external_random_context_t* c, uint8_t* out, size_t size, size_t* len) {
    static const uint8_t nonce[8];
    if (!t_rng.on) return PSA_ERROR_INSUFFICIENT_ENTROPY;
    // The first block becomes the next key, so that a later leak does not reveal earlier output.
    uint8_t next[64];
    crypto_chacha20_djb(next, 0, 64, t_rng.key, nonce, 0);
    crypto_chacha20_djb(out, 0, size, t_rng.key, nonce, 1);
    memcpy(t_rng.key, next, 32);
    crypto_wipe(next, 64);
    *len = size;
    return PSA_SUCCESS;
}
void crypto_seed(bsio_bytes seed) { crypto_blake2b(t_rng.key, 32, seed.p, (size_t)seed.len); t_rng.on = true; }
void crypto_seed_from(bsio_bytes secret, bsio_bytes data) {
    crypto_blake2b_ctx c;
    uint64_t n = (uint64_t)secret.len;
    crypto_blake2b_init(&c, 32);
    crypto_blake2b_update(&c, (uint8_t*)&n, 8);
    crypto_blake2b_update(&c, secret.p, (size_t)secret.len);
    crypto_blake2b_update(&c, data.p, (size_t)data.len);
    crypto_blake2b_final(&c, t_rng.key);
    t_rng.on = true;
}
void crypto_unseed(void) { crypto_wipe(&t_rng, sizeof t_rng); }

#ifdef MBEDTLS_THREADING_ALT
static int m_init(mbedtls_platform_mutex_t* m) { InitializeSRWLock(m); return 0; }
static void m_free(mbedtls_platform_mutex_t* m) { }
static int m_lock(mbedtls_platform_mutex_t* m) { AcquireSRWLockExclusive(m); return 0; }
static int m_unlock(mbedtls_platform_mutex_t* m) { ReleaseSRWLockExclusive(m); return 0; }
static int c_init(mbedtls_platform_condition_variable_t* c) { InitializeConditionVariable(c); return 0; }
static void c_free(mbedtls_platform_condition_variable_t* c) { }
static int c_signal(mbedtls_platform_condition_variable_t* c) { WakeConditionVariable(c); return 0; }
static int c_all(mbedtls_platform_condition_variable_t* c) { WakeAllConditionVariable(c); return 0; }
static int c_wait(mbedtls_platform_condition_variable_t* c, mbedtls_platform_mutex_t* m) { return SleepConditionVariableSRW(c, m, INFINITE, 0) ? 0 : MBEDTLS_ERR_THREADING_USAGE_ERROR; }
#endif

static void start(void) {
#ifdef MBEDTLS_THREADING_ALT
    mbedtls_threading_set_alt(m_init, m_free, m_lock, m_unlock, c_init, c_free, c_signal, c_all, c_wait);
#endif
    if (psa_crypto_init() != PSA_SUCCESS) bs_fail("the cryptography library did not start");
}
#if defined(_WIN32)
static BOOL CALLBACK start_once(PINIT_ONCE o, PVOID p, PVOID* c) { start(); return TRUE; }
void crypto_start(void) { static INIT_ONCE once = INIT_ONCE_STATIC_INIT; InitOnceExecuteOnce(&once, start_once, NULL, NULL); }
#elif defined(__wasm__)
void crypto_start(void) { static bool done; if (!done) { done = true; start(); } }
#else
#include <pthread.h>
void crypto_start(void) { static pthread_once_t once = PTHREAD_ONCE_INIT; pthread_once(&once, start); }
#endif

bsio_bytes crypto_bytes(const void* p, size_t n) {
    bsio_bytes b = { bs_array((int64_t)n, 1), (int64_t)n };
    if (n) memcpy(b.p, p, n);
    return b;
}
static bsio_bytes nothing_view(void) { return (bsio_bytes){0}; }
static bsio_bytes nothing(void) { return crypto_bytes(NULL, 0); }

int32_t crypto_error(int64_t e) {
    switch (e) {
    case 0: return 0;
    case PSA_ERROR_NOT_SUPPORTED: case MBEDTLS_ERR_PK_FEATURE_UNAVAILABLE: case MBEDTLS_ERR_PK_UNKNOWN_PK_ALG: case MBEDTLS_ERR_PK_UNKNOWN_NAMED_CURVE:
        return CRYPTO_UNSUPPORTED;
    case PSA_ERROR_INVALID_SIGNATURE: case PSA_ERROR_INVALID_PADDING: return CRYPTO_AUTH;
    case PSA_ERROR_INSUFFICIENT_MEMORY: bs_fail("out of memory");
    case MBEDTLS_ERR_PK_PASSWORD_REQUIRED: case MBEDTLS_ERR_PK_PASSWORD_MISMATCH: return CRYPTO_AUTH;
    case PSA_ERROR_INVALID_ARGUMENT: case PSA_ERROR_DATA_INVALID: return CRYPTO_DATA;
    case PSA_ERROR_GENERIC_ERROR: case PSA_ERROR_CORRUPTION_DETECTED: case PSA_ERROR_BAD_STATE: case PSA_ERROR_INSUFFICIENT_ENTROPY: case PSA_ERROR_NOT_PERMITTED:
        return CRYPTO_OTHER;
    default: return CRYPTO_DATA;
    }
}

bool bscrypto_same(bsio_bytes a, bsio_bytes b) {
    if (a.len != b.len) return false;
    uint8_t d = 0;
    for (int64_t i = 0; i < a.len; i++) d |= a.p[i] ^ b.p[i];
#if defined(__GNUC__)
    __asm__("" : "+r"(d));
#endif
    return d == 0;
}
void bscrypto_wipe(bsio_bytes* b) { if (b->len) crypto_wipe(b->p, (size_t)b->len); }

// ---- hashes ----

// As System.Security.Cryptography.HashAlgorithm.
static const psa_algorithm_t hashes[] = {
    0, PSA_ALG_MD5, PSA_ALG_SHA_1, PSA_ALG_SHA_224, PSA_ALG_SHA_256, PSA_ALG_SHA_384, PSA_ALG_SHA_512,
    PSA_ALG_SHA3_224, PSA_ALG_SHA3_256, PSA_ALG_SHA3_384, PSA_ALG_SHA3_512, 0,
};
enum { BLAKE2B = 11, HASH_MAX = 64, BLOCK_MAX = 144 };

typedef struct { int32_t alg; union { psa_hash_operation_t psa; crypto_blake2b_ctx blake; }; } hash;

int32_t bscrypto_hash_size(int32_t alg) { return alg == BLAKE2B ? 64 : (int32_t)PSA_HASH_LENGTH(hashes[alg]); }
static size_t block_size(int32_t alg) { return alg == BLAKE2B ? 128 : PSA_HASH_BLOCK_LENGTH(hashes[alg]); }
static void must(psa_status_t s) { if (s != PSA_SUCCESS) bs_fail(s == PSA_ERROR_INSUFFICIENT_MEMORY ? "out of memory" : "the cryptography library failed"); }

static void h_init(hash* h, int32_t alg) {
    h->alg = alg;
    if (alg == BLAKE2B) { crypto_blake2b_init(&h->blake, 64); return; }
    crypto_start();
    h->psa = psa_hash_operation_init();
    must(psa_hash_setup(&h->psa, hashes[alg]));
}
static void h_add(hash* h, const void* p, size_t n) {
    if (!n) return;
    if (h->alg == BLAKE2B) crypto_blake2b_update(&h->blake, p, n); else must(psa_hash_update(&h->psa, p, n));
}
static size_t h_end(hash* h, uint8_t* out) {
    size_t n = 64;
    if (h->alg == BLAKE2B) crypto_blake2b_final(&h->blake, out); else must(psa_hash_finish(&h->psa, out, PSA_HASH_LENGTH(hashes[h->alg]), &n)); // the exact size, because the whole room is overwritten
    return n;
}
static void h_copy(const hash* from, hash* to) {
    if (from->alg == BLAKE2B) { *to = *from; return; }
    to->alg = from->alg;
    to->psa = psa_hash_operation_init();
    must(psa_hash_clone(&from->psa, &to->psa));
}
static void h_drop(hash* h) { if (h->alg != BLAKE2B) psa_hash_abort(&h->psa); crypto_wipe(h, sizeof *h); }

// A hash, or an HMAC when it has a key: then both starting states are kept, ready to be copied.
typedef struct { hash now, inner, outer; bool keyed; } digest;

static void key_states(int32_t alg, bsio_bytes key, hash* inner, hash* outer) {
    uint8_t k[BLOCK_MAX] = {0};
    size_t block = block_size(alg);
    if ((size_t)key.len > block) { hash h; h_init(&h, alg); h_add(&h, key.p, (size_t)key.len); h_end(&h, k); h_drop(&h); }
    else if (key.len) memcpy(k, key.p, (size_t)key.len);
    for (size_t i = 0; i < block; i++) k[i] ^= 0x36;
    h_init(inner, alg);
    h_add(inner, k, block);
    for (size_t i = 0; i < block; i++) k[i] ^= 0x36 ^ 0x5c;
    h_init(outer, alg);
    h_add(outer, k, block);
    crypto_wipe(k, sizeof k);
}
static size_t mac_end(hash* h, const hash* outer, uint8_t* out) {
    size_t n = h_end(h, out);
    h_drop(h);
    hash o;
    h_copy(outer, &o);
    h_add(&o, out, n);
    h_end(&o, out);
    h_drop(&o);
    return n;
}

int64_t bscrypto_digest_new(int32_t alg, bool keyed, bsio_bytes key) {
    digest* d = bs_alloc(sizeof *d);
    d->keyed = keyed;
    if (keyed) { key_states(alg, key, &d->inner, &d->outer); h_copy(&d->inner, &d->now); }
    else h_init(&d->now, alg);
    return (int64_t)(intptr_t)d;
}
void bscrypto_digest_add(int64_t h, bsio_bytes data, int64_t at, int64_t n) {
    if (at < 0 || n < 0 || at > data.len - n) bs_index_fail(at < 0 ? at : at + n, data.len);
    h_add(&((digest*)(intptr_t)h)->now, data.p + at, (size_t)n);
}
// The result so far; `restart` begins again, otherwise more data can still be added.
bsio_bytes bscrypto_digest_result(int64_t h, bool restart) {
    digest* d = (digest*)(intptr_t)h;
    uint8_t out[HASH_MAX];
    int32_t alg = d->now.alg;
    hash end;
    h_copy(&d->now, &end);
    size_t n;
    if (d->keyed) n = mac_end(&end, &d->outer, out); else { n = h_end(&end, out); h_drop(&end); }
    if (restart) { h_drop(&d->now); if (d->keyed) h_copy(&d->inner, &d->now); else h_init(&d->now, alg); }
    return crypto_bytes(out, n);
}
void bscrypto_digest_free(int64_t h) {
    digest* d = (digest*)(intptr_t)h;
    h_drop(&d->now);
    if (d->keyed) { h_drop(&d->inner); h_drop(&d->outer); }
    bs_free(d);
}
bsio_bytes bscrypto_hash(int32_t alg, bsio_bytes data) {
    hash h;
    uint8_t out[HASH_MAX];
    h_init(&h, alg);
    h_add(&h, data.p, (size_t)data.len);
    size_t n = h_end(&h, out);
    h_drop(&h);
    return crypto_bytes(out, n);
}
bsio_bytes bscrypto_blake2b(bsio_bytes data, bsio_bytes key, int32_t size) {
    bsio_bytes r = { bs_array(size, 1), size };
    crypto_blake2b_keyed(r.p, (size_t)size, key.p, (size_t)key.len, data.p, (size_t)data.len);
    return r;
}

// ---- keys from secrets ----

static size_t mac(const hash* inner, const hash* outer, const void* a, size_t an, const void* b, size_t bn, uint8_t* out) {
    hash h;
    h_copy(inner, &h);
    h_add(&h, a, an);
    h_add(&h, b, bn);
    return mac_end(&h, outer, out);
}

bsio_bytes bscrypto_hkdf(int32_t alg, bsio_bytes secret, bsio_bytes salt, bsio_bytes info, int32_t size) {
    hash in, out;
    uint8_t prk[HASH_MAX], t[HASH_MAX];
    key_states(alg, salt, &in, &out);
    size_t n = mac(&in, &out, secret.p, (size_t)secret.len, NULL, 0, prk);
    h_drop(&in); h_drop(&out);
    key_states(alg, (bsio_bytes){ prk, (int64_t)n }, &in, &out);
    bsio_bytes r = { bs_array(size, 1), size };
    size_t have = 0;
    for (int64_t at = 0, i = 1; at < size; i++) {
        uint8_t c = (uint8_t)i;
        hash h;
        h_copy(&in, &h);
        h_add(&h, t, have);
        h_add(&h, info.p, (size_t)info.len);
        h_add(&h, &c, 1);
        have = mac_end(&h, &out, t);
        size_t k = (size_t)(size - at) < have ? (size_t)(size - at) : have;
        memcpy(r.p + at, t, k);
        at += (int64_t)k;
    }
    h_drop(&in); h_drop(&out);
    crypto_wipe(prk, sizeof prk);
    crypto_wipe(t, sizeof t);
    return r;
}

static void pbkdf2(int32_t alg, bsio_bytes password, const uint8_t* salt, size_t salt_len, int32_t rounds, uint8_t* to, size_t size) {
    hash in, out;
    uint8_t u[HASH_MAX], t[HASH_MAX];
    key_states(alg, password, &in, &out);
    for (uint32_t i = 1; size; i++) {
        uint8_t be[4] = { (uint8_t)(i >> 24), (uint8_t)(i >> 16), (uint8_t)(i >> 8), (uint8_t)i };
        size_t n = mac(&in, &out, salt, salt_len, be, 4, u);
        memcpy(t, u, n);
        for (int32_t r = 1; r < rounds; r++) {
            mac(&in, &out, u, n, NULL, 0, u);
            for (size_t k = 0; k < n; k++) t[k] ^= u[k];
        }
        size_t k = size < n ? size : n;
        memcpy(to, t, k);
        to += k;
        size -= k;
    }
    h_drop(&in); h_drop(&out);
    crypto_wipe(u, sizeof u);
    crypto_wipe(t, sizeof t);
}
bsio_bytes bscrypto_pbkdf2(int32_t alg, bsio_bytes password, bsio_bytes salt, int32_t rounds, int32_t size) {
    bsio_bytes r = { bs_array(size, 1), size };
    bs_block_enter();
    pbkdf2(alg, password, salt.p, (size_t)salt.len, rounds, r.p, (size_t)size);
    bs_block_exit();
    return r;
}

// scrypt, RFC 7914.
static uint32_t le(const uint8_t* p) { return p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | (uint32_t)p[3] << 24; }
static uint32_t rotl(uint32_t v, int n) { return v << n | v >> (32 - n); }
static void salsa8(uint32_t b[16]) {
    uint32_t x[16];
    memcpy(x, b, 64);
    for (int i = 0; i < 4; i++) {
        static const uint8_t q[8][4] = { {0,4,8,12}, {5,9,13,1}, {10,14,2,6}, {15,3,7,11}, {0,1,2,3}, {5,6,7,4}, {10,11,8,9}, {15,12,13,14} };
        for (int k = 0; k < 8; k++) {
            uint32_t *a = &x[q[k][0]], *c = &x[q[k][1]], *d = &x[q[k][2]], *e = &x[q[k][3]];
            *c ^= rotl(*a + *e, 7); *d ^= rotl(*c + *a, 9); *e ^= rotl(*d + *c, 13); *a ^= rotl(*e + *d, 18);
        }
    }
    for (int i = 0; i < 16; i++) b[i] += x[i];
}
static void block_mix(const uint32_t* b, uint32_t* y, size_t r) {
    uint32_t x[16];
    memcpy(x, b + (2 * r - 1) * 16, 64);
    for (size_t i = 0; i < 2 * r; i++) {
        for (int k = 0; k < 16; k++) x[k] ^= b[i * 16 + k];
        salsa8(x);
        memcpy(y + ((i & 1) ? r + i / 2 : i / 2) * 16, x, 64);
    }
}
bsio_bytes bscrypto_scrypt(bsio_bytes password, bsio_bytes salt, int32_t cost, int32_t r, int32_t p, int32_t size) {
    size_t words = 32 * (size_t)r, n = (size_t)cost;
    bsio_bytes out = { bs_array(size, 1), size };
    uint8_t* b = bs_alloc_raw((int64_t)(words * 4 * (size_t)p));
    uint32_t* v = bs_alloc_raw((int64_t)(words * 4 * (n + 2)));
    uint32_t *x = v + words * n, *y = x + words;
    bs_block_enter();
    pbkdf2(4, password, salt.p, (size_t)salt.len, 1, b, words * 4 * (size_t)p);
    for (int32_t k = 0; k < p; k++) {
        uint8_t* q = b + (size_t)k * words * 4;
        for (size_t i = 0; i < words; i++) x[i] = le(q + i * 4);
        for (size_t i = 0; i < n; i++) { memcpy(v + i * words, x, words * 4); block_mix(x, y, (size_t)r); uint32_t* t = x; x = y; y = t; }
        for (size_t i = 0; i < n; i++) {
            uint32_t* at = v + (x[(2 * (size_t)r - 1) * 16] & (n - 1)) * words;
            for (size_t j = 0; j < words; j++) x[j] ^= at[j];
            block_mix(x, y, (size_t)r);
            uint32_t* t = x; x = y; y = t;
        }
        for (size_t i = 0; i < words; i++) { uint32_t w = x[i]; q[i * 4] = (uint8_t)w; q[i * 4 + 1] = (uint8_t)(w >> 8); q[i * 4 + 2] = (uint8_t)(w >> 16); q[i * 4 + 3] = (uint8_t)(w >> 24); }
    }
    pbkdf2(4, password, b, words * 4 * (size_t)p, 1, out.p, (size_t)size);
    bs_block_exit();
    crypto_wipe(b, words * 4 * (size_t)p);
    crypto_wipe(v, words * 4 * (n + 2));
    bs_free(b);
    bs_free(v);
    return out;
}
// `kind` is 0 for Argon2d, 1 for Argon2i and 2 for Argon2id.
bsio_bytes bscrypto_argon2(int32_t kind, bsio_bytes password, bsio_bytes salt, bsio_bytes key, bsio_bytes extra, int32_t kib, int32_t passes, int32_t lanes, int32_t size) {
    bsio_bytes out = { bs_array(size, 1), size };
    void* work = bs_alloc_raw((int64_t)kib * 1024);
    crypto_argon2_config c = { (uint32_t)kind, (uint32_t)kib, (uint32_t)passes, (uint32_t)lanes };
    crypto_argon2_inputs i = { password.p, salt.p, (uint32_t)password.len, (uint32_t)salt.len };
    crypto_argon2_extras e = { key.p, extra.p, (uint32_t)key.len, (uint32_t)extra.len };
    bs_block_enter();
    crypto_argon2(out.p, (uint32_t)size, work, c, i, e);
    bs_block_exit();
    bs_free(work);
    return out;
}

// ---- ciphers ----

static int32_t load(psa_key_type_t type, psa_algorithm_t alg, psa_key_usage_t usage, bsio_bytes key, psa_key_id_t* id) {
    crypto_start();
    psa_key_attributes_t a = psa_key_attributes_init();
    psa_set_key_type(&a, type);
    psa_set_key_algorithm(&a, alg);
    psa_set_key_usage_flags(&a, usage);
    psa_status_t s = psa_import_key(&a, key.p, (size_t)key.len, id);
    return s == PSA_ERROR_INVALID_ARGUMENT ? CRYPTO_KEY : crypto_error(s);
}

// As System.Security.Cryptography.AeadAlgorithm: AES-GCM, AES-CCM, ChaCha20-Poly1305 and XChaCha20-Poly1305. The 16-byte tag follows the text.
bsio_bytes bscrypto_aead(int32_t alg, bool seal, bsio_bytes key, bsio_bytes nonce, bsio_bytes extra, bsio_bytes in, int32_t* error) {
    size_t n = (size_t)in.len, out_len = 0;
    if (!seal && n < 16) { *error = CRYPTO_AUTH; return nothing(); }
    n = seal ? n + 16 : n - 16;
    bsio_bytes out = { bs_array((int64_t)n, 1), (int64_t)n };
    if (alg == 4) {
        if (seal) crypto_aead_lock(out.p, out.p + in.len, key.p, nonce.p, extra.p, (size_t)extra.len, in.p, (size_t)in.len);
        else if (crypto_aead_unlock(out.p, in.p + n, key.p, nonce.p, extra.p, (size_t)extra.len, in.p, n)) *error = CRYPTO_AUTH;
    } else {
        psa_algorithm_t a = alg == 1 ? PSA_ALG_GCM : alg == 2 ? PSA_ALG_CCM : PSA_ALG_CHACHA20_POLY1305;
        psa_key_id_t id = 0;
        *error = load(alg == 3 ? PSA_KEY_TYPE_CHACHA20 : PSA_KEY_TYPE_AES, a, seal ? PSA_KEY_USAGE_ENCRYPT : PSA_KEY_USAGE_DECRYPT, key, &id);
        if (!*error) {
            psa_status_t s = seal
                ? psa_aead_encrypt(id, a, nonce.p, (size_t)nonce.len, extra.p, (size_t)extra.len, in.p, (size_t)in.len, out.p, n, &out_len)
                : psa_aead_decrypt(id, a, nonce.p, (size_t)nonce.len, extra.p, (size_t)extra.len, in.p, (size_t)in.len, out.p, n, &out_len);
            *error = crypto_error(s);
            psa_destroy_key(id);
        }
    }
    if (*error) { crypto_wipe(out.p, n); bs_free(out.p); return nothing(); }
    return out;
}

// `mode` 1 is AES-CBC with PKCS #7 padding, 2 is AES-CTR.
bsio_bytes bscrypto_cipher(int32_t mode, bool encrypt, bsio_bytes key, bsio_bytes iv, bsio_bytes in, int32_t* error) {
    psa_algorithm_t a = mode == 1 ? PSA_ALG_CBC_PKCS7 : PSA_ALG_CTR;
    psa_key_id_t id = 0;
    *error = load(PSA_KEY_TYPE_AES, a, encrypt ? PSA_KEY_USAGE_ENCRYPT : PSA_KEY_USAGE_DECRYPT, key, &id);
    if (*error) return nothing();
    psa_cipher_operation_t op = psa_cipher_operation_init();
    size_t room = (size_t)in.len + 32, n = 0, m = 0;
    uint8_t* out = bs_alloc_raw((int64_t)room);
    psa_status_t s = encrypt ? psa_cipher_encrypt_setup(&op, id, a) : psa_cipher_decrypt_setup(&op, id, a);
    if (!s) s = psa_cipher_set_iv(&op, iv.p, (size_t)iv.len);
    if (!s) s = psa_cipher_update(&op, in.p, (size_t)in.len, out, room, &n);
    if (!s) s = psa_cipher_finish(&op, out + n, room - n, &m);
    psa_cipher_abort(&op);
    psa_destroy_key(id);
    *error = crypto_error(s);
    bsio_bytes r = s ? nothing() : crypto_bytes(out, n + m);
    crypto_wipe(out, room);
    bs_free(out);
    return r;
}

// ---- public key cryptography ----

// Keys travel as bytes. Secret: the seed of Ed25519, the scalar of the other curves, PKCS #1 for RSA. Public: the point, or PKCS #1.
static bool curve25519(int32_t alg) { return alg == KEY_ED25519 || alg == KEY_X25519; }
static psa_key_type_t key_type(int32_t alg, bool secret) {
    psa_key_type_t t = alg == KEY_RSA ? PSA_KEY_TYPE_RSA_KEY_PAIR : PSA_KEY_TYPE_ECC_KEY_PAIR(alg == KEY_K256 ? PSA_ECC_FAMILY_SECP_K1 : PSA_ECC_FAMILY_SECP_R1);
    return secret ? t : PSA_KEY_TYPE_PUBLIC_KEY_OF_KEY_PAIR(t);
}
static int32_t key_bits(int32_t alg) { return alg == KEY_P384 ? 384 : alg == KEY_P521 ? 521 : 256; }

static bsio_bytes export(psa_key_id_t id, bool secret, int32_t* error) {
    uint8_t buf[PSA_EXPORT_KEY_PAIR_MAX_SIZE > PSA_EXPORT_PUBLIC_KEY_MAX_SIZE ? PSA_EXPORT_KEY_PAIR_MAX_SIZE : PSA_EXPORT_PUBLIC_KEY_MAX_SIZE];
    size_t n = 0;
    psa_status_t s = secret ? psa_export_key(id, buf, sizeof buf, &n) : psa_export_public_key(id, buf, sizeof buf, &n);
    *error = crypto_error(s);
    bsio_bytes r = s ? nothing() : crypto_bytes(buf, n);
    crypto_wipe(buf, sizeof buf);
    return r;
}

bsio_bytes bscrypto_key_new(int32_t alg, int32_t bits, bsio_bytes seed, int32_t* error) {
    if (curve25519(alg)) return crypto_bytes(seed.p, 32);
    crypto_start();
    crypto_seed(seed);
    psa_key_attributes_t a = psa_key_attributes_init();
    psa_set_key_type(&a, key_type(alg, true));
    psa_set_key_bits(&a, (size_t)(alg == KEY_RSA ? bits : key_bits(alg)));
    psa_set_key_usage_flags(&a, PSA_KEY_USAGE_EXPORT);
    psa_key_id_t id = 0;
    bs_block_enter();
    psa_status_t s = psa_generate_key(&a, &id);
    bs_block_exit();
    crypto_unseed();
    if ((*error = crypto_error(s))) return nothing();
    bsio_bytes r = export(id, true, error);
    psa_destroy_key(id);
    return r;
}
bsio_bytes bscrypto_key_public(int32_t alg, bsio_bytes secret, int32_t* error) {
    if (curve25519(alg)) {
        uint8_t seed[32], both[64], open[32];
        if (secret.len != 32) { *error = CRYPTO_KEY; return nothing(); }
        memcpy(seed, secret.p, 32);
        if (alg == KEY_ED25519) crypto_ed25519_key_pair(both, open, seed); else crypto_x25519_public_key(open, seed);
        crypto_wipe(seed, 32);
        crypto_wipe(both, 64);
        return crypto_bytes(open, 32);
    }
    psa_key_id_t id = 0;
    crypto_seed_from(secret, nothing_view());
    *error = load(key_type(alg, true), 0, PSA_KEY_USAGE_EXPORT, secret, &id);
    bsio_bytes r = *error ? nothing() : export(id, false, error);
    psa_destroy_key(id);
    crypto_unseed();
    return r;
}
int32_t bscrypto_key_bits(int32_t alg, bsio_bytes open) {
    if (alg != KEY_RSA) return curve25519(alg) ? 256 : key_bits(alg);
    psa_key_id_t id = 0;
    if (load(key_type(alg, false), 0, PSA_KEY_USAGE_EXPORT, open, &id)) return 0;
    psa_key_attributes_t a = psa_key_attributes_init();
    psa_get_key_attributes(id, &a);
    psa_destroy_key(id);
    return (int32_t)psa_get_key_bits(&a);
}
// 0 when the bytes are a key of that kind.
int32_t bscrypto_key_check(int32_t alg, bool secret, bsio_bytes key) {
    if (curve25519(alg)) return key.len == 32 ? 0 : CRYPTO_KEY;
    psa_key_id_t id = 0;
    crypto_seed_from(key, nothing_view());
    int32_t e = load(key_type(alg, secret), 0, PSA_KEY_USAGE_EXPORT, key, &id);
    crypto_unseed();
    psa_destroy_key(id);
    return e ? CRYPTO_KEY : 0;
}

// The PSA algorithm of a System.Security.Cryptography.SignatureScheme, or 0 if the key cannot do it.
static psa_algorithm_t scheme_of(int32_t alg, int32_t scheme, bool sign) {
    static const psa_algorithm_t h[] = { PSA_ALG_SHA_256, PSA_ALG_SHA_384, PSA_ALG_SHA_512 };
    int32_t family = scheme / 10, k = scheme % 10;
    if (family == 2) return alg == KEY_RSA || curve25519(alg) ? 0 : sign ? PSA_ALG_DETERMINISTIC_ECDSA(h[k]) : PSA_ALG_ECDSA(h[k]);
    if (alg != KEY_RSA) return 0;
    return family == 3 ? PSA_ALG_RSA_PSS(h[k]) : family == 4 ? PSA_ALG_RSA_PKCS1V15_SIGN(h[k]) : 0;
}
bsio_bytes bscrypto_sign(int32_t alg, int32_t scheme, bsio_bytes secret, bsio_bytes data, int32_t* error) {
    uint8_t out[PSA_SIGNATURE_MAX_SIZE];
    if (alg == KEY_ED25519 && scheme == 10) {
        uint8_t seed[32], both[64], open[32];
        memcpy(seed, secret.p, 32);
        crypto_ed25519_key_pair(both, open, seed);
        crypto_ed25519_sign(out, both, data.p, (size_t)data.len);
        crypto_wipe(seed, 32);
        crypto_wipe(both, 64);
        return crypto_bytes(out, 64);
    }
    psa_algorithm_t a = scheme_of(alg, scheme, true);
    if (!a) { *error = CRYPTO_UNSUPPORTED; return nothing(); }
    psa_key_id_t id = 0;
    size_t n = 0;
    // The generator only blinds the computation and salts PSS, so it can come from the key and the message.
    crypto_seed_from(secret, data);
    *error = load(key_type(alg, true), a, PSA_KEY_USAGE_SIGN_MESSAGE, secret, &id);
    if (!*error) *error = crypto_error(psa_sign_message(id, a, data.p, (size_t)data.len, out, sizeof out, &n));
    crypto_unseed();
    psa_destroy_key(id);
    return *error ? nothing() : crypto_bytes(out, n);
}
bool bscrypto_verify(int32_t alg, int32_t scheme, bsio_bytes open, bsio_bytes data, bsio_bytes signature) {
    if (alg == KEY_ED25519 && scheme == 10) return signature.len == 64 && !crypto_ed25519_check(signature.p, open.p, data.p, (size_t)data.len);
    psa_algorithm_t a = scheme_of(alg, scheme, false);
    if (!a) return false;
    psa_key_id_t id = 0;
    if (load(key_type(alg, false), a, PSA_KEY_USAGE_VERIFY_MESSAGE, open, &id)) return false;
    psa_status_t s = psa_verify_message(id, a, data.p, (size_t)data.len, signature.p, (size_t)signature.len);
    psa_destroy_key(id);
    return s == PSA_SUCCESS;
}
bsio_bytes bscrypto_agree(int32_t alg, bsio_bytes secret, bsio_bytes open, int32_t* error) {
    uint8_t out[PSA_RAW_KEY_AGREEMENT_OUTPUT_MAX_SIZE];
    size_t n = 32;
    if (alg == KEY_X25519) {
        static const uint8_t zero[32];
        crypto_x25519(out, secret.p, open.p);
        if (!crypto_verify32(out, zero)) *error = CRYPTO_KEY;
    } else if (alg == KEY_RSA || alg == KEY_ED25519) *error = CRYPTO_UNSUPPORTED;
    else {
        psa_key_id_t id = 0;
        crypto_seed_from(secret, open);
        *error = load(key_type(alg, true), PSA_ALG_ECDH, PSA_KEY_USAGE_DERIVE, secret, &id);
        if (!*error && psa_raw_key_agreement(PSA_ALG_ECDH, id, open.p, (size_t)open.len, out, sizeof out, &n)) *error = CRYPTO_KEY;
        crypto_unseed();
        psa_destroy_key(id);
    }
    bsio_bytes r = *error ? nothing() : crypto_bytes(out, n);
    crypto_wipe(out, sizeof out);
    return r;
}
// RSA-OAEP. `h` is 0 for SHA-256, 1 for SHA-384, 2 for SHA-512 and 3 for SHA-1. The seed is only for encryption.
bsio_bytes bscrypto_rsa(bool encrypt, int32_t h, bsio_bytes key, bsio_bytes data, bsio_bytes label, bsio_bytes seed, int32_t* error) {
    static const psa_algorithm_t hs[] = { PSA_ALG_SHA_256, PSA_ALG_SHA_384, PSA_ALG_SHA_512, PSA_ALG_SHA_1 };
    psa_algorithm_t a = PSA_ALG_RSA_OAEP(hs[h]);
    uint8_t out[PSA_ASYMMETRIC_ENCRYPT_OUTPUT_MAX_SIZE];
    size_t n = 0;
    psa_key_id_t id = 0;
    if (encrypt) crypto_seed(seed); else crypto_seed_from(key, data);
    *error = load(key_type(KEY_RSA, !encrypt), a, encrypt ? PSA_KEY_USAGE_ENCRYPT : PSA_KEY_USAGE_DECRYPT, key, &id);
    if (!*error) *error = crypto_error(encrypt
        ? psa_asymmetric_encrypt(id, a, data.p, (size_t)data.len, label.p, (size_t)label.len, out, sizeof out, &n)
        : psa_asymmetric_decrypt(id, a, data.p, (size_t)data.len, label.p, (size_t)label.len, out, sizeof out, &n));
    if (*error && !encrypt) *error = CRYPTO_AUTH; // one answer for every bad text
    crypto_unseed();
    psa_destroy_key(id);
    bsio_bytes r = *error ? nothing() : crypto_bytes(out, n);
    crypto_wipe(out, sizeof out);
    return r;
}
// ECDSA signatures between r || s and the ASN.1 form of X.509 and TLS.
bsio_bytes bscrypto_ecdsa_form(int32_t alg, bool to_der, bsio_bytes in, int32_t* error) {
    uint8_t out[160];
    size_t n = 0;
    int e = to_der ? mbedtls_ecdsa_raw_to_der((size_t)key_bits(alg), in.p, (size_t)in.len, out, sizeof out, &n)
                   : mbedtls_ecdsa_der_to_raw((size_t)key_bits(alg), in.p, (size_t)in.len, out, sizeof out, &n);
    if (e) { *error = CRYPTO_DATA; return nothing(); }
    return crypto_bytes(out, n);
}

// ---- key files ----

static const struct { uint8_t len, oid[9]; } oids[] = {
    [KEY_ED25519] = { 3, { 0x2b, 0x65, 0x70 } }, [KEY_X25519] = { 3, { 0x2b, 0x65, 0x6e } },
    [KEY_P256] = { 8, { 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x03, 0x01, 0x07 } }, [KEY_P384] = { 5, { 0x2b, 0x81, 0x04, 0x00, 0x22 } },
    [KEY_P521] = { 5, { 0x2b, 0x81, 0x04, 0x00, 0x23 } }, [KEY_K256] = { 5, { 0x2b, 0x81, 0x04, 0x00, 0x0a } },
    [KEY_RSA] = { 9, { 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x01, 0x01 } },
};
static const uint8_t oid_ec[] = { 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x02, 0x01 };

// ASN.1 written from the end back.
typedef struct { uint8_t* start; uint8_t* at; } der;
static void d_put(der* d, const void* p, size_t n) { if ((size_t)(d->at - d->start) < n) bs_fail("key too large"); d->at -= n; memcpy(d->at, p, n); }
static void d_wrap(der* d, uint8_t tag, size_t n) {
    uint8_t h[6] = { tag };
    size_t k = 2;
    if (n < 128) h[1] = (uint8_t)n;
    else if (n < 256) { h[1] = 0x81; h[2] = (uint8_t)n; k = 3; }
    else { h[1] = 0x82; h[2] = (uint8_t)(n >> 8); h[3] = (uint8_t)n; k = 4; }
    d_put(d, h, k);
}
static void d_algorithm(der* d, int32_t alg) {
    uint8_t* end = d->at;
    if (alg == KEY_RSA) d_wrap(d, 0x05, 0);
    d_put(d, oids[alg].oid, oids[alg].len);
    d_wrap(d, 0x06, oids[alg].len);
    if (alg != KEY_RSA && !curve25519(alg)) { d_put(d, oid_ec, sizeof oid_ec); d_wrap(d, 0x06, sizeof oid_ec); }
    d_wrap(d, 0x30, (size_t)(end - d->at));
}
static void d_bits(der* d, bsio_bytes b) { uint8_t z = 0; d_put(d, b.p, (size_t)b.len); d_put(d, &z, 1); d_wrap(d, 0x03, (size_t)b.len + 1); }

// PKCS #8 when there is a secret, SubjectPublicKeyInfo otherwise.
bsio_bytes bscrypto_key_write(int32_t alg, bsio_bytes secret, bsio_bytes open) {
    size_t room = (size_t)(secret.len + open.len) + 128;
    uint8_t* buf = bs_alloc_raw((int64_t)room);
    der d = { buf, buf + room };
    uint8_t* end = d.at;
    if (!secret.len) d_bits(&d, open);
    else {
        if (alg == KEY_RSA) d_put(&d, secret.p, (size_t)secret.len);
        else if (curve25519(alg)) { d_put(&d, secret.p, 32); d_wrap(&d, 0x04, 32); }
        else {
            static const uint8_t one[] = { 0x02, 0x01, 0x01 };
            d_bits(&d, open);
            d_wrap(&d, 0xa1, (size_t)(end - d.at));
            d_put(&d, secret.p, (size_t)secret.len);
            d_wrap(&d, 0x04, (size_t)secret.len);
            d_put(&d, one, 3);
            d_wrap(&d, 0x30, (size_t)(end - d.at));
        }
        d_wrap(&d, 0x04, (size_t)(end - d.at));
    }
    d_algorithm(&d, alg);
    if (secret.len) { static const uint8_t zero[] = { 0x02, 0x01, 0x00 }; d_put(&d, zero, 3); }
    d_wrap(&d, 0x30, (size_t)(end - d.at));
    bsio_bytes r = crypto_bytes(d.at, (size_t)(end - d.at));
    crypto_wipe(buf, room);
    bs_free(buf);
    return r;
}

// The curve25519 forms, which Mbed TLS does not read. 0 if `b` is something else.
static int32_t read25519(bsio_bytes b, bool secret, const uint8_t** key) {
    uint8_t *p = b.p, *end = b.p + b.len;
    size_t n;
    int v;
    if (mbedtls_asn1_get_tag(&p, end, &n, 0x30)) return 0;
    if (secret && mbedtls_asn1_get_int(&p, end, &v)) return 0;
    if (mbedtls_asn1_get_tag(&p, end, &n, 0x30) || mbedtls_asn1_get_tag(&p, end, &n, 0x06) || n != 3 || memcmp(p, "\x2b\x65", 2) || (p[2] != 0x70 && p[2] != 0x6e)) return 0;
    int32_t alg = p[2] == 0x70 ? KEY_ED25519 : KEY_X25519;
    p += 3;
    if (secret ? mbedtls_asn1_get_tag(&p, end, &n, 0x04) || mbedtls_asn1_get_tag(&p, end, &n, 0x04) : mbedtls_asn1_get_tag(&p, end, &n, 0x03) || n-- != 33 || *p++ != 0) return -1;
    if (n != 32) return -1;
    *key = p;
    return alg;
}
static int32_t algorithm_of(const psa_key_attributes_t* a) {
    psa_key_type_t t = PSA_KEY_TYPE_PUBLIC_KEY_OF_KEY_PAIR(psa_get_key_type(a));
    size_t bits = psa_get_key_bits(a);
    if (t == PSA_KEY_TYPE_RSA_PUBLIC_KEY) return KEY_RSA;
    if (t == PSA_KEY_TYPE_ECC_PUBLIC_KEY(PSA_ECC_FAMILY_SECP_R1)) return bits == 256 ? KEY_P256 : bits == 384 ? KEY_P384 : bits == 521 ? KEY_P521 : 0;
    if (t == PSA_KEY_TYPE_ECC_PUBLIC_KEY(PSA_ECC_FAMILY_SECP_K1) && bits == 256) return KEY_K256;
    return 0;
}
// Reads PKCS #8 (also encrypted), SEC 1 and PKCS #1 secrets, or SubjectPublicKeyInfo and PKCS #1 public keys.
bsio_bytes bscrypto_key_read(bool secret, bsio_bytes data, bsio_bytes password, int32_t* alg, int32_t* error) {
    const uint8_t* raw;
    int32_t a = read25519(data, secret, &raw);
    if (a > 0) { *alg = a; return crypto_bytes(raw, 32); }
    if (a < 0) { *error = CRYPTO_DATA; return nothing(); }
    crypto_start();
    mbedtls_pk_context pk;
    mbedtls_pk_init(&pk);
    crypto_seed_from(data, password);
    bsio_bytes r = {0};
    int e = secret ? mbedtls_pk_parse_key(&pk, data.p, (size_t)data.len, password.len ? password.p : NULL, (size_t)password.len) : mbedtls_pk_parse_public_key(&pk, data.p, (size_t)data.len);
    *error = e ? crypto_error(e) : 0;
    if (e && secret && !password.len) {
        // An encrypted key starts with the cipher used, where a plain one has its version.
        uint8_t* p = data.p;
        size_t n;
        if (!mbedtls_asn1_get_tag(&p, data.p + data.len, &n, 0x30) && p < data.p + data.len && *p == 0x30) *error = CRYPTO_AUTH;
    }
    if (!e) {
        psa_key_attributes_t at = psa_key_attributes_init();
        psa_key_id_t id = 0;
        if (!(e = mbedtls_pk_get_psa_attributes(&pk, secret ? PSA_KEY_USAGE_SIGN_MESSAGE : PSA_KEY_USAGE_VERIFY_MESSAGE, &at))) {
            psa_set_key_usage_flags(&at, PSA_KEY_USAGE_EXPORT);
            e = mbedtls_pk_import_into_psa(&pk, &at, &id);
        }
        *alg = algorithm_of(&at);
        if (e || !*alg) *error = CRYPTO_UNSUPPORTED; else r = export(id, secret, error);
        psa_destroy_key(id);
    }
    crypto_unseed();
    mbedtls_pk_free(&pk);
    return r.p ? r : nothing();
}
int32_t crypto_load_key(mbedtls_pk_context* pk, int32_t alg, bsio_bytes secret, bsio_bytes open) {
    if (alg == KEY_X25519) return CRYPTO_UNSUPPORTED;
    crypto_start();
    bsio_bytes d = bscrypto_key_write(alg, secret, open);
    int e = secret.len ? mbedtls_pk_parse_key(pk, d.p, (size_t)d.len, NULL, 0) : mbedtls_pk_parse_public_key(pk, d.p, (size_t)d.len);
    crypto_wipe(d.p, (size_t)d.len);
    bs_free(d.p);
    return crypto_error(e);
}
