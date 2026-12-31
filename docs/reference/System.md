# System

## Action

```csharp
delegate void Action();
```

## Action<T1, T2, T3, T4, T5, T6, T7, T8>

```csharp
delegate void Action<in T1, in T2, in T3, in T4, in T5, in T6, in T7, in T8>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g, T8 h);
```

## Action<T1, T2, T3, T4, T5, T6, T7>

```csharp
delegate void Action<in T1, in T2, in T3, in T4, in T5, in T6, in T7>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g);
```

## Action<T1, T2, T3, T4, T5, T6>

```csharp
delegate void Action<in T1, in T2, in T3, in T4, in T5, in T6>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f);
```

## Action<T1, T2, T3, T4, T5>

```csharp
delegate void Action<in T1, in T2, in T3, in T4, in T5>(T1 a, T2 b, T3 c, T4 d, T5 e);
```

## Action<T1, T2, T3, T4>

```csharp
delegate void Action<in T1, in T2, in T3, in T4>(T1 a, T2 b, T3 c, T4 d);
```

## Action<T1, T2, T3>

```csharp
delegate void Action<in T1, in T2, in T3>(T1 a, T2 b, T3 c);
```

## Action<T1, T2>

```csharp
delegate void Action<in T1, in T2>(T1 a, T2 b);
```

## Action<T>

```csharp
delegate void Action<in T>(T a);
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
    static T[] Empty<T>();
    /// Smallest first. Equal items keep their order.
    static void Sort<T>(mut T[] array);
    /// By a function that returns a negative number when the first item goes before the second.
    static void Sort<T>(mut T[] array, Func<T, T, int> compare);
    static void Reverse<T>(mut T[] array);
    static void Swap<T>(mut T[] array, int i, int j);
    /// Puts a clone of the value in every position.
    static void Fill<T>(mut T[] array, T value);
    /// Puts the default value in every position.
    static void Clear<T>(mut T[] array);
    /// Clones `count` items over those of another array.
    static void Copy<T>(T[] from, int start, mut T[] to, int at, int count);
    static void Copy<T>(T[] from, mut T[] to, int count);
    /// The same items in an array of another size: those that do not fit are freed, new positions get the default value.
    static void Resize<T>(mut T[] array, int size);
    /// First position of an item, or -1.
    static int IndexOf<T>(T[] array, T item);
    static int LastIndexOf<T>(T[] array, T item);
    static int FindIndex<T>(T[] array, Func<T, bool> test);
    static bool Exists<T>(T[] array, Func<T, bool> test);
    static bool TrueForAll<T>(T[] array, Func<T, bool> test);
    static void ForEach<T>(T[] array, Action<T> action);
    static R[] ConvertAll<T, R>(T[] array, Func<T, R> map);
    /// Position of an item in a sorted array, or the complement (`~`) of where it would go.
    static int BinarySearch<T>(T[] array, T item);
}

abstract class Array
{
    int Length { get; }
    /// Number of dimensions: 2 for `T[,]`.
    int Rank { get; }
    /// Size of one dimension.
    int GetLength(int dimension);
    int GetLowerBound(int dimension);
    /// Last index of one dimension.
    int GetUpperBound(int dimension);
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
struct Byte : IEquatable<byte>, IHashable, IComparable<byte>, INumber<byte>, IFormattable
{
    const byte MaxValue = 255;
    const byte MinValue = 0;
    string ToString();
    string ToString(string format);
    bool Equals(byte other);
    ulong Hash();
    int CompareTo(byte other);
    byte Plus(byte other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static byte Parse(string text) fails FormatError;
    /// In a base from 2 to 36, with the digits `0` to `9` and then letters in either case. No prefix such as `0x`.
    static byte Parse(string text, int radix) fails FormatError;
    /// In a base from 2 to 36, with `-` for negative numbers. For the bits of a number use the formats `X` and `B`.
    string ToString(int radix);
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
    static void Write(string? text);
    static void Write<T>(T value);
    static void WriteLine<T>(T value);
    static void WriteLine();
    static void WriteLine(string? text);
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
readonly struct DateTime : IEquatable<DateTime>, IComparable<DateTime>, IHashable, IFormattable, IShaped<DateTime>
{
    /// Ends the program if the date does not exist; use `Create` for values that come from outside.
    DateTime(int year, int month, int day, int hour = 0, int minute = 0, int second = 0);
    static DateTime? Create(int year, int month, int day, int hour = 0, int minute = 0, int second = 0);
    static DateTime MinValue { get; }
    static DateTime MaxValue { get; }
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
    /// A standard format, such as `d` or `s`, or a pattern such as `yyyy-MM-dd HH:mm`. Names are in English.
    /// `f` and `F` give up to nine digits of the second.
    string ToString(string format);
    /// The date format of HTTP headers: `Wed, 30 Dec 2026 16:12:47 GMT`.
    string ToHttpDate();
    /// Reads ISO 8601: a date, optionally with a time, a fraction and `Z` or an offset. Without an offset the time is UTC.
    static DateTime Parse(string text) fails FormatError;
    /// Reads text written in a format of `ToString(format)`. Parts that the format leaves out are those of 0001-01-01 00:00.
    static DateTime Parse(string text, string format) fails FormatError;
}
```

