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
        var methods = Methods(compilation).ToList();
        var types = Types(((Compilation)compilation).Assembly.GlobalNamespace).ToList();
        // Programs that use .NET get declarations made for each version of them.
        var past = Keep && a.Dotnet is null ? new Incremental(compilation, methods, types) : null;
        // The rest was right the last time and has not changed since.
        bool some = past?.Dirty is { } d0 && d0.Count * 3 < methods.Count + 3;
        foreach (var d in some ? OfBodies(past!.Dirty!) : compilation.GetDiagnostics())
        {
            if (d.Severity != DiagnosticSeverity.Error || d.Id == "CS5001") continue;
            // A switch with an arm for every named value of an enum is complete; a number that is not one of them ends the program.
            if (d.Id == "CS8524") continue;
            if (d.Id is "CS8509" or "CS8846") { a.Diagnostics.Add(Diag.Create("BS5001", d.Location, MissingPattern(d))); continue; }
            var text = Hints.InWords(d.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
            if (d.Id == "CS1061" && text.Contains("'GetAwaiter'"))
            {
                if (d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan).StartsWith("await")) a.Diagnostics.Add(Diag.Create("BS9002", d.Location, "await", "a call waits for its result; `fork F(x)` runs it at the same time, and `(move task).Join()` gives what it returned"));
                continue;
            }
            if (d.Id == "CS1061" && text.Contains("'Propagate'")) { a.Diagnostics.Add(Diag.Create("BS3003", d.Location)); continue; }
            if (d.Id is "CS1510" or "CS0192" or "CS0199" or "CS0206" or "CS1605" or "CS1657") { a.Diagnostics.Add(Diag.Create("BS1009", d.Location, d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan))); continue; }
            var diag = new Diag(d.Id, d.Location, text, Hints.For(d, text));
            a.Diagnostics.Add(a.Dotnet?.Explain(diag) ?? diag);
        }

        Driver.Step("types and names");
        // A function C# already rejected has an incomplete tree; the others still get every B# check.
        var broken = a.Diagnostics.Where(d => d.Id.StartsWith("CS") || d.Id is "BS1009" or "BS3003").Select(d => d.Location).ToList();
        methods.RemoveAll(m => SymbolFacts.Syntax(m) is { } s && broken.Any(l => l.SourceTree == s.SyntaxTree && l.SourceSpan.IntersectsWith(s.Span)));
        var summaries = new Checker.Summaries(a.Body);
        if (past != null)
        {
            if (a.Diagnostics.Count == 0) summaries = past.Settle(a.Body);
            if (past.Dirty is { } dirty) methods.RemoveAll(m => !dirty.Contains(m));
        }
        if (Keep && methods.Count > 0) summaries.Library = new(types);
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
        if (past?.Dirty is null) foreach (var t in types) Deriving.Check(t, a.Diagnostics);
        for (int i = 0; i < results.Length; i++)
            if (results[i].Body is { } b && results[i].Diags.Count == 0) { Checker.Check(b, summaries, a.Diagnostics); Refinements.Check(b, a.Diagnostics); }

        if (a.Diagnostics.Count == 0) { past?.Save(summaries); summaries.Library?.Save(); }
        // The binder works on many functions at once and reports in any order.
        var order = compilation.SyntaxTrees.Select((t, i) => (t, i)).ToDictionary(x => x.t, x => x.i);
        var sorted = a.Diagnostics.OrderBy(d => d.Location.SourceTree is { } t && order.TryGetValue(t, out var i) ? i : -1).ThenBy(d => d.Location.SourceSpan.Start).ToList();
        a.Diagnostics.Clear();
        a.Diagnostics.AddRange(sorted);
        Driver.Step("borrows and refinements");
        a.Main = ((Compilation)compilation).GetEntryPoint(default);
        if (a.Main is { } main)
            foreach (var n in Signature.ClauseTypes(main, "needs")) a.Diagnostics.Add(Diag.Create("BS2004", main.Locations[0], main.Name, n));
        foreach (var m in Methods(compilation))
            if (m.GetAttributes().FirstOrDefault(x => x.AttributeClass?.Name == "testAttribute") is { } t) a.Tests.Add(((string)t.ConstructorArguments[0].Value!, m));
        return a;
    }

    /// <summary>Whether checks leave what they learn in the cache for the next process.</summary>
    public static bool Keep { get; set; }

    private static IEnumerable<Diagnostic> OfBodies(IEnumerable<IMethodSymbol> methods)
    {
        foreach (var g in methods.Select(m => SymbolFacts.Syntax(m)).OfType<SyntaxNode>().GroupBy(n => n.SyntaxTree))
        {
            foreach (var d in g.Key.GetDiagnostics()) yield return d;
            foreach (var n in g) foreach (var d in Models.For(g.Key).GetMethodBodyDiagnostics(n.Span)) yield return d;
        }
    }

    /// <summary>Makes another function the entry point: a class without namespace and one of its methods.</summary>
    public void StartAt(string type, string method) => Main = Methods(Compilation).First(m => m.Name == method && m.ContainingType.Name == type);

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

    /// <summary>Who calls through a base class, an interface or a service gives only the services declared there.</summary>
    private void ServicesOfOverrides(INamedTypeSymbol t)
    {
        void Compare(IMethodSymbol m, IMethodSymbol declared, Location at)
        {
            var given = Signature.Needs(declared.OriginalDefinition);
            foreach (var n in Signature.ClauseTypes(m.OriginalDefinition, "needs"))
                if (!given.Contains(n)) Diagnostics.Add(Diag.Create("BS2003", at, m.ExplicitInterfaceImplementations.IsEmpty ? m.Name : $"{m.ContainingType.Name}.{declared.Name}", n, $"{declared.ContainingType.Name}.{declared.Name}"));
        }
        foreach (var m in t.GetMembers().OfType<IMethodSymbol>())
        {
            if (m.OverriddenMethod is { } over) Compare(m, over, m.Locations[0]);
            // `interface J : I { int I.G() { … } }`: a class takes this one where it does not write its own.
            if (t.TypeKind == TypeKind.Interface) foreach (var declared in m.ExplicitInterfaceImplementations) Compare(m, declared, m.Locations[0]);
        }
        if (t.TypeKind == TypeKind.Interface) return;
        foreach (var i in t.AllInterfaces)
            foreach (var x in i.GetMembers().OfType<IMethodSymbol>())
                if (t.FindImplementationForInterfaceMember(x) is IMethodSymbol { ContainingType.TypeKind: not TypeKind.Interface } m
                    && (SymbolEqualityComparer.Default.Equals(m.ContainingType, t) || t.BaseType?.AllInterfaces.Contains(i, SymbolEqualityComparer.Default) != true))
                    Compare(m, x, SymbolEqualityComparer.Default.Equals(m.ContainingType, t) ? m.Locations[0] : t.Locations[0]);
    }

    /// <summary>State every task can reach: statics and shareable services.</summary>
    private void SharedState(CSharpCompilation c, List<IMethodSymbol> methods)
    {
        foreach (var t in Types(((Compilation)c).Assembly.GlobalNamespace)) ServicesOfOverrides(t);
        foreach (var t in Types(((Compilation)c).Assembly.GlobalNamespace))
            foreach (var m in t.GetMembers())
                if (m is IEventSymbol) Diagnostics.Add(Diag.Create("BS9002", m.Locations[0], "event", "keep the listeners in a `List<Action<T>>`, or send the values through a `Channel<T>`"));
                else if (m is IPropertySymbol { GetMethod: { } get, Type: var kept } p && t.TypeKind != TypeKind.Interface && !Ty.Of(kept).IsCopy && Signature.BackingField(p) != null && Getters.GivesOwned(get))
                    Diagnostics.Add(Diag.Create("BS1017", p.Locations[0], p.Name));
                else if (m is IFieldSymbol { IsStatic: true, IsConst: false, IsReadOnly: false, IsImplicitlyDeclared: false } or IPropertySymbol { IsStatic: true, SetMethod: not null })
                    Diagnostics.Add(Diag.Create("BS6004", m.Locations[0], m.Name));
                else if (m is IFieldSymbol { IsStatic: true, IsConst: false } sf && DefaultValues.Broken(Ty.Of(sf.Type)) is { } broken && !Initialized(sf))
                    Diagnostics.Add(Diag.Create("BS4003", (sf.AssociatedSymbol ?? sf).Locations[0], $"`{(sf.AssociatedSymbol ?? sf).Name}`", broken));
        static bool Initialized(IFieldSymbol f) => SymbolFacts.Syntax(f.AssociatedSymbol ?? f) is VariableDeclaratorSyntax { Initializer: not null } or PropertyDeclarationSyntax { Initializer: not null };
        foreach (var m in methods.Where(m => m.IsAsync && m.Name != WellKnownMemberNames.TopLevelStatementsEntryPointMethodName))
            Diagnostics.Add(Diag.Create("BS9002", m.Locations[0], "async", "any function can wait: return the value itself, not a `Task`, and start it with `fork` where it should run at the same time"));
        foreach (var m in methods.Where(SymbolFacts.CannotFail))
            Diagnostics.Add(Diag.Create("BS9002", m.Locations[0], m.MethodKind == MethodKind.Constructor ? "fails on a constructor" : "fails on an operator", $"write a static function, as in `static {m.ContainingType.Name} Make(…) fails {Signature.ClauseTypes(m, "fails").First()}`"));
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
