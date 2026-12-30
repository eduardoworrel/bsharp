# System.Security.Cryptography

## Aead

Encryption with the pieces a protocol dictates. The nonce must never repeat with the same key; when nothing dictates it, use `SealedBox`.
The encrypted text is as long as the plain one plus a tag of 16 bytes at its end.

```csharp
static class Aead
{
    static int NonceSize(AeadAlgorithm algorithm);
    /// `extra` is not encrypted, only protected against changes; the same must be given to decrypt.
    static byte[] Encrypt(AeadAlgorithm algorithm, byte[] key, byte[] nonce, byte[] text, byte[] extra) fails CryptoError;
    static byte[] Encrypt(AeadAlgorithm algorithm, byte[] key, byte[] nonce, byte[] text) fails CryptoError;
    static byte[] Decrypt(AeadAlgorithm algorithm, byte[] key, byte[] nonce, byte[] text, byte[] extra) fails CryptoError;
    static byte[] Decrypt(AeadAlgorithm algorithm, byte[] key, byte[] nonce, byte[] text) fails CryptoError;
}
```

## AeadAlgorithm

Encryption that also detects any change to the text.

```csharp
enum AeadAlgorithm
{
    /// AES with 16, 24 or 32 bytes of key and 12 of nonce. The usual choice of protocols.
    AesGcm = 1,
    /// As `AesGcm`, for protocols that ask for CCM.
    AesCcm,
    /// 32 bytes of key and 12 of nonce.
    ChaCha20Poly1305,
    /// 32 bytes of key and 24 of nonce: long enough to be drawn at random for every message.
    XChaCha20Poly1305,
}
```

## Certificate

An X.509 certificate: a public key and the names of its owner, signed by an authority. Safe to use from several tasks.

```csharp
class Certificate
{
    /// As in `CN=example.com, O=Example`.
    readonly string Subject;
    readonly string Issuer;
    /// Hexadecimal digits, as in `03:5A:7F`.
    readonly string SerialNumber;
    readonly DateTime NotBefore;
    readonly DateTime NotAfter;
    /// True when it may sign other certificates.
    readonly bool IsAuthority;
    static Certificate FromDer(byte[] der) fails CryptoError;
    /// Every certificate of a PEM text, in order. A server's file has its own first and then those of the authorities between it and the root.
    static List<Certificate> ReadPem(string pem) fails CryptoError;
    static Certificate FromPem(string pem) fails CryptoError;
    view byte[] Der { get; }
    string ToPem();
    view PublicKey PublicKey { get; }
    /// Hash of the whole certificate, by which people and pins identify it.
    byte[] Fingerprint(HashAlgorithm algorithm = HashAlgorithm.SHA256);
    Certificate Clone();
    /// The names it vouches for.
    List<CertificateName> Names();
    /// Checks at the current time that this certificate leads to one of the roots and, unless `host` is empty, that it belongs to that host.
    /// `between` are the certificates of other authorities on the way, in any order. The error says what is wrong.
    void Verify(TrustStore roots, string host, List<Certificate> between) fails IoError needs Clock;
    void Verify(TrustStore roots, string host) fails IoError needs Clock;
}
```

## CertificateName

A name that a certificate vouches for.

```csharp
class CertificateName
{
    readonly CertificateNameKind Kind;
    readonly string Value;
    CertificateName(CertificateNameKind kind, string value);
}
```

## CertificateNameKind

```csharp
enum CertificateNameKind { Mail = 1, Dns = 2, Uri = 6, Address = 7 }
```

## CertificateRequest

What a new certificate says.

```csharp
class CertificateRequest
{
    /// As in `CN=example.com,O=Example`. A comma inside a value is written `\,`.
    string Subject;
    List<CertificateName> Names;
    DateTime NotBefore;
    DateTime NotAfter;
    /// May sign other certificates.
    bool IsAuthority;
    /// Longest chain of authorities below this one; -1 for no limit.
    int PathLength;
    bool ForServers;
    bool ForClients;
    CertificateRequest(string subject, DateTime notBefore, DateTime notAfter);
    /// Valid from now on, for the given time.
    static CertificateRequest For(string subject, TimeSpan life) needs Clock;
    mut void AddDnsName(string name);
    mut void AddAddress(IpAddress address);
    /// A certificate signed with the key it is about: for a root, a development server or a test.
    Certificate SignSelf(PrivateKey key) fails CryptoError needs Random;
    /// A certificate for `subject`, signed by an authority.
    Certificate Sign(PublicKey subject, Certificate authority, PrivateKey authorityKey) fails CryptoError needs Random;
    /// The request that a certificate authority asks for (PKCS #10, label `CERTIFICATE REQUEST`), in PEM.
    string ToPkcs10(PrivateKey key) fails CryptoError;
}
```

