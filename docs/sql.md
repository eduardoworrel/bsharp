# SQL

`System.Data` runs statements on SQLite and PostgreSQL. SQLite is built into the program; PostgreSQL is reached over the network without other libraries.

```csharp
using System.Data;

@derive(SqlRow)
record User(long Id, string Name, int? Age);

static List<User> Adults() needs Database fails SqlError
    => Sql.Query<User>("select id, name, age from users where age >= ? order by name", 18)?;

provide (Sqlite.Open("app.db")?) { foreach (var u in Adults()?) Console.WriteLine(u.Name); }
provide (Postgres.Open("postgres://me:secret@db.example.com/app?sslmode=verify-full")?) { Adults()?; }
```

`Database` is a service: a function that touches the database says so in its signature, and a test provides `Sqlite.Memory()`.

## Statements

- Each `?` stands for the next value, which never becomes part of the statement's text. In PostgreSQL, `$1` works too, and `??` is the operator `?`.
- Values can also be written in place: `` Sql.Query<User>($"select * from users where id = {id}") `` keeps `id` apart from the text, as a `?` does. `{Sql.Name(column)}` puts a name there and `{Sql.Raw(text)}` anything. When everything between braces is a constant `string`, C# makes it plain text before `Sql` sees it: use `?` for those.
- `Query` gives every row, `First` the first one, and `Rows` one at a time for long results.
- `Execute` says how many rows changed. `LastId` exists only in SQLite; in PostgreSQL ask with `returning id`.
- `Script` runs several statements separated by `;`, without values.
- `Insert("users", value)` adds a row from a value's members. Null members are left to the column's default.

## Rows

`@derive(SqlRow)` reads a row into a record or class. Tuples, numbers, text and other simple types need no declaration.

- `AgeGroup` matches the columns `AgeGroup` and `age_group`; `[Column("e_mail")]` gives another name.
- A column that a member needs and is not there, or a value that does not fit it, is a `SqlError` that names it. Extra columns are ignored.
- Enums are kept by name, `DateTime` as ISO text or a PostgreSQL timestamp, `byte[]` as bytes and other lists as PostgreSQL arrays, whose text SQLite keeps as it is.
- PostgreSQL's `numeric` and other types without a counterpart arrive as text.

## Transactions

```csharp
var t = Sql.Begin()?;
provide (t)
{
    Sql.Execute("update accounts set balance = balance - ? where id = ?", 10, from)?;
    Sql.Execute("update accounts set balance = balance + ? where id = ?", 10, to)?;
}
(move t).Commit()?;
```

A transaction is a `Database`, so functions work the same inside it. Without `Commit`, by an error or an early return, everything is undone. A transaction begun inside another can be undone alone.

`Sql.Migrate(script1, script2, …)` runs the scripts that the database has not seen, each in a transaction. Add new ones at the end.

## Errors and connections

`SqlError.Kind` tells apart what a program usually handles, such as `Unique`, `ForeignKey`, `Busy` and `Connection`. `Code` has the database's own code.

Tasks share a `Database`. Each statement takes a free connection, up to `MaxConnections`, and a connection that breaks is replaced. A statement on a broken connection is not repeated, because it may have run.

`PostgresOptions.Tls` is `Prefer` by default, which encrypts when the server can but does not check who it is. Over a network that you do not control, use `Verify` or `sslmode=verify-full`.

A new kind of database derives from `SqlDriver`, `SqlSession` and `SqlCursor`, and gets the pool, transactions and typed rows.

`eng/postgres-tests.sh` runs the PostgreSQL tests on a temporary server.