## DayOfWeek

```csharp
enum DayOfWeek { Sunday, Monday, Tuesday, Wednesday, Thursday, Friday, Saturday }
```

## Decimal

Decimal number with up to 28 digits, for money and other values that must not change when written in decimal.
Holds a 96-bit whole number and how many of its digits are decimals, so `1.50` keeps its zero.
Results are exact when they fit, or rounded half to even. Overflow and division by zero end the program.
JSON gets all the digits, as a number.

```csharp
struct Decimal : IEquatable<decimal>, IHashable, IComparable<decimal>, INumber<decimal>, IFormattable, IShaped<decimal>
{
    static readonly decimal Zero;
    static readonly decimal One;
    static readonly decimal MinusOne;
    static readonly decimal MaxValue;
    static readonly decimal MinValue;
    /// Three parts of the whole number, 32 bits each, the sign, and the number of decimals from 0 to 28.
    Decimal(int lo, int mid, int hi, bool isNegative, byte scale);
    /// How many digits come after the point.
    byte Scale { get; }
    static bool IsNegative(decimal value);
    static decimal Add(decimal a, decimal b);
    static decimal Subtract(decimal a, decimal b);
    static decimal Multiply(decimal a, decimal b);
    static decimal Divide(decimal a, decimal b);
    /// Has the sign of `a`.
    static decimal Remainder(decimal a, decimal b);
    static decimal Negate(decimal value);
    static decimal Abs(decimal value);
    static int Sign(decimal value);
    static int Compare(decimal a, decimal b);
    static decimal operator +(decimal a, decimal b);
    static decimal operator -(decimal a, decimal b);
    static decimal operator *(decimal a, decimal b);
    static decimal operator /(decimal a, decimal b);
    static decimal operator %(decimal a, decimal b);
    static decimal operator +(decimal a);
    static decimal operator -(decimal a);
    static decimal operator ++(decimal a);
    static decimal operator --(decimal a);
    static bool operator ==(decimal a, decimal b);
    static bool operator !=(decimal a, decimal b);
    static bool operator <(decimal a, decimal b);
    static bool operator >(decimal a, decimal b);
    static bool operator <=(decimal a, decimal b);
    static bool operator >=(decimal a, decimal b);
    /// Half to even, unless another way is given.
    static decimal Round(decimal value, int decimals = 0, MidpointRounding mode = MidpointRounding.ToEven);
    static decimal Floor(decimal value);
    static decimal Ceiling(decimal value);
    static decimal Truncate(decimal value);
    /// The same number without zeros at the end of the decimals.
    static decimal Normalize(decimal value);
    static implicit operator decimal(sbyte v);
    static implicit operator decimal(short v);
    static implicit operator decimal(int v);
    static implicit operator decimal(long v);
    static implicit operator decimal(byte v);
    static implicit operator decimal(ushort v);
    static implicit operator decimal(uint v);
    static implicit operator decimal(ulong v);
    static implicit operator decimal(char v);
    /// Keeps 15 digits, the ones that a `double` is sure of: `(decimal)0.1` is `0.1`.
    static explicit operator decimal(double v);
    /// Keeps 7 digits.
    static explicit operator decimal(float v);
    static explicit operator sbyte(decimal v);
    static explicit operator short(decimal v);
    static explicit operator int(decimal v);
    static explicit operator long(decimal v);
    static explicit operator byte(decimal v);
    static explicit operator ushort(decimal v);
    static explicit operator uint(decimal v);
    static explicit operator ulong(decimal v);
    static explicit operator char(decimal v);
    static explicit operator double(decimal v);
    static explicit operator float(decimal v);
    /// The nearest `double`.
    double ToDouble();
    /// All the decimals, also zeros at the end.
    string ToString();
    /// The formats of floating-point numbers. Half rounds away from zero.
    string ToString(string format);
    /// Parses decimal text, with an optional exponent. More digits than fit are rounded.
    static decimal Parse(string text) fails FormatError;
    bool Equals(decimal other);
    int CompareTo(decimal other);
    /// Equal numbers have the same hash: `1.0` and `1.00`.
    ulong Hash();
    decimal Plus(decimal other);
}
```

