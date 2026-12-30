// TLS over memory: the B# side moves the bytes, so nothing here waits. See lib/System/Net/Security/Tls.bs.
#include "bscrypto.h"
#include <mbedtls/error.h>
#include <mbedtls/ssl.h>
#include <stdio.h>

typedef struct identity { struct identity* next; crypto_certs* chain; mbedtls_pk_context key; } identity;
typedef struct { mbedtls_ssl_config ssl; identity* ids; char** protocols; int32_t protocol_count; bool server; } config;
typedef struct { uint8_t* p; size_t at, len, cap; } queue;
typedef struct { mbedtls_ssl_context ssl; config* conf; crypto_rng rng; queue in, out; int64_t now_ms; bool ended, closed; int error; uint8_t address[16]; int address_len; } conn;

static config* C(int64_t h) { return (config*)(intptr_t)h; }
static conn* K(int64_t h) { return (conn*)(intptr_t)h; }

static void q_add(queue* q, const uint8_t* p, size_t n) {
    if (q->at == q->len) q->at = q->len = 0;
    if (q->len + n > q->cap) {
        size_t have = q->len - q->at, cap = (have + n) * 2;
        uint8_t* b = bs_alloc_raw((int64_t)cap);
        if (have) memcpy(b, q->p + q->at, have);
        bs_free(q->p);
        *q = (queue){ b, 0, have, cap };
    }
    if (n) memcpy(q->p + q->len, p, n);
    q->len += n;
}
static int bio_send(void* c, const unsigned char* p, size_t n) { q_add(&((conn*)c)->out, p, n); return (int)n; }
static int bio_recv(void* c, unsigned char* p, size_t n) {
    conn* k = c;
    size_t have = k->in.len - k->in.at;
    if (!have) return k->ended ? 0 : MBEDTLS_ERR_SSL_WANT_READ;
    if (n > have) n = have;
    memcpy(p, k->in.p + k->in.at, n);
    k->in.at += n;
    return (int)n;
}

// ---- configuration, shared by many connections ----

static uint8_t lower(uint8_t c) { return c >= 'A' && c <= 'Z' ? (uint8_t)(c + 32) : c; }
static bool same_text(const uint8_t* a, const uint8_t* b, size_t n) { for (size_t i = 0; i < n; i++) if (lower(a[i]) != lower(b[i])) return false; return true; }
static bool covers(const mbedtls_x509_crt* c, const uint8_t* host, size_t n) {
    for (const mbedtls_x509_sequence* s = &c->subject_alt_names; s && s->buf.p; s = s->next) {
        if ((s->buf.tag & 0x1f) != MBEDTLS_X509_SAN_DNS_NAME) continue;
        const uint8_t* p = s->buf.p;
        size_t k = s->buf.len;
        if (k == n && same_text(p, host, n)) return true;
        if (k > 2 && p[0] == '*' && p[1] == '.') {
            const uint8_t* dot = memchr(host, '.', n); // the star stands for one whole label
            if (dot && dot != host && (size_t)(host + n - dot) == k - 1 && same_text(dot, p + 1, k - 1)) return true;
        }
    }
    return false;
}
// The first identity stays when no certificate has the name.
static int choose(void* c, mbedtls_ssl_context* ssl, const unsigned char* host, size_t n) {
    for (identity* i = ((config*)c)->ids; i; i = i->next)
        if (covers(&i->chain->first, host, n)) return mbedtls_ssl_set_hs_own_cert(ssl, &i->chain->first, &i->key);
    return 0;
}

