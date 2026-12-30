# System.Data

## ColumnAttribute

Column of a member in SQL. Without it names match when they differ only in case and `_`: `created_at` is `CreatedAt`.

```csharp
class ColumnAttribute : Attribute
{
    ColumnAttribute(string name);
}
```

## Database

A relational database as a service. `Sql` has the comfortable way to use it. Tasks can share it: each statement
takes a free connection. A transaction is a `Database` too, so functions work the same inside and outside one.

```csharp
shareable service Database
{
        /// In `text`, each `?` stands for the next value. `all` says that every row will be read at once, which some
    /// databases do faster; otherwise rows come as they are read.
    SqlCursor Open(string text, SqlValue[] args, bool all) fails SqlError;
        /// Runs a statement and gives how many rows it changed.
    SqlDone Execute(string text, SqlValue[] args) fails SqlError;
        /// Runs several statements separated by `;`, without values.
    void Script(string text) fails SqlError;
        /// Inside a transaction this starts a nested one, which can be undone alone.
    SqlTransaction Begin() fails SqlError;
}
```

## Postgres

PostgreSQL over its network protocol, without other libraries.

```csharp
static class Postgres
{
    /// Uses a database given by its URL. Connections open when the first statements need them.
    static SqlDatabase Open(string url) fails SqlError;
    static SqlDatabase Open(move PostgresOptions options);
    static SqlDatabase Open(move PostgresOptions options, move Network network);
}
```

## PostgresOptions

