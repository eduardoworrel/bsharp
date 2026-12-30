# HTTP

`System.Net.Http` has a client, a server and a router for HTTP/1.1.

## Client

`Http` is a service, so a function that calls an API says so and a test can answer for it.

```csharp
using System.Net.Http;

static string Title(string url) needs Http fails IoError, HttpStatusError
{
    var page = Http.Get(url)?.EnsureSuccess()?;
    return page.ReadText()?;
}

provide (new HttpClient()) { Console.WriteLine(Title("http://example.com")?); }
```

- `Send` returns when the headers arrive; the body comes while it is read. Any status is a normal answer until `EnsureSuccess`.
- One client serves every task and keeps connections open for reuse. `HttpClientOptions` has the time limits, redirects and header size. To limit a whole exchange use `Task.WithTimeout`.
- `Authorization` and `Cookie` headers do not follow a redirect to another server.
- `https` addresses need a certificate that the operating system trusts. `HttpClientOptions.Tls` changes that, for a private authority for example.
- `new HttpClient(network)` uses another network, such as `MemoryNetwork.Share()`.

## Server

```csharp
var app = new HttpRouter();
app.Get("/users/{id}", r => HttpResponse.Text($"user {r.Route("id")}"));
app.Post("/upload", r => { var data = r.Body.ReadToEnd(1000000) ?? new byte[0]; return HttpResponse.NoContent(); });

provide (new HostNetwork(), new HostClock())
{
    var server = HttpServer.Listen(8080)?;
    server.Run(r => app.Handle(move r));
}
```

- Each connection has its own task, so a function may wait without holding the others. `MaxConnections` limits them.
- A function owns its request. It can send the body back or pass it on without a copy.
- The router borrows its functions, so they can use the services and variables around them, as long as tasks can share those.
- `server.Stop()` lets the requests being answered finish.
- For HTTPS, set `HttpServerOptions.Tls = new TlsServerOptions(TlsIdentity.FromPem(certificates, key)?)`.
- `HttpResponse.Json(value)` and `request.ReadJson<T>()` use types with `@derive(Json)`. See [json.md](json.md).
- A body from `HttpBody.From(stream)` or a `BodySource` goes out in chunks while it is produced. `Flush` sends what there is.
- Requests that two servers could read differently (repeated `Host` or `Content-Length`, `Content-Length` with `Transfer-Encoding`, folded lines) get an error and lose the connection.

## Tests

`LoopbackHttp` gives the requests to a function, without a network:

```csharp
provide (new LoopbackHttp(r => app.Handle(move r)))
{
    Assert.Equal("user 7", Http.Get("http://api/users/7")?.ReadText()?);
}
```

With `MemoryNetwork` the real client and server talk inside one test, in virtual time.
