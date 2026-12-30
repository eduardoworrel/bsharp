# Regular expressions

```csharp
using System.Text.RegularExpressions;

var mail = new Regex(@"(?<user>[\w.]+)@(\w+)\.com");
if (mail.Match(text) is Some(var m)) Console.WriteLine($"{m["user"]} at byte {m.Index}");
foreach (var m in mail.Matches(text)) Console.WriteLine(m.Value);
string hidden = mail.Replace(text, "${user}@…");
string shorter = mail.Replace(text, m => m.Value.Slice(0, 1).Clone());
var parts = new Regex(@"\s*,\s*").Split(line);
```

`new Regex(…)` is for patterns written in the program: a wrong one ends it. A pattern that comes from outside goes through `Regex.Parse(pattern)?`, which fails with `RegexError` and says where the problem is.

A `Match` borrows the text and the pattern. `m[1]` and `m["name"]` are `view string?`, null for a group that did not take part; `Span` gives positions, in bytes.

## Time

Matching follows every alternative at once, so the time grows with the text and no pattern explodes. Look-around (`(?=…)`, `(?!…)`, `(?<=…)`, `(?<!…)`), atomic groups (`(?>…)`, `a++`) and references (`\1`, `\k<name>`) need the other method, which tries one alternative at a time and can take very long on some texts. `IsLinear` tells which one a pattern uses: check it before accepting patterns from outside.

## Differences from .NET

- `\d` is `0` to `9`. Use `\p{Nd}` for every script.
- Groups are numbered from left to right, named or not.
- `.` and sets match whole characters, never half of one.
- When a repetition can match nothing, as in `(a|\b)+`, it goes on while it can take characters. .NET may stop at the empty turn, or report that turn as the group's text.
- `Split` leaves out the text of groups.
- There are no conditional groups, balancing groups, `RightToLeft` or `\p{IsGreek}` blocks. Counted repetitions go up to 1000.
