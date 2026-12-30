# System.Text.RegularExpressions

## Match

Where a pattern matched. Borrows the text and the pattern.

```csharp
class Match
{
    view string Value { get; }
    /// Byte of the text where the match starts.
    int Index { get; }
    int Length { get; }
    /// Byte of the text after the match.
    int End { get; }
    string ToString();
    /// Text of a group, or null if it did not take part. A group inside a repetition keeps its last turn.
    view string? this[int group] { get; }
    /// Text of a named group. A name the pattern does not have ends the program.
    view string? this[string name] { get; }
    /// Where a group starts and ends.
    Option<(int Start, int End)> Span(int group);
    Option<(int Start, int End)> Span(string name);
    /// The text around the match.
    view string Before { get; }
    view string After { get; }
}
```

## Regex

A compiled pattern. It never changes, so tasks can share it.

The syntax is that of .NET, without conditional groups, balancing groups and right-to-left matching.
Time grows in proportion to the text, whatever the pattern, unless `IsLinear` is false.

```csharp
class Regex
{
    readonly RegexOptions Options;
    /// For patterns written in the program: one that is not valid ends it. Use `Parse` for a pattern that comes from outside.
    Regex(string pattern, RegexOptions options = RegexOptions.None);
    /// Compiles a pattern that may be wrong, such as one a person typed.
    static Regex Parse(string pattern, RegexOptions options = RegexOptions.None) fails RegexError;
    /// The pattern text.
    string ToString();
    /// False for patterns with look-around, atomic groups or references to groups: those try one way at a time, and some
    /// texts can make them take very long. Check it before running a pattern from outside over a long text.
    bool IsLinear { get; }
    /// Number of groups, counting the whole match as group 0.
    int GroupCount { get; }
    /// Number of a named group, or -1.
    int GroupNumber(string name);
    Seq<view string> GroupNames();
    bool IsMatch(string text);
    /// The first match, starting the search at a position of the text.
    Option<Match> Match(string text, int start = 0);
    /// Every match, from left to right, without overlaps. Each one is found when it is asked for.
    Seq<Match> Matches(string text);
    int Count(string text);
    /// Replaces the matches. `$1`, `${name}` and `$0` stand for groups, and `$$` for a dollar.
    string Replace(string text, string with, int count = int.MaxValue);
    /// Replaces each match with what the function returns.
    string Replace(string text, Func<Match, string> with, int count = int.MaxValue);
    /// The parts of the text between the matches.
    List<view string> Split(string text);
    /// A pattern that matches exactly this text.
    static string Escape(string text);
}
```

## RegexError

Why a pattern is not valid.

```csharp
class RegexError
{
    readonly string Pattern;
    readonly string Message;
    /// Byte of the pattern where the problem is.
    readonly int Position;
    RegexError(move string pattern, move string message, int position);
    string ToString();
}
```

## RegexOptions

```csharp
enum RegexOptions
{
    None = 0,
    IgnoreCase = 1,
    /// `^` and `$` also match at the start and end of each line.
    Multiline = 2,
    /// `.` also matches a line feed.
    Singleline = 4,
    /// White space in the pattern is ignored and `#` starts a comment.
    IgnorePatternWhitespace = 8,
    /// Groups without a name do not capture.
    ExplicitCapture = 16,
}
```
