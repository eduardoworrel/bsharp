# System

## Action

```csharp
delegate void Action();
```

## Action<T1, T2, T3>

```csharp
delegate void Action<T1, T2, T3>(T1 a, T2 b, T3 c);
```

## Action<T1, T2>

```csharp
delegate void Action<T1, T2>(T1 a, T2 b);
```

## Action<T>

```csharp
delegate void Action<T>(T a);
```

## ArgAttribute

How a member is written on the command line. Without it, `DryRun` is `--dry-run`.

```csharp
class ArgAttribute : Attribute
{
    ArgAttribute();
    ArgAttribute(string name);
    /// One letter: `Short = "v"` is `-v`.
    string? Short { get; set; }
    /// Taken by its place and not by a name.
    bool Position { get; set; }
    /// Text for `--help`. The `///` comment of the member serves too.
    string? Help { get; set; }
    /// Word that stands for the value in `--help`.
    string? Value { get; set; }
}
```

## Args

Command line to any type with `@derive(Args)`: `bool` members are flags, lists repeat, an enum with payload is a set of commands.

```csharp
static class Args
{
    static T Parse<[Derives(typeof(Args))] T>(string program, string[] args) fails ArgsError;
    static T Parse<[Derives(typeof(Args))] T>(string program, List<string> args) fails ArgsError;
    static string Help<[Derives(typeof(Args))] T>(string program);
}
```

## ArgsError

Why the command line was not accepted, or the help that was asked for.

```csharp
class ArgsError
{
    readonly string Message;
    /// The person asked for help: `Message` is the answer and not a mistake.
    readonly bool IsHelp;
    ArgsError(move string message, bool isHelp = false);
    string ToString();
}
```

## ArgsReader

Sorts the words by member first, then hands them out as values.

```csharp
struct ArgsReader : IShapeReader<ArgsError>
{
    ArgsReader(view string program, view List<string> words);
    ArgsError Missing(Shape shape, int member);
    ArgsError Invalid(Shape shape, string message);
    mut void BeginRecord(Shape shape) fails ArgsError;
    mut int NextMember(Shape shape) fails ArgsError;
    mut int BeginCase(Shape sum) fails ArgsError;
    /// A command takes the rest of the line, so nothing follows it in the outer record.
    mut void EndCase(Shape sum, int index) fails ArgsError;
    /// Absent members never get here, so what is here is a value.
    mut bool ReadNull() fails ArgsError;
    mut bool ReadBool() fails ArgsError;
    mut long ReadInt(long min, long max) fails ArgsError;
    mut ulong ReadUInt(ulong max) fails ArgsError;
    mut double ReadFloat() fails ArgsError;
    mut char ReadChar() fails ArgsError;
    mut string ReadText() fails ArgsError;
    mut int ReadChoice(Shape shape) fails ArgsError;
    mut void BeginSequence() fails ArgsError;
    mut bool NextItem() fails ArgsError;
    mut void BeginMap() fails ArgsError;
    mut bool NextEntry() fails ArgsError;
}
```

## Array

```csharp
abstract class Array
{
    int Length { get; }
}
```

## Assert

Checks for `test` blocks. A failed check ends the test with a message.

```csharp
static class Assert
{
    static void True(bool condition);
    static void False(bool condition);
    static void Equal<T>(T expected, T actual);
    static void NotEqual<T>(T unexpected, T actual);
    static void Fail(string message);
}
```

## Attribute

```csharp
abstract class Attribute { }
```

## AttributeTargets

```csharp
enum AttributeTargets { All = 32767 }
```

## AttributeUsageAttribute

```csharp
class AttributeUsageAttribute : Attribute
{
    AttributeUsageAttribute(AttributeTargets validOn);
    bool AllowMultiple { get; set; }
    bool Inherited { get; set; }
}
```

## Bencher

Counts and times the iterations of a benchmark. What comes before the first `Step` is not measured.

    [Benchmark] static void Sum(mut Bencher b) { var xs = Make(); while (b.Step()) Bencher.Keep(Sum(xs)); }

```csharp
class Bencher
{
    /// Used by the program that `bsharp benchmark` writes.
    Bencher(int index);
    /// True when `bsharp benchmark` asked for this benchmark.
    static bool Chosen(int index);
    /// True while there are iterations to run.
    mut bool Step();
    /// Prepares the next round, or returns false at the end. The first rounds find how many iterations fill a sample.
    mut bool Round();
    /// Makes the compiler believe the value is used, so that the work to compute it is not removed.
    static void Keep<T>(T value);
}
```

## BenchmarkAttribute

A function that `bsharp benchmark` measures: `[Benchmark] static void Name(mut Bencher b)`.

```csharp
class BenchmarkAttribute : Attribute { }
```

## Boolean

```csharp
struct Boolean : IEquatable<bool>, IHashable, IComparable<bool>
{
    string ToString();
    bool Equals(bool other);
    ulong Hash();
    int CompareTo(bool other);
}
```

## Byte

```csharp
struct Byte : IEquatable<byte>, IHashable, IComparable<byte>, INumber<byte>
{
    const byte MaxValue = 255;
    const byte MinValue = 0;
    string ToString();
    bool Equals(byte other);
    ulong Hash();
    int CompareTo(byte other);
    byte Plus(byte other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static byte Parse(string text) fails FormatError;
}
```

## Bytes

Block operations on byte arrays.

```csharp
static class Bytes
{
    static void Copy(byte[] from, int fromIndex, mut byte[] to, int toIndex, int count);
    /// Moves bytes inside one array; the ranges may overlap.
    static void Move(mut byte[] data, int from, int to, int count);
    static void Fill(mut byte[] data, int start, int count, byte value);
    static bool Equal(byte[] a, byte[] b);
    static byte[] Slice(byte[] data, int start, int count);
    static byte[] Clone(byte[] data);
    static byte[] Concat(byte[] a, byte[] b);
}
```

## Char

32-bit Unicode scalar (16 bits in C#).

```csharp
struct Char : IEquatable<char>, IHashable, IComparable<char>
{
    string ToString();
    bool Equals(char other);
    ulong Hash();
    int CompareTo(char other);
    /// 0 to 9 only, the digits number parsing accepts. `IsNumber` covers every script.
    static bool IsDigit(char c);
    static bool IsNumber(char c);
    static bool IsLetter(char c);
    static bool IsLetterOrDigit(char c);
    static bool IsUpper(char c);
    static bool IsLower(char c);
    static bool IsPunctuation(char c);
    static bool IsSymbol(char c);
    static bool IsControl(char c);
    static bool IsWhiteSpace(char c);
    /// One character to one character: `ß` has no single upper case and stays as it is.
    static char ToUpper(char c);
    static char ToLower(char c);
}
```

## CharEnumerator

```csharp
struct CharEnumerator
{
    CharEnumerator(view string text);
    char Current { get; }
    mut bool MoveNext();
}
```

## Clock

Time as a service: a test provides a `ManualClock` and decides what time it is.

```csharp
shareable service Clock
{
    DateTime Now();
    /// Time since an arbitrary start; never goes back. Use it to measure.
    TimeSpan Monotonic();
    void Sleep(TimeSpan time);
    /// How far local time is from UTC at a given moment.
    TimeSpan UtcOffset(DateTime at);
}
```

## Console

```csharp
static class Console
{
    static void Write(string text);
    static void Write<T>(T value);
    static void WriteLine<T>(T value);
    static void WriteLine();
    static void WriteLine(string text);
    /// The next line of the input without its end, or null after the last one.
    static string? ReadLine();
    /// The input as bytes. `ReadLine` reads ahead, so a program uses one or the other.
    static Stream OpenStandardInput();
    static Stream OpenStandardOutput();
    static Stream OpenStandardError();
}
```

## DateTime

A moment in UTC, from year 1 to year 9999, with nanoseconds. For the current one, use the `Clock` service.

```csharp
readonly struct DateTime : IEquatable<DateTime>, IComparable<DateTime>, IHashable, IShaped<DateTime>
{
    /// Ends the program if the date does not exist; use `Create` for values that come from outside.
    DateTime(int year, int month, int day, int hour = 0, int minute = 0, int second = 0);
    static DateTime? Create(int year, int month, int day, int hour = 0, int minute = 0, int second = 0);
    static DateTime UnixEpoch { get; }
    static DateTime FromUnixTimeSeconds(long seconds);
    static DateTime FromUnixTimeMilliseconds(long ms);
    static DateTime FromUnixTime(long seconds, int nanoseconds);
    long ToUnixTimeSeconds();
    long ToUnixTimeMilliseconds();
    int Year { get; }
    int Month { get; }
    int Day { get; }
    int Hour { get; }
    int Minute { get; }
    int Second { get; }
    int Millisecond { get; }
    int Nanosecond { get; }
    DayOfWeek DayOfWeek { get; }
    int DayOfYear { get; }
    DateTime Date { get; }
    TimeSpan TimeOfDay { get; }
    DateTime AddSeconds(long n);
    DateTime AddMinutes(long n);
    DateTime AddHours(long n);
    DateTime AddDays(long n);
    /// Same day in another month, or that month's last day when it is shorter.
    DateTime AddMonths(int n);
    DateTime AddYears(int n);
    static DateTime operator +(DateTime a, TimeSpan b);
    static DateTime operator -(DateTime a, TimeSpan b);
    /// Ends the program if the dates are more than 292 years apart.
    static TimeSpan operator -(DateTime a, DateTime b);
    static bool operator ==(DateTime a, DateTime b);
    static bool operator !=(DateTime a, DateTime b);
    static bool operator <(DateTime a, DateTime b);
    static bool operator >(DateTime a, DateTime b);
    static bool operator <=(DateTime a, DateTime b);
    static bool operator >=(DateTime a, DateTime b);
    bool Equals(DateTime other);
    int CompareTo(DateTime other);
    ulong Hash();
    static bool IsLeapYear(int year);
    static int DaysInMonth(int year, int month);
    /// ISO 8601: `2026-12-30T16:12:47Z`, with a fraction only when there is one.
    string ToString();
    /// The date format of HTTP headers: `Wed, 30 Dec 2026 16:12:47 GMT`.
    string ToHttpDate();
    /// Reads ISO 8601: a date, optionally with a time, a fraction and `Z` or an offset. Without an offset the time is UTC.
    static DateTime Parse(string text) fails FormatError;
}
```

## DayOfWeek

```csharp
enum DayOfWeek { Sunday, Monday, Tuesday, Wednesday, Thursday, Friday, Saturday }
```

## Double

```csharp
struct Double : IEquatable<double>, IComparable<double>, INumber<double>
{
    const double MaxValue = 1.7976931348623157E+308;
    const double MinValue = -1.7976931348623157E+308;
    const double NaN = (double)0.0 / (double)0.0;
    const double PositiveInfinity = (double)1.0 / (double)0.0;
    const double NegativeInfinity = (double)-1.0 / (double)0.0;
    string ToString();
    bool Equals(double other);
    int CompareTo(double other);
    double Plus(double other);
    double ToDouble();
    static bool IsNaN(double v);
    static double Parse(string text) fails FormatError;
}
```

## Environment

What the program sees of the process and machine it runs in.

```csharp
shareable service Environment
{
    /// Value of a variable, or null.
    string? GetVariable(string name);
    List<string> VariableNames();
    /// Arguments after the program's name.
    List<string> Arguments();
        /// Where this program is on the disk.
    string ExecutablePath() fails IoError;
        string CurrentDirectory() fails IoError;
        string HomeDirectory() fails IoError;
    string TempDirectory();
        string UserName() fails IoError;
        string MachineName() fails IoError;
    Platform Platform();
    int ProcessorCount();
    long ProcessId();
    /// Certificate authorities that the system keeps outside of files, in DER: the keychain of macOS and the store of Windows.
    List<byte[]> SystemCertificates();
    string GetVariable(string name, string fallback);
}
```

## FlagsAttribute

```csharp
class FlagsAttribute : Attribute { }
```

## FormatError

```csharp
class FormatError
{
    readonly string Text;
    readonly string Expected;
    FormatError(move string text, move string expected);
    string ToString();
}
```

## Func<R>

```csharp
delegate R Func<R>();
```

## Func<T, R>

```csharp
delegate R Func<T, R>(T a);
```

## Func<T1, T2, R>

```csharp
delegate R Func<T1, T2, R>(T1 a, T2 b);
```

## Func<T1, T2, T3, R>

```csharp
delegate R Func<T1, T2, T3, R>(T1 a, T2 b, T3 c);
```

## HostClock

```csharp
layer HostClock : Clock
{
    DateTime Now();
    TimeSpan Monotonic();
    void Sleep(TimeSpan time);
    TimeSpan UtcOffset(DateTime at);
}
```

## HostEnvironment

```csharp
layer HostEnvironment : Environment
{
    string? GetVariable(string name);
    List<string> VariableNames();
    List<string> Arguments();
    string ExecutablePath() fails IoError;
    string CurrentDirectory() fails IoError;
    string HomeDirectory() fails IoError;
    string TempDirectory();
    string UserName() fails IoError;
    string MachineName() fails IoError;
    Platform Platform();
    int ProcessorCount();
    long ProcessId();
    List<byte[]> SystemCertificates();
}
```

## HostRandom

```csharp
layer HostRandom : Random
{
    ulong NextUInt64();
    void Fill(mut byte[] buffer);
}
```

## ICloneable<T>

Explicit duplication of an owner: B# has no hidden copies.

```csharp
interface ICloneable<T>
{
    T Clone();
}
```

## IComparable<T>

```csharp
interface IComparable<T>
{
    int CompareTo(T other);
}
```

## IDisposable

```csharp
interface IDisposable
{
    mut void Dispose();
}
```

## IEquatable<T>

```csharp
interface IEquatable<T>
{
    bool Equals(T other);
}
```

## IHashable

```csharp
interface IHashable
{
    ulong Hash();
}
```

## INumber<T>

What generic sums and averages need. Any value type can implement it.

```csharp
interface INumber<T>
{
    T Plus(T other);
    double ToDouble();
}
```

## IShapeReader<E>

Supplies the parts of a value. Every method may fail with the reader's own error.

```csharp
interface IShapeReader<E>
{
    /// What comes next, without taking it, where the source says it: `Optional` for an absent value. null when only the
    /// expected type can tell.
    mut ShapeKind? Peek();
    /// True when the next value is absent, which also takes it.
    mut bool ReadNull() fails E;
    mut bool ReadBool() fails E;
    mut long ReadInt(long min, long max) fails E;
    mut ulong ReadUInt(ulong max) fails E;
    mut double ReadFloat() fails E;
    mut char ReadChar() fails E;
    mut string ReadText() fails E;
    /// Position of the value among the names of a plain enum.
    mut int ReadChoice(Shape shape) fails E;
    mut void BeginSequence() fails E;
    /// False after the last item.
    mut bool NextItem() fails E;
    mut void BeginMap() fails E;
    /// False after the last entry; otherwise the key and then the value follow.
    mut bool NextEntry() fails E;
    mut void BeginRecord(Shape shape) fails E;
    /// Position of the next member present, in any order, or -1 at the end.
    mut int NextMember(Shape shape) fails E;
    /// Position of the case; its record follows.
    mut int BeginCase(Shape sum) fails E;
    mut void EndCase(Shape sum, int index) fails E;
    /// Error for a required member that never came.
    mut E Missing(Shape shape, int member);
    /// Error for a value that was read but is not acceptable.
    mut E Invalid(Shape shape, string message);
}
```

## IShapeWriter

Receives the parts of a value in order.

```csharp
interface IShapeWriter
{
    mut void Null();
    mut void Bool(bool value);
    mut void Int(long value);
    mut void UInt(ulong value);
    mut void Float(double value);
    mut void Char(char value);
    mut void Text(string value);
    /// Value of a plain enum. `index` is -1 when no name has the value.
    mut void Choice(Shape shape, int index, long value);
    mut void BeginSequence(int count);
    /// Comes before each item.
    mut void Item();
    mut void EndSequence();
    mut void BeginMap(int count);
    /// Comes before each key; the key and then the value follow.
    mut void Entry();
    mut void EndMap();
    mut void BeginRecord(Shape shape);
    /// Comes before the value of a member.
    mut void Member(Shape shape, int index);
    mut void EndRecord();
    /// Surrounds the record of the case.
    mut void BeginCase(Shape sum, int index);
    mut void EndCase(Shape sum, int index);
}
```

## IShaped<T>

Type that writes and reads itself, such as a collection or a number with a text form.

```csharp
interface IShaped<T>
{
    void WriteShape<W>(mut W writer) where W : IShapeWriter;
    static abstract T ReadShape<R, E>(mut R reader) fails E where R : IShapeReader<E>;
}
```

## Index

```csharp
readonly struct Index
{
    Index(int value, bool fromEnd = false);
    int GetOffset(int length);
    static implicit operator Index(int value);
}
```

## Int16

```csharp
struct Int16 : IEquatable<short>, IHashable, IComparable<short>, INumber<short>
{
    const short MaxValue = 32767;
    const short MinValue = -32768;
    string ToString();
    bool Equals(short other);
    ulong Hash();
    int CompareTo(short other);
    short Plus(short other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static short Parse(string text) fails FormatError;
}
```

## Int32

```csharp
struct Int32 : IEquatable<int>, IHashable, IComparable<int>, INumber<int>
{
    const int MaxValue = 2147483647;
    const int MinValue = -2147483648;
    string ToString();
    bool Equals(int other);
    ulong Hash();
    int CompareTo(int other);
    int Plus(int other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static int Parse(string text) fails FormatError;
}
```

## Int64

```csharp
struct Int64 : IEquatable<long>, IHashable, IComparable<long>, INumber<long>
{
    const long MaxValue = 9223372036854775807;
    const long MinValue = -9223372036854775808;
    string ToString();
    bool Equals(long other);
    ulong Hash();
    int CompareTo(long other);
    long Plus(long other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static long Parse(string text) fails FormatError;
}
```

## ManualClock

A clock that only moves when told to. `Sleep` moves it by the time asked and returns at once.

```csharp
layer ManualClock(DateTime start) : Clock
{
    DateTime Now();
    TimeSpan Monotonic();
    void Sleep(TimeSpan time);
    TimeSpan UtcOffset(DateTime at);
    void Advance(TimeSpan time);
    void SetUtcOffset(TimeSpan offset);
}
```

## Math

```csharp
static class Math
{
    static int Min(int a, int b);
    static int Max(int a, int b);
    static long Min(long a, long b);
    static long Max(long a, long b);
    static double Min(double a, double b);
    static double Max(double a, double b);
    static int Abs(int v);
    static long Abs(long v);
    static double Abs(double v);
    static double Sqrt(double v);
    static double Floor(double v);
    static double Ceiling(double v);
    static double Pow(double a, double b);
    static double Sin(double v);
    static double Cos(double v);
    const double PI = 3.14159265358979323846;
}
```

## MemoryEnvironment

An environment described by the test. Variables, arguments and directories hold only what was set.

```csharp
layer MemoryEnvironment : Environment
{
    void SetVariable(string name, string value);
    void RemoveVariable(string name);
    void SetArguments(List<string> arguments);
    void SetExecutablePath(string path);
    void SetCurrentDirectory(string path);
    void SetHomeDirectory(string path);
    void SetUserName(string name);
    void SetPlatform(Platform platform);
    void SetProcessorCount(int count);
    string? GetVariable(string name);
    List<string> VariableNames();
    List<string> Arguments();
    string ExecutablePath() fails IoError;
    string CurrentDirectory() fails IoError;
    string HomeDirectory() fails IoError;
    string TempDirectory();
    string UserName() fails IoError;
    string MachineName() fails IoError;
    Platform Platform();
    int ProcessorCount();
    long ProcessId();
}
```

## Nullable<T>

```csharp
struct Nullable<T> where T : struct
{
    Nullable(move T value);
    bool HasValue { get; }
    T Value { get; }
    view T GetValueOrDefault();
    view T GetValueOrDefault(T other);
    static implicit operator Nullable<T>(move T value);
    static explicit operator T(Nullable<T> value);
}
```

## Object

```csharp
class Object
{
    Object();
    virtual string ToString();
    virtual bool Equals(object? other);
    virtual int GetHashCode();
}
```

## ObsoleteAttribute

```csharp
class ObsoleteAttribute : Attribute
{
    ObsoleteAttribute(string message);
}
```

## OneOf<A, B, C, D>

```csharp
union OneOf<A, B, C, D>(A, B, C, D);
```

## OneOf<A, B, C>

```csharp
union OneOf<A, B, C>(A, B, C);
```

## OneOf<A, B>

```csharp
union OneOf<A, B>(A, B);
```

## Option

```csharp
static class Option
{
    static Option<T> Some<T>(move T value);
    static Option<T> None<T>();
}
```

## Option<T>

```csharp
enum Option<T>
{
    None,
    Some(T Value);

