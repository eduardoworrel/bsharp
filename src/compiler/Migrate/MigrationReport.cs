using System.Text;

namespace BSharp.Migrate;

/// <summary>What was converted, what may behave in another way and what is left for a person.</summary>
public static class MigrationReport
{
    private static string Count(int n, string one) => $"{n} {one}{(n == 1 ? "" : "s")}";

    private static string Summary(MigrationResult r)
    {
        int decisions = r.Decisions.Count(), checks = r.Checks.Count();
        return $"{r.Ready} of {Count(r.Functions, "function")} ready, {Count(decisions, "decision")} to make, {Count(checks, "place")} to check. "
            + (r.Compiles ? "The result compiles." : "The result does not compile until the decisions are made.");
    }

    /// <summary>Differences that no single place shows.</summary>
    private static IEnumerable<string> General(MigrationResult r)
    {
        if (r.Arithmetic > 0) yield return $"{Count(r.Arithmetic, "operation")} on whole numbers: one that does not fit ends the program, where C# would go on with a wrong number. Where wrapping around looked intended, `unchecked` was written.";
        yield return "An index out of range, a missing key and a division by zero end the program with a message. They are not errors that `catch` receives.";
        yield return "Numbers and dates are written and read the same on every machine, as with `CultureInfo.InvariantCulture`.";
    }

    public static string Short(MigrationResult r, string? folder)
    {
        var s = new StringBuilder();
        foreach (var n in r.Notes)
        {
            s.Append($"{n.From}:{n.FromLine}: {(n.Kind == FindingKind.Decision ? "decide" : "check")}: {n.Reason}\n");
            if (n.Advice != null) s.Append($"  help: {n.Advice}\n");
        }
        if (r.Arithmetic > 0) s.Append($"check: {General(r).First()}\n");
        if (r.Notes.Count > 0 || r.Arithmetic > 0) s.Append('\n');
        s.Append(Summary(r)).Append('\n');
        if (folder != null) s.Append($"written to {folder}\n");
        return s.ToString();
    }

    public static string Full(MigrationResult r, CSharpInput input)
    {
        var s = new StringBuilder($"# From C# to B#: {input.Name}\n\n{Summary(r)}\n");
        if (input.Packages.Count > 0)
            s.Append($"\nThe C# project also uses {string.Join(", ", input.Packages.Select(p => $"`{p}`"))}. B# can call .NET libraries: see docs/dotnet.md.\n");
        void Table(string title, string about, IEnumerable<MigrationNote> notes)
        {
            var all = notes.ToList();
            if (all.Count == 0) return;
            s.Append($"\n## {title}\n\n{about}\n");
            foreach (var file in all.GroupBy(n => (n.From, n.To)))
            {
                s.Append($"\n### {file.Key.From}, now src/{file.Key.To.Replace('\\', '/')}\n\n");
                foreach (var same in file.GroupBy(n => (n.Reason, n.Advice)))
                    s.Append($"- {(same.Count() == 1 ? "Line" : "Lines")} {string.Join(", ", same.Select(n => n.FromLine == n.ToLine ? $"{n.ToLine}" : $"{n.ToLine} (C#: {n.FromLine})"))}: {same.Key.Reason}.{(same.Key.Advice is { } advice ? $" What to do: {advice}." : "")}\n");
            }
        }
        Table("To decide", "The C# is still there, under a `TODO(migrate)` comment. Lines are those of the B# file.", r.Decisions);
        Table("To check", "Converted, and it may behave in another way.", r.Checks);
        s.Append("\n## Everywhere\n\n");
        foreach (var g in General(r)) s.Append($"- {g}\n");
        return s.ToString();
    }
}
