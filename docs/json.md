# JSON

```csharp
using System.Text;

@derive(Json)
record Order(int Id, string Customer, List<Line> Lines, DateTime? Paid = null);
@derive(Json)
record Line(string Product, int Quantity);

string text = Json.Write(order);
var order = Json.Parse<Order>(text)?;
```

- A value goes straight to text and back. A wrong type or a missing member is a `JsonError` with its line and column. Keys that match no member are ignored unless `RejectUnknown` is set.
- `JsonOptions` has indentation, `Camel` or `Snake` names, and leaving out null members. `[JsonName("...")]` names one member.
- An `enum` with values inside becomes `{"Circle": {"Radius": 2}}`; with `[JsonTag("type")]` on it, `{"type": "Circle", "Radius": 2}`. A plain `enum` is its name.
- `byte[]` is base64 text, and a list of numbers is accepted too.
- `DateTime` is ISO text and `TimeSpan` an ISO duration such as `PT1M30S`.

## Without a type

`JsonValue` holds any JSON, alone or as a member of a derived type:

```csharp
var v = Json.Parse<JsonValue>(text)?;
string city = v["address"]["city"].AsText() ?? "unknown";

var body = JsonValue.Object();
body.Set("ok", true);
Console.WriteLine(body.ToString());
```

What is not there is a null value, so a path never fails. Whole numbers of up to 64 bits are kept exactly. `To<T>()` and `JsonValue.From(value)` go between a value and a type.

## Newtonsoft.Json

[Jotter](../packages/jotter/README.md) is a package with the API of Newtonsoft.Json (`JsonConvert`, `JObject`, JSONPath, merging), rewritten in B#. It also reads what is not strictly JSON, such as comments and names without quotes.

A reader or writer of another format can use the fast steps of this library through `JsonText`: finding the end of a text, reading a number, quoting.

## In HTTP

`HttpResponse.Json(value)`, `HttpRequest.Json("POST", url, value)` and `ReadJson<T>()` on requests and responses.
