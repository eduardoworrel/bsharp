// X.509 certificates: reading, checking and writing.
#include "bscrypto.h"
#include <mbedtls/asn1write.h>
#include <mbedtls/x509_csr.h>
#include <time.h>

static crypto_certs* certs(int64_t h) { return (crypto_certs*)(intptr_t)h; }

int64_t bscrypto_certs_new(void) {
    crypto_start();
    crypto_certs* c = bs_alloc(sizeof *c);
    mbedtls_x509_crt_init(&c->first);
    return (int64_t)(intptr_t)c;
}
void bscrypto_certs_free(int64_t h) { mbedtls_x509_crt_free(&certs(h)->first); bs_free(certs(h)); }
int32_t bscrypto_certs_add(int64_t h, bsio_bytes der) {
    int e = mbedtls_x509_crt_parse_der(&certs(h)->first, der.p, (size_t)der.len);
    if (!e) certs(h)->count++;
    return crypto_error(e);
}

// The first certificate: subject, issuer or serial number.
bs_str bscrypto_cert_text(int64_t h, int32_t what) {
    const mbedtls_x509_crt* c = &certs(h)->first;
    char buf[2048];
    int n = what == 2 ? mbedtls_x509_serial_gets(buf, sizeof buf, &c->serial) : mbedtls_x509_dn_gets(buf, sizeof buf, what == 0 ? &c->subject : &c->issuer);
    return bs_string_new(buf, n < 0 ? 0 : n);
}
// Days since 1970, as in lib/System/DateTime.bs.
static int64_t seconds(const mbedtls_x509_time* t) {
    int64_t y = t->mon <= 2 ? t->year - 1 : t->year, era = y / 400, yoe = y - era * 400;
    int64_t doy = (153 * (t->mon + (t->mon > 2 ? -3 : 9)) + 2) / 5 + t->day - 1;
    return (era * 146097 + yoe * 365 + yoe / 4 - yoe / 100 + doy - 719468) * 86400 + t->hour * 3600 + t->min * 60 + t->sec;
}
int64_t bscrypto_cert_time(int64_t h, bool end) { return seconds(end ? &certs(h)->first.valid_to : &certs(h)->first.valid_from); }
bool bscrypto_cert_is_ca(int64_t h) { return mbedtls_x509_crt_get_ca_istrue(&certs(h)->first) > 0; }
bsio_bytes bscrypto_cert_key(int64_t h) { return crypto_bytes(certs(h)->first.pk_raw.p, certs(h)->first.pk_raw.len); }
// The alternative name number `i` and its kind: 1 mail, 2 DNS name, 6 URI, 7 address; 0 after the last one.
bsio_bytes bscrypto_cert_name(int64_t h, int32_t i, int32_t* kind) {
    *kind = 0;
    for (const mbedtls_x509_sequence* s = &certs(h)->first.subject_alt_names; s && s->buf.p; s = s->next)
        if (!i--) { *kind = s->buf.tag & 0x1f; return crypto_bytes(s->buf.p, s->buf.len); }
    return crypto_bytes(NULL, 0);
}