## CryptoError

```csharp
class CryptoError
{
    readonly CryptoErrorKind Kind;
    /// What was being done, as in "decrypt".
    readonly string Operation;
    CryptoError(CryptoErrorKind kind, string operation);
    string ToString();
}
```

## CryptoErrorKind

The numbers are shared with runtime/bscrypto.h.

```csharp
enum CryptoErrorKind
{
    /// The key does not fit the algorithm, or is not a key at all.
    InvalidKey = 1,
    /// Wrong key, password or signature, or changed data. Nothing tells which.
    NotAuthentic,
    InvalidData, Unsupported, Other,
}
```

## Digest

```csharp
static class Digest
{
    /// How many bytes the result has.
    static int Size(HashAlgorithm algorithm);
    static byte[] Compute(HashAlgorithm algorithm, byte[] data);
    static byte[] Compute(HashAlgorithm algorithm, string text);
    /// Hash of everything left in a stream.
    static byte[] Compute<[Owned] S>(HashAlgorithm algorithm, mut S stream) fails IoError where S : Stream;
    static byte[] SHA256(byte[] data);
    static byte[] SHA256(string text);
    static byte[] SHA512(byte[] data);
    static byte[] SHA512(string text);
    /// BLAKE2b with 1 to 64 bytes of result and, for a keyed hash, a key of up to 64 bytes.
    static byte[] Blake2b(byte[] data, int size, byte[] key);
    static byte[] Blake2b(byte[] data, int size = 64);
}
```

## EcdsaSignature

The two ways to write an ECDSA signature.

```csharp
static class EcdsaSignature
{
    /// From `r` and `s` side by side to the ASN.1 form of X.509 and TLS.
    static byte[] ToDer(KeyAlgorithm curve, byte[] raw) fails CryptoError;
    static byte[] FromDer(KeyAlgorithm curve, byte[] der) fails CryptoError;
}
```

## FixedTime

Comparison that takes the same time whatever the contents, so that the time does not reveal where two secrets differ.

```csharp
static class FixedTime
{
    static bool Equal(byte[] a, byte[] b);
    static bool Equal(string a, string b);
}
```

## HashAlgorithm

The numbers are shared with runtime/bscrypto.c.

```csharp
enum HashAlgorithm
{
    /// Broken; only for old protocols.
    MD5 = 1,
    /// Broken; only for old protocols.
    SHA1,
    SHA224, SHA256, SHA384, SHA512, SHA3_224, SHA3_256, SHA3_384, SHA3_512,
    /// With 64 bytes of result; see `Digest.Blake2b` for other sizes.
    BLAKE2b,
}
```

## Hmac

Proof that data came from someone who has the key.

```csharp
static class Hmac
{
    static byte[] Compute(HashAlgorithm algorithm, byte[] key, byte[] data);
    static byte[] Compute(HashAlgorithm algorithm, byte[] key, string text);
    static bool Verify(HashAlgorithm algorithm, byte[] key, byte[] data, byte[] mac);
}
```

## IncrementalHash

Hash, or HMAC when it has a key, of data that comes in parts.

```csharp
class IncrementalHash
{
    IncrementalHash(HashAlgorithm algorithm);
    IncrementalHash(HashAlgorithm algorithm, byte[] key);
    mut void Append(byte[] data);
    mut void Append(byte[] data, int offset, int count);
    mut void Append(string text);
    /// The result up to here. More data may follow.
    byte[] Result();
    /// The result up to here; then starts again with the same algorithm and key.
    mut byte[] ResultAndReset();
}
```

## Kdf

Keys made from other secrets.

