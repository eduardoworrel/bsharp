# System.Net

## Connection

A TCP connection, or what stands for one. Closed when its last owner's scope ends.

```csharp
abstract class Connection : Stream
{
    abstract EndPoint Local { get; }
    abstract EndPoint Remote { get; }
    /// Longest wait of one read or one write; null waits forever. Passing it fails with `TimedOut`.
    TimeSpan? ReadTimeout;
    TimeSpan? WriteTimeout;
    /// Another handle to the same connection, so that one task can read while another writes.
    abstract Connection Share();
    /// Tells the other side that nothing more will come. Reading still works.
    abstract mut void CloseWrite() fails IoError;
    /// Small writes go out at once (the default) or are gathered.
    virtual mut void SetNoDelay(bool on) fails IoError;
    virtual mut void SetKeepAlive(bool on) fails IoError;
    /// Reads what is already here, without waiting: -1 when nothing is, 0 at the end.
    virtual mut int ReadNow(mut byte[] buffer, int offset, int count) fails IoError;
    /// Writes what fits without waiting and returns how many bytes that was.
    virtual mut int WriteNow(byte[] data, int offset, int count) fails IoError;
}
```

## Datagram

A message received by a `UdpSocket`.

```csharp
class Datagram
{
    readonly byte[] Data;
    readonly EndPoint From;
    Datagram(move byte[] data, EndPoint from);
}
```

## EndPoint

```csharp
readonly struct EndPoint : IEquatable<EndPoint>
{
    readonly IpAddress Address;
    readonly int Port;
    /// Port 0 asks the system for a free one when listening.
    EndPoint(IpAddress address, int port);
    static bool operator ==(EndPoint a, EndPoint b);
    static bool operator !=(EndPoint a, EndPoint b);
    bool Equals(EndPoint other);
    string ToString();
}
```

## HostNetwork

```csharp
layer HostNetwork : Network
{
    List<IpAddress> Resolve(string host) fails IoError;
    Connection Connect(EndPoint to, TimeSpan? timeout) fails IoError;
    Listener Listen(EndPoint at, int backlog) fails IoError;
    UdpSocket Bind(EndPoint at) fails IoError;
    Selector Select() fails IoError;
}
```

## IpAddress

An IPv4 or IPv6 address. Mirrors `bsio_addr`: the bytes in network order, in two words.

```csharp
readonly struct IpAddress : IEquatable<IpAddress>, IHashable
{
    static IpAddress V4(byte a, byte b, byte c, byte d);
    /// Eight groups of 16 bits.
    static IpAddress V6(ushort a, ushort b, ushort c, ushort d, ushort e, ushort f, ushort g, ushort h, uint scope = 0);
    /// 4 or 16 bytes in network order.
    static IpAddress? FromBytes(byte[] b, int offset, int count);
    byte[] ToBytes();
    /// This machine.
    static IpAddress Loopback { get; }
    static IpAddress LoopbackV6 { get; }
    /// Every address of this machine, for listening.
    static IpAddress Any { get; }
    static IpAddress AnyV6 { get; }
    bool IsV6 { get; }
    bool IsAny { get; }
    bool IsLoopback { get; }
    uint Scope { get; }
    static bool operator ==(IpAddress a, IpAddress b);
    static bool operator !=(IpAddress a, IpAddress b);
    bool Equals(IpAddress other);
    ulong Hash();
    /// IPv6 is written as RFC 5952 asks: lower case, and the longest run of zero groups as `::`.
    string ToString();
    static IpAddress Parse(string text) fails FormatError;
    /// Null when the text is not an address, as with a host name.
    static IpAddress? Read(string text);
}
```

## Listener

```csharp
abstract class Listener
{
    abstract EndPoint Local { get; }
    /// Waits for the next connection. Several tasks may accept from one listener.
    abstract Connection Accept(TimeSpan? timeout = null) fails IoError;
}
```

## MemoryNetwork

A network inside one test. Every address belongs to the same machine, so a listener on `Any` hears all of them.
Waits use the scheduler's clock, which is virtual in tests: a slow network costs no real time.

```csharp
layer MemoryNetwork : Network
{
    MemoryNetwork();
    /// Another handle to the same network, for a layer that keeps its own, such as `HttpClient`.
    MemoryNetwork Share();
    /// Gives a name to an address. A name can have several, tried in the order they were added.
    void AddHost(string name, IpAddress address);
    /// Time everything sent from now on takes to arrive.
    void SetLatency(TimeSpan time);
    /// The next `count` UDP messages get lost.
    void LoseDatagrams(int count);
    /// Connections to this address wait until their time runs out, as with a machine that is off.
    void Unplug(IpAddress address);
    List<IpAddress> Resolve(string host) fails IoError;
    Connection Connect(EndPoint to, TimeSpan? timeout) fails IoError;
    Listener Listen(EndPoint at, int backlog) fails IoError;
    UdpSocket Bind(EndPoint at) fails IoError;
    Selector Select() fails IoError;
}
```

## Network

The network as a service. `HostNetwork` is the real one; `MemoryNetwork` joins tasks of the same test.

```csharp
shareable service Network
{
        /// Addresses of a host name, in the order to try them.
    List<IpAddress> Resolve(string host) fails IoError;
        Connection Connect(EndPoint to, TimeSpan? timeout) fails IoError;
        Listener Listen(EndPoint at, int backlog) fails IoError;
        UdpSocket Bind(EndPoint at) fails IoError;
        /// Waits for many connections of this network at once.
    Selector Select() fails IoError;
    
    Listener Listen(EndPoint at) fails IoError;
    
    /// Connects to a name or an address in text. Every address of the name is tried until one answers.
    Connection Connect(string host, int port, TimeSpan? timeout = null) fails IoError;
}
```

## Ready

What can be done with a connection without waiting. At the end, or after a failure, `CanRead` is true and reading tells.

```csharp
readonly struct Ready
{
    /// The number given to `Selector.Add`.
    readonly long Key;
    readonly bool CanRead;
    readonly bool CanWrite;
    Ready(long key, bool canRead, bool canWrite);
}
```

## Selector

Waits for many connections at once, so that one task can serve them all with `ReadNow` and `WriteNow`.
A connection that is closed leaves by itself.

```csharp
abstract class Selector
{
    /// Starts telling when the connection has something to read. `key`, zero or more, says which one it is.
    abstract mut void Add(Connection connection, long key) fails IoError;
    /// Changes what to tell about: something to read, room to write, both or none.
    /// Ask for room only while something is waiting to go out, because there almost always is.
    abstract mut void Watch(Connection connection, long key, bool reads, bool writes) fails IoError;
    abstract mut void Remove(Connection connection) fails IoError;
    /// Waits until something can be done and puts it in `ready`, which is emptied first.
    /// `ready` is left empty when the time ran out or a `Waker` ended the wait.
    abstract mut void Wait(mut List<Ready> ready, TimeSpan? timeout = null) fails IoError;
    /// Lets other tasks end the wait.
    abstract Waker Waker();
}
```

## UdpSocket

```csharp
abstract class UdpSocket
{
    abstract EndPoint Local { get; }
    /// Sends one message. As UDP goes, it may never arrive.
    abstract void Send(byte[] data, EndPoint to) fails IoError;
    abstract Datagram Receive(TimeSpan? timeout = null) fails IoError;
    virtual void SetBroadcast(bool on) fails IoError;
}
```

## Waker

```csharp
abstract class Waker
{
    /// Ends the wait that is going on, or the next one. Several calls may end only one.
    abstract void Wake();
}
```