// 0 when the chain leads to one of the roots, is valid at `now` and, if a host is given, belongs to it. Otherwise a set of reasons.
int32_t bscrypto_certs_verify(int64_t chain, int64_t roots, bs_str host, int64_t now) {
    char name[256];
    if (host.len > 255 || (host.len && memchr(host.p, 0, (size_t)host.len))) return MBEDTLS_X509_BADCERT_CN_MISMATCH;
    memcpy(name, host.p ? host.p : "", (size_t)host.len);
    name[host.len] = 0;
    uint32_t flags = 0;
    t_clock_ms = now * 1000;
    int e = mbedtls_x509_crt_verify(&certs(chain)->first, certs(roots)->count ? &certs(roots)->first : NULL, NULL, host.len ? name : NULL, &flags, NULL, NULL);
    return e && !flags ? MBEDTLS_X509_BADCERT_OTHER : (int32_t)(flags & 0x7fffffff);
}
bs_str bscrypto_verify_text(int32_t flags) {
    static const struct { int32_t flag; const char* text; } why[] = {
        { MBEDTLS_X509_BADCERT_EXPIRED, "the certificate has expired" }, { MBEDTLS_X509_BADCERT_FUTURE, "the certificate is not valid yet" },
        { MBEDTLS_X509_BADCERT_CN_MISMATCH, "the certificate belongs to another host" }, { MBEDTLS_X509_BADCERT_NOT_TRUSTED, "no trusted authority signed the certificate" },
        { MBEDTLS_X509_BADCERT_REVOKED, "the certificate was revoked" }, { MBEDTLS_X509_BADCERT_MISSING, "no certificate was sent" },
        { MBEDTLS_X509_BADCERT_KEY_USAGE | MBEDTLS_X509_BADCERT_EXT_KEY_USAGE | MBEDTLS_X509_BADCERT_NS_CERT_TYPE, "the certificate is not meant for this use" },
        { MBEDTLS_X509_BADCERT_BAD_MD | MBEDTLS_X509_BADCERT_BAD_PK | MBEDTLS_X509_BADCERT_BAD_KEY, "the certificate is signed with weak cryptography" },
    };
    char buf[600];
    size_t n = 0;
    for (size_t i = 0; i < sizeof why / sizeof *why; i++)
        if (flags & why[i].flag) { size_t k = strlen(why[i].text); if (n) { memcpy(buf + n, "; ", 2); n += 2; } memcpy(buf + n, why[i].text, k); n += k; }
    if (!n && flags) { n = 34; memcpy(buf, "the certificate cannot be verified", 34); }
    return bs_string_new(buf, (int64_t)n);
}

static mbedtls_md_type_t digest_for(int32_t alg) { return alg == KEY_P384 ? MBEDTLS_MD_SHA384 : alg == KEY_P521 ? MBEDTLS_MD_SHA512 : MBEDTLS_MD_SHA256; }
static char* c_string(bs_str s) { char* p = bs_alloc_raw(s.len + 1); if (s.len) memcpy(p, s.p, (size_t)s.len); p[s.len] = 0; return p; }

// Alternative names come as kind, 16-bit length and bytes. The list points into `names`.
typedef struct { mbedtls_x509_san_list* list; } sans;
static sans read_names(bsio_bytes names) {
    int64_t count = 0;
    for (int64_t at = 0; at < names.len; at += 3 + (names.p[at + 1] << 8 | names.p[at + 2])) count++;
    sans r = { count ? bs_alloc(count * (int64_t)sizeof(mbedtls_x509_san_list)) : NULL };
    for (int64_t at = 0, i = 0; i < count; i++) {
        size_t n = (size_t)(names.p[at + 1] << 8 | names.p[at + 2]);
        r.list[i].node.type = names.p[at];
        r.list[i].node.san.unstructured_name = (mbedtls_x509_buf){ names.p[at], n, names.p + at + 3 };
        r.list[i].next = i + 1 < count ? &r.list[i + 1] : NULL;
        at += 3 + (int64_t)n;
    }
    return r;
}

typedef struct { bs_str subject, issuer, from, to; int32_t subject_alg, issuer_alg, path; bool ca, server, client; } request;

