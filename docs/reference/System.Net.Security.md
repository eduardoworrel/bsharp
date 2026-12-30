# System.Net.Security

## ClientCertificates

```csharp
enum ClientCertificates { Ignore, Require }
```

## TlsClient

Puts TLS over connections to servers. Make one and share it.

```csharp
class TlsClient
{
    TlsClient(move TlsClientOptions options);
    /// Agrees on the encryption and checks that the server is `host`, a name or an address. Nothing is sent to a server that fails the check.
    TlsConnection Connect(move Connection inner, string host) fails IoError needs Clock, Random;
}
```

## TlsClientOptions

```csharp
class TlsClientOptions
{
    /// Protocols to offer (ALPN), the preferred one first, as in "h2" and "http/1.1".
    List<string> Protocols;
    /// Makes later connections to a server cheaper with what it gave in earlier ones of the same `TlsClient`. The server's certificate
    /// was checked in the first one, for the same name, and must still be within its dates.
    bool ResumeSessions;
    /// For servers that ask who the client is.
    List<TlsIdentity> Identities;
    TlsVersion MinimumVersion;
    TlsVersion MaximumVersion;
    /// Longest time for the first exchange; null waits forever.
    TimeSpan? HandshakeTimeout;
    /// Servers must have a certificate that leads to one of `roots`. `TrustStore.System()` gives those of the operating system.
    TlsClientOptions(move TrustStore roots);
    /// Encrypts without checking who the server is: anyone on the way can read and change everything. To accept one certificate that
    /// no authority signed, add it to a `TrustStore` instead.
    static TlsClientOptions DangerouslyTrustAnyServer();
}
```

## TlsConnection

An encrypted connection. Dropping its last handle says goodbye to the other side.

```csharp
class TlsConnection : Connection
{
    EndPoint Local { get; }
    EndPoint Remote { get; }
    Connection Share();
    /// 0 only after the other side said goodbye. If the connection just ends, someone may have cut it, and the read fails with `UnexpectedEnd`.
    mut int Read(mut byte[] buffer, int offset, int count) fails IoError;
    mut void Write(byte[] data, int offset, int count) fails IoError;
    mut void CloseWrite() fails IoError;
    mut void SetNoDelay(bool on) fails IoError;
    mut void SetKeepAlive(bool on) fails IoError;
    /// The protocol both sides agreed on (ALPN); empty if none.
    string Protocol();
    string CipherSuite();
    TlsVersion Version { get; }
    /// Whether this connection goes on from the keys of an earlier one instead of checking the certificate again.
    bool IsResumed { get; }
    /// What the other side sent, its own certificate first. Empty on servers that do not ask for one.
    List<Certificate> PeerCertificates();
}
```

## TlsIdentity

A private key with the certificates that vouch for it, the owner's first and then those of the authorities below the root.

```csharp
class TlsIdentity
{
    /// Fails if the key is not the one of the first certificate, or is Ed25519 or X25519, which TLS does not support here.
    static TlsIdentity Create(List<Certificate> certificates, PrivateKey key) fails CryptoError;
    static TlsIdentity FromPem(string certificates, string key, string password = "") fails CryptoError;
}
```

## TlsServer

Puts TLS over connections that a listener accepted. Make one and share it.

```csharp
class TlsServer
{
    TlsServer(move TlsServerOptions options);
    /// Waits for the client's side of the exchange, so call it in the task that serves the connection, not in the one that accepts others.
    TlsConnection Accept(move Connection inner) fails IoError needs Clock, Random;
}
```

## TlsServerOptions

```csharp
class TlsServerOptions
{
    /// The first one whose certificate has the name that the client asks for is used, or else the first of all.
    List<TlsIdentity> Identities;
    /// Protocols accepted (ALPN), the preferred one first. A client that offers only others is refused.
    List<string> Protocols;
    ClientCertificates ClientCertificates;
    /// Lets clients resume a session for up to a day, also when they come back in another connection. Servers that require certificates
    /// of clients never do, so that each connection is checked.
    bool ResumeSessions;
    /// The authorities that sign the certificates of clients.
    TrustStore ClientRoots;
    TlsVersion MinimumVersion;
    TlsVersion MaximumVersion;
    /// Longest time for the first exchange; null waits forever.
    TimeSpan? HandshakeTimeout;
    TlsServerOptions(move TlsIdentity identity);
}
```

## TlsVersion

```csharp
enum TlsVersion { Tls12 = 12, Tls13 = 13 }
```
