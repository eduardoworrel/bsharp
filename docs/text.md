# Text

`string` is UTF-8 and immutable. `char` is a whole Unicode character, never half of one. `Length` and every position count bytes; `CharCount` counts characters.

```csharp
string s = "olá";
s.Length            // 4
s.CharCount         // 3
s[0]                // a byte
foreach (char c in s) { … }
s.Chars().Reverse().Join("")   // "álo"; Chars() has every query method
```

## Views

Methods that only choose a part of a text return a `view string`, which copies nothing and keeps the text borrowed: `s[2..]`, `Substring`, `Slice`, `Trim`, `TrimStart`, `TrimEnd`, `TrimPrefix`, `TrimSuffix`, `Split`, `SplitOnce`, `Lines`, `Words`. Use `.Clone()` to keep the part longer than the text.

```csharp
if (line.SplitOnce("=") is Some(var (key, value))) config.Set(key.Trim().Clone(), value.Trim().Clone());
foreach (var word in text.Words()) counts.GetOrAddClone(word, 0)++;
```

`Lines` and `Words` read as they go; `Split` returns a list. A range that cuts a character in half gives a view that is not valid text on its own, so take positions from `IndexOf` or the methods above.

## Characters and case

`char.IsLetter`, `IsUpper`, `IsNumber`, `IsPunctuation`, `IsWhiteSpace` and the others follow the Unicode categories. `ToUpper`, `ToLower`, `EqualsIgnoreCase` and `CompareIgnoreCase` map one character to one character and depend on no language: `ß` stays `ß` in upper case, and `İ` is not treated as in Turkish. `CompareTo` and sorting follow character order.

For patterns, see [regular expressions](regex.md); for formats of numbers and dates, [numbers and dates](numbers.md).

## One character, many ways to write it

Texts are compared byte by byte, so `é` written as one character differs from `e` followed by an accent. `Normalize()` gives one way of writing, for keys, searches and comparisons of text that comes from outside. The forms are those of .NET: `FormC` (the default) joins letters and marks, `FormD` separates them, and `FormKC` and `FormKD` also replace variants, such as `ﬁ` by `fi`.

What people see as one character can also be several: `Graphemes()` goes through them as views, so a family emoji, a flag or a letter with accents is one item. Use it to count, cut or reverse text for display.

```csharp
"e\u0301" == "é"                  // false
"e\u0301".Normalize() == "é"      // true
"👍🏽🇧🇷".CharCount                 // 4
"👍🏽🇧🇷".Graphemes().Count()       // 2
```

## Bytes

`ToBytes()` copies the UTF-8 bytes. `string.FromBytes(bytes)` fails with `FormatError` when they are not valid UTF-8, so a `string` always holds valid text.

## Building

A type with `[InterpolatedStringHandler]` can receive a `$"..."` part by part, as in C#. `[InterpolatedStringHandlerArgument("level")]` on the parameter also gives its constructor other arguments of the call (`""` is the object that has the method), and a last `out bool` says whether the parts are evaluated at all.

`StringBuilder` appends in place, and has `AppendJoin`, `Insert`, `Remove`, `Replace` and `Truncate`. `string.Format("{0,8:F2}", x)` takes the same width and format as `$"{x,8:F2}"`; prefer interpolation, which the compiler checks. A format that names a missing argument ends the program.

`eng/unicode_categories.py`, `eng/unicode_normalize.py` and `eng/unicode_graphemes.pl` generate the tables in `runtime/`.

## Identifiers

`Guid.NewGuid()` gives a random identifier and `Guid.CreateVersion7()` one that starts with the time, so that new ones sort after old ones. Both need the `Random` service, so a test with `SeededRandom` always gets the same ones. `Guid.Parse` reads them, and JSON and SQL carry them as text. `ToBytes()` keeps the order of the text, as RFC 9562 asks; `ToByteArray()` of .NET swaps the first three groups.
