# System.Text

## Base64

Bytes as text, 6 bits per character (RFC 4648).

```csharp
static class Base64
{
    static string Encode(byte[] data);
    /// With `-` and `_`, and without `=`: safe in URLs and file names.
    static string EncodeUrl(byte[] data);
    /// Reads both alphabets, with or without the `=` at the end. Spaces and line breaks are not accepted.
    static byte[] Decode(string text) fails FormatError;
}
```

## Hex

Bytes written as pairs of hexadecimal digits.

```csharp
static class Hex
{
    static string Encode(byte[] data);
    /// Either case is accepted; anything else between or around the digits is not.
    static byte[] Decode(string text) fails FormatError;
}
```

## Json

JSON to and from any type with `@derive(Json)`.

```csharp
static class Json
{
    static string Write<[Derives(typeof(Json))] T>(T value);
    static string Write<[Derives(typeof(Json))] T>(T value, JsonOptions options);
    static T Parse<[Derives(typeof(Json))] T>(string text) fails JsonError;
    static T Parse<[Derives(typeof(Json))] T>(string text, JsonOptions options) fails JsonError;
}
```

## JsonError

Where and why a text is not the JSON that was expected.

```csharp
class JsonError
{
    readonly string Message;
    readonly int Line;
    readonly int Column;
    JsonError(move string message, int line, int column);
    string ToString();
}
```

## JsonKind

```csharp
enum JsonKind { Null, Bool, Number, Text, Array, Object }
```

## JsonNameAttribute

Key of a member or case in JSON.

```csharp
class JsonNameAttribute : Attribute
{
    JsonNameAttribute(string name);
}
```

## JsonNames

```csharp
enum JsonNames { Declared, Camel, Snake }
```

## JsonOptions

```csharp
class JsonOptions
{
    /// Two spaces per level and one item per line.
    bool Indented { get; init; }
    /// How member names become keys. `[JsonName("...")]` wins over it.
    JsonNames Names { get; init; }
    /// Leaves out members whose value is absent instead of writing `null`.
    bool OmitNull { get; init; }
    /// Makes a key that matches no member an error.
    bool RejectUnknown { get; init; }
}
```

## JsonReader

Reads JSON text straight into values, without a tree in between.

```csharp
struct JsonReader : IShapeReader<JsonError>
{
    JsonReader(view string text, view JsonOptions options);
    JsonError Missing(Shape shape, int member);
    JsonError Invalid(Shape shape, string message);
    mut void End() fails JsonError;
    mut ShapeKind? Peek();
    mut bool ReadNull() fails JsonError;
    mut bool ReadBool() fails JsonError;
    mut long ReadInt(long min, long max) fails JsonError;
    mut ulong ReadUInt(ulong max) fails JsonError;
    mut double ReadFloat() fails JsonError;
    mut string ReadNumber() fails JsonError;
    mut char ReadChar() fails JsonError;
    mut string ReadText() fails JsonError;
    /// Base64; a list of numbers is accepted too.
    mut byte[]? ReadBytes() fails JsonError;
    mut int ReadChoice(Shape shape) fails JsonError;
    mut void BeginSequence() fails JsonError;
    mut bool NextItem() fails JsonError;
    mut void BeginMap() fails JsonError;
    mut bool NextEntry() fails JsonError;
    mut void BeginRecord(Shape shape) fails JsonError;
    mut int NextMember(Shape shape) fails JsonError;
    mut int BeginCase(Shape sum) fails JsonError;
    mut void EndCase(Shape sum, int index) fails JsonError;
}
```

## JsonTagAttribute

Writes the case of an enum as a member of its own record: `[JsonTag("type")]` gives `{"type": "Circle", "Radius": 2}`.

```csharp
class JsonTagAttribute : Attribute
{
    JsonTagAttribute(string key);
}
```

## JsonText

The fast steps of `Json`, for other readers and writers of JSON. Positions count bytes, and one outside the text ends the program.

```csharp
static class JsonText
{
    /// First byte from `start` on that JSON does not write as it is (a quote, a backslash or a control character), or the length of the text.
    static int PlainEnd(string text, int start);
    /// The position after `wanted` between quotes, if that is what the text has at `start`; otherwise -1. Also -1 when `wanted` needs an escape.
    static int QuotedEnd(string text, int start, string wanted);
    /// Reads a number without an exponent, of up to 19 digits, and gives the position after it; -1 for what has to be read in another way.
    static int ReadDouble(string text, int start, mut double value);
    /// Adds the text between quotes and returns true, or changes nothing when a part of it needs an escape.
    static bool AppendQuoted(mut StringBuilder to, string text);
    /// As `AppendQuoted`, with a colon after the text and, if `comma`, a comma before it.
    static bool AppendKey(mut StringBuilder to, string text, bool comma);
    /// The text of the builder, leaving it empty. A long text is not copied.
    static string Take(mut StringBuilder from);
}
```

