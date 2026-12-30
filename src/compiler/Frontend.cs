using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace BSharp;

/// <summary>From .bs source to a bound Roslyn compilation.</summary>
public static class Frontend
{
    public static readonly CSharpParseOptions ParseOptions = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None)
        .WithFeatures([new("bsharp", "true"), new("FileBasedProgram", "true")]);

    private static readonly CSharpCompilationOptions Options = new(
        OutputKind.ConsoleApplication, allowUnsafe: true, checkOverflow: true, nullableContextOptions: NullableContextOptions.Enable,
        concurrentBuild: true, specificDiagnosticOptions: Suppressed.Select(id => KeyValuePair.Create(id, ReportDiagnostic.Suppress))
            .Concat(NullErrors.Select(id => KeyValuePair.Create(id, ReportDiagnostic.Error))));

    // C# warnings that make no sense in B# (generic pointer copy, extern without DllImport, code after an inserted `return`...).
    private static IEnumerable<string> Suppressed => ["CS8500", "CS0626", "CS0162", "CS0649", "CS0169", "CS0660", "CS0661", "CS8981", "CS0465", "CS0414", "CS0824", "CS8019", "CS0436", "CS0108", "CS0114", "CS1701"];
    // Null is checked: dereferencing T? without a test does not compile.
    private static IEnumerable<string> NullErrors => ["CS8600", "CS8601", "CS8602", "CS8603", "CS8604", "CS8625", "CS8629", "CS8618", "CS8655", "CS8847",
        // The same, for the parts of a type: `List<string?>` is not `List<string>`, and an override or a lambda keeps what it promised.
        "CS8597", "CS8605", "CS8607", "CS8608", "CS8609", "CS8610", "CS8611", "CS8612", "CS8613", "CS8614", "CS8615", "CS8616", "CS8617", "CS8619", "CS8620", "CS8621", "CS8622", "CS8624",
        "CS8631", "CS8633", "CS8634", "CS8643", "CS8644", "CS8645", "CS8667", "CS8670", "CS8714", "CS8762", "CS8764", "CS8765", "CS8766", "CS8767", "CS8768", "CS8769", "CS8774", "CS8775", "CS8777", "CS8819", "CS9264",
        // A switch expression covers every case.
        "CS8509", "CS8524", "CS8846"];

    public static SyntaxTree Parse(string text, string path) => CSharpSyntaxTree.ParseText(SourceText.From(text, System.Text.Encoding.UTF8), ParseOptions, path);

    private static readonly Lazy<CSharpCompilation> s_core = new(() =>
        CSharpCompilation.Create("bsharp.core", LibraryFiles().AsParallel().AsOrdered().Select(f => Parse(File.ReadAllText(f), f)), options: Options.WithOutputKind(OutputKind.DynamicallyLinkedLibrary)));

    public static CSharpCompilation Core => s_core.Value;
    public static Compilation Library => Core;

    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        if (Environment.GetEnvironmentVariable("BSHARP_HOME") is { Length: > 0 } home) return home;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "lib", "System")) && Directory.Exists(Path.Combine(d.FullName, "runtime"))) return d.FullName;
        throw new InvalidOperationException("B# installation not found; set BSHARP_HOME");
    }

    private static IEnumerable<string> LibraryFiles() => Directory.EnumerateFiles(Path.Combine(Root, "lib"), "*.bs", SearchOption.AllDirectories).Order(StringComparer.Ordinal);

    /// <summary>Namespaces every program sees without asking.</summary>
    private static readonly SyntaxTree s_usings = Parse("global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Text; global using System.Threading; global using System.Threading.Tasks; global using Dotnet; global using static Globals; internal static partial class Globals { }", "<usings>");

    public static CSharpCompilation Create(string name, IEnumerable<SyntaxTree> trees, OutputKind kind = OutputKind.ConsoleApplication, IReadOnlyList<CSharpCompilation>? references = null)
        => CSharpCompilation.Create(name, [.. trees, s_usings], [Core.ToMetadataReference(), .. (references ?? []).Select(r => r.ToMetadataReference())], Options.WithOutputKind(kind));
}
