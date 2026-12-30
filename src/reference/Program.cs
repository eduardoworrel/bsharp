// Writes docs/reference from the public declarations of lib/ and their /// texts, one page for each namespace.
//   dotnet run --project src/reference             writes the pages
//   dotnet run --project src/reference -- --check  exits with 1 if they are out of date
using System.Text;
using System.Text.RegularExpressions;
using BSharp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var folder = Path.Combine(Frontend.Root, "docs", "reference");
var pages = new SortedDictionary<string, SortedDictionary<string, List<BaseTypeOrDelegate>>>(StringComparer.Ordinal);
foreach (var tree in Frontend.Core.SyntaxTrees)
{
    foreach (var node in tree.GetRoot().DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<MemberDeclarationSyntax>())
    {
        if (node is not (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax) || !Reference.IsPublic(node)) continue;
        var ns = string.Join(".", node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()));
        var type = new BaseTypeOrDelegate(node);
        if (Reference.IsPlumbing(ns, type.Name)) continue;
        if (!pages.TryGetValue(ns, out var types)) pages[ns] = types = new(StringComparer.Ordinal);
        if (!types.TryGetValue(type.Name, out var parts)) types[type.Name] = parts = [];
        parts.Add(type);
    }
}

var files = new Dictionary<string, string>();
var index = new StringBuilder("# Reference\n\nEverything public in the base library, taken from the sources in `lib/` by `dotnet run --project src/reference`. Do not edit these pages: change the `///` text next to the declaration.\n\n| Namespace | Types |\n|---|---|\n");
foreach (var (ns, types) in pages)
{
    var page = new StringBuilder($"# {ns}\n");
    foreach (var (name, parts) in types)
    {
        page.Append($"\n## {name}\n\n");
        var text = string.Join("\n\n", parts.Select(p => Reference.Doc(p.Node)).Where(t => t != ""));
        if (text != "") page.Append(text).Append("\n\n");
        page.Append("```csharp\n");
        for (int i = 0; i < parts.Count; i++) { if (i > 0) page.Append('\n'); Reference.Write(page, parts[i].Node, ""); }
        page.Append("```\n");
    }
    files[ns + ".md"] = page.ToString();
    index.Append($"| [{ns}]({ns}.md) | {string.Join(", ", types.Keys.Select(t => $"`{t}`"))} |\n");
}
files["README.md"] = index.ToString();

if (args is ["--check"])
{
    var stale = files.Where(f => !File.Exists(Path.Combine(folder, f.Key)) || File.ReadAllText(Path.Combine(folder, f.Key)) != f.Value).Select(f => f.Key)
        .Concat(Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Select(f => Path.GetFileName(f)).Where(f => !files.ContainsKey(f)) : []).ToList();
    if (stale.Count == 0) { Console.WriteLine($"{files.Count} pages are up to date"); return 0; }
    Console.WriteLine($"FAIL docs/reference is out of date ({string.Join(", ", stale)}); run `dotnet run --project src/reference`");
    return 1;
}
if (Directory.Exists(folder)) Directory.Delete(folder, true);
Directory.CreateDirectory(folder);
foreach (var (name, text) in files) File.WriteAllText(Path.Combine(folder, name), text);
Console.WriteLine($"{files.Count} pages in {folder}");
return 0;

sealed record BaseTypeOrDelegate(MemberDeclarationSyntax Node)
{
    public string Name => Node switch
    {
        TypeDeclarationSyntax t => t.Identifier.Text + Parameters(t.TypeParameterList),
        BaseTypeDeclarationSyntax t => t.Identifier.Text,
        DelegateDeclarationSyntax d => d.Identifier.Text + Parameters(d.TypeParameterList),
        _ => "",
    };

    private static string Parameters(TypeParameterListSyntax? list) => list is null ? "" : "<" + string.Join(", ", list.Parameters.Select(p => p.Identifier.Text)) + ">";
}

static class Reference
{
    /// <summary>Types that exist for the compiler, or for generated code, and that no program uses by name.</summary>
    public static bool IsPlumbing(string ns, string name) => ns is "" or "System.Runtime.CompilerServices" or "System.Runtime.InteropServices" or "System.Reflection" or "System.Diagnostics.CodeAnalysis"
        || ns == "Dotnet" && name is "DotnetBridge" or "DotnetCallback"
        || ns == "System" && name is "Void" or "ValueType" or "Enum" or "Delegate" or "MulticastDelegate" or "ParamArrayAttribute" or "IntPtr" or "UIntPtr" or "Type" or "Exception"
            or "RuntimeFieldHandle" or "RuntimeMethodHandle" or "RuntimeTypeHandle";