bsio_bytes bscrypto_cert_write(const request* q, bsio_bytes subject_open, bsio_bytes issuer_secret, bsio_bytes issuer_open, bsio_bytes serial, bsio_bytes names, int32_t* error) {
    crypto_start();
    crypto_seed_from(issuer_secret, serial);
    mbedtls_pk_context subject, issuer;
    mbedtls_x509write_cert w;
    mbedtls_pk_init(&subject);
    mbedtls_pk_init(&issuer);
    mbedtls_x509write_crt_init(&w);
    char *sn = c_string(q->subject), *in = c_string(q->issuer), *from = c_string(q->from), *to = c_string(q->to);
    sans s = read_names(names);
    static uint8_t oid_server[] = { 0x2b, 6, 1, 5, 5, 7, 3, 1 }, oid_client[] = { 0x2b, 6, 1, 5, 5, 7, 3, 2 };
    mbedtls_asn1_sequence use_client = { { MBEDTLS_ASN1_OID, sizeof oid_client, oid_client }, NULL };
    mbedtls_asn1_sequence use_server = { { MBEDTLS_ASN1_OID, sizeof oid_server, oid_server }, q->client ? &use_client : NULL };
    size_t room = 8192 + (size_t)names.len;
    uint8_t* buf = bs_alloc_raw((int64_t)room);
    int e = 0;
    int32_t k = crypto_load_key(&subject, q->subject_alg, (bsio_bytes){0}, subject_open);
    if (!k) k = crypto_load_key(&issuer, q->issuer_alg, issuer_secret, issuer_open);
    if (!k) {
        mbedtls_x509write_crt_set_md_alg(&w, digest_for(q->issuer_alg));
        mbedtls_x509write_crt_set_subject_key(&w, &subject);
        mbedtls_x509write_crt_set_issuer_key(&w, &issuer);
        (e = mbedtls_x509write_crt_set_subject_name(&w, sn)) || (e = mbedtls_x509write_crt_set_issuer_name(&w, in))
            || (e = mbedtls_x509write_crt_set_serial_raw(&w, serial.p, (size_t)serial.len)) || (e = mbedtls_x509write_crt_set_validity(&w, from, to))
            || (e = mbedtls_x509write_crt_set_basic_constraints(&w, q->ca, q->path))
            || (e = mbedtls_x509write_crt_set_subject_key_identifier(&w)) || (e = mbedtls_x509write_crt_set_authority_key_identifier(&w))
            || (e = mbedtls_x509write_crt_set_key_usage(&w, q->ca ? MBEDTLS_X509_KU_KEY_CERT_SIGN | MBEDTLS_X509_KU_CRL_SIGN
                : MBEDTLS_X509_KU_DIGITAL_SIGNATURE | (q->subject_alg == KEY_RSA ? MBEDTLS_X509_KU_KEY_ENCIPHERMENT : 0)))
            || (s.list && (e = mbedtls_x509write_crt_set_subject_alternative_name(&w, s.list)))
            || ((q->server || q->client) && (e = mbedtls_x509write_crt_set_ext_key_usage(&w, q->server ? &use_server : &use_client)))
            || (e = mbedtls_x509write_crt_der(&w, buf, room));
        k = e < 0 ? crypto_error(e) : 0;
    }
    bsio_bytes r = k ? crypto_bytes(NULL, 0) : crypto_bytes(buf + room - e, (size_t)e);
    *error = k;
    bs_free(sn); bs_free(in); bs_free(from); bs_free(to); bs_free(s.list); bs_free(buf);
    mbedtls_x509write_crt_free(&w);
    mbedtls_pk_free(&subject);
    mbedtls_pk_free(&issuer);
    crypto_unseed();
    return r;
}

bsio_bytes bscrypto_csr_write(bs_str subject, int32_t alg, bsio_bytes secret, bsio_bytes open, bsio_bytes names, int32_t* error) {
    crypto_start();
    crypto_seed_from(secret, names);
    mbedtls_pk_context key;
    mbedtls_x509write_csr w;
    mbedtls_pk_init(&key);
    mbedtls_x509write_csr_init(&w);
    char* sn = c_string(subject);
    sans s = read_names(names);
    size_t room = 8192 + (size_t)names.len;
    uint8_t* buf = bs_alloc_raw((int64_t)room);
    int e = 0;
    int32_t k = crypto_load_key(&key, alg, secret, open);
    if (!k) {
        mbedtls_x509write_csr_set_md_alg(&w, digest_for(alg));
        mbedtls_x509write_csr_set_key(&w, &key);
        (e = mbedtls_x509write_csr_set_subject_name(&w, sn)) || (s.list && (e = mbedtls_x509write_csr_set_subject_alternative_name(&w, s.list))) || (e = mbedtls_x509write_csr_der(&w, buf, room));
        k = e < 0 ? crypto_error(e) : 0;
    }
    bsio_bytes r = k ? crypto_bytes(NULL, 0) : crypto_bytes(buf + room - e, (size_t)e);
    *error = k;
    bs_free(sn); bs_free(s.list); bs_free(buf);
    mbedtls_x509write_csr_free(&w);
    mbedtls_pk_free(&key);
    crypto_unseed();
    return r;
}
