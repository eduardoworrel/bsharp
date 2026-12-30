namespace BSharp;

public static class Driver
{
    public static int Main(string[] args)
    {
        var errs = Frontend.Core.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
        foreach (var d in errs.Take(60)) Console.WriteLine(d);
        Console.WriteLine(errs.Count);
        return 0;
    }
}