## Double

```csharp
struct Double : IEquatable<double>, IHashable, IComparable<double>, INumber<double>, IFormattable
{
    const double MaxValue = 1.7976931348623157E+308;
    const double MinValue = -1.7976931348623157E+308;
    const double NaN = (double)0.0 / (double)0.0;
    const double PositiveInfinity = (double)1.0 / (double)0.0;
    const double NegativeInfinity = (double)-1.0 / (double)0.0;
    string ToString();
    string ToString(string format);
    bool Equals(double other);
    /// Zeros of both signs are equal, so they have the same hash.
    ulong Hash();
    int CompareTo(double other);
    double Plus(double other);
    double ToDouble();
    static bool IsNaN(double v);
    static bool IsInfinity(double v);
    static bool IsFinite(double v);
    /// The smallest number above zero.
    const double Epsilon = 5e-324;
    static double Parse(string text) fails FormatError;
}
```

## EnumExtensions

```csharp
static class EnumExtensions
{
    /// True when every bit of `flag` is set.
    static bool HasFlag<T>(this T value, T flag) where T : struct, Enum;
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
delegate R Func<out R>();
```

## Func<T, R>

```csharp
delegate R Func<in T, out R>(T a);
```

## Func<T1, T2, R>

```csharp
delegate R Func<in T1, in T2, out R>(T1 a, T2 b);
```

## Func<T1, T2, T3, R>

```csharp
delegate R Func<in T1, in T2, in T3, out R>(T1 a, T2 b, T3 c);
```

## Func<T1, T2, T3, T4, R>

```csharp
delegate R Func<in T1, in T2, in T3, in T4, out R>(T1 a, T2 b, T3 c, T4 d);
```

## Func<T1, T2, T3, T4, T5, R>

```csharp
delegate R Func<in T1, in T2, in T3, in T4, in T5, out R>(T1 a, T2 b, T3 c, T4 d, T5 e);
```

## Func<T1, T2, T3, T4, T5, T6, R>

```csharp
delegate R Func<in T1, in T2, in T3, in T4, in T5, in T6, out R>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f);
```

## Func<T1, T2, T3, T4, T5, T6, T7, R>

```csharp
delegate R Func<in T1, in T2, in T3, in T4, in T5, in T6, in T7, out R>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g);
```

## Func<T1, T2, T3, T4, T5, T6, T7, T8, R>

```csharp
delegate R Func<in T1, in T2, in T3, in T4, in T5, in T6, in T7, in T8, out R>(T1 a, T2 b, T3 c, T4 d, T5 e, T6 f, T7 g, T8 h);
```

## Guid

Identifier of 128 bits, such as `0189f7e2-7b1c-7c3a-9d2e-5f6a7b8c9d0e`. Order is that of the text.