## JsonValue

Any JSON, for when its form is not known before. It can be a member of a type with `@derive(Json)`.
Asking for something that is not there gives null, so a path such as `v["user"]["name"].AsText()` never fails.

```csharp
class JsonValue : IShaped<JsonValue>, IEquatable<JsonValue>, ICloneable<JsonValue>
{
    readonly JsonKind Kind;
    JsonValue();
    JsonValue(bool value);
    JsonValue(long value);
    JsonValue(ulong value);
    JsonValue(double value);
    JsonValue(string value);
    JsonValue(move List<JsonValue> items);
    JsonValue(move Dictionary<string, JsonValue> members);
    static JsonValue Array();
    static JsonValue Object();
    static implicit operator JsonValue(bool v);
    static implicit operator JsonValue(int v);
    static implicit operator JsonValue(long v);
    static implicit operator JsonValue(double v);
    static implicit operator JsonValue(string? v);
    bool IsNull { get; }
    bool? AsBool();
    /// A number without a fraction that fits.
    long? AsInt();
    double? AsFloat();
    view string? AsText();
    /// Items of an array; empty for anything else.
    view List<JsonValue> Items { get; }
    /// Members of an object in their order; empty for anything else.
    view Dictionary<string, JsonValue> Members { get; }
    /// Number of items or members.
    int Count { get; }
    /// Member of an object, or a null value.
    view JsonValue this[string name] { get; }
    /// Item of an array, or a null value.
    view JsonValue this[int index] { get; }
    /// Adds an item to an array.
    mut void Add(move JsonValue item);
    /// Adds or replaces a member of an object.
    mut void Set(string name, move JsonValue value);
    /// Reads it into a type, as `Json.Parse` does with text.
    T To<[Derives(typeof(Json))] T>() fails JsonError;
    /// The value of a type as JSON.
    static JsonValue From<[Derives(typeof(Json))] T>(T value);
    /// The JSON text.
    string ToString();
    /// Order of members does not matter; `1` and `1.0` are the same number.
    bool Equals(JsonValue other);
    JsonValue Clone();
}
```

## JsonWriter

Writes JSON text part by part. Commas, keys and indentation are its own business.

```csharp
struct JsonWriter : IShapeWriter
{
    JsonWriter(view JsonOptions options);
    mut string Finish();
    mut void Null();
    mut void Bool(bool value);
    mut void Int(long value);
    mut void UInt(ulong value);
    /// JSON has no infinities and no NaN: they become `null`.
    mut void Float(double value);
    mut void Number(string digits);
    mut void Char(char value);
    mut void Text(string value);
    /// Base64, as most programs expect.
    mut bool Bytes(byte[] value);
    mut void Choice(Shape shape, int index, long value);
    mut void BeginSequence(int count);
    mut void Item();
    mut void EndSequence();
    mut void BeginMap(int count);
    mut void Entry();
    mut void EndMap();
    mut void BeginRecord(Shape shape);
    mut void Member(Shape shape, int index);
    mut void EndRecord();
    mut void BeginCase(Shape sum, int index);
    mut void EndCase(Shape sum, int index);
}
```

## NormalizationForm

The normal forms of Unicode: C joins letters and marks and D separates them; the K forms also replace variants.

```csharp
enum NormalizationForm { FormC = 1, FormD = 2, FormKC = 5, FormKD = 6 }
```

## StringBuilder

```csharp
class StringBuilder
{
    StringBuilder();
    int Length { get; }
    mut void Append(string? text);
    mut void Append(char c);
    /// Byte at a position.
    byte this[int index] { get; }
    /// One byte of UTF-8 text; whole characters may arrive in pieces.
    mut void AppendByte(byte value);
    mut void Append(int value);
    mut void Append(long value);
    mut void Append(double value);
    mut void Append(bool value);
    mut void AppendLine();
    mut void AppendLine(string text);
    /// Every item as text, with a separator between them.
    mut void AppendJoin<T>(string separator, IEnumerable<T> items);
    mut void Insert(int index, string text);
    mut void Remove(int index, int length);
    mut void Truncate(int length);
    mut void Replace(string old, string with);
    mut void Clear();
    string ToString();
}
```

## Utf8

Text and its bytes. Strings are UTF-8 already, so no conversion happens.

```csharp
static class Utf8
{
    /// The bytes of a text without copying.
    static view byte[] View(string text);
    static bool IsValid(byte[] data);
    static byte[] GetBytes(string text);
    /// Invalid sequences are kept as they are; test with `IsValid` when the bytes come from outside.
    static string GetString(byte[] data);
    static string GetString(byte[] data, int start, int count);
}
```
