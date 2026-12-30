# System.Net.Http

## ApiError

Failure of a method of an API: the status and a message for whoever called it. In a client, `Status` 0 means that
there was no answer, or that it could not be understood.

```csharp
class ApiError
{
    readonly int Status;
    readonly string Message;
    ApiError(int status, string message);
    static ApiError BadRequest(string message);
    static ApiError Unauthorized(string message);
    static ApiError Forbidden(string message);
    static ApiError NotFound(string message);
    static ApiError Conflict(string message);
    string ToString();
}
```

## BodyAttribute

The parameter that is the body, where its type does not say it already.

```csharp
class BodyAttribute : Attribute { }
```

## BodySource

Content produced while it is sent, for bodies that are long or never end.

```csharp
abstract class BodySource
{
    /// Writes everything. `Flush` sends what was written so far. Sending fails when the other side goes away.
    abstract mut void WriteTo(mut HttpOutput to) fails IoError;
}
```

## Cookie

A cookie that a server gives to a client.

```csharp
class Cookie
{
    readonly string Name;
    readonly string Value;
    string Path;
    /// Empty limits it to the host that sent it.
    string Domain;
    /// null ends it with the browser session; zero deletes it.
    TimeSpan? MaxAge;
    bool Secure;
    /// Hidden from scripts, unless changed.
    bool HttpOnly;
    SameSite SameSite;
    /// The value may not have spaces, quotes, commas, semicolons or anything outside ASCII: encode it before, with `Url.Encode` for example.
    Cookie(string name, string value);
    string ToString();
}
```

## DeleteAttribute

```csharp
class DeleteAttribute : Attribute
{
    DeleteAttribute(string path);
    int Status { get; set; }
}
```

## FallibleHandler<E>

```csharp
delegate HttpResponse FallibleHandler<E>(move HttpRequest request) fails E;
```

## FormData

`a=1&b=two+words`: the format of queries and of simple HTML forms.

```csharp
static class FormData
{
    static List<(string Name, string Value)> Read(string text);
    static string Write(List<(string Name, string Value)> values);
}
```

## GetAttribute

Path of a method of an API, with `{name}` for the parameters in it. `Status` is the one of a good answer.

```csharp
class GetAttribute : Attribute
{
    GetAttribute(string path);
    int Status { get; set; }
}
```

## HeaderAttribute

A parameter that travels in a header.

```csharp
class HeaderAttribute : Attribute
{
    HeaderAttribute(string name);
}
```

## Http

Sending HTTP requests as a service. `HttpClient` uses the network; `LoopbackHttp` gives them to a function,
so that code that calls an API can be tested against it without a network.

```csharp
shareable service Http
{
        /// Sends a request and waits for the headers of the answer. The body arrives while it is read. Any status is
    /// a normal answer; `EnsureSuccess` turns the others into errors.
    HttpResponse Send(move HttpRequest request) fails IoError;
    
    HttpResponse Get(string url) fails IoError;
        HttpResponse Delete(string url) fails IoError;
        HttpResponse Post(string url, string type, move HttpBody body) fails IoError;
        HttpResponse Put(string url, string type, move HttpBody body) fails IoError;
        HttpResponse Send(string method, string url, string type, move HttpBody body) fails IoError;
}
```

## HttpApi

An HTTP API written as a service with `@derive(HttpApi)`. `HttpApiServer` answers requests with an implementation of
it, and `HttpApi.Connect` gives a client with the same methods. Its methods fail with `ApiError` or do not fail.

```csharp
static class HttpApi
{
    /// The API at an address, with the options and the network of this client.
    static S Connect<[Derives(typeof(HttpApi))] S>(string address, move HttpClient http);
    /// The API over any `Http`, such as `LoopbackHttp` in a test. That may borrow what is around it, so the service needs `[HoldsBorrows]`.
    static S Connect<[Derives(typeof(HttpApi)), HoldsBorrows] S>(string address, move Http http);
    /// The same, over the network.
    static S Connect<[Derives(typeof(HttpApi))] S>(string address);
}
```

## HttpApiServer<S>

Answers the requests of the API `S`.

