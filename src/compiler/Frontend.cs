using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace BSharp;

/// <summary>Do fonte .bs até a compilação ligada do Roslyn.</summary>
public static class Frontend
{
    public static readonly CSharpParseOptions ParseOptions = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None)
        .WithFeatures([new("bsharp", "true")]);

    private static readonly CSharpCompilationOptions Options = new(
        OutputKind.ConsoleApplication, allowUnsafe: true, checkOverflow: true, nullableContextOptions: NullableContextOptions.Enable,
        concurrentBuild: true, specificDiagnosticOptions: Suppressed.Select(id => KeyValuePair.Create(id, ReportDiagnostic.Suppress))
            .Concat(NullErrors.Select(id => KeyValuePair.Create(id, ReportDiagnostic.Error))));

    // Avisos do C# que não fazem sentido no B# (cópia de ponteiro genérico, extern sem DllImport, código após `return` inserido...).
    private static IEnumerable<string> Suppressed => ["CS8500", "CS0626", "CS0162", "CS0649", "CS0169", "CS0660", "CS0661", "CS8981", "CS0465", "CS0414", "CS0824", "CS8019", "CS0436", "CS0108", "CS0114", "CS1701", "CS8509"];
    // Nulo é verificado: desreferenciar T? sem testar não compila.
    private static IEnumerable<string> NullErrors => ["CS8600", "CS8601", "CS8602", "CS8603", "CS8604", "CS8625", "CS8629", "CS8618"];

    public static SyntaxTree Parse(string text, string path) => CSharpSyntaxTree.ParseText(SourceText.From(text, System.Text.Encoding.UTF8), ParseOptions, path);

    private static readonly Lazy<CSharpCompilation> s_core = new(() =>
        CSharpCompilation.Create("bsharp.core", LibraryFiles().Select(f => Parse(File.ReadAllText(f), f)), options: Options.WithOutputKind(OutputKind.DynamicallyLinkedLibrary)));

    public static CSharpCompilation Core => s_core.Value;

    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        if (Environment.GetEnvironmentVariable("BSHARP_HOME") is { Length: > 0 } home) return home;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "lib", "System")) && Directory.Exists(Path.Combine(d.FullName, "runtime"))) return d.FullName;
        throw new InvalidOperationException("instalação do B# não encontrada; defina BSHARP_HOME");
    }

    private static IEnumerable<string> LibraryFiles() => Directory.EnumerateFiles(Path.Combine(Root, "lib"), "*.bs", SearchOption.AllDirectories).Order(StringComparer.Ordinal);

    public static CSharpCompilation Create(string name, IEnumerable<SyntaxTree> trees, OutputKind kind = OutputKind.ConsoleApplication)
        => CSharpCompilation.Create(name, trees, [Core.ToMetadataReference()], Options.WithOutputKind(kind));
}
