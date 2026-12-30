# Cryptography and TLS

`System.Security.Cryptography` has few choices on purpose. Each task has one type that does it well, and the older or lower-level pieces are there for protocols that ask for them.

| To | Use |
|---|---|
| Store passwords | `Password` |
| Encrypt data with a key | `SealedBox` |
| Sign, and check who signed | `PrivateKey`, `PublicKey` |
| Agree on a key with someone | `PrivateKey.Agree`, then `Kdf.Hkdf` |
| Prove that data was not changed | `Hmac` |
| Identify data by its content | `Digest`, `IncrementalHash` |
| Compare secrets | `FixedTime` |
| Speak a protocol that dictates the pieces | `Aead`, `LegacyAes`, `Kdf` |

What makes keys, salts or nonces has `needs Random`. Programs provide `HostRandom`, the generator of the operating system. Tests can provide `SeededRandom` to get the same keys every time; never use it for real keys.

## Passwords

`Password.Hash` uses Argon2id with a new salt. The text it returns has everything needed to check it later, also after the settings change.

```csharp
using System.Security.Cryptography;

provide (new HostRandom())
{
    var stored = Password.Hash("correct horse");
    Console.WriteLine(Password.Verify("correct horse", stored));
    Console.WriteLine(Password.Verify("battery staple", stored));
    Console.WriteLine(Password.NeedsRehash(stored));
}
```

```output
true
false
false
```

## Encryption

`SealedBox` encrypts whole messages and notices any change to them. The extra data is not hidden, but the message only opens with the same one.

```csharp
using System.Security.Cryptography;
using System.Text;

provide (new HostRandom())
{
    var key = SealedBox.NewKey();
    var box = SealedBox.Seal(key, Utf8.GetBytes("under the mat"), Utf8.GetBytes("ada"))?;
    Console.WriteLine(Utf8.GetString(SealedBox.Open(key, box, Utf8.GetBytes("ada"))?));
    Console.WriteLine(SealedBox.Open(key, box, Utf8.GetBytes("bob")).IsOk);
    Console.WriteLine(key);
}
```

```output
under the mat
false
[secret]
```

A key is a `Secret`: ownership tells when nobody can use it any more, and at that point its bytes are erased. It never shows its contents as text, and `Reveal` is the only way to read them. `PrivateKey` works the same way.

## Signatures

```csharp
using System.Security.Cryptography;
using System.Text;

provide (new HostRandom())
{
    var key = PrivateKey.Generate(KeyAlgorithm.Ed25519);
    var signature = key.Sign(Utf8.GetBytes("pay 10"))?;
    Console.WriteLine(key.PublicKey.Verify(SignatureScheme.Ed25519, Utf8.GetBytes("pay 10"), signature));
    Console.WriteLine(key.PublicKey.Verify(SignatureScheme.Ed25519, Utf8.GetBytes("pay 99"), signature));
}
```

```output
true
false
```

`FromPem` and `ToPem` read and write the files that OpenSSL and other tools use.

## TLS

An `https` address is all a client needs: it accepts servers whose certificate leads to an authority that the operating system trusts. For a private authority, give its certificate to the client:

```csharp
using System.IO;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;

static HttpClient Inside(string authority) fails CryptoError
{
    var roots = new TrustStore();
    roots.Add(Certificate.FromPem(authority)?);
    return new HttpClient(new HttpClientOptions { Tls = new TlsClientOptions(move roots) });
}
```

A server takes its certificates and its key:

```csharp
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;

static void Serve(string certificates, string key) needs Network, Clock fails CryptoError, IoError
{
    var options = new HttpServerOptions { Tls = new TlsServerOptions(TlsIdentity.FromPem(certificates, key)?) };
    var server = HttpServer.Listen(new EndPoint(IpAddress.Any, 443), move options)?;
    server.Run(r => HttpResponse.Text("hello"));
}
```

- TLS 1.2 and 1.3 are accepted. `MinimumVersion` and `MaximumVersion` narrow that.
- `ClientCertificates.Require` with `ClientRoots` makes the server ask who the client is; the client answers with `Identities`.
- `TlsClient` and `TlsServer` put TLS over any `Connection`, for protocols other than HTTP. [PostgreSQL](../sql.md) uses them.
- `CertificateRequest` signs certificates for tests and private authorities, and writes the request that a public authority asks for.

[cryptography.bs](../../examples/cryptography.bs) and [https.bs](../../examples/https.bs) are whole programs. The second one makes an authority, serves a page over TLS in memory, and shows a client that refuses the server.

The reference has every type: [System.Security.Cryptography](../reference/System.Security.Cryptography.md) and [System.Net.Security](../reference/System.Net.Security.md).