```csharp
class HttpApiServer<[Derives(typeof(HttpApi))] S>
{
    /// `maxBody` is the largest body in bytes. A mistake in the declaration, such as two methods with the same path, ends the program.
    HttpApiServer(int maxBody = 16777216);
    /// Whether the request is for this API.
    bool Takes(HttpRequest request);
    HttpResponse Handle(S service, move HttpRequest request);
}
```

## HttpBody

Content of a request or response. It is read once, as a stream; content in memory can also be sent again.

```csharp
class HttpBody : Stream
{
    /// No content.
    HttpBody();
    static HttpBody Of(string text);
    static HttpBody Of(move byte[] data);
    /// Content from a file or another connection. Without a length it goes out in chunks.
    static HttpBody From(move Stream stream, long? length = null);
    static HttpBody From(move BodySource source);
    /// How many bytes it has, when that is known before reading.
    long? Length { get; }
    bool IsEmpty { get; }
    mut int Read(mut byte[] buffer, int offset, int count) fails IoError;
    mut void Write(byte[] data, int offset, int count) fails IoError;
}
```

## HttpClient

HTTP/1.1 over the network, reusing connections. One client serves any number of tasks.

```csharp
layer HttpClient : Http
{
    HttpClient() : this(new HostNetwork(), new HttpClientOptions());
    HttpClient(move HttpClientOptions options) : this(new HostNetwork(), move options);
    HttpClient(move Network network) : this(move network, new HttpClientOptions());
    HttpClient(move Network network, move HttpClientOptions options);
    /// Connections waiting for another request.
    int IdleConnections { get; }
    HttpResponse Send(move HttpRequest request) fails IoError;
}
```

## HttpClientOptions

```csharp
class HttpClientOptions
{
    TimeSpan? ConnectTimeout;
    /// Longest wait for the headers of the answer, and for each piece of its body. To limit a whole exchange use `Task.WithTimeout`.
    TimeSpan? ReadTimeout;
    TimeSpan? WriteTimeout;
    /// Zero returns redirects as they are.
    int MaxRedirects;
    /// Connections kept open for each server, and for how long.
    int IdlePerServer;
    TimeSpan IdleTimeout;
    int MaxHeaderBytes;
    /// Sent when the request does not say another; empty sends none.
    string UserAgent;
    /// How servers of `https` addresses are checked. Without it, they need a certificate that the operating system trusts.
    TlsClientOptions? Tls;
    HttpClientOptions();
}
```

## HttpHandler

Answers a request; it owns the request, so it can send its body back or pass it on.

```csharp
delegate HttpResponse HttpHandler(move HttpRequest request);
```

## HttpHeader

One line of a header block.

```csharp
class HttpHeader
{
    readonly string Name;
    readonly string Value;
}
```

## HttpHeaders

Headers of a request or response, in order. Names are the same in any case, and a name may appear more than once.

```csharp
class HttpHeaders : ICloneable<HttpHeaders>
{
    HttpHeaders();
    int Count { get; }
    ref HttpHeader this[int index] { get; }
    /// Adds a line, also when the name is there already. Line breaks in the value become spaces, so a value from
    /// outside cannot add headers. A name with characters that HTTP does not allow ends the program.
    mut void Add(string name, string value);
    /// Leaves one line with this name.
    mut void Set(string name, string value);
    mut bool Remove(string name);
    /// First value with this name.
    view string? Get(string name);
    List<view string> GetAll(string name);
    bool Contains(string name);
    /// Whether a header that holds a list, such as `Connection`, has this item.
    bool HasItem(string name, string item);
    HttpHeaders Clone();
    string ToString();
}
```

## HttpOutput

Where a body is written. Gathers small pieces; `Flush` sends them.

```csharp
class HttpOutput : Stream
{
    mut void Write(byte[] data, int offset, int count) fails IoError;
    mut void Flush() fails IoError;
    mut int Read(mut byte[] buffer, int offset, int count) fails IoError;
}
```

## HttpRequest