int64_t bstls_config_new(bool server) {
    crypto_start();
    config* c = bs_alloc(sizeof *c);
    c->server = server;
    mbedtls_ssl_config_init(&c->ssl);
    if (mbedtls_ssl_config_defaults(&c->ssl, server ? MBEDTLS_SSL_IS_SERVER : MBEDTLS_SSL_IS_CLIENT, MBEDTLS_SSL_TRANSPORT_STREAM, MBEDTLS_SSL_PRESET_DEFAULT)) bs_fail("out of memory");
    if (server) mbedtls_ssl_conf_sni(&c->ssl, choose, c);
    return (int64_t)(intptr_t)c;
}
void bstls_config_free(int64_t h) {
    config* c = C(h);
    mbedtls_ssl_config_free(&c->ssl);
    for (identity* i = c->ids; i;) { identity* n = i->next; mbedtls_pk_free(&i->key); bs_free(i); i = n; }
    for (int32_t i = 0; i < c->protocol_count; i++) bs_free(c->protocols[i]);
    bs_free(c->protocols);
    bs_free(c);
}
void bstls_config_versions(int64_t h, int32_t min, int32_t max) {
    mbedtls_ssl_conf_min_tls_version(&C(h)->ssl, min == 13 ? MBEDTLS_SSL_VERSION_TLS1_3 : MBEDTLS_SSL_VERSION_TLS1_2);
    mbedtls_ssl_conf_max_tls_version(&C(h)->ssl, max == 12 ? MBEDTLS_SSL_VERSION_TLS1_2 : MBEDTLS_SSL_VERSION_TLS1_3);
}
// `mode` is 0 to accept anyone, 1 to check a certificate if there is one, 2 to require it. The roots must outlive the configuration.
void bstls_config_trust(int64_t h, int64_t roots, int32_t mode) {
    if (roots) mbedtls_ssl_conf_ca_chain(&C(h)->ssl, &((crypto_certs*)(intptr_t)roots)->first, NULL);
    mbedtls_ssl_conf_authmode(&C(h)->ssl, mode == 0 ? MBEDTLS_SSL_VERIFY_NONE : mode == 1 ? MBEDTLS_SSL_VERIFY_OPTIONAL : MBEDTLS_SSL_VERIFY_REQUIRED);
}
// The chain must outlive the configuration.
int32_t bstls_config_identity(int64_t h, int64_t chain, int32_t alg, bsio_bytes secret, bsio_bytes open) {
    identity* i = bs_alloc(sizeof *i);
    i->chain = (crypto_certs*)(intptr_t)chain;
    mbedtls_pk_init(&i->key);
    crypto_seed_from(secret, open);
    int32_t e = crypto_load_key(&i->key, alg, secret, open);
    crypto_unseed();
    if (!e) e = crypto_error(mbedtls_ssl_conf_own_cert(&C(h)->ssl, &i->chain->first, &i->key));
    if (e) { mbedtls_pk_free(&i->key); bs_free(i); return e; }
    identity** end = &C(h)->ids;
    while (*end) end = &(*end)->next;
    *end = i;
    return 0;
}
// One protocol after the other, each with its length in front, as in the ALPN extension.
int32_t bstls_config_protocols(int64_t h, bsio_bytes packed) {
    config* c = C(h);
    int32_t n = 0;
    for (int64_t at = 0; at < packed.len; at += 1 + packed.p[at]) n++;
    if (!n) return 0;
    c->protocols = bs_alloc((n + 1) * (int64_t)sizeof(char*));
    for (int64_t at = 0; at < packed.len; at += 1 + packed.p[at]) {
        char* s = bs_alloc((int64_t)packed.p[at] + 1);
        memcpy(s, packed.p + at + 1, packed.p[at]);
        c->protocols[c->protocol_count++] = s;
    }
    return crypto_error(mbedtls_ssl_conf_alpn_protocols(&c->ssl, (const char* const*)c->protocols));
}

// ---- connections ----

// Randomness and time belong to the connection; they are lent to the thread during each call.
static conn* enter(int64_t h) { conn* k = K(h); t_rng = k->rng; t_clock_ms = k->now_ms; return k; }
static void leave(conn* k) { k->rng = t_rng; crypto_unseed(); }

// Mbed TLS checks names; an address is compared here, because it must not be sent as a server name.
static int check_address(void* c, mbedtls_x509_crt* crt, int depth, uint32_t* flags) {
    conn* k = c;
    if (depth || !k->address_len) return 0;
    for (const mbedtls_x509_sequence* s = &crt->subject_alt_names; s && s->buf.p; s = s->next)
        if ((s->buf.tag & 0x1f) == MBEDTLS_X509_SAN_IP_ADDRESS && s->buf.len == (size_t)k->address_len && !memcmp(s->buf.p, k->address, s->buf.len)) return 0;
    *flags |= MBEDTLS_X509_BADCERT_CN_MISMATCH;
    return 0;
}

