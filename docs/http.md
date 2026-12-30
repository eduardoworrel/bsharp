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
- `https` addresses need a certificate that the operating system trusts. `HttpClientOptions.Tls` changes that, for a private authority for example. See [TLS](guide/security.md#tls).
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

## An API as a service

One declaration gives the server its routes and the client its methods:

```csharp
@derive(HttpApi)
[PathPrefix("/api")]
shareable service Users
{
    [Get("/users/{id}")] User Find(long id) fails ApiError;
    [Get("/users")] List<User> Search(string? name, int limit = 10) fails ApiError;
    [Post("/users", Status = 201)] User Add(NewUser user, [Header("X-Key")] string? key) fails ApiError;
}

layer LiveUsers : Users { … }

// Server
var users = new LiveUsers();
var api = new HttpApiServer<Users>();
server.Run(r => api.Handle(users, move r));

// Client
Users remote = HttpApi.Connect<Users>("https://example.com");
var ada = remote.Find(1)?;
```

- A parameter named in the path comes from there. In `POST`, `PUT` and `PATCH` the one that is a record, list or map is the JSON body, and `[Body]` chooses another. The rest are in the query, where a list repeats its name.
- Methods fail with `ApiError` or do not fail. Its status and message travel as `{"error": "..."}`. An argument that is missing or wrong is a 400 that names it.
- In the client, `Status` 0 means that the server did not answer or said something else. A failure in a method declared without `fails` ends the program, so declare it on the ones that go over a network.
- A mistake in the declaration, such as two bodies or the same path twice, ends the program when the server or client is made.
- To have other routes beside an API, ask `api.Takes(request)`.
- `HttpApi.Connect<Users>(address, client)` uses an `HttpClient` with your options. Code that needs `Users` can be tested with any layer of it.
- To test the client and the server together without a network, mark the service `[HoldsBorrows]` and connect with `new LoopbackHttp(r => api.Handle(users, move r))`.

[examples/http_api.bs](../examples/http_api.bs) is a whole program with such an API.

## Tests

`LoopbackHttp` gives the requests to a function, without a network:

```csharp
provide (new LoopbackHttp(r => app.Handle(move r)))
{
    Assert.Equal("user 7", Http.Get("http://api/users/7")?.ReadText()?);
}
```

With `MemoryNetwork` the real client and server talk inside one test, in virtual time.
