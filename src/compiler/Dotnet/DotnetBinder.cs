using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp.Dotnet;

/// <summary>Everything a program needs to use .NET: B# declarations, C stubs and the .NET assembly behind them.</summary>
public sealed class DotnetBindings
{
    /// <summary>B# classes for the .NET types in use.</summary>
    public required SyntaxTree Tree { get; init; }
    /// <summary>C functions the declarations call.</summary>
    public required string Stubs { get; init; }
    public required byte[] Assembly { get; init; }
    public required DotnetReferences References { get; init; }
    /// <summary>All of .NET the program can reach, bound or not.</summary>
    public required Compilation Net { get; init; }
    /// <summary>Members that exist in .NET but could not be bound, with the reason.</summary>
    public required IReadOnlyDictionary<string, string> Skipped { get; init; }

    /// <summary>Writes `program.dotnet` next to the program and returns the C sources to link.</summary>
    public List<string> Write(string output)
    {
        var dir = output + ".dotnet";
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        if (References.Published is { } from)
            foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(dir, Path.GetRelativePath(from, f));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(f, to, true);
            }
        else File.WriteAllText(Path.Combine(dir, DotnetReferences.BridgeName + ".runtimeconfig.json"), DotnetReferences.RuntimeConfig);
        if (References.Published is { } copied && Path.GetFileName(copied).StartsWith("out-", StringComparison.Ordinal)) Directory.Delete(copied, true);
        File.WriteAllBytes(Path.Combine(dir, DotnetReferences.BridgeName + ".dll"), Assembly);
        var c = Path.Combine(dir, "stubs.c");
        File.WriteAllText(c, Stubs + $"const char* const bsdn_directory = \"{Path.GetFileName(dir).Replace("\\", "\\\\").Replace("\"", "\\\"")}\";\n");
        return [c, System.IO.Path.Combine(Frontend.Root, "runtime", "bsdotnet.c")];
    }

    /// <summary>Explains a C# error about a member of a .NET type that was left out.</summary>
    public Diag Explain(Diag d)
    {
        if (d.Id == "CS0104" && d.Message.Contains("'Dotnet.")) return d with { Hint = "B# and .NET both have this type; open the .NET namespace with an alias, as in `using Net = Dotnet.System;`, and write `Net.` before its types" };
        if (d.Id == "CS1503" && d.Message.Contains("'Dotnet.DotnetHandle'")) return d with { Hint = "create .NET objects with `New`, as in `Regex.New(pattern)?`" };
        if (d.Id is not ("CS1061" or "CS0117" or "CS1501" or "CS1503" or "CS1729" or "CS7036" or "CS1929" or "CS0426" or "CS0234") || !d.Location.IsInSource) return d;
        var text = d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan);
        var name = text.Split('.', '(', '<')[^1];
        return Skipped.TryGetValue(text.Split('(', '<')[0].Split('.')[^1], out var why) || Skipped.TryGetValue(name, out why) ? d with { Hint = $".NET has `{text}`, but it cannot be used from B#: {why}" } : d;
    }
}

/// <summary>
/// Finds the .NET types and members a program names and writes the code that connects both sides.
/// Only members whose names appear in the program are bound, and the types in their signatures follow.
/// </summary>
internal sealed partial class DotnetBinder
{
    private readonly Compilation _net;
    private readonly HashSet<string> _words;
    private readonly HashSet<string> _bad;
    private readonly SortedDictionary<string, string> _skipped = new(StringComparer.Ordinal);

    private sealed class Bound(INamedTypeSymbol def, int id)
    {
        public readonly INamedTypeSymbol Def = def;
        public readonly int Id = id;
        public readonly StringBuilder Members = new(), Links = new();
        public readonly HashSet<string> Signatures = [];
        public HashSet<string> LinkSignatures = [];
    }
    private readonly Dictionary<INamedTypeSymbol, Bound> _types = new(SymbolEqualityComparer.Default);
    private readonly List<Bound> _order = [];
    private readonly Queue<Bound> _queue = new();

    private DotnetBinder(Compilation net, HashSet<string> words, HashSet<string> bad) { _net = net; _words = words; _bad = bad; }

    /// <summary>Whether any file mentions .NET; other programs pay nothing.</summary>
    public static bool IsUsed(SyntaxTree t) => t.FilePath != "<usings>" && t.GetText().ToString() is var s && s.Contains("Dotnet", StringComparison.Ordinal) && t.GetRoot().DescendantTokens().Any(x => x.IsKind(SyntaxKind.IdentifierToken) && x.Text.StartsWith("Dotnet", StringComparison.Ordinal));