```csharp
class PostgresOptions
{
    string Host;
    int Port;
    string User;
    string Password;
    /// Empty uses the user's name.
    string Database;
    PostgresTls Tls;
    /// Authorities accepted by `Verify`; null uses the system's.
    TrustStore? Roots;
    /// Shown in the server's list of connections.
    string ApplicationName;
    TimeSpan? ConnectTimeout;
    /// Longest wait for a piece of an answer; null waits as long as the statement takes.
    TimeSpan? ReadTimeout;
    int MaxConnections;
    PostgresOptions();
    /// Reads `postgres://user:password@host:5432/database?sslmode=verify-full`.
    static PostgresOptions Parse(string url) fails SqlError;
}
```

## PostgresTls

How a connection to PostgreSQL is encrypted.

```csharp
enum PostgresTls
{
    Disable,
    /// Encrypts if the server can. Nobody reading the network sees the data, but the server is not checked.
    Prefer,
    /// Always encrypts, without checking who the server is.
    Require,
    /// Encrypts and checks the server's certificate and name.
    Verify,
}
```

## Sql

Statements on the provided `Database`. Values go in place of each `?` and never become part of the statement's text.

```csharp
static class Sql
{
    /// Every row of the result.
    static List<T> Query<[Derives(typeof(SqlRow))] T>(string text, params SqlValue[] args) needs Database fails SqlError;
    /// The first row, if there is one.
    static Option<T> First<[Derives(typeof(SqlRow))] T>(string text, params SqlValue[] args) needs Database fails SqlError;
    /// Rows one at a time, for results that should not be in memory at once.
    static SqlRows<T> Rows<[Derives(typeof(SqlRow))] T>(string text, params SqlValue[] args) needs Database fails SqlError;
    /// Runs a statement; the result says how many rows changed and, where the database has it, the id of the last one added.
    static SqlDone Execute(string text, params SqlValue[] args) needs Database fails SqlError;
    /// Runs several statements separated by `;`.
    static void Script(string text) needs Database fails SqlError;
    static List<T> Query<[Derives(typeof(SqlRow))] T>(move SqlText text) needs Database fails SqlError;
    static Option<T> First<[Derives(typeof(SqlRow))] T>(move SqlText text) needs Database fails SqlError;
    static SqlRows<T> Rows<[Derives(typeof(SqlRow))] T>(move SqlText text) needs Database fails SqlError;
    static SqlDone Execute(move SqlText text) needs Database fails SqlError;
    /// The name of a table or column, inside an interpolated statement.
    static SqlRaw Name(string name);
    /// Text that is part of the statement itself. It must never come from outside the program.
    static SqlRaw Raw(string text);
    /// Starts a transaction: `var t = Sql.Begin()?; provide (t) { … } (move t).Commit()?;`.
    static SqlTransaction Begin() needs Database fails SqlError;
    /// Adds a row with the members of a value. Members that are null are left to the column's default.
    static SqlDone Insert<[Derives(typeof(SqlRow))] T>(string table, T row) needs Database fails SqlError;
    /// A name of a table or column, for statements built by a program.
    static string Quote(string name);
    /// Brings the tables up to date: runs the scripts that this database has not seen, in order, each in its transaction.
    /// Add new scripts at the end and leave the old ones as they are.
    static int Migrate(params string[] scripts) needs Database fails SqlError;
}
```

## SqlCursor

Rows of a result, read in order. Keeps its connection until it is dropped.

```csharp
abstract class SqlCursor
{
    /// Names of the columns.
    List<string> Columns;
    /// Values of the current row.
    List<SqlValue> Row;
    /// Goes to the next row; false after the last.
    abstract mut bool Next() fails SqlError;
}
```

## SqlDatabase

A `Database` over any driver, with a limited number of connections opened as needed.

```csharp
layer SqlDatabase : Database
{
    /// `wait` is the longest time a statement waits for a free connection.
    SqlDatabase(move SqlDriver driver, int maxConnections = 8, TimeSpan? wait = null);
    /// Connections open and not in use.
    int IdleConnections { get; }
    SqlCursor Open(string text, SqlValue[] args, bool all) fails SqlError;
    SqlDone Execute(string text, SqlValue[] args) fails SqlError;
    void Script(string text) fails SqlError;
    SqlTransaction Begin() fails SqlError;
}
```

## SqlDone

What `Execute` did.

```csharp
readonly record struct SqlDone(long Changes, long LastId);
```

## SqlDriver

Opens connections to one database. This is what a new kind of database implements.

```csharp
abstract class SqlDriver
{
    abstract SqlSession Connect() fails SqlError;
}
```

## SqlError

Why a statement failed.

```csharp
class SqlError
{
    readonly SqlErrorKind Kind;
    /// The database's own code: SQLSTATE in PostgreSQL, the extended result code in SQLite. Empty when the error is not the database's.
    readonly string Code;
    readonly string Message;
    /// The statement involved; may be empty.
    readonly string Statement;
    SqlError(SqlErrorKind kind, string code, string message, string statement = "");
    string ToString();
}
```

## SqlErrorKind

```csharp
enum SqlErrorKind { Other, Connection, Syntax, Unique, ForeignKey, NotNull, Check, Busy, Conversion, ReadOnly, Cancelled }
```

## SqlRaw

Text that goes into a statement as it is.

```csharp
class SqlRaw
{
    readonly string Text;
}
```

## SqlRow

Rows as values of any type with `@derive(SqlRow)`: columns go to the members with their names. A number, a text or
another simple type takes the first column, and a tuple takes the columns in order.

```csharp
static class SqlRow { }
```

## SqlRowReader

Builds a value from the columns of a row.

```csharp
class SqlRowReader : IShapeReader<SqlError>
{
    SqlRowReader();
    mut void Load(List<string> names, move List<SqlValue> row);
    mut bool ReadNull() fails SqlError;
    mut bool ReadBool() fails SqlError;
    mut long ReadInt(long min, long max) fails SqlError;
    mut ulong ReadUInt(ulong max) fails SqlError;
    mut double ReadFloat() fails SqlError;
    mut char ReadChar() fails SqlError;
    mut string ReadText() fails SqlError;
    /// Enums are kept as their number or their name.
    mut int ReadChoice(Shape shape) fails SqlError;
    mut byte[]? ReadBytes() fails SqlError;
    mut void BeginSequence() fails SqlError;
    mut bool NextItem() fails SqlError;
    mut void BeginMap() fails SqlError;
    mut bool NextEntry() fails SqlError;
    mut void BeginRecord(Shape shape) fails SqlError;
    mut int NextMember(Shape shape) fails SqlError;
    mut int BeginCase(Shape sum) fails SqlError;
    mut void EndCase(Shape sum, int index) fails SqlError;
    mut SqlError Missing(Shape shape, int member);
    mut SqlError Invalid(Shape shape, string message);
}
```

## SqlRowWriter

Names and values of the members of a record.

```csharp
class SqlRowWriter : IShapeWriter
{
    List<string> Names;
    List<SqlValue> Values;
    string Problem;
    SqlRowWriter();
    mut void Null();
    mut void Bool(bool value);
    mut void Int(long value);
    mut void UInt(ulong value);
    mut void Float(double value);
    mut void Char(char value);
    mut void Text(string value);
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

## SqlRows<T>

Typed rows, read one at a time.

```csharp
class SqlRows<T>
{
    mut Option<T> Next() fails SqlError;
}
```

## SqlSession

One open connection. Handles made by `Share` are the same connection, which does one thing at a time.

```csharp
abstract class SqlSession
{
    abstract SqlSession Share();
    /// With `all`, everything may be read at once; otherwise a long result should come in parts.
    abstract SqlCursor Open(string text, SqlValue[] args, bool all) fails SqlError;
    abstract SqlDone Execute(string text, SqlValue[] args) fails SqlError;
    abstract void Script(string text) fails SqlError;
    /// False when the connection cannot be used again.
    abstract bool IsHealthy { get; }
}
```

## SqlText

A statement written as `$"select * from t where id = {id}"`: the values are kept apart from the text and never become part of it.
`{Sql.Name(table)}` and `{Sql.Raw(text)}` are the exceptions.

```csharp
class SqlText
{
    SqlText(int literalLength, int formattedCount);
    mut void AppendLiteral(string text);
    mut void AppendFormatted(move SqlValue value);
    mut void AppendFormatted(SqlRaw text);
    /// The statement with `?` for each value.
    string ToString();
}
```

## SqlTransaction

Statements that count together or not at all. Provide it to run functions inside it, then `Commit`; without that,
everything is undone when it goes out of scope.

```csharp
layer SqlTransaction : Database
{
    SqlCursor Open(string text, SqlValue[] args, bool all) fails SqlError;
    SqlDone Execute(string text, SqlValue[] args) fails SqlError;
    void Script(string text) fails SqlError;
    SqlTransaction Begin() fails SqlError;
    /// Makes the changes last. If this fails, nothing was changed.
    move void Commit() fails SqlError;
}
```

## SqlValue

A value that goes into a statement or comes out of a column. Numbers, text, `bool`, bytes, dates and their `T?` convert to it.

```csharp
enum SqlValue
{
    Null,
    Bool(bool Value),
    Int(long Value),
    Float(double Value),
    Text(string Value),
    Blob(byte[] Value);

    static implicit operator SqlValue(bool v) => SqlValue.Bool(v);
    static implicit operator SqlValue(long v) => SqlValue.Int(v);
    static implicit operator SqlValue(double v) => SqlValue.Float(v);
    static implicit operator SqlValue(string? v) => v == null ? SqlValue.Null : SqlValue.Text(v.Clone());
    static implicit operator SqlValue(byte[] v) => SqlValue.Blob(Bytes.Clone(v));
    static implicit operator SqlValue(DateTime v) => SqlValue.Text(v.ToString());
    static implicit operator SqlValue(bool? v) => v is bool x ? SqlValue.Bool(x) : SqlValue.Null;
    static implicit operator SqlValue(long? v) => v is long x ? SqlValue.Int(x) : SqlValue.Null;
    static implicit operator SqlValue(double? v) => v is double x ? SqlValue.Float(x) : SqlValue.Null;
    static implicit operator SqlValue(DateTime? v) => v is DateTime x ? SqlValue.Text(x.ToString()) : SqlValue.Null;

    bool IsNull => this is Null;
    SqlValue Clone() => this switch
    {
        Null => SqlValue.Null,
        Bool(var b) => SqlValue.Bool(b),
        Int(var n) => SqlValue.Int(n),
        Float(var f) => SqlValue.Float(f),
        Text(var s) => SqlValue.Text(s.Clone()),
        Blob(var b) => SqlValue.Blob(Bytes.Clone(b)),
    };
    string ToString() => this switch
    {
        Null => "null",
        Bool(var b) => b.ToString(),
        Int(var n) => n.ToString(),
        Float(var f) => f.ToString(),
        Text(var s) => s.Clone(),
        Blob(var b) => $"{b.Length} bytes",
    };
}
```

## Sqlite

SQLite, inside the program. Foreign keys are checked and `"text"` in double quotes is always a name.

```csharp
static class Sqlite
{
    /// Opens a database file.
    static SqlDatabase Open(string path) fails SqlError;
    static SqlDatabase Open(string path, SqliteOptions options) fails SqlError;
    /// An empty database that lives in memory as long as its layer, for tests and temporary work.
    static SqlDatabase Memory() fails SqlError;
}
```

## SqliteOptions

```csharp
class SqliteOptions
{
    bool ReadOnly;
    /// Makes the file when it does not exist.
    bool Create;
    /// Lets readers and one writer work at the same time. It adds two files beside the database.
    bool WriteAhead;
    /// Longest wait for another connection that holds the file.
    TimeSpan BusyTimeout;
    int MaxConnections;
    SqliteOptions();
}
```
