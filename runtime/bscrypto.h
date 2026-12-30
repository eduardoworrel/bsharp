// Cryptography for lib/System/Security/Cryptography, over the libraries in vendor/. For the C side only.
#pragma once
#include "bsio.h"
#include <mbedtls/pk.h>
#include <mbedtls/x509_crt.h>
#include <monocypher.h>
#include <psa/crypto.h>

// Failures, as System.Security.Cryptography.CryptoErrorKind.
enum { CRYPTO_KEY = 1, CRYPTO_AUTH, CRYPTO_DATA, CRYPTO_UNSUPPORTED, CRYPTO_OTHER };
// As System.Security.Cryptography.KeyAlgorithm.
enum { KEY_ED25519 = 1, KEY_X25519, KEY_P256, KEY_P384, KEY_P521, KEY_K256, KEY_RSA };

void crypto_start(void); // idempotent; every entry point that reaches Mbed TLS calls it

// Mbed TLS draws from one place. Each call that needs randomness first sets the generator of its thread from a seed
// that comes from the program's Random service, and clears it afterwards, so a seeded test repeats exactly.
typedef struct { uint8_t key[32]; uint64_t block; bool on; } crypto_rng;
extern _Thread_local crypto_rng t_rng;
extern _Thread_local int64_t t_clock_ms; // what Mbed TLS sees as the current time
void crypto_seed(bsio_bytes seed);
void crypto_seed_from(bsio_bytes secret, bsio_bytes data); // for operations whose result does not depend on randomness
void crypto_unseed(void);

bsio_bytes crypto_bytes(const void* p, size_t n);
int32_t crypto_error(int64_t psa); // of a PSA or Mbed TLS code
int32_t crypto_load_key(mbedtls_pk_context* pk, int32_t alg, bsio_bytes secret, bsio_bytes open); // 0 or a failure

// Certificates one after the other, for trust and for chains.
typedef struct { mbedtls_x509_crt first; int32_t count; } crypto_certs;
