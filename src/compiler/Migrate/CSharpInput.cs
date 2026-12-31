using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Migrate;

/// <summary>C# to convert, bound with the C# rules and the .NET libraries it uses.</summary>
public sealed class CSharpInput
{
    public required CSharpCompilation Compilation { get; init; }
    /// <summary>The files to convert, without what the build adds.</summary>
    public required IReadOnlyList<SyntaxTree> Trees { get; init; }
    public string Name { get; init; } = "program";
    /// <summary>Paths of the result are relative to this folder.</summary>
    public string Root { get; init; } = "";
    /// <summary>NuGet packages and other projects, as the project names them.</summary>
    public IReadOnlyList<string> Packages { get; init; } = [];
    public bool Checked { get; init; }

    private static readonly string[] s_implicit = ["System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading", "System.Threading.Tasks"];

    /// <summary>Loose files or a text. They see the namespaces that a new project sees without asking.</summary>
    public static CSharpInput FromTexts(IReadOnlyList<(string Path, string Text)> files, string root, string name)
    {
        var options = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None).WithFeatures([new("FileBasedProgram", "true")]);
        var trees = files.Select(f => Parse(f.Text, f.Path, options)).ToList();
        var problems = new List<Diag>();
        var net = Dotnet.DotnetReferences.Resolve(trees, problems);
        if (problems.Count > 0) throw new CliError(problems[0].Message + (problems[0].Hint is { } h ? "; " + h : ""));
        var usings = Parse(string.Concat(s_implicit.Select(n => $"global using {n};")), "<usings>", options);
        return Bind(trees, usings, net.Assemblies, name, root, [], false);
    }

    /// <summary>A project, read by MSBuild itself: it runs what the project's build files say, as `dotnet build` does.</summary>
    public static CSharpInput FromProject(string file)
    {
        file = Path.GetFullPath(file);
        var dir = Path.GetDirectoryName(file)!;
        JsonNode Ask(params string[] arguments)
        {
            var (code, output, error) = Processes.Capture("dotnet", ["msbuild", file, "-nologo", .. arguments], new Dictionary<string, string> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1" });
            int start = output.IndexOf('{');
            if (code != 0 || start < 0) throw new CliError($"`dotnet` could not read {Projects.Display(file)}:\n{(output + error).Trim()}");
            return JsonNode.Parse(output[start..])!;
        }
        var frameworks = Ask("-getProperty:TargetFramework,TargetFrameworks,NETCoreAppMaximumVersion")["Properties"]!;
        string[] target = (string?)frameworks["TargetFramework"] is { Length: > 0 } || (string?)frameworks["TargetFrameworks"] is not { Length: > 0 } several ? []
            : Framework(several, (string?)frameworks["NETCoreAppMaximumVersion"]) is var one ? [$"-p:TargetFramework={one}", $"-p:TargetFrameworks={one}"] : [];
        var json = Ask(["-restore", .. target, "-t:ResolveReferences;GenerateGlobalUsings",
            "-getItem:Compile,ReferencePathWithRefAssemblies,ReferencePath,PackageReference,ProjectReference,Using", "-getProperty:AssemblyName,DefineConstants,CheckForOverflowUnderflow,NoWarn"]);
        IEnumerable<JsonNode> Items(string kind) => json["Items"]?[kind]?.AsArray().OfType<JsonNode>() ?? [];
        string Property(string name) => (string?)json["Properties"]?[name] ?? "";

        var options = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, preprocessorSymbols: Property("DefineConstants").Split(';', StringSplitOptions.RemoveEmptyEntries));
        var made = Path.Combine(dir, "obj") + Path.DirectorySeparatorChar;
        var paths = Items("Compile").Select(i => (string)i["FullPath"]!).Where(p => !p.StartsWith(made) && File.Exists(p)).Distinct().Order(StringComparer.Ordinal).ToList();
        if (paths.Count == 0) throw new CliError($"{Projects.Display(file)} has no C# files");
        var trees = paths.Select(p => Parse(File.ReadAllText(p), p, options)).ToList();
        var usings = Parse(string.Concat(Items("Using").Select(u =>
            (string?)u["Static"] is { Length: > 0 } s && s.Equals("true", StringComparison.OrdinalIgnoreCase) ? $"global using static global::{u["Identity"]};"
            : (string?)u["Alias"] is { Length: > 0 } alias ? $"global using {alias} = global::{u["Identity"]};" : $"global using global::{u["Identity"]};")), "<usings>", options);
        var references = Items("ReferencePathWithRefAssemblies").Concat(Items("ReferencePath")).Select(r => (string)r["FullPath"]!).Where(File.Exists).DistinctBy(Path.GetFileName).ToList();
        var packages = Items("PackageReference").Select(p => $"{p["Identity"]}@{p["Version"]}").Concat(Items("ProjectReference").Select(p => (string)p["Identity"]!)).ToList();
        return Bind(trees, usings, references, Property("AssemblyName") is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(file), dir, packages, Property("CheckForOverflowUnderflow").Equals("true", StringComparison.OrdinalIgnoreCase), Property("NoWarn"));
    }

    /// <summary>A library may be built for several frameworks: the newest .NET that the installed SDK can build has the most of what B# offers.</summary>
    private static string Framework(string several, string? newest)
    {
        var all = several.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var limit = Version.TryParse(newest, out var v) ? v : new Version(int.MaxValue, 0);
        Version? Number(string f) => f.StartsWith("net") && f.Contains('.') && Version.TryParse(f.AsSpan(3), out var n) && n <= limit ? n : null;
        return all.Where(f => Number(f) != null).MaxBy(Number) ?? all.FirstOrDefault(f => f.StartsWith("netstandard")) ?? all[0];
    }

    private static SyntaxTree Parse(string text, string path, CSharpParseOptions options) => CSharpSyntaxTree.ParseText(SourceText.From(text, System.Text.Encoding.UTF8), options, path);

    private static CSharpInput Bind(List<SyntaxTree> trees, SyntaxTree usings, IEnumerable<string> assemblies, string name, string root, IReadOnlyList<string> packages, bool isChecked, string silenced = "")
    {
        bool program = trees.Any(t => t.GetCompilationUnitRoot().Members.Any(m => m is GlobalStatementSyntax));
        var options = new CSharpCompilationOptions(program ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, checkOverflow: isChecked, nullableContextOptions: NullableContextOptions.Enable,
            specificDiagnosticOptions: silenced.Split([';', ',', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Select(id => KeyValuePair.Create(int.TryParse(id, out int n) ? $"CS{n:0000}" : id, ReportDiagnostic.Suppress)));
        var c = CSharpCompilation.Create(name, [.. trees, usings], assemblies.Select(a => MetadataReference.CreateFromFile(a)), options);
        return new() { Compilation = c, Trees = trees, Name = name, Root = root, Packages = packages, Checked = isChecked };
    }

    /// <summary>What C# itself refuses.</summary>
    public IReadOnlyList<Diagnostic> Errors() => [.. Compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
}
