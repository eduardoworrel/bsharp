using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp;

/// <summary>Bound and checked program, ready for code generation.</summary>
public sealed class Analysis
{
    public readonly List<Diag> Diagnostics = [];
    /// <summary>Problems found while lowering library or generic code on demand.</summary>
    public readonly List<Diag> Late = [];
    public bool HasErrors => Diagnostics.Count > 0;
    /// <summary>What was checked, with the declarations of the .NET members it uses.</summary>
    public CSharpCompilation Compilation { get; private set; } = null!;
    public IMethodSymbol? Main { get; private set; }
    /// <summary>The .NET libraries in use, if any.</summary>
    public Dotnet.DotnetBindings? Dotnet { get; private set; }
    public List<(string Name, IMethodSymbol Method)> Tests { get; } = [];
    private readonly ConcurrentDictionary<IMethodSymbol, MirBody?> _bodies = new(SymbolEqualityComparer.Default);

    public MirBody? Body(IMethodSymbol m) => _bodies.GetOrAdd(m, x => Lowering.Lower(x, Late));

    /// <summary>The bodies lowered so far.</summary>
    public IEnumerable<MirBody> Bodies => _bodies.Values.OfType<MirBody>();

    /// <summary>
    /// For processes that analyse many times: remembers what the shared tables hold now, so that <see cref="Release"/> can drop everything a later analysis adds.
    /// Types and symbols of that analysis must not be used after the release.
    /// </summary>
    public static void Mark()
    {
        Models.Register(Frontend.Core);
        Ty.Mark();
        Models.Mark();
    }
    public static void Release()
    {
        Ty.Release();
        Models.Release();
    }

    public static Analysis Run(IReadOnlyList<SyntaxTree> trees, bool tests)
        => Run(Frontend.Create("program", trees, trees.Any(t => t.GetCompilationUnitRoot().Members.Any(m => m is GlobalStatementSyntax)) || !tests ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary));

    /// <summary>Checks one compilation. The packages it references are only read; each is checked by its own call.</summary>
    public static Analysis Run(CSharpCompilation compilation)
    {
        var a = new Analysis();
        a.Dotnet = BSharp.Dotnet.DotnetBinder.Bind([.. compilation.SyntaxTrees.Where(t => t.FilePath != "<usings>")], a.Diagnostics);
        if (a.HasErrors) return a;
        return a.Check(a.Dotnet is { } net ? compilation.AddSyntaxTrees(net.Tree) : compilation);
    }

    /// <summary>Checks a compilation that already has the declarations of the .NET members it uses.</summary>
    public static Analysis Run(CSharpCompilation compilation, BSharp.Dotnet.DotnetBindings? net) => new Analysis { Dotnet = net }.Check(compilation);

