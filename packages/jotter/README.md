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
2026-12-31, Intel(R) Xeon(R) Processor @ 2.80GHz, 4 processors, Linux 6.18.44-fc-v5836. B# at 5177e75 with Ubuntu clang version 18.1.3 (1ubuntu1), .NET SDK 10.0.116 (JIT, tiered PGO), Newtonsoft.Json 13.0.4. 9 processes of 2 s for each number: median, and range in parentheses.

**Read into a tree and visit every value** (MB/s, more is better)

| | people, 6.9 MB | compat, 21.3 MB | countries, 3.1 MB |
|---|--:|--:|--:|
| Jotter | 185 (148 to 284) | 92 (68 to 140) | 74 (67 to 114) |
| `System.Text.Json` of B# | 109 (88 to 167) | 54 (45 to 66) | 59 (50 to 80) |
| Newtonsoft.Json | 25 (18 to 26) | 11 (10 to 13) | 10 (6 to 11) |
| Newtonsoft.Json, tuned GC | 53 (46 to 88) | 15 (10 to 21) | 20 (13 to 29) |
| System.Text.Json (.NET) | 40 (32 to 56) | 19 (17 to 22) | 15 (14 to 24) |
| System.Text.Json (.NET), tuned GC | 94 (66 to 129) | 31 (27 to 39) | 26 (22 to 42) |
| `JsonDocument` (.NET), read only | 218 (124 to 253) | 102 (81 to 159) | 46 (40 to 79) |
| `JsonDocument` (.NET), read only, tuned GC | 168 (112 to 254) | 114 (95 to 167) | 48 (41 to 80) |
| Newtonsoft.Json, looking for dates | 22 (17 to 25) |  |  |
| Newtonsoft.Json, looking for dates, tuned GC | 55 (46 to 64) |  |  |

**Write a tree** (MB/s, more is better)

| | people, 6.9 MB | compat, 21.3 MB | countries, 3.1 MB |
|---|--:|--:|--:|
| Jotter | 603 (396 to 730) | 306 (198 to 439) | 131 (114 to 188) |
| `System.Text.Json` of B# | 455 (302 to 650) | 243 (229 to 319) | 137 (104 to 198) |
| Newtonsoft.Json | 222 (182 to 283) | 122 (71 to 139) | 52 (44 to 77) |
| Newtonsoft.Json, tuned GC | 219 (132 to 283) | 85 (65 to 128) | 55 (41 to 85) |
| System.Text.Json (.NET) | 317 (306 to 480) | 231 (142 to 279) | 202 (143 to 263) |
| System.Text.Json (.NET), tuned GC | 372 (290 to 498) | 220 (145 to 282) | 180 (153 to 279) |

**Read into typed objects** (MB/s, more is better)

| | people, 6.9 MB |
|---|--:|
| Jotter | 246 (230 to 434) |
| `System.Text.Json` of B# | 290 (244 to 524) |
| Newtonsoft.Json | 78 (61 to 99) |
| Newtonsoft.Json, tuned GC | 135 (87 to 160) |
| System.Text.Json (.NET) | 132 (114 to 175) |
| System.Text.Json (.NET), tuned GC | 209 (115 to 267) |
| System.Text.Json (.NET), source generator | 148 (112 to 182) |
| System.Text.Json (.NET), source generator, tuned GC | 158 (126 to 232) |

**Write typed objects** (MB/s, more is better)

| | people, 6.9 MB |
|---|--:|
| Jotter | 442 (352 to 705) |
| `System.Text.Json` of B# | 640 (557 to 988) |
| Newtonsoft.Json | 222 (167 to 254) |
| Newtonsoft.Json, tuned GC | 173 (147 to 202) |
| System.Text.Json (.NET) | 294 (267 to 407) |
| System.Text.Json (.NET), tuned GC | 322 (276 to 403) |
| System.Text.Json (.NET), source generator | 300 (280 to 368) |
| System.Text.Json (.NET), source generator, tuned GC | 280 (251 to 322) |

**Read into a tree and visit every value** (peak memory of a process that does it once, MiB, less is better)