```csharp
static class Kdf
{
    /// HKDF (RFC 5869): keys from a secret that is already strong, such as the result of a key agreement. `info` separates one use from another.
    static byte[] Hkdf(HashAlgorithm algorithm, byte[] secret, byte[] salt, byte[] info, int size);
    /// PBKDF2 (RFC 8018), for protocols that ask for it. For new passwords use `Password`.
    static byte[] Pbkdf2(HashAlgorithm algorithm, byte[] password, byte[] salt, int iterations, int size);
    /// scrypt (RFC 7914). `cost` is a power of two; the memory used is about 128 * cost * blockSize bytes.
    static byte[] Scrypt(byte[] password, byte[] salt, int cost, int blockSize, int parallelism, int size);
    /// Argon2id (RFC 9106), the best choice for passwords. Lanes are computed one after the other.
    static byte[] Argon2id(byte[] password, byte[] salt, int memoryKiB, int passes, int lanes, int size);
    /// Every variant of Argon2, with its optional key and extra data. `kind` is 0 for Argon2d, 1 for Argon2i and 2 for Argon2id.
    static byte[] Argon2(int kind, byte[] password, byte[] salt, byte[] key, byte[] extra, int memoryKiB, int passes, int lanes, int size);
}
```

## KeyAlgorithm

The numbers are shared with runtime/bscrypto.h.

```csharp
enum KeyAlgorithm
{
    /// Signatures. The best choice when nothing else is asked for.
    Ed25519 = 1,
    /// Key agreement. The best choice when nothing else is asked for.
    X25519,
    /// Signatures (ECDSA) and key agreement (ECDH) on the NIST curves.
    P256, P384, P521,
    /// The curve of Bitcoin and Ethereum.
    Secp256k1,
    /// Signatures and encryption of short texts.
    Rsa,
}
```

## LegacyAes

AES in the older modes, only for formats that ask for them. They do not notice changes to the text: add an HMAC, or use `Aead`.

```csharp
static class LegacyAes
{
    /// CBC with PKCS #7 padding.
    static byte[] EncryptCbc(byte[] key, byte[] iv, byte[] text) fails CryptoError;
    static byte[] DecryptCbc(byte[] key, byte[] iv, byte[] text) fails CryptoError;
    /// CTR: the same operation encrypts and decrypts. `counter` is the first block of the counter.
    static byte[] Ctr(byte[] key, byte[] counter, byte[] text) fails CryptoError;
}
```

## Password

Stored passwords. The text says how it was made, so old ones still work after the settings change.

```csharp
static class Password
{
    /// Hash to store: Argon2id with a new salt, as in `$argon2id$v=19$m=19456,t=2,p=1$...$...`.
    static string Hash(string password) needs Random;
    static string Hash(string password, int memoryKiB, int passes) needs Random;
    /// False for a wrong password and for a text that is not a stored password.
    static bool Verify(string password, string stored);
    /// True when the stored text was made with weaker settings than today's. Hash the password again after it was verified.
    static bool NeedsRehash(string stored);
}
```

## Pem

```csharp
static class Pem
{
    static string Write(string label, byte[] data);
    /// Every block of the text, in order. What is outside the blocks is ignored, as files often carry comments.
    static List<PemBlock> Read(string text) fails FormatError;
}
```

## PemBlock

One block of a PEM text: `-----BEGIN label-----`, Base64 and `-----END label-----`.

```csharp
class PemBlock
{
    readonly string Label;
    readonly byte[] Data;
    PemBlock(string label, move byte[] data);
}
```

## PrivateKey

A key pair. The secret half is erased when the owner's scope ends. Safe to use from several tasks.

```csharp
class PrivateKey
{
    readonly KeyAlgorithm Algorithm;
    /// A new key. `bits` is only for RSA: 2048, 3072 or 4096.
    static PrivateKey Generate(KeyAlgorithm algorithm, int bits = 3072) needs Random;
    /// The bare secret: the seed for Ed25519, the scalar for the other curves, PKCS #1 for RSA.
    view byte[] RevealRaw();
    static PrivateKey FromRaw(KeyAlgorithm algorithm, byte[] secret) fails CryptoError;
    /// Reads PKCS #8, also encrypted with a password, SEC 1 or PKCS #1. A wrong password gives `NotAuthentic`.
    static PrivateKey FromDer(byte[] der, string password = "") fails CryptoError;
    /// Reads the first private key of a PEM text.
    static PrivateKey FromPem(string pem, string password = "") fails CryptoError;
    /// PKCS #8, not encrypted. Whoever reads it owns the key.
    Secret RevealDer();
    string RevealPem();
    view PublicKey PublicKey { get; }
    PrivateKey Clone();
    string ToString();
    /// The same data and key always give the same signature, so no randomness is needed.
    byte[] Sign(SignatureScheme scheme, byte[] data) fails CryptoError;
    /// Signs with the usual scheme for this kind of key.
    byte[] Sign(byte[] data) fails CryptoError;
    static SignatureScheme DefaultScheme(KeyAlgorithm algorithm);
    /// The secret that both sides reach, each with its private key and the other's public one. Pass it through `Kdf.Hkdf` before using it as a key.
    Secret Agree(PublicKey other) fails CryptoError;
    /// Reads what `PublicKey.Encrypt` made.
    byte[] Decrypt(byte[] text, HashAlgorithm hash = HashAlgorithm.SHA256) fails CryptoError;
}
```