```csharp
class HttpRequest
{
    /// `GET`, `POST`…, in upper case.
    string Method;
    Url Url;
    HttpHeaders Headers;
    HttpBody Body;
    /// On a server, who sent it.
    EndPoint? Remote;
    HttpRequest(string method, move Url url);
    static HttpRequest Create(string method, string url) fails IoError;
    /// Value of a `{name}` in the route that matched, or empty when the route has no such part.
    view string Route(string name);
    string? GetQuery(string name);
    string? GetCookie(string name);
    mut void SetContent(string type, move HttpBody body);
    /// A request whose body is a value as JSON.
    static HttpRequest Json<[Derives(typeof(System.Text.Json))] T>(string method, string url, T value) fails IoError;
    /// The body as a type. `limit` is its largest size in bytes.
    mut T ReadJson<[Derives(typeof(System.Text.Json))] T>(int limit = 16777216) fails IoError, JsonError;
    /// `Authorization: Basic`.
    mut void SetBasicAuth(string user, string password);
    mut void SetBearer(string token);
    /// Fields of a simple HTML form in the body.
    mut List<(string Name, string Value)> ReadForm(int limit = 1048576) fails IoError;
}
```

## HttpResponse

```csharp
class HttpResponse
{
    int Status;
    HttpHeaders Headers;
    HttpBody Body;
    /// On a client, the address that answered, after redirects.
    Url? Url;
    HttpResponse(int status);
    HttpResponse(int status, string type, move HttpBody body) : this(status);
    static HttpResponse Text(string text, int status = 200);
    static HttpResponse Json<[Derives(typeof(System.Text.Json))] T>(T value, int status = 200);
    static HttpResponse Html(string html, int status = 200);
    static HttpResponse Data(string type, move byte[] data);
    /// 204, for an operation with nothing to say.
    static HttpResponse NoContent();
    static HttpResponse NotFound();
    static HttpResponse Error(int status);
    static HttpResponse Redirect(string to, int status = 303);
    bool IsSuccess { get; }
    /// Goes on only with a 2xx status.
    move HttpResponse EnsureSuccess() fails HttpStatusError;
    mut string ReadText(int limit = int.MaxValue) fails IoError;
    /// The body as a type, whatever the status is. `limit` is its largest size in bytes.
    mut T ReadJson<[Derives(typeof(System.Text.Json))] T>(int limit = int.MaxValue) fails IoError, JsonError;
    mut void SetCookie(Cookie cookie);
}
```

## HttpRouter

Chooses a function by method and path. In a pattern, `{name}` takes one part of the path and a final `{*name}`
takes the rest; the function reads them with `request.Route("name")`. Fixed text wins over `{name}`, whatever the
order in which routes were added. The router keeps borrows of its functions, so they can use services and variables
of the block that made it.

```csharp
class HttpRouter
{
    HttpRouter();
    mut void Get(string pattern, [Concurrent] HttpHandler handler);
    mut void Post(string pattern, [Concurrent] HttpHandler handler);
    mut void Put(string pattern, [Concurrent] HttpHandler handler);
    mut void Patch(string pattern, [Concurrent] HttpHandler handler);
    mut void Delete(string pattern, [Concurrent] HttpHandler handler);
    /// Adds a route. A mistake in the pattern, or two routes for the same requests, ends the program.
    mut void Map(string method, string pattern, [Concurrent] HttpHandler handler);
    /// Answers a request: 404 when no pattern matches, 405 when only the method is wrong. `HEAD` uses the `GET` route
    /// and `OPTIONS` tells the methods, unless there are routes for them.
    HttpResponse Handle(move HttpRequest request);
}
```

## HttpServer

HTTP/1.1 server. `Run` answers requests with a function, each connection in its own task.

```csharp
class HttpServer
{
    HttpServer(move Listener listener) : this(move listener, new HttpServerOptions());
    HttpServer(move Listener listener, move HttpServerOptions options);
    /// Listens on every address of this machine; port 0 picks a free one.
    static HttpServer Listen(int port) needs Network fails IoError;
    static HttpServer Listen(EndPoint at) needs Network fails IoError;
    static HttpServer Listen(EndPoint at, move HttpServerOptions options) needs Network fails IoError;
    EndPoint Local { get; }
    /// Stops accepting. Requests being answered finish, and `Run` returns when they do.
    void Stop();
    /// Serves until `Stop` or until the task is cancelled. The function runs in several tasks at once.
    void Run([Concurrent] HttpHandler handler) needs Clock;
    /// Same, for a function that may fail. Its errors become an answer with status 500, without their text.
    void Run<E>([Concurrent] FallibleHandler<E> handler, [Concurrent] Action<E> onError) needs Clock;
}
```

