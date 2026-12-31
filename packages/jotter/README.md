# Jotter

JSON for B#, with the API that users of Newtonsoft.Json know: `JsonConvert`, `JObject`, `JArray`, `JToken`, `JsonTextReader`, `JsonTextWriter`, `SelectToken` with JSONPath, merging, naming strategies and the usual settings.

Jotter is a rewrite in B# of part of [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) 13.0.4 by James Newton-King, used under its MIT license ([LICENSE](LICENSE)). It is a separate project: it is not made, supported or endorsed by the author of Newtonsoft.Json, and mistakes in it are ours.

```toml
[dependencies]
jotter = { path = "packages/jotter" }
```

```csharp
using Jotter;
using Jotter.Linq;

@derive(Json)
record Line(string Item, int Count, [JsonProperty("unit_price")] double Price);
@derive(Json)
record Order(int Id, List<Line> Lines, string? Note = null);

string text = JsonConvert.SerializeObject(order, Formatting.Indented);
var order = JsonConvert.DeserializeObject<Order>(text)?;

var o = JObject.Parse(text)?;
int count = (int)o["Lines"]![0]!["Count"]!;
o["Note"] = "paid";
o.Edit("Lines").Edit(0)["Count"] = 7;
foreach (var item in o.SelectTokens("$.Lines[?(@.Count > 2)].Item")?) Console.WriteLine(item);
```

## The main difference: no reflection

Newtonsoft.Json looks at a type while the program runs. B# has no reflection at run time. `@derive(Json)` on a type makes the compiler write its conversion, so:

- A type without `@derive(Json)`, or with a member that JSON cannot hold, is an error when the program is compiled, at that member.
- Only what is used is in the program, and a conversion does no lookup of types.
- A type that belongs to somebody else and does not derive `Json` cannot be converted. The original can do that.
- A member that is not nullable and has no initial value has to be in the JSON. That takes the place of `Required`.

Failures are values: methods say `fails JsonException`, and `?` passes the error on. Messages, paths, lines and positions are those of the original. Using the writer wrongly, such as closing an array that is not open, stops the program instead.

## What is different

| Newtonsoft.Json | Jotter |
|---|---|
| `Parent`, `Next`, `Path`, `Replace` of a token | A tree owns its tokens, so a token does not know where it is. `Edit(name)` changes a child in place. A tree cannot contain itself. |
| `ReferenceLoopHandling`, `PreserveReferencesHandling` | Not needed: values cannot form a cycle |
| `TypeNameHandling` | `[JsonTag("type")]` on an `enum` with values. Only the cases it declares can be created, so a document cannot choose any type. |
| `JsonConverter` | `IShaped<T>` on the type |
| `StringEnumConverter` | `StringEnums = true` in the settings; `[EnumMember(Value = "...")]` works |
| `ContractResolver` | `NamingStrategy` in the settings |
| `[JsonIgnore]` | `[Skip]` |
| `DateParseHandling.DateTime` by default | `None` by default: text stays text in a tree. A `DateTime` member is read either way. |
| `TimeSpan` as `00:01:30` | `PT1M30S` in typed objects |
| A property is a token (`JProperty`), also for `$..[?()]` | It is a name and a value |
| Empty text for an `int?` is null, `null` text for a class is null | An error, unless the type is optional |
| `$['a','b']` with `errorWhenNoMatch` always fails | It fails when a name is missing |

Not covered: `new Date(...)` constructors, `[JsonExtensionData]`, `Order`, error handlers and serialization callbacks, `JTokenReader` and `JTokenWriter`, `TraceWriter`, XML, BSON, Schema, asynchronous methods, and reading while the text arrives: the reader takes the whole text, and the writer keeps what it writes until `Flush`.

## How it is checked

- `bsharp test packages/jotter` runs the tests ported from the original, and property tests: random trees and objects are read back as they were written, and the quick way of reading agrees with the careful one on broken text too.
- `python3 packages/jotter/compare/run.py` asks Newtonsoft.Json and Jotter the same questions, some written by hand and most of them changed at random: reading, positions, error messages, paths, merging, names and typed objects. It fails on any difference that is not in its list, and prints how many times each listed one appears.

## Speed

`python3 packages/jotter/bench/run.py --write` measures again. The documents are downloaded and checked against their SHA-256. "Tuned GC" is .NET without the concurrent collector and with a first generation of 64 MB (`DOTNET_gcConcurrent=0`, `DOTNET_GCgen0size=0x4000000`), which is faster here than what .NET does by default.

<!-- results -->
<!-- /results -->

How to read this:

- B# has no garbage collector: a tree is freed when it goes away, and that time is in these numbers.
- Newtonsoft.Json gets a `string` and the others UTF-8, the form that each reads best. Opening the file is not counted.
- `JsonDocument` is not a tree that can be changed, and it does not make a string until it is asked for one.
- "Tree" is `JToken` in Newtonsoft.Json and Jotter, `JsonNode` in System.Text.Json and `JsonValue` in B#. Newtonsoft.Json has `DateParseHandling.None`, except where the table says that it looks for dates.