| | people, 6.9 MB | compat, 21.3 MB | countries, 3.1 MB |
|---|--:|--:|--:|
| Jotter | 36 (36 to 36) | 164 (164 to 164) | 29 (29 to 29) |
| `System.Text.Json` of B# | 61 (61 to 61) | 276 (276 to 276) | 64 (64 to 64) |
| Newtonsoft.Json | 125 (124 to 125) | 535 (534 to 542) | 114 (114 to 114) |
| Newtonsoft.Json, tuned GC | 125 (125 to 126) | 557 (556 to 557) | 120 (120 to 120) |
| System.Text.Json (.NET) | 93 (93 to 93) | 344 (344 to 344) | 93 (93 to 93) |
| System.Text.Json (.NET), tuned GC | 98 (97 to 98) | 357 (357 to 357) | 93 (93 to 93) |
| `JsonDocument` (.NET), read only | 58 (58 to 58) | 95 (95 to 95) | 51 (51 to 51) |
| `JsonDocument` (.NET), read only, tuned GC | 58 (58 to 58) | 139 (139 to 139) | 51 (51 to 51) |
| Newtonsoft.Json, looking for dates | 125 (124 to 125) |  |  |
| Newtonsoft.Json, looking for dates, tuned GC | 125 (125 to 125) |  |  |

**Read into typed objects** (peak memory of a process that does it once, MiB, less is better)

| | people, 6.9 MB |
|---|--:|
| Jotter | 24 (24 to 24) |
| `System.Text.Json` of B# | 24 (24 to 24) |
| Newtonsoft.Json | 77 (77 to 77) |
| Newtonsoft.Json, tuned GC | 96 (95 to 96) |
| System.Text.Json (.NET) | 57 (57 to 57) |
| System.Text.Json (.NET), tuned GC | 57 (57 to 57) |
| System.Text.Json (.NET), source generator | 56 (56 to 56) |
| System.Text.Json (.NET), source generator, tuned GC | 56 (56 to 56) |

**A whole short program** (reads `bench/small.json`, changes a number, writes it indented; 30 starts)

| | ms | peak MiB |
|---|--:|--:|
| Jotter | 2.1 (1.6 to 4.6) | 2.4 |
| Newtonsoft.Json, JIT | 144.4 (108.0 to 196.4) | 34.8 |
| System.Text.Json (.NET), JIT | 91.5 (66.9 to 114.1) | 32.5 |
| Newtonsoft.Json, Native AOT | 9.0 (7.0 to 13.7) | 12.4 |
| System.Text.Json (.NET), Native AOT | 8.8 (6.7 to 16.3) | 11.9 |
<!-- /results -->

How to read this:

- B# has no garbage collector: a tree is freed when it goes away, and that time is in these numbers.
- Newtonsoft.Json gets a `string` and the others UTF-8, the form that each reads best. Opening the file is not counted.
- `JsonDocument` is not a tree that can be changed, and it does not make a string until it is asked for one.
- "Tree" is `JToken` in Newtonsoft.Json and Jotter, `JsonNode` in System.Text.Json and `JsonValue` in B#. Newtonsoft.Json has `DateParseHandling.None`, except where the table says that it looks for dates.

What the numbers say:

- Against Newtonsoft.Json, Jotter reads a tree about 7 to 8 times as fast (3.5 to 6 times with the tuned GC), writes one about 2.5 times as fast, and needs a quarter to a third of the memory. Typed objects are read about 3 times as fast (1.8 with the tuned GC) and written twice as fast.
- Jotter is not always first. `System.Text.Json` of .NET writes the coordinates of `countries` faster (202 against 131 MB/s). `JsonDocument` reads `people` and `compat` faster, and `compat` in less memory, because it only makes an index of the text. For typed objects, `System.Text.Json` of B# is faster than Jotter in both directions: use Jotter for the API, the lenient reading and the settings, not to gain speed over it.
- The machine is a shared virtual one and the ranges are wide, up to twice between the slowest and the fastest process. Differences below about 30% should not be read as a result.