    // What stands before a member in an interface, a service or an enum is public without saying so.
    public static bool IsPublic(MemberDeclarationSyntax m) => m.Modifiers.Any(SyntaxKind.PublicKeyword)
        || m.Parent is InterfaceDeclarationSyntax && !m.Modifiers.Any(SyntaxKind.PrivateKeyword) && !m.Modifiers.Any(SyntaxKind.InternalKeyword);

    /// <summary>The declaration as written, without bodies. The tree keeps the source text, so this is B# and not the C# it was rewritten to.</summary>
    public static void Write(StringBuilder to, MemberDeclarationSyntax node, string indent)
    {
        if (node is not BaseTypeDeclarationSyntax type || type is EnumDeclarationSyntax || !type.OpenBraceToken.Span.IsEmpty && IsSum(type))
        {
            to.Append(indent).Append(Clean(Head(node))).Append('\n');
            return;
        }
        to.Append(indent).Append(Clean(Head(node)));
        var members = ((type as TypeDeclarationSyntax)?.Members ?? default).Where(m => m is not DestructorDeclarationSyntax && IsPublic(m) && !Head(m).StartsWith("[Obsolete")).ToList();
        if (members.Count == 0) { to.Append(type.OpenBraceToken.Span.IsEmpty ? ";\n" : " { }\n"); return; }
        to.Append('\n').Append(indent).Append("{\n");
        foreach (var m in members)
        {
            var doc = Doc(m);
            if (doc != "") foreach (var line in doc.Split('\n')) to.Append(indent).Append("    /// ").Append(line).Append('\n');
            Write(to, m, indent + "    ");
        }
        to.Append(indent).Append("}\n");
    }

    private static bool IsSum(BaseTypeDeclarationSyntax type) => type.GetFirstToken().Text == "enum" || type.DescendantTokens().TakeWhile(t => t != type.OpenBraceToken).Any(t => t.Text == "enum");

    /// <summary>Source text from the first modifier to where the body starts.</summary>
    private static string Head(MemberDeclarationSyntax m)
    {
        var text = m.SyntaxTree.GetText();
        int start = m.Modifiers.Count > 0 ? m.Modifiers[0].SpanStart : m.AttributeLists.Count > 0 ? m.AttributeLists[^1].GetLastToken().GetNextToken().SpanStart : m.SpanStart;
        int end = m switch
        {
            BaseMethodDeclarationSyntax { Body: { } body } => body.SpanStart,
            BaseMethodDeclarationSyntax { ExpressionBody: { } arrow } => arrow.SpanStart,
            PropertyDeclarationSyntax { ExpressionBody: { } arrow } => arrow.SpanStart,
            IndexerDeclarationSyntax { ExpressionBody: { } arrow } => arrow.SpanStart,
            FieldDeclarationSyntax { Declaration.Variables: [{ Initializer: { } value }] } when !m.Modifiers.Any(SyntaxKind.ConstKeyword) => value.SpanStart,
            EnumDeclarationSyntax => m.Span.End,
            BaseTypeDeclarationSyntax t when IsSum(t) => m.Span.End,
            BaseTypeDeclarationSyntax { OpenBraceToken: { Span.IsEmpty: false } brace } => brace.SpanStart,
            _ => m.Span.End,
        };
        var head = text.ToString(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(start, end)).TrimEnd();
        if (m is BasePropertyDeclarationSyntax { AccessorList: { } list })
            head = text.ToString(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(start, list.SpanStart)).TrimEnd() + " { " + string.Concat(list.Accessors.Where(a => a.Modifiers.Count == 0).Select(a => a.Keyword.Text + "; ")) + "}";
        else if (m is PropertyDeclarationSyntax or IndexerDeclarationSyntax) head += " { get; }";
        return m is BaseTypeDeclarationSyntax ? head.TrimEnd(';') : head.EndsWith(';') || head.EndsWith('}') ? head : head + ";";
    }

    private static string Clean(string head) => Regex.Replace(head.Replace("global::", ""), @"\b(public|unsafe|extern|override|sealed|partial|new) (?=[\w(\[])", m => m.Groups[1].Value == "new" ? m.Value : "").Replace("\r", "");

    /// <summary>The /// lines right above a declaration.</summary>
    public static string Doc(MemberDeclarationSyntax m)
    {
        var lines = m.GetLeadingTrivia().ToFullString().Split('\n').Select(l => l.Trim()).ToList();
        while (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
        var doc = new List<string>();
        for (int i = lines.Count - 1; i >= 0 && lines[i].StartsWith("///"); i--) doc.Insert(0, lines[i][3..] is [' ', .. var rest] ? rest : lines[i][3..]);
        return string.Join("\n", doc).Trim('\n');
    }
}