```csharp
readonly struct Guid : IEquatable<Guid>, IComparable<Guid>, IHashable, IFormattable, IShaped<Guid>
{
    static Guid Empty { get; }
    /// All bits set: comes after every other.
    static Guid AllBitsSet { get; }
    /// Random (version 4). With `SeededRandom` in tests, always the same ones.
    static Guid NewGuid() needs Random;
    /// Starts with the time in milliseconds (version 7), so new ones come after old ones, which databases store better.
    static Guid CreateVersion7() needs Clock, Random;
    static Guid CreateVersion7(DateTime time) needs Random;
    int Version { get; }
    /// The 16 bytes in the order of the text, as in RFC 9562. `ToByteArray()` of .NET swaps some of them.
    byte[] ToBytes();
    /// null unless there are 16 bytes.
    static Guid? FromBytes(byte[] bytes);
    string ToString();
    /// `D` with hyphens, `N` without, `B` in braces, `P` in parentheses.
    string ToString(string format);
    /// Reads the formats of `ToString`, in upper or lower case.
    static Guid Parse(string text) fails FormatError;
    static bool operator ==(Guid a, Guid b);
    static bool operator !=(Guid a, Guid b);
    static bool operator <(Guid a, Guid b);
    static bool operator >(Guid a, Guid b);
    static bool operator <=(Guid a, Guid b);
    static bool operator >=(Guid a, Guid b);
    bool Equals(Guid other);
    int CompareTo(Guid other);
    ulong Hash();
}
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

## IFormattable

Text in a format chosen by the caller: `$"{price:N2}"` is `price.ToString("N2")`.

```csharp
interface IFormattable
{
    string ToString(string format);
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
The numbers. A generic function writes `where T : unmanaged, INumber<T>` and then uses `T.Zero`, `a + b * c` and `a < b`.

```csharp
interface INumber<T> where T : INumber<T>
{
    T Plus(T other);
    double ToDouble();
    static abstract T Zero { get; }
    static abstract T One { get; }
    /// The number with this value; the program ends if it does not fit.
    static abstract T FromInt(int value);
    static abstract T operator -(T value);
    static abstract T operator ++(T value);
    static abstract T operator --(T value);
    static abstract T operator +(T a, T b);
    static abstract T operator -(T a, T b);
    static abstract T operator *(T a, T b);
    static abstract T operator /(T a, T b);
    static abstract T operator %(T a, T b);
    static abstract bool operator ==(T a, T b);
    static abstract bool operator !=(T a, T b);
    static abstract bool operator <(T a, T b);
    static abstract bool operator >(T a, T b);
    static abstract bool operator <=(T a, T b);
    static abstract bool operator >=(T a, T b);
}
```

## IProxy<E>

Answers the calls of a service made by `Shape.Proxy`. `A` has the shape of the method and `T` is its result: `Unit` when it has none,
which `Shape.Read` gives without reading anything. An error in a method that cannot fail ends the program.

```csharp
interface IProxy<E>
{
        T Call<T, A>(int method, A arguments) fails E;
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
    /// The digits of a number, as they are in the source.
    mut string ReadNumber() fails E;
    mut char ReadChar() fails E;
    mut string ReadText() fails E;
    /// Position of the value among the names of a plain enum.
    mut int ReadChoice(Shape shape) fails E;
    /// A whole `byte[]`. Null, the default, means that it has to be read as a sequence of numbers.
    mut byte[]? ReadBytes() fails E;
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
    /// A decimal number with all its digits, such as `1.50`.
    mut void Number(string digits);
    mut void Char(char value);
    mut void Text(string value);
    /// Value of a plain enum. `index` is -1 when no name has the value.
    mut void Choice(Shape shape, int index, long value);
    /// Takes a `byte[]` whole. False, the default, leaves it to be written as a sequence of numbers.
    mut bool Bytes(byte[] value);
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
    static abstract T ReadShape<R, [Owned] E>(mut R reader) fails E where R : IShapeReader<E>;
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
struct Int16 : IEquatable<short>, IHashable, IComparable<short>, INumber<short>, IFormattable
{
    const short MaxValue = 32767;
    const short MinValue = -32768;
    string ToString();
    string ToString(string format);
    bool Equals(short other);
    ulong Hash();
    int CompareTo(short other);
    short Plus(short other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static short Parse(string text) fails FormatError;
    /// In a base from 2 to 36, with the digits `0` to `9` and then letters in either case. No prefix such as `0x`.
    static short Parse(string text, int radix) fails FormatError;
    /// In a base from 2 to 36, with `-` for negative numbers. For the bits of a number use the formats `X` and `B`.
    string ToString(int radix);
}
```

## Int32

```csharp
struct Int32 : IEquatable<int>, IHashable, IComparable<int>, INumber<int>, IFormattable
{
    const int MaxValue = 2147483647;
    const int MinValue = -2147483648;
    string ToString();
    string ToString(string format);
    bool Equals(int other);
    ulong Hash();
    int CompareTo(int other);
    int Plus(int other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static int Parse(string text) fails FormatError;
    /// In a base from 2 to 36, with the digits `0` to `9` and then letters in either case. No prefix such as `0x`.
    static int Parse(string text, int radix) fails FormatError;
    /// In a base from 2 to 36, with `-` for negative numbers. For the bits of a number use the formats `X` and `B`.
    string ToString(int radix);
}
```

## Int64

```csharp
struct Int64 : IEquatable<long>, IHashable, IComparable<long>, INumber<long>, IFormattable
{
    const long MaxValue = 9223372036854775807;
    const long MinValue = -9223372036854775808;
    string ToString();
    string ToString(string format);
    bool Equals(long other);
    ulong Hash();
    int CompareTo(long other);
    long Plus(long other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static long Parse(string text) fails FormatError;
    /// In a base from 2 to 36, with the digits `0` to `9` and then letters in either case. No prefix such as `0x`.
    static long Parse(string text, int radix) fails FormatError;
    /// In a base from 2 to 36, with `-` for negative numbers. For the bits of a number use the formats `X` and `B`.
    string ToString(int radix);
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

Functions over numbers. The ones that round say how; the others follow the C library.

```csharp
static class Math
{
    const double PI = 3.14159265358979323846;
    const double E = 2.7182818284590452354;
    const double Tau = 6.283185307179586476925;
    static sbyte Min(sbyte a, sbyte b);
    static sbyte Max(sbyte a, sbyte b);
    static byte Min(byte a, byte b);
    static byte Max(byte a, byte b);
    static short Min(short a, short b);
    static short Max(short a, short b);
    static ushort Min(ushort a, ushort b);
    static ushort Max(ushort a, ushort b);
    static int Min(int a, int b);
    static int Max(int a, int b);
    static uint Min(uint a, uint b);
    static uint Max(uint a, uint b);
    static long Min(long a, long b);
    static long Max(long a, long b);
    static ulong Min(ulong a, ulong b);
    static ulong Max(ulong a, ulong b);
    static float Min(float a, float b);
    static float Max(float a, float b);
    static double Min(double a, double b);
    static double Max(double a, double b);
    static decimal Min(decimal a, decimal b);
    static decimal Max(decimal a, decimal b);
    /// The number, or the limit that it passes. Ends the program if the limits are reversed.
    static sbyte Clamp(sbyte value, sbyte min, sbyte max);
    static byte Clamp(byte value, byte min, byte max);
    static short Clamp(short value, short min, short max);
    static ushort Clamp(ushort value, ushort min, ushort max);
    static int Clamp(int value, int min, int max);
    static uint Clamp(uint value, uint min, uint max);
    static long Clamp(long value, long min, long max);
    static ulong Clamp(ulong value, ulong min, ulong max);
    static float Clamp(float value, float min, float max);
    static double Clamp(double value, double min, double max);
    static decimal Clamp(decimal value, decimal min, decimal max);
    static sbyte Abs(sbyte v);
    static short Abs(short v);
    static int Abs(int v);
    static long Abs(long v);
    static float Abs(float v);
    static double Abs(double v);
    static decimal Abs(decimal v);
    static int Sign(int v);
    static int Sign(long v);
    /// Ends the program if the number is NaN.
    static int Sign(double v);
    static int Sign(decimal v);
    static double CopySign(double size, double sign);
    static (int Quotient, int Remainder) DivRem(int a, int b);
    static (long Quotient, long Remainder) DivRem(long a, long b);
    static (uint Quotient, uint Remainder) DivRem(uint a, uint b);
    static (ulong Quotient, ulong Remainder) DivRem(ulong a, ulong b);
    static long BigMul(int a, int b);
    static double Floor(double v);
    static double Ceiling(double v);
    static double Truncate(double v);
    static decimal Floor(decimal v);
    static decimal Ceiling(decimal v);
    static decimal Truncate(decimal v);
    /// The nearest whole number. Halves go to the even one, unless another way is given.
    static double Round(double v, MidpointRounding mode = MidpointRounding.ToEven);
    /// With up to 15 decimals. A `double` seldom holds a decimal fraction exactly; for money use `decimal`.
    static double Round(double v, int decimals, MidpointRounding mode = MidpointRounding.ToEven);
    static decimal Round(decimal v, int decimals = 0, MidpointRounding mode = MidpointRounding.ToEven);
    static double Sqrt(double v);
    static double Cbrt(double v);
    static double Exp(double v);
    static double Log(double v);
    static double Log2(double v);
    static double Log10(double v);
    static double Log(double v, double newBase);
    static double Pow(double a, double b);
    /// a * b + c, rounded once.
    static double FusedMultiplyAdd(double a, double b, double c);
    static double Sin(double v);
    static double Cos(double v);
    static double Tan(double v);
    static double Asin(double v);
    static double Acos(double v);
    static double Atan(double v);
    static double Sinh(double v);
    static double Cosh(double v);
    static double Tanh(double v);
    static double Asinh(double v);
    static double Acosh(double v);
    static double Atanh(double v);
    /// Angle of the point (x, y), from -PI to PI.
    static double Atan2(double y, double x);
    static (double Sin, double Cos) SinCos(double v);
}
```

## MathF

The functions of `Math` for `float`, without going through `double`.

```csharp
static class MathF
{
    const float PI = 3.14159265f;
    const float E = 2.71828183f;
    const float Tau = 6.28318531f;
    static float Min(float a, float b);
    static float Max(float a, float b);
    static float Abs(float v);
    /// Ends the program if the number is NaN.
    static int Sign(float v);
    static float CopySign(float size, float sign);
    static float Floor(float v);
    static float Ceiling(float v);
    static float Truncate(float v);
    /// The nearest whole number. Halves go to the even one, unless another way is given.
    static float Round(float v, MidpointRounding mode = MidpointRounding.ToEven);
    static float Sqrt(float v);
    static float Cbrt(float v);
    static float Exp(float v);
    static float Log(float v);
    static float Log2(float v);
    static float Log10(float v);
    static float Log(float v, float newBase);
    static float Pow(float a, float b);
    /// a * b + c, rounded once.
    static float FusedMultiplyAdd(float a, float b, float c);
    static float Sin(float v);
    static float Cos(float v);
    static float Tan(float v);
    static float Asin(float v);
    static float Acos(float v);
    static float Atan(float v);
    static float Sinh(float v);
    static float Cosh(float v);
    static float Tanh(float v);
    static float Asinh(float v);
    static float Acosh(float v);
    static float Atanh(float v);
    /// Angle of the point (x, y), from -PI to PI.
    static float Atan2(float y, float x);
    static (float Sin, float Cos) SinCos(float v);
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

## MidpointRounding

Where a number halfway between two others goes.

```csharp
enum MidpointRounding { ToEven, AwayFromZero, ToZero, ToNegativeInfinity, ToPositiveInfinity }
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
    static bool Equals(object? a, object? b);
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
struct SByte : IEquatable<sbyte>, IHashable, IComparable<sbyte>, INumber<sbyte>, IFormattable
{
    const sbyte MaxValue = 127;
    const sbyte MinValue = -128;
    string ToString();
    string ToString(string format);
    bool Equals(sbyte other);
    ulong Hash();
    int CompareTo(sbyte other);
    sbyte Plus(sbyte other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static sbyte Parse(string text) fails FormatError;
    /// In a base from 2 to 36, with the digits `0` to `9` and then letters in either case. No prefix such as `0x`.
    static sbyte Parse(string text, int radix) fails FormatError;
    /// In a base from 2 to 36, with `-` for negative numbers. For the bits of a number use the formats `X` and `B`.
    string ToString(int radix);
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
    /// Calls a method of a service by its position: the reader supplies the arguments as a record, and the writer receives the result, if there is one.
    static void Invoke<S, R, W, E>(S service, int method, mut R reader, mut W writer) fails E where R : IShapeReader<E> where W : IShapeWriter;
    /// A layer of the service `S` that turns every call into `proxy.Call`. The proxy may hold borrows when the service is marked `[HoldsBorrows]` (`System.Threading.Tasks`).
    static S Proxy<S, P, E>(move P proxy) where P : IProxy<E>;
    ShapeKind Kind { get; }
    /// Size of a number.
    int Bits { get; }
    view string Name { get; }
    view string Doc { get; }
    /// Members of a record, cases of a sum, values of a plain enum or methods of a service. The shape of a method is a record of its parameters.
    int Count { get; }
    /// What an optional, sequence or map holds, or the result of a method. `HasElement` is false for a method without a result.
    Shape Element { get; }
    bool HasElement { get; }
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
enum ShapeKind { Bool, Int, UInt, Float, Char, Text, Optional, Sequence, Map, Tuple, Record, Sum, Choice, Service }
```

## Single

```csharp
struct Single : IEquatable<float>, IHashable, IComparable<float>, INumber<float>, IFormattable
{
    const float MaxValue = 3.40282347E+38F;
    const float MinValue = -3.40282347E+38F;
    const float NaN = (float)0.0 / (float)0.0;
    const float PositiveInfinity = (float)1.0 / (float)0.0;
    const float NegativeInfinity = (float)-1.0 / (float)0.0;
    string ToString();
    string ToString(string format);
    bool Equals(float other);
    /// Zeros of both signs are equal, so they have the same hash.
    ulong Hash();
    int CompareTo(float other);
    float Plus(float other);
    double ToDouble();
    static bool IsNaN(float v);
    static bool IsInfinity(float v);
    static bool IsFinite(float v);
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
    static string Concat(params string?[] parts);
    /// Negative, zero or positive, comparing characters by number.
    static int Compare(string a, string b);
    String(char c, int count);
    String(char[] chars);
    int IndexOf(string value);
    int IndexOf(string value, int start);
    bool Contains(string value);
    bool StartsWith(string value);
    bool EndsWith(string value);
    /// Characters, one by one. `Length` counts bytes; `CharCount` counts characters.
    Seq<char> Chars();
    /// Characters as people see them: `é` is one even when written with a separate accent, and so is a family emoji.
    Seq<view string> Graphemes();
    int CharCount { get; }
    int IndexOf(char value);
    bool Contains(char value);
    bool StartsWith(char value);
    bool EndsWith(char value);
    int LastIndexOf(string value);
    int LastIndexOf(char value);
    /// The same text with each character written in one way, so that equal-looking texts are equal.
    /// The K forms also replace variants, such as `ﬁ` by `fi` and `²` by `2`.
    string Normalize(System.Text.NormalizationForm form = System.Text.NormalizationForm.FormC);
    bool IsNormalized(System.Text.NormalizationForm form = System.Text.NormalizationForm.FormC);
    view string Trim();
    view string TrimStart();
    view string TrimEnd();
    /// Without repetitions of a character at both ends.
    view string Trim(char c);
    /// What follows `prefix`, or the whole text if it does not start with it.
    view string TrimStart(char c);
    view string TrimEnd(char c);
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
    static string Join<T>(string separator, move Seq<T> items);
    static string Join<T>(string separator, T[] items);
    static string Join(string separator, params string[] items);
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
readonly record struct TimeSpan(long Nanoseconds) : IComparable<TimeSpan>, IFormattable, IShaped<TimeSpan>
{
    static TimeSpan Zero { get; }
    static TimeSpan MaxValue { get; }
    static TimeSpan FromMicroseconds(long n);
    static TimeSpan FromMilliseconds(long n);
    static TimeSpan FromSeconds(double n);
    static TimeSpan FromMinutes(double n);
    static TimeSpan FromHours(double n);
    static TimeSpan FromDays(double n);
    int Days { get; }
    int Hours { get; }
    int Minutes { get; }
    int Seconds { get; }
    int Milliseconds { get; }
    double TotalDays { get; }
    double TotalHours { get; }
    double TotalMinutes { get; }
    double TotalSeconds { get; }
    double TotalMilliseconds { get; }
    /// Without the sign.
    TimeSpan Duration();
    int CompareTo(TimeSpan other);
    static TimeSpan operator +(TimeSpan a, TimeSpan b);
    static TimeSpan operator -(TimeSpan a, TimeSpan b);
    static TimeSpan operator *(TimeSpan a, long n);
    static TimeSpan operator -(TimeSpan a);
    static TimeSpan operator /(TimeSpan a, long n);
    static double operator /(TimeSpan a, TimeSpan b);
    static bool operator <(TimeSpan a, TimeSpan b);
    static bool operator >(TimeSpan a, TimeSpan b);
    static bool operator <=(TimeSpan a, TimeSpan b);
    static bool operator >=(TimeSpan a, TimeSpan b);
    string ToString();
    /// `c` is `1.02:03:04.5` with the parts that are needed, `g` the same without days when there are none, and any other
    /// text a pattern of `d`, `h`, `m`, `s`, `f` and `F`, such as `hh:mm:ss.fff`. A pattern leaves out the sign.
    string ToString(string format);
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
struct UInt16 : IEquatable<ushort>, IHashable, IComparable<ushort>, INumber<ushort>, IFormattable
{
    const ushort MaxValue = 65535;
    const ushort MinValue = 0;
    string ToString();
    string ToString(string format);
    bool Equals(ushort other);
    ulong Hash();
    int CompareTo(ushort other);
    ushort Plus(ushort other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static ushort Parse(string text) fails FormatError;
    /// In a base from 2 to 36, with the digits `0` to `9` and then letters in either case. No prefix such as `0x`.
    static ushort Parse(string text, int radix) fails FormatError;
    /// In a base from 2 to 36, with `-` for negative numbers. For the bits of a number use the formats `X` and `B`.
    string ToString(int radix);
}
```

## UInt32

```csharp
struct UInt32 : IEquatable<uint>, IHashable, IComparable<uint>, INumber<uint>, IFormattable
{
    const uint MaxValue = 4294967295;
    const uint MinValue = 0;
    string ToString();
    string ToString(string format);
    bool Equals(uint other);
    ulong Hash();
    int CompareTo(uint other);
    uint Plus(uint other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static uint Parse(string text) fails FormatError;
    /// In a base from 2 to 36, with the digits `0` to `9` and then letters in either case. No prefix such as `0x`.
    static uint Parse(string text, int radix) fails FormatError;
    /// In a base from 2 to 36, with `-` for negative numbers. For the bits of a number use the formats `X` and `B`.
    string ToString(int radix);
}
```

## UInt64

```csharp
struct UInt64 : IEquatable<ulong>, IHashable, IComparable<ulong>, INumber<ulong>, IFormattable
{
    const ulong MaxValue = 18446744073709551615;
    const ulong MinValue = 0;
    string ToString();
    string ToString(string format);
    bool Equals(ulong other);
    ulong Hash();
    int CompareTo(ulong other);
    ulong Plus(ulong other);
    double ToDouble();
    /// Parses decimal text; fails if there is anything besides the number or if it does not fit.
    static ulong Parse(string text) fails FormatError;
    /// In a base from 2 to 36, with the digits `0` to `9` and then letters in either case. No prefix such as `0x`.
    static ulong Parse(string text, int radix) fails FormatError;
    /// In a base from 2 to 36, with `-` for negative numbers. For the bits of a number use the formats `X` and `B`.
    string ToString(int radix);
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

## ValueTuple<T1, T2, T3, T4, T5, T6, T7>

```csharp
struct ValueTuple<T1, T2, T3, T4, T5, T6, T7>
{
    T1 Item1;
    T2 Item2;
    T3 Item3;
    T4 Item4;
    T5 Item5;
    T6 Item6;
    T7 Item7;
    ValueTuple(move T1 a, move T2 b, move T3 c, move T4 d, move T5 e, move T6 f, move T7 g);
}
```

## ValueTuple<T1, T2, T3, T4, T5, T6>

```csharp
struct ValueTuple<T1, T2, T3, T4, T5, T6>
{
    T1 Item1;
    T2 Item2;
    T3 Item3;
    T4 Item4;
    T5 Item5;
    T6 Item6;
    ValueTuple(move T1 a, move T2 b, move T3 c, move T4 d, move T5 e, move T6 f);
}
```

## ValueTuple<T1, T2, T3, T4, T5>

```csharp
struct ValueTuple<T1, T2, T3, T4, T5>
{
    T1 Item1;
    T2 Item2;
    T3 Item3;
    T4 Item4;
    T5 Item5;
    ValueTuple(move T1 a, move T2 b, move T3 c, move T4 d, move T5 e);
}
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