## PublicKey

The half of a key pair that anyone may see. Safe to use from several tasks.

```csharp
class PublicKey
{
    readonly KeyAlgorithm Algorithm;
    /// The bare key: 32 bytes for the 25519 curves, 04, x and y for the others, PKCS #1 for RSA.
    view byte[] Raw { get; }
    static PublicKey FromRaw(KeyAlgorithm algorithm, byte[] data) fails CryptoError;
    /// Reads SubjectPublicKeyInfo, the usual binary form, or PKCS #1.
    static PublicKey FromDer(byte[] der) fails CryptoError;
    /// Reads the first public key of a PEM text.
    static PublicKey FromPem(string pem) fails CryptoError;
    byte[] ToDer();
    string ToPem();
    /// Size of the key in bits.
    int Bits { get; }
    /// False for a wrong signature and for a scheme that this kind of key does not have.
    bool Verify(SignatureScheme scheme, byte[] data, byte[] signature);
    /// RSA-OAEP: only the owner of the private key can read the text, which must be short (190 bytes for a key of 2048 bits and SHA-256).
    byte[] Encrypt(byte[] text, HashAlgorithm hash = HashAlgorithm.SHA256) fails CryptoError needs Random;
    bool Equals(PublicKey other);
    PublicKey Clone();
}
```

## SealedBox

Encrypts whole messages with one key. Each gets its own random nonce, which travels at its front.

```csharp
static class SealedBox
{
    const int KeySize = 32;
    static Secret NewKey() needs Random;
    static byte[] Seal(Secret key, byte[] text, byte[] extra) fails CryptoError needs Random;
    static byte[] Seal(Secret key, byte[] text) fails CryptoError needs Random;
    static byte[] Seal(Secret key, string text) fails CryptoError needs Random;
    static byte[] Open(Secret key, byte[] sealed_, byte[] extra) fails CryptoError;
    static byte[] Open(Secret key, byte[] sealed_) fails CryptoError;
}
```

## Secret

Bytes that must not leak: they are erased when the owner's scope ends and never appear in text.

```csharp
class Secret
{
    /// Takes over the array; no copy of it is left behind.
    Secret(move byte[] data);
    Secret(string text);
    int Length { get; }
    view byte[] Reveal();
    Secret Clone();
    bool Equals(Secret other);
    string ToString();
    /// Erases bytes in a way that the optimizer does not remove.
    static void Wipe(mut byte[] data);
}
```

## SignatureScheme

Algorithm of a signature. The numbers are shared with runtime/bscrypto.c.

```csharp
enum SignatureScheme
{
    Ed25519 = 10,
    /// Any curve except the 25519 ones. The signature is `r` and `s` side by side, as in JWT; see `EcdsaSignature` for the form of X.509.
    EcdsaSha256 = 20, EcdsaSha384, EcdsaSha512,
    RsaPssSha256 = 30, RsaPssSha384, RsaPssSha512,
    /// The older RSA signature, for protocols that ask for it.
    RsaPkcs1Sha256 = 40, RsaPkcs1Sha384, RsaPkcs1Sha512,
}
```

## TrustStore

The authorities whose signatures are believed.

```csharp
class TrustStore
{
    /// Trusts nobody until certificates are added.
    TrustStore();
    int Count { get; }
    mut void Add(Certificate root);
    /// Adds every certificate of a PEM text that can be read and returns how many.
    mut int AddPem(string pem);
    /// The authorities that the operating system trusts. `SSL_CERT_FILE` replaces them with those of a PEM file.
    static TrustStore System() fails IoError needs FileSystem, Environment;
}
```