    bool IsSome => this is Some;
    bool IsNone => this is None;
    T Propagate();
}
```

## Platform

```csharp
enum Platform { Linux, MacOS, Windows, WebAssembly }
```

## Random

Randomness as a service. `HostRandom` is fit for keys and tokens; `SeededRandom` repeats itself, for tests and simulations.

```csharp
shareable service Random
{
    ulong NextUInt64();
    void Fill(mut byte[] buffer);
    /// From `min` to `max - 1`, all equally likely.
    int Next(int min, int max);
    int Next(int max);
    long NextInt64(long min, long max);
    /// From 0 to `bound - 1`. Values that would favour the low results are drawn again.
    ulong Below(ulong bound);
    /// From 0 inclusive to 1 exclusive.
    double NextDouble();
    bool NextBool();
    byte[] NextBytes(int count);
}
```

## Range

```csharp
readonly struct Range
{
    readonly Index Start;
    readonly Index End;
    Range(Index start, Index end);
    static Range StartAt(Index start);
    static Range EndAt(Index end);
    static Range All { get; }
}
```

## Result<T, E>

Result of a function with `fails E`.

```csharp
struct Result<T, E>
{
    bool IsOk { get; }
    bool IsError { get; }
    T Propagate();
    static implicit operator Result<T, E>(T value);
    ref T Value { get; }
    ref E Error { get; }
}
```

## SByte

```csharp
struct SByte : IEquatable<sbyte>, IHashable, IComparable<sbyte>, INumber<sbyte>
{
    const sbyte MaxValue = 127;
    const sbyte MinValue = -128;
    string ToString();
    bool Equals(sbyte other);
    ulong Hash();
    int CompareTo(sbyte other);
    sbyte Plus(sbyte other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static sbyte Parse(string text) fails FormatError;
}
```

## SeededRandom

Repeats the same sequence for the same seed (xoshiro256**). Never use it for secrets.

```csharp
layer SeededRandom(ulong seed) : Random
{
    ulong NextUInt64();
    void Fill(mut byte[] buffer);
}
```

## Shape

Description of a type, built by the compiler: names, members, attributes and `///` texts.
Records list their members, sums their cases (each one a record) and plain enums their values.

```csharp
readonly struct Shape
{
    static Shape Of<T>();
    /// Walks a value, calling the writer for each part.
    static void Write<T, W>(T value, mut W writer) where W : IShapeWriter;
    /// Builds a value from what the reader supplies.
    static T Read<T, R, E>(mut R reader) fails E where R : IShapeReader<E>;
    ShapeKind Kind { get; }
    /// Size of a number.
    int Bits { get; }
    view string Name { get; }
    view string Doc { get; }
    /// Members of a record, cases of a sum or values of a plain enum.
    int Count { get; }
    /// What an optional, sequence or map holds.
    Shape Element { get; }
    Shape Key { get; }
    view string MemberName(int i);
    view string MemberDoc(int i);
    Shape MemberShape(int i);
    bool IsRequired(int i);
    long MemberValue(int i);
    /// Position of a member by its name in the source, or -1.
    int Find(string name);
    /// Text of an attribute argument, or null: `[Arg(Short = "v")]` is `Attribute(i, "Arg", "Short")`. Without a name it is the first argument.
    view string? Attribute(int member, string attribute, string argument = "");
    view string? Attribute(string attribute, string argument = "");
}
```

## ShapeAttribute

Kind that a type with its own `IShaped` shows to readers and writers. Its element and key are its type arguments.

```csharp
class ShapeAttribute : Attribute
{
    ShapeAttribute(ShapeKind kind);
}
```

## ShapeKind

```csharp
enum ShapeKind { Bool, Int, UInt, Float, Char, Text, Optional, Sequence, Map, Tuple, Record, Sum, Choice }
```

## Single

```csharp
struct Single : IEquatable<float>, IComparable<float>, INumber<float>
{
    const float MaxValue = 3.40282347E+38F;
    const float MinValue = -3.40282347E+38F;
    const float NaN = (float)0.0 / (float)0.0;
    const float PositiveInfinity = (float)1.0 / (float)0.0;
    const float NegativeInfinity = (float)-1.0 / (float)0.0;
    string ToString();
    bool Equals(float other);
    int CompareTo(float other);
    float Plus(float other);
    double ToDouble();
    static bool IsNaN(float v);
    static float Parse(string text) fails FormatError;
}
```

## Stopwatch

Measures elapsed time.

```csharp
readonly struct Stopwatch
{
    static Stopwatch StartNew() needs Clock;
    TimeSpan Elapsed() needs Clock;
}
```

## String

Immutable UTF-8 text with a single owner. Indices and lengths count bytes; `foreach` walks characters.

```csharp
class String : IEquatable<string>, IHashable, IComparable<string>, ICloneable<string>
{
    const string Empty = "";
    int Length { get; }
    byte this[int index] { get; }
    view string Slice(int start, int length);
    /// Bytes in a range, as a view: `text[2..]`, `text[..^1]`.
    view string this[Range range] { get; }
    view string Substring(int start);
    view string Substring(int start, int length);
    static bool IsNullOrEmpty(string? s);
    string ToString();
    string Clone();
    bool Equals(string other);
    ulong Hash();
    int CompareTo(string other);
    static bool operator ==(string? a, string? b);
    static bool operator !=(string? a, string? b);
    /// `{0}`, `{1,8}` and `{0:F2}` as in C#. An interpolated string (`$"{x:F2}"`) checks the same thing at compile time.
    static string Format(string format, params object?[] args);
    static string Concat(string? a, string? b);
    int IndexOf(string value);
    int IndexOf(string value, int start);
    bool Contains(string value);
    bool StartsWith(string value);
    bool EndsWith(string value);
    /// Characters, one by one. `Length` counts bytes; `CharCount` counts characters.
    Seq<char> Chars();
    int CharCount { get; }
    int IndexOf(char value);
    bool Contains(char value);
    bool StartsWith(char value);
    bool EndsWith(char value);
    int LastIndexOf(string value);
    int LastIndexOf(char value);
    view string Trim();
    view string TrimStart();
    view string TrimEnd();
    /// Without repetitions of a character at both ends.
    view string Trim(char c);
    /// What follows `prefix`, or the whole text if it does not start with it.
    view string TrimPrefix(string prefix);
    view string TrimSuffix(string suffix);
    static bool IsNullOrWhiteSpace(string? s);
    List<view string> Split(char separator);
    /// At most `count` parts; the last one keeps the rest.
    List<view string> Split(string separator, int count);
    /// The two sides of the first separator, or None when it does not appear.
    Option<(view string Before, view string After)> SplitOnce(string separator);
    /// Lines without their ending, which may be `\n` or `\r\n`. A final line ending adds no empty line.
    Seq<view string> Lines();
    /// The parts between white space, none of them empty.
    Seq<view string> Words();
    string PadLeft(int width);
    /// Widths count characters.
    string PadLeft(int width, char fill);
    string PadRight(int width);
    string PadRight(int width, char fill);
    string Repeat(int count);
    string Insert(int index, string text);
    string Remove(int index);
    string Remove(int index, int length);
    static string Join<T>(string separator, IEnumerable<T> items);
    static string Join<T>(string separator, T[] items);
    bool EqualsIgnoreCase(string other);
    int CompareIgnoreCase(string other);
    byte[] ToBytes();
    /// Text from UTF-8 bytes; fails if they are not valid.
    static string FromBytes(byte[] bytes) fails FormatError;
    /// Parts without copying: each one borrows from this text.
    List<view string> Split(string separator);
    string Replace(string old, string with);
    string ToUpper();
    string ToLower();
    CharEnumerator GetEnumerator();
}
```

## Structural

Structural operations on any type, generated by the compiler. Generic collections are built on them.

```csharp
static class Structural
{
    /// Same contents. Uses `IEquatable<T>` when the type implements it.
    static bool Same<T>(T a, T b);
    /// Hash consistent with `Same`. Uses `IHashable` when the type implements it.
    static ulong Hash<T>(T value);
    /// Negative, zero or positive. Uses `IComparable<T>` when the type implements it.
    static int CompareTo<T>(T a, T b);
    /// Duplicates any value whose parts can be cloned. A view duplicates to the same view.
    static T Clone<T>(this T value);
}
```

## TimeSpan

Length of time in nanoseconds. In JSON and other formats it is an ISO 8601 duration, such as `PT1M30S`.

```csharp
readonly record struct TimeSpan(long Nanoseconds) : IComparable<TimeSpan>, IShaped<TimeSpan>
{
    static TimeSpan Zero { get; }
    static TimeSpan MaxValue { get; }
    static TimeSpan FromMicroseconds(long n);
    static TimeSpan FromMilliseconds(long n);
    static TimeSpan FromSeconds(double n);
    static TimeSpan FromMinutes(double n);
    static TimeSpan FromHours(double n);
    long Milliseconds { get; }
    double TotalMilliseconds { get; }
    double TotalSeconds { get; }
    int CompareTo(TimeSpan other);
    static TimeSpan operator +(TimeSpan a, TimeSpan b);
    static TimeSpan operator -(TimeSpan a, TimeSpan b);
    static TimeSpan operator *(TimeSpan a, long n);
    static bool operator <(TimeSpan a, TimeSpan b);
    static bool operator >(TimeSpan a, TimeSpan b);
    static bool operator <=(TimeSpan a, TimeSpan b);
    static bool operator >=(TimeSpan a, TimeSpan b);
    string ToString();
    /// ISO 8601: `P1DT2H3M4.5S`.
    string ToIsoString();
    /// Reads `PT1M30.5S`, or the short form `1m30s` with `d`, `h`, `m`, `s`, `ms`, `us` and `ns`.
    static TimeSpan Parse(string text) fails FormatError;
    /// The same, or null.
    static TimeSpan? Read(string text);
}
```

## UInt16

```csharp
struct UInt16 : IEquatable<ushort>, IHashable, IComparable<ushort>, INumber<ushort>
{
    const ushort MaxValue = 65535;
    const ushort MinValue = 0;
    string ToString();
    bool Equals(ushort other);
    ulong Hash();
    int CompareTo(ushort other);
    ushort Plus(ushort other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static ushort Parse(string text) fails FormatError;
}
```

## UInt32

```csharp
struct UInt32 : IEquatable<uint>, IHashable, IComparable<uint>, INumber<uint>
{
    const uint MaxValue = 4294967295;
    const uint MinValue = 0;
    string ToString();
    bool Equals(uint other);
    ulong Hash();
    int CompareTo(uint other);
    uint Plus(uint other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static uint Parse(string text) fails FormatError;
}
```

## UInt64

```csharp
struct UInt64 : IEquatable<ulong>, IHashable, IComparable<ulong>, INumber<ulong>
{
    const ulong MaxValue = 18446744073709551615;
    const ulong MinValue = 0;
    string ToString();
    bool Equals(ulong other);
    ulong Hash();
    int CompareTo(ulong other);
    ulong Plus(ulong other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static ulong Parse(string text) fails FormatError;
}
```

## Unit

```csharp
struct Unit : IEquatable<Unit>
{
    bool Equals(Unit other);
}
```

## ValueTuple

```csharp
struct ValueTuple { }
```

## ValueTuple<T1, T2, T3, T4>

```csharp
struct ValueTuple<T1, T2, T3, T4>
{
    T1 Item1;
    T2 Item2;
    T3 Item3;
    T4 Item4;
    ValueTuple(move T1 a, move T2 b, move T3 c, move T4 d);
}
```

## ValueTuple<T1, T2, T3>

```csharp
struct ValueTuple<T1, T2, T3>
{
    T1 Item1;
    T2 Item2;
    T3 Item3;
    ValueTuple(move T1 a, move T2 b, move T3 c);
}
```

## ValueTuple<T1, T2>

```csharp
struct ValueTuple<T1, T2>
{
    T1 Item1;
    T2 Item2;
    ValueTuple(move T1 a, move T2 b);
}
```

## ValueTuple<T1>

```csharp
struct ValueTuple<T1>
{
    T1 Item1;
    ValueTuple(move T1 a);
}
```

## View<T>

Read-only borrow of T, written `view T`. Same representation as T; never frees anything.

```csharp
readonly struct View<T>
{
    static implicit operator View<T>(T value);
    static implicit operator T(View<T> value);
}
```