// `host` is empty on servers and when `address` holds the bytes of an IP address. 0 when the host name cannot be used.
int64_t bstls_open(int64_t h, bs_str host, bsio_bytes address, int64_t now, bsio_bytes seed) {
    char name[256];
    if (host.len > 255 || (host.len && memchr(host.p, 0, (size_t)host.len))) return 0;
    if (host.len) memcpy(name, host.p, (size_t)host.len);
    name[host.len] = 0;
    conn* k = bs_alloc(sizeof *k);
    k->conf = C(h);
    k->now_ms = now * 1000;
    crypto_seed(seed);
    mbedtls_ssl_init(&k->ssl);
    if (mbedtls_ssl_setup(&k->ssl, &k->conf->ssl)) bs_fail("out of memory");
    if (!k->conf->server) {
        k->address_len = (int)address.len;
        if (address.len) memcpy(k->address, address.p, (size_t)address.len);
        if (mbedtls_ssl_set_hostname(&k->ssl, host.len ? name : NULL)) bs_fail("out of memory");
        mbedtls_ssl_set_verify(&k->ssl, check_address, k);
    }
    mbedtls_ssl_set_bio(&k->ssl, k, bio_send, bio_recv, NULL);
    leave(k);
    return (int64_t)(intptr_t)k;
}
void bstls_free(int64_t h) {
    conn* k = K(h);
    mbedtls_ssl_free(&k->ssl);
    bs_free(k->in.p);
    bs_free(k->out.p);
    crypto_wipe(k, sizeof *k);
    bs_free(k);
}
// What arrived from the other side; nothing at all means that it closed the connection.
void bstls_feed(int64_t h, bsio_bytes data, int32_t n) { if (n) q_add(&K(h)->in, data.p, (size_t)n); else K(h)->ended = true; }
// What must be sent to the other side.
bsio_bytes bstls_take(int64_t h) {
    queue* q = &K(h)->out;
    bsio_bytes r = crypto_bytes(q->p ? q->p + q->at : NULL, q->len - q->at);
    q->at = q->len = 0;
    return r;
}

bool bstls_has_output(int64_t h) { return K(h)->out.at < K(h)->out.len; }

enum { DONE = 0, WANT_INPUT = -1, FAILED = -2, CLOSED = -3 };
static int32_t outcome(conn* k, int e) {
    if (e == MBEDTLS_ERR_SSL_WANT_READ) return WANT_INPUT;
    if (e == MBEDTLS_ERR_SSL_PEER_CLOSE_NOTIFY) { k->closed = true; return CLOSED; }
    k->error = e;
    return FAILED;
}
int32_t bstls_handshake(int64_t h) {
    conn* k = enter(h);
    int e;
    do e = mbedtls_ssl_handshake(&k->ssl); while (e == MBEDTLS_ERR_SSL_WANT_WRITE || e == MBEDTLS_ERR_SSL_RECEIVED_NEW_SESSION_TICKET);
    leave(k);
    return e ? outcome(k, e) : DONE;
}
// Bytes read (at least one) or one of the outcomes above.
int32_t bstls_read(int64_t h, bsio_bytes* to, int32_t at, int32_t n) {
    if (at < 0 || n < 0 || at > to->len - n) bs_index_fail(at < 0 ? at : (int64_t)at + n, to->len);
    if (K(h)->closed) return CLOSED;
    conn* k = enter(h);
    int e;
    do e = mbedtls_ssl_read(&k->ssl, to->p + at, (size_t)n); while (e == MBEDTLS_ERR_SSL_WANT_WRITE || e == MBEDTLS_ERR_SSL_RECEIVED_NEW_SESSION_TICKET);
    leave(k);
    return e > 0 ? e : e == 0 ? outcome(k, MBEDTLS_ERR_SSL_CONN_EOF) : outcome(k, e);
}
int32_t bstls_write(int64_t h, bsio_bytes data, int32_t at, int32_t n) {
    if (at < 0 || n < 0 || at > data.len - n) bs_index_fail(at < 0 ? at : (int64_t)at + n, data.len);
    conn* k = enter(h);
    int e = 0;
    while (n > 0) {
        e = mbedtls_ssl_write(&k->ssl, data.p + at, (size_t)n);
        if (e == MBEDTLS_ERR_SSL_WANT_WRITE) continue;
        if (e < 0) break;
        at += e;
        n -= e;
    }
    leave(k);
    return e < 0 ? outcome(k, e) : DONE;
}
void bstls_close(int64_t h) { conn* k = enter(h); mbedtls_ssl_close_notify(&k->ssl); leave(k); }