    public static DotnetBindings? Bind(IReadOnlyList<SyntaxTree> trees, List<Diag> diags)
    {
        if (!trees.Any(IsUsed)) return null;
        var problems = new List<Diag>();
        var refs = DotnetReferences.Resolve(trees, problems);
        if (problems.Count > 0) { diags.AddRange(problems); return null; }

        var words = trees.SelectMany(t => t.GetRoot().DescendantTokens()).Where(t => !t.IsKind(SyntaxKind.StringLiteralToken)).Select(t => t.ValueText).ToHashSet();
        var parse = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None);
        var bridge = CSharpSyntaxTree.ParseText(File.ReadAllText(System.IO.Path.Combine(Frontend.Root, "runtime", "dotnet", "Bridge.cs")), parse, "Bridge.cs");
        var net = CSharpCompilation.Create(DotnetReferences.BridgeName, [bridge], refs.Assemblies.Select(a => MetadataReference.CreateFromFile(a)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, optimizationLevel: OptimizationLevel.Release, nullableContextOptions: NullableContextOptions.Annotations, deterministic: true));

        // A member may break a C# rule the binder does not model; the C# compiler finds those, and the next round leaves them out.
        var bad = new HashSet<string>();
        var reasons = new Dictionary<string, string>();
        while (true)
        {
            var b = new DotnetBinder(net, words, bad);
            foreach (var t in trees) b.Seed(t);
            var declarations = b.Finish();
            var entry = CSharpSyntaxTree.ParseText(b.Glue(), parse, "Entry.cs");
            var all = net.AddSyntaxTrees(entry);
            using var stream = new MemoryStream();
            var result = all.Emit(stream);
            if (result.Success)
            {
                foreach (var (k, v) in reasons) b._skipped.TryAdd(k, v);
                return new()
                {
                    Tree = Frontend.Parse(declarations, "<.NET>"), Stubs = b.Stubs(), Assembly = stream.ToArray(), References = refs, Net = net, Skipped = b._skipped,
                };
            }
            int before = bad.Count;
            foreach (var e in result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                if (e.Location.SourceTree == entry && b.OpAt(e.Location.GetLineSpan().StartLinePosition.Line) is { } op && bad.Add(op.Key)) reasons[op.Name] = e.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            if (bad.Count == before)
            {
                diags.Add(new Diag("BS7004", Location.None, "internal error in the .NET bindings: " + result.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error)));
                return null;
            }
        }
    }

    // ---- which types ----

    /// <summary>Binds the types named after `Dotnet.`, or after an alias of a .NET namespace, and those of the namespaces opened with `using Dotnet.…`.</summary>
    private void Seed(SyntaxTree tree)
    {
        foreach (var u in tree.GetRoot().DescendantNodes().OfType<UsingDirectiveSyntax>()) if (u is { Alias: null, NamespaceOrType: NameSyntax n }) _visible.Add(n.ToString());
        var aliases = tree.GetRoot().DescendantNodes().OfType<UsingDirectiveSyntax>().Where(u => u.Alias != null && u.NamespaceOrType is NameSyntax).ToDictionarySafe(u => u.Alias!.Name.Identifier.ValueText, u => Chain(u.NamespaceOrType));
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is not (QualifiedNameSyntax or MemberAccessExpressionSyntax) || node.Parent is QualifiedNameSyntax q && q.Left == node || node.Parent is MemberAccessExpressionSyntax m && m.Expression == node) continue;
            var chain = Chain(node);
            if (chain.Count > 0 && aliases.TryGetValue(chain[0], out var full)) chain = [.. full, .. chain.Skip(1)];
            int at = chain.Count > 0 && chain[0] is "global" ? 1 : 0;
            if (chain.Count <= at || chain[at] != "Dotnet") continue;
            INamespaceSymbol ns = _net.GlobalNamespace;
            for (int i = at + 1; i <= chain.Count; i++)
            {
                if (i < chain.Count) foreach (var t in ns.GetTypeMembers(chain[i])) NeedNamed(t);
                if (i < chain.Count && ns.GetNamespaceMembers().FirstOrDefault(x => x.Name == chain[i]) is { } inner) { ns = inner; continue; }
                if (i == chain.Count && !ns.IsGlobalNamespace && node.Parent is UsingDirectiveSyntax u) Open(ns, u.Alias is null);
                break;
            }
        }
    }

    private static List<string> Chain(SyntaxNode n) => n switch
    {
        QualifiedNameSyntax q => [.. Chain(q.Left), q.Right.Identifier.ValueText],
        MemberAccessExpressionSyntax m => [.. Chain(m.Expression), m.Name.Identifier.ValueText],
        AliasQualifiedNameSyntax a => [a.Alias.Identifier.ValueText, a.Name.Identifier.ValueText],
        SimpleNameSyntax s => [s.Identifier.ValueText],
        InvocationExpressionSyntax i => Chain(i.Expression),
        _ => [],
    };

    private readonly SortedSet<string> _opened = new(StringComparer.Ordinal);

    private void Open(INamespaceSymbol ns, bool types)
    {
        // Exists for `using` even when the program ends up needing none of its types.
        _opened.Add(string.Join(".", ns.ToDisplayString().Split('.').Select(Id)));
        if (types) foreach (var t in ns.GetTypeMembers())
        {
            if (t.DeclaredAccessibility != Accessibility.Public) continue;
            // What B# has under the same name keeps the short name; the .NET one is written in full or through an alias.
            if (_words.Contains(t.Name) && !IsInBSharp(t)) NeedNamed(t);
            else if (t is { IsStatic: true, MightContainExtensionMethods: true } && t.GetMembers().Any(m => m is IMethodSymbol { IsExtensionMethod: true, DeclaredAccessibility: Accessibility.Public } && _words.Contains(m.Name))) Need(t);
        }
    }

    /// <summary>Namespaces of B# itself that the program sees without qualification.</summary>
    private readonly HashSet<string> _visible = ["System", "System.Collections.Generic", "System.Text"];

    private bool IsInBSharp(INamedTypeSymbol t) => _visible.Contains(t.ContainingNamespace.ToDisplayString()) && Frontend.Core.GetTypeByMetadataName($"{t.ContainingNamespace.ToDisplayString()}.{t.MetadataName}") is { DeclaredAccessibility: Accessibility.Public };

    private void NeedNamed(INamedTypeSymbol t)
    {
        if (t.DeclaredAccessibility != Accessibility.Public || t.TypeKind == TypeKind.Delegate || t.SpecialType is SpecialType.System_Object or SpecialType.System_Void) return;
        if (t.IsRefLikeType) { _skipped[t.Name] = "it is a stack-only type"; return; }
        if (FlatParams(t).Count > 6) { _skipped[t.Name] = "it has more than six type arguments"; return; }
        Need(t);
        foreach (var n in t.GetTypeMembers()) if (_words.Contains(n.Name)) NeedNamed(n);
    }
    /// <summary>Types that B# has itself (numbers, text) or that have no values: only their static members are bound.</summary>
    private static bool IsStatic(INamedTypeSymbol t) => t.IsStatic || IsPlain(t) || t.SpecialType == SpecialType.System_String;

    private void Need(INamedTypeSymbol def)
    {
        def = def.OriginalDefinition;
        if (def.SpecialType == SpecialType.System_Object || _types.ContainsKey(def)) return;
        var b = new Bound(def, _order.Count + 1);
        _types[def] = b;
        _order.Add(b);
        _queue.Enqueue(b);
        if (def.ContainingType is { } c) Need(c);
        if (!IsStatic(def) && def is { TypeKind: TypeKind.Class, BaseType: { SpecialType: not SpecialType.System_Object } parent }) Bs(parent, false);
    }

    // ---- writing the declarations ----

    private string Finish()
    {
        while (true)
        {
            while (_queue.TryDequeue(out var b)) if (b.Def.TypeKind != TypeKind.Enum) Members(b);
            // Conversions, operators and extension methods depend on which types ended up bound, and may bind more.
            int count = _order.Count;
            foreach (var b in _order.ToArray())
            {
                b.Links.Clear();
                b.LinkSignatures = [.. b.Signatures];
                if (b.Def.TypeKind != TypeKind.Enum && !IsStatic(b.Def)) Links(b);
            }
            foreach (var b in _order.ToArray()) if (b.Def.IsStatic) Extensions(b);
            if (_order.Count == count) break;
        }

        var sb = new StringBuilder("#nullable enable\n");
        foreach (var g in _order.Where(b => b.Def.ContainingType is null).GroupBy(b => b.Def.ContainingNamespace.IsGlobalNamespace ? "" : "." + string.Join(".", b.Def.ContainingNamespace.ToDisplayString().Split('.').Select(Id))).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            sb.Append($"namespace Dotnet{g.Key}\n{{\n");
            foreach (var b in g) Declare(sb, b);
            sb.Append("}\n");
        }
        foreach (var n in _opened) sb.Append($"namespace Dotnet.{n} {{ }}\n");
        sb.Append("namespace Dotnet\n{\n");
        foreach (var d in _delegates) sb.Append(d);
        sb.Append("    internal static unsafe class DotnetEntry\n    {\n");
        foreach (var op in _ops) sb.Append($"        [global::System.Runtime.CompilerServices.Native(\"bsdn_{op.Id}\")] internal static extern long F{op.Id}({string.Join(", ", op.BsParams)});\n");
        return sb.Append("    }\n}\n").ToString();
    }

    private void Declare(StringBuilder sb, Bound b)
    {
        var t = b.Def;
        if (t.TypeKind == TypeKind.Enum)
        {
            var under = t.EnumUnderlyingType!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
            sb.Append($"    public enum {Id(t.Name)} : {under} {{ {string.Join(", ", t.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).Select(f => $"{Id(f.Name)} = {Convert.ToString(f.ConstantValue, System.Globalization.CultureInfo.InvariantCulture)}"))} }}\n");
            return;
        }
        var generics = t.Arity == 0 ? "" : "<" + string.Join(", ", t.TypeParameters.Select(Name)) + ">";
        if (IsStatic(t)) sb.Append($"    public static unsafe class {Id(t.Name)}{generics}\n    {{\n");
        else
        {
            var parent = ParentOf(t) is { } p ? Bs(p, false)! : Prefix + ".DotnetObject";
            sb.Append($"    public unsafe class {Id(t.Name)}{generics} : {parent}{(OwnsDispose(t) ? ", global::System.IDisposable" : "")}\n    {{\n");
            sb.Append($"        public {Id(t.Name)}(global::Dotnet.DotnetHandle handle) : base(handle) {{ }}\n");
            sb.Append($"        public override void DescribeDotnetType(void* sink) {{ global::Dotnet.DotnetBridge.TypeId(sink, {b.Id}); {string.Concat(FlatParams(t).Select(p => $"global::Dotnet.DotnetBridge.TypeArg(sink, {TypeOf(Name(p))}); "))}}}\n");
            var self = SelfText(t);
            sb.Append($"        /// Another reference to the same .NET object.\n        public {self} Share() => new {self}(new global::Dotnet.DotnetHandle(global::Dotnet.DotnetBridge.Share(DotnetReference)));\n");
            if (OwnsDispose(t)) sb.Append("        public mut void Dispose() => global::Dotnet.DotnetBridge.Check(global::Dotnet.DotnetBridge.Dispose(DotnetReference));\n");
        }
        sb.Append(b.Members).Append(b.Links);
        foreach (var n in _order.Where(x => SymbolEqualityComparer.Default.Equals(x.Def.ContainingType, t))) Declare(sb, n);
        sb.Append("    }\n");
    }

    private INamedTypeSymbol? ParentOf(INamedTypeSymbol t) => t is { TypeKind: TypeKind.Class, BaseType: { SpecialType: not SpecialType.System_Object } p } && _types.ContainsKey(p.OriginalDefinition) && Bs(p, false) != null ? p : null;

    private string SelfText(INamedTypeSymbol t) => Path(t, FlatParams(t).Select(Name).ToList());

    private static bool IsDisposable(ITypeSymbol t) => t.SpecialType == SpecialType.System_IDisposable || t.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable);
    private bool OwnsDispose(INamedTypeSymbol t) => IsDisposable(t) && !(ParentOf(t) is { } p && IsDisposable(p));

    private static string TypeOf(string bs) => $"global::System.Runtime.CompilerServices.Raw.TypeOf<{bs}>()";

    // ---- the C side ----

    private string Stubs()
    {
        var sb = new StringBuilder($"#include \"bsdotnet.h\"\nvoid* bsdn_table[{_ops.Count + 1}];\nconst int32_t bsdn_count = {_ops.Count};\n");
        for (int i = 0; i < _ops.Count; i++)
        {
            var op = _ops[i];
            sb.Append($"int64_t bsdn_{op.Id}({string.Join(", ", op.CTypes.Select((c, k) => $"{c} a{k}").DefaultIfEmpty("void"))}) {{ {(op.Console ? "bsdn_flush(); " : "")}return ((int64_t(*)({string.Join(", ", op.CTypes.DefaultIfEmpty("void"))}))bsdn_entry({i}))({string.Join(", ", op.CTypes.Select((_, k) => "a" + k))}); }}\n");
        }
        return sb.ToString();
    }
}

file static class Extensions
{
    public static Dictionary<K, V> ToDictionarySafe<T, K, V>(this IEnumerable<T> source, Func<T, K> key, Func<T, V> value) where K : notnull
    {
        var r = new Dictionary<K, V>();
        foreach (var x in source) r[key(x)] = value(x);
        return r;
    }
}
