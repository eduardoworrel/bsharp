# Dotnet

## DotnetEnumerator<T>

`foreach` over a .NET sequence. An exception while advancing ends the program.

```csharp
struct DotnetEnumerator<T>
{
    DotnetEnumerator(DotnetHandle handle);
    T Current { get; }
    mut bool MoveNext();
}
```

## DotnetException

An exception thrown by .NET, as a B# error.

```csharp
class DotnetException : DotnetObject
{
    DotnetException(DotnetHandle handle) : base(handle);
    string Message();
    /// Full name of the exception's type, such as `System.IO.FileNotFoundException`.
    string TypeName();
    /// The full report, with the .NET stack.
    string Details();
    string ToString();
}
```

## DotnetHandle

Ownership of one reference to a .NET object, as the generated constructors receive it.

```csharp
readonly struct DotnetHandle
{
    readonly long Value;
    DotnetHandle(long value);
}
```

## DotnetHost

The .NET runtime inside this process. Callbacks handed to .NET stop working when the last host is dropped.

```csharp
layer DotnetHost : DotnetRuntime
{
    /// Finds and starts the installed .NET runtime. Starting it again is cheap.
    static DotnetHost Start() fails DotnetStartError;
    string Version();
}
```

## DotnetObject

A .NET object. Dropping it releases this reference; the .NET collector frees the object when no reference is left.

```csharp
class DotnetObject
{
    readonly long DotnetReference;
    DotnetObject(DotnetHandle handle);
    virtual void DescribeDotnetType(void* sink);
    string ToString();
    /// The result of the object's own `Equals`.
    bool ValueEquals(DotnetObject? other);
    bool SameObject(DotnetObject? other);
    /// The object as T: another .NET type, a number, `bool`, `char`, `string`, an array or a .NET enum.
    T To<T>() fails DotnetException;
    bool Is<T>();
    /// Any value .NET understands, as a .NET object.
    static DotnetObject From<T>(T value) needs DotnetRuntime;
    static implicit operator DotnetObject(string value);
    static implicit operator DotnetObject(int value);
    static implicit operator DotnetObject(long value);
    static implicit operator DotnetObject(double value);
    static implicit operator DotnetObject(bool value);
    static long Reference(DotnetObject? value);
}
```

## DotnetRuntime

Capability to use .NET: static members and constructors of .NET types need it.

```csharp
shareable service DotnetRuntime
{
    string Version();
}
```

## DotnetStartError

```csharp
class DotnetStartError
{
    readonly string Message;
    DotnetStartError(move string message);
    string ToString();
}
```