    private Analysis Check(CSharpCompilation compilation)
    {
        var a = this;
        Models.Register(Frontend.Core);
        Driver.Step("library");
        a.Compilation = compilation;
        Register(compilation);
        foreach (var d in compilation.GetDiagnostics())
        {
            if (d.Severity != DiagnosticSeverity.Error || d.Id == "CS5001") continue;
            if (d.Id is "CS8509" or "CS8524" or "CS8846") { a.Diagnostics.Add(Diag.Create("BS5001", d.Location, MissingPattern(d))); continue; }
            var diag = new Diag(d.Id, d.Location, d.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
            a.Diagnostics.Add(a.Dotnet?.Explain(diag) ?? diag);
        }

        Driver.Step("types and names");
        var methods = Methods(compilation).ToList();
        // A function C# already rejected has an incomplete tree; the others still get every B# check.
        var broken = a.Diagnostics.Where(d => d.Id.StartsWith("CS")).Select(d => d.Location).ToList();
        methods.RemoveAll(m => SymbolFacts.Syntax(m) is { } s && broken.Any(l => l.SourceTree == s.SyntaxTree && l.SourceSpan.IntersectsWith(s.Span)));
        var results = new (MirBody? Body, List<Diag> Diags)[methods.Count];
        for (int i = 0; i < methods.Count; i++)
        {
            var diags = new List<Diag>();
            results[i] = (Lowering.Lower(methods[i], diags), diags);
            a._bodies[methods[i]] = results[i].Body;
        }
        Driver.Step("lower");
        foreach (var r in results) a.Diagnostics.AddRange(r.Diags);
        a.SharedState(compilation, methods);
        foreach (var t in Types(((Compilation)compilation).Assembly.GlobalNamespace)) Deriving.Check(t, a.Diagnostics);
        var summaries = new Checker.Summaries(a.Body);
        for (int i = 0; i < results.Length; i++)
            if (results[i].Body is { } b && results[i].Diags.Count == 0) { Checker.Check(b, summaries, a.Diagnostics); Refinements.Check(b, a.Diagnostics); }

        Driver.Step("borrows and refinements");
        a.Main = ((Compilation)compilation).GetEntryPoint(default);
        foreach (var m in methods)
            if (m.GetAttributes().FirstOrDefault(x => x.AttributeClass?.Name == "testAttribute") is { } t) a.Tests.Add(((string)t.ConstructorArguments[0].Value!, m));
        return a;
    }

    /// <summary>Makes another function the entry point: a class without namespace and one of its methods.</summary>
    public void StartAt(string type, string method) => Main = _bodies.Keys.First(m => m.Name == method && m.ContainingType.Name == type);

    private static void Register(CSharpCompilation c)
    {
        Models.Register(c);
        foreach (var r in c.References.OfType<CompilationReference>())
            if (r.Compilation is CSharpCompilation x && x != Frontend.Core) Register(x);
    }

    private static string MissingPattern(Diagnostic d)
    {
        var m = d.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        int i = m.IndexOf('\''), j = m.IndexOf("' is not covered", StringComparison.Ordinal);
        return i >= 0 && j > i ? m[(i + 1)..j] : m;
    }

    /// <summary>State every task can reach: statics and shareable services.</summary>
    private void SharedState(CSharpCompilation c, List<IMethodSymbol> methods)
    {
        foreach (var t in Types(((Compilation)c).Assembly.GlobalNamespace))
            foreach (var m in t.GetMembers())
                if (m is IFieldSymbol { IsStatic: true, IsConst: false, IsReadOnly: false, IsImplicitlyDeclared: false } or IPropertySymbol { IsStatic: true, SetMethod: not null })
                    Diagnostics.Add(Diag.Create("BS6004", m.Locations[0], m.Name));
        foreach (var m in methods)
        {
            if (m.MethodKind != MethodKind.Ordinary || !Signature.Modifier(m, "mut")) continue;
            foreach (var i in m.ContainingType.AllInterfaces.Where(i => i.IsShareableService()))
                foreach (var x in i.GetMembers().OfType<IMethodSymbol>())
                    if (SymbolEqualityComparer.Default.Equals(m.ContainingType.FindImplementationForInterfaceMember(x), m)) Diagnostics.Add(Diag.Create("BS6005", m.Locations[0], m.Name, i.Name));
        }
    }

    /// <summary>Runs the checker over the base library itself.</summary>
    public static List<Diag> CheckLibrary()
    {
        Models.Register(Frontend.Core);
        var a = new Analysis();
        var summaries = new Checker.Summaries(a.Body);
        var diags = new List<Diag>();
        foreach (var m in Methods(Frontend.Core))
            if (a.Body(m) is { } b) { Checker.Check(b, summaries, diags); Refinements.Check(b, diags); }
        return [.. a.Late, .. diags];
    }

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceOrTypeSymbol s)
    {
        foreach (var m in s.GetMembers())
        {
            if (m is INamespaceSymbol n) foreach (var t in Types(n)) yield return t;
            else if (m is INamedTypeSymbol t) { yield return t; foreach (var x in Types(t)) yield return x; }
        }
    }

    /// <summary>Every method with a body, in source order.</summary>
    public static IEnumerable<IMethodSymbol> Methods(CSharpCompilation c)
    {
        foreach (var t in Types(((Compilation)c).Assembly.GlobalNamespace))
            foreach (var m in t.GetMembers().OfType<IMethodSymbol>())
            {
                if (m.IsAbstract || m.IsExtern || t.IsSumCase() || m.MethodKind == MethodKind.StaticConstructor && m.IsImplicitlyDeclared) continue;
                if (m.IsImplicitlyDeclared && m.Name != "<Main>$" && !(m.MethodKind == MethodKind.Constructor && t.TypeKind == TypeKind.Class && !t.IsRecord)) continue;
                if (m.AssociatedSymbol is IPropertySymbol p && (p.IsExtern || Signature.BackingField(p) != null)) continue;
                yield return m;
            }
    }
}
