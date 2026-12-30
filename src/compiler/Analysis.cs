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
    public IMethodSymbol? Main { get; private set; }
    public List<(string Name, IMethodSymbol Method)> Tests { get; } = [];
    private readonly ConcurrentDictionary<IMethodSymbol, MirBody?> _bodies = new(SymbolEqualityComparer.Default);

    public MirBody? Body(IMethodSymbol m) => _bodies.GetOrAdd(m, x => Lowering.Lower(x, Late));

    public static Analysis Run(IReadOnlyList<SyntaxTree> trees, bool tests)
    {
        var a = new Analysis();
        Models.Register(Frontend.Core);
        var compilation = Frontend.Create("program", trees, trees.Any(t => t.GetCompilationUnitRoot().Members.Any(m => m is GlobalStatementSyntax)) || !tests ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary);
        Models.Register(compilation);
        foreach (var d in compilation.GetDiagnostics())
        {
            if (d.Severity != DiagnosticSeverity.Error || tests && d.Id == "CS5001") continue;
            a.Diagnostics.Add(new Diag(d.Id, d.Location, d.GetMessage()));
        }
        if (a.HasErrors) return a;

        var methods = Methods(compilation).ToList();
        var results = new (MirBody? Body, List<Diag> Diags)[methods.Count];
        for (int i = 0; i < methods.Count; i++)
        {
            var diags = new List<Diag>();
            results[i] = (Lowering.Lower(methods[i], diags), diags);
            a._bodies[methods[i]] = results[i].Body;
        }
        foreach (var r in results) a.Diagnostics.AddRange(r.Diags);

        a.Main = ((Compilation)compilation).GetEntryPoint(default);
        foreach (var m in methods)
            if (m.GetAttributes().FirstOrDefault(x => x.AttributeClass?.Name == "testAttribute") is { } t) a.Tests.Add(((string)t.ConstructorArguments[0].Value!, m));
        return a;
    }

    /// <summary>Every method with a body, in source order.</summary>
    public static IEnumerable<IMethodSymbol> Methods(CSharpCompilation c)
    {
        IEnumerable<INamedTypeSymbol> Types(INamespaceOrTypeSymbol s)
        {
            foreach (var m in s.GetMembers())
            {
                if (m is INamespaceSymbol n) foreach (var t in Types(n)) yield return t;
                else if (m is INamedTypeSymbol t) { yield return t; foreach (var x in Types(t)) yield return x; }
            }
        }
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