## HttpServerOptions

```csharp
class HttpServerOptions
{
    /// Connections served at the same time; others wait to be accepted.
    int MaxConnections;
    int MaxHeaderBytes;
    /// Reading more than this of a body fails. Below zero there is no limit.
    long MaxBodyBytes;
    /// Longest time for a client to send the headers of a request.
    TimeSpan HeaderTimeout;
    /// Longest wait for a piece of a body to arrive or to be taken.
    TimeSpan BodyTimeout;
    /// How long a connection may wait for its next request.
    TimeSpan IdleTimeout;
    /// Serves HTTPS, with this certificate, instead of HTTP.
    TlsServerOptions? Tls;
    HttpServerOptions();
}
```

## HttpStatus

Reason phrases, for the status line.

```csharp
static class HttpStatus
{
    static string Describe(int status);
}
```

## HttpStatusError

A response whose status is not 2xx, from `EnsureSuccess`.

```csharp
class HttpStatusError
{
    readonly int Status;
    readonly string Url;
    /// Start of the body, for messages.
    readonly string Body;
    string ToString();
}
```

## LoopbackHttp

`Http` answered by a function of the same program, such as the routes of the API being tested.

```csharp
layer LoopbackHttp : Http
{
    LoopbackHttp([Concurrent] HttpHandler handler);
    HttpResponse Send(move HttpRequest request) fails IoError;
}
```

## PatchAttribute

```csharp
class PatchAttribute : Attribute
{
    PatchAttribute(string path);
    int Status { get; set; }
}
```

## PathPrefixAttribute

Start of every path of an API.

```csharp
class PathPrefixAttribute : Attribute
{
    PathPrefixAttribute(string path);
}
```

## PostAttribute

```csharp
class PostAttribute : Attribute
{
    PostAttribute(string path);
    int Status { get; set; }
}
```

## PutAttribute

```csharp
class PutAttribute : Attribute
{
    PutAttribute(string path);
    int Status { get; set; }
}
```

## SameSite

```csharp
enum SameSite { Default, Lax, Strict, None }
```

## Url

An absolute address such as `https://user@host:8443/a/b?x=1#top`. Kept in the form that goes on the wire:
scheme and host in lower case, other characters percent-encoded, no `.` or `..` segments.

```csharp
class Url : IEquatable<Url>, IHashable, ICloneable<Url>
{
    readonly string Scheme;
    /// `user` or `user:password`, still encoded; empty when absent. `ToString` leaves it out.
    readonly string UserInfo;
    /// A name or an address; IPv6 addresses have no brackets here.
    readonly string Host;
    /// The port in the text, or the usual one of the scheme.
    readonly int Port;
    /// Encoded, starting with `/`.
    readonly string Path;
    /// Encoded, without the `?`.
    readonly string Query;
    readonly string Fragment;
    static Url Parse(string text) fails FormatError;
    /// The usual port of a scheme, or 0.
    static int DefaultPort(string scheme);
    /// The address that a link found at this one points to.
    Url Resolve(string link) fails FormatError;
    /// What a request line carries: the path and the query.
    string Target();
    /// Host with brackets where needed, and the port when it is not the usual one.
    string Authority();
    /// Scheme, host and port: two URLs with the same origin belong to the same server.
    string Origin();
    /// The whole URL, without `UserInfo`, so that passwords do not end up in messages.
    string ToString();
    bool Equals(Url other);
    ulong Hash();
    Url Clone();
    /// Decoded parts of the path: `/a/b%2Fc` gives `a` and `b/c`; `/` gives none.
    List<string> Segments();
    /// The names and values of the query, decoded and in order.
    List<(string Name, string Value)> QueryValues();
    /// First value with this name in the query.
    string? GetQuery(string name);
    /// The same URL with one more value in its query.
    Url WithQuery(string name, string value);
    /// Encodes text to be one segment of a path or one value of a query.
    static string Encode(string text);
    /// Decodes `%41`. A `%` that is not followed by two digits stays; bytes that are not UTF-8 become U+FFFD.
    static string Decode(string text);
}
```