// True when the last failure was the connection ending without a goodbye.
bool bstls_cut(int64_t h) { return K(h)->error == MBEDTLS_ERR_SSL_CONN_EOF; }
static const char* alert(int a) {
    switch (a) {
    case MBEDTLS_SSL_ALERT_MSG_HANDSHAKE_FAILURE: case MBEDTLS_SSL_ALERT_MSG_INSUFFICIENT_SECURITY: return "no cryptography in common";
    case MBEDTLS_SSL_ALERT_MSG_BAD_CERT: case MBEDTLS_SSL_ALERT_MSG_UNSUPPORTED_CERT: case MBEDTLS_SSL_ALERT_MSG_CERT_UNKNOWN: return "it does not accept the certificate";
    case MBEDTLS_SSL_ALERT_MSG_CERT_REVOKED: return "the certificate was revoked";
    case MBEDTLS_SSL_ALERT_MSG_CERT_EXPIRED: return "the certificate has expired";
    case MBEDTLS_SSL_ALERT_MSG_UNKNOWN_CA: return "it does not trust who signed the certificate";
    case MBEDTLS_SSL_ALERT_MSG_ACCESS_DENIED: return "access denied";
    case MBEDTLS_SSL_ALERT_MSG_PROTOCOL_VERSION: return "no TLS version in common";
    case MBEDTLS_SSL_ALERT_MSG_UNRECOGNIZED_NAME: return "it does not know the host name";
    case MBEDTLS_SSL_ALERT_MSG_NO_CERT: case MBEDTLS_SSL_ALERT_MSG_CERT_REQUIRED: return "it requires a client certificate";
    case MBEDTLS_SSL_ALERT_MSG_NO_APPLICATION_PROTOCOL: return "no protocol in common";
    }
    return NULL;
}
bs_str bscrypto_verify_text(int32_t flags);
bs_str bstls_error(int64_t h) {
    conn* k = K(h);
    char buf[200];
    uint32_t flags = mbedtls_ssl_get_verify_result(&k->ssl);
    if (k->error == MBEDTLS_ERR_X509_CERT_VERIFY_FAILED && flags && flags != UINT32_MAX) return bscrypto_verify_text((int32_t)flags);
    if (k->error == MBEDTLS_ERR_SSL_NO_CLIENT_CERTIFICATE) return bs_string_new("no certificate was sent", 23);
    if (k->error == MBEDTLS_ERR_SSL_BAD_PROTOCOL_VERSION) return bs_string_new("no TLS version in common", 24);
    if (k->error == MBEDTLS_ERR_SSL_NO_APPLICATION_PROTOCOL) return bs_string_new("no protocol in common", 21);
    if (k->error == MBEDTLS_ERR_SSL_FATAL_ALERT_MESSAGE) {
        int a = mbedtls_ssl_get_fatal_alert(&k->ssl);
        const char* why = alert(a);
        int n = why ? snprintf(buf, sizeof buf, "refused by the other side: %s", why) : snprintf(buf, sizeof buf, "refused by the other side: alert %d", a);
        return bs_string_new(buf, n);
    }
    mbedtls_strerror(k->error, buf, sizeof buf);
    const char* text = !strncmp(buf, "SSL - ", 6) ? buf + 6 : buf;
    return bs_string_new(text, (int64_t)strlen(text));
}

int32_t bstls_version(int64_t h) { return mbedtls_ssl_get_version_number(&K(h)->ssl) == MBEDTLS_SSL_VERSION_TLS1_3 ? 13 : 12; }
bs_str bstls_text(int64_t h, bool protocol) {
    const char* s = protocol ? mbedtls_ssl_get_alpn_protocol(&K(h)->ssl) : mbedtls_ssl_get_ciphersuite(&K(h)->ssl);
    return bs_string_new(s ? s : "", s ? (int64_t)strlen(s) : 0);
}
// Certificate number `i` that the other side sent, or nothing.
bsio_bytes bstls_peer(int64_t h, int32_t i) {
    const mbedtls_x509_crt* c = mbedtls_ssl_get_peer_cert(&K(h)->ssl);
    while (c && i-- > 0) c = c->next;
    return c ? crypto_bytes(c->raw.p, c->raw.len) : crypto_bytes(NULL, 0);
}
