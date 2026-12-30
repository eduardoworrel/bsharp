using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp.Tools;

/// <summary>Symbols written the way B# source writes them.</summary>
internal static class Display
{
    public static string Type(ITypeSymbol? t)
    {
        switch (t)
        {
            case null: return "?";
            case IArrayTypeSymbol a: return Type(a.ElementType) + Null(a) + "[]";
            case IPointerTypeSymbol p: return Type(p.PointedAtType) + "*";
            case ITypeParameterSymbol p: return p.Name + Null(p);
            case IErrorTypeSymbol e: return e.Name.Length > 0 ? e.Name : "?";
            case INamedTypeSymbol n:
                if (n.IsSystem("View", 1)) return "view " + Type(n.TypeArguments[0]);
                if (n.IsSystem("Nullable", 1)) return Type(n.TypeArguments[0]) + "?";
                if (n.IsTupleType) return "(" + string.Join(", ", n.TupleElements.Select(e => Type(e.Type) + (e.IsExplicitlyNamedTupleElement ? " " + e.Name : ""))) + ")";
                if (n.IsAnonymousType) return "new { " + string.Join(", ", n.GetMembers().OfType<IPropertySymbol>().Select(p => p.Name)) + " }";
                var keyword = Keyword(n.SpecialType);
                if (keyword != null) return keyword + Null(n);
                var name = n.ContainingType is { } c && !IsGlobals(c) ? Type(c) + "." + n.Name : n.Name;
                return name + (n.TypeArguments.IsEmpty ? "" : "<" + string.Join(", ", n.TypeArguments.Select(Type)) + ">") + Null(n);
        }
        return t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
    }

    private static string Null(ITypeSymbol t) => t.NullableAnnotation == NullableAnnotation.Annotated && !t.IsValueType ? "?" : "";

    private static string? Keyword(SpecialType s) => s switch
    {
        SpecialType.System_Void => "void", SpecialType.System_Boolean => "bool", SpecialType.System_Char => "char", SpecialType.System_String => "string", SpecialType.System_Object => "object",
        SpecialType.System_SByte => "sbyte", SpecialType.System_Byte => "byte", SpecialType.System_Int16 => "short", SpecialType.System_UInt16 => "ushort", SpecialType.System_Int32 => "int",
        SpecialType.System_UInt32 => "uint", SpecialType.System_Int64 => "long", SpecialType.System_UInt64 => "ulong", SpecialType.System_Single => "float", SpecialType.System_Double => "double",
        SpecialType.System_IntPtr => "nint", SpecialType.System_UIntPtr => "nuint", _ => null,
    };

    public static bool IsGlobals(ITypeSymbol? t) => t is INamedTypeSymbol { Name: "Globals", ContainingType: null } or { Name: ['_', '_', 'T', 'e', 's', 't', 's', ..] };

    public static string Parameter(IParameterSymbol p)
    {
        var mode = p.IsMoveParam() ? "move " : p.RefKind switch { RefKind.Ref => "mut ", RefKind.Out => "out ", RefKind.In or RefKind.RefReadOnlyParameter => "ref ", _ => p.IsParams ? "params " : "" };
        return mode + Type(p.Type) + " " + p.Name + (p.HasExplicitDefaultValue ? " = " + Constant(p.ExplicitDefaultValue, p.Type) : "");
    }

    public static string Constant(object? v, ITypeSymbol? type) => v switch
    {
        null => type is { IsValueType: true } ? "default" : "null",
        string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"",
        char c => "'" + c + "'",
        bool b => b ? "true" : "false",
        _ => type is INamedTypeSymbol { TypeKind: TypeKind.Enum } e && e.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, v)) is { } f
            ? e.Name + "." + f.Name : Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    /// <summary>`needs` and `fails` clauses as written, with a leading space.</summary>
    public static string Clauses(ISymbol m)
    {
        var clauses = SymbolFacts.Syntax(m) switch { MethodDeclarationSyntax d => d.ConstraintClauses, LocalFunctionStatementSyntax l => l.ConstraintClauses, DelegateDeclarationSyntax d => d.ConstraintClauses, _ => default };
        return string.Concat(clauses.Select(c => " " + string.Join(' ', c.ToString().Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))));
    }

    public static bool HasClause(ISymbol m, string keyword) => SymbolFacts.Syntax(m) switch { MethodDeclarationSyntax d => d.ConstraintClauses, LocalFunctionStatementSyntax l => l.ConstraintClauses, _ => default }
        is var clauses && clauses.Any(c => c.WhereKeyword.Text == keyword);

    /// <summary>Return type without the Result that `fails` adds.</summary>
    public static string Return(IMethodSymbol m)
    {
        var t = m.ReturnType;
        if (HasClause(m, "fails") && t is INamedTypeSymbol n && n.IsSystem("Result", 2)) t = n.TypeArguments[0];
        if (t is INamedTypeSymbol u && u.IsSystem("Unit", 0)) return "void";
        return (m.ReturnsByRef ? "mut " : m.ReturnsByRefReadonly ? "ref " : "") + Type(t);
    }

    public static string Signature(ISymbol s, bool container = true)
    {
        var sb = new StringBuilder();
        switch (s)
        {
            case INamedTypeSymbol t:
                if (t.TypeKind == TypeKind.Delegate && t.DelegateInvokeMethod is { } inv) return $"delegate {Return(inv)} {Type(t)}({string.Join(", ", inv.Parameters.Select(Parameter))})";
                if (t.IsSumCase()) return $"{(container ? Type(t.ContainingType) + "." : "")}{t.Name}{CasePayload(t)}";
                if (t.IsRefinement() && SymbolFacts.Syntax(t) is { } r) return OneLine(r.ToString().TrimEnd(';'));
                sb.Append(Kind(t)).Append(' ').Append(Type(t));
                if (t.TypeKind == TypeKind.Enum && t.EnumUnderlyingType is { SpecialType: not SpecialType.System_Int32 } u) sb.Append(" : ").Append(Type(u));
                var bases = new List<ITypeSymbol>();
                if (t.TypeKind == TypeKind.Class && t.BaseType is { SpecialType: not SpecialType.System_Object } b) bases.Add(b);
                bases.AddRange(t.Interfaces.Where(i => !(t.IsRecord && i.Name == "IEquatable") && i.Name != "IUnion"));
                if (bases.Count > 0) sb.Append(" : ").Append(string.Join(", ", bases.Select(Type)));
                return sb.ToString();
            case IMethodSymbol m:
                var type = m.ContainingType;
                if (m.MethodKind == MethodKind.Constructor) return type.IsSumCase() ? Signature(type, container) : $"{Type(type)}({string.Join(", ", m.Parameters.Select(Parameter))})";
                if (m.MethodKind == MethodKind.Destructor) return $"~{type.Name}()";
                if (m.IsStatic && !IsGlobals(type) && m.MethodKind != MethodKind.LocalFunction) sb.Append("static ");
                if (global::BSharp.Signature.Modifier(m.OriginalDefinition, "mut")) sb.Append("mut ");
                if (global::BSharp.Signature.Modifier(m.OriginalDefinition, "move")) sb.Append("move ");
                sb.Append(Return(m)).Append(' ');
                if (container && type != null && !IsGlobals(type) && m.MethodKind is not (MethodKind.LocalFunction or MethodKind.AnonymousFunction)) sb.Append(Type(type)).Append('.');
                sb.Append(m.MethodKind == MethodKind.UserDefinedOperator ? "operator " + m.Name : m.Name);
                if (m.TypeArguments.Length > 0) sb.Append('<').Append(string.Join(", ", m.TypeArguments.Select(Type))).Append('>');
                sb.Append('(').Append(string.Join(", ", m.Parameters.Select(Parameter))).Append(')').Append(Clauses(m));
                return sb.ToString();
            case IPropertySymbol p:
                sb.Append(p.IsStatic ? "static " : "").Append(p.ReturnsByRef ? "mut " : "").Append(Type(p.Type)).Append(' ');
                if (container) sb.Append(Type(p.ContainingType)).Append('.');
                sb.Append(p.IsIndexer ? "this[" + string.Join(", ", p.Parameters.Select(Parameter)) + "]" : p.Name);
                var get = p.GetMethod is { DeclaredAccessibility: not Accessibility.Private };
                var set = p.SetMethod is { DeclaredAccessibility: not Accessibility.Private };
                return sb.Append(" { ").Append(get ? "get; " : "").Append(set ? p.SetMethod!.IsInitOnly ? "init; " : "set; " : "").Append('}').ToString();
            case IFieldSymbol f:
                if (f.ContainingType?.TypeKind == TypeKind.Enum) return $"{f.ContainingType.Name}.{f.Name} = {f.ConstantValue}";
                sb.Append(f.IsConst ? "const " : f.IsStatic ? "static " : "").Append(f.IsReadOnly ? "readonly " : "").Append(Type(f.Type)).Append(' ');
                if (container && f.ContainingType is { IsTupleType: false }) sb.Append(Type(f.ContainingType)).Append('.');
                sb.Append(f.Name);
                if (f.IsConst) sb.Append(" = ").Append(Constant(f.ConstantValue, f.Type));
                return sb.ToString();
            case ILocalSymbol l: return (l.IsConst ? "const " : l.RefKind == RefKind.Ref ? "mut " : l.RefKind == RefKind.None ? "" : "ref ") + Type(l.Type) + " " + l.Name + (l.HasConstantValue ? " = " + Constant(l.ConstantValue, l.Type) : "");
            case IParameterSymbol p: return Parameter(p);
            case ITypeParameterSymbol p: return p.Name;
            case INamespaceSymbol n: return "namespace " + n.ToDisplayString();
            case ILabelSymbol l: return l.Name + ":";
        }
        return s.ToDisplayString();
    }

    private static string OneLine(string s) => string.Join(' ', s.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries));

    private static string CasePayload(INamedTypeSymbol t) => SymbolFacts.Syntax(t) is RecordDeclarationSyntax { ParameterList: not null }
        ? "(" + string.Join(", ", t.InstanceConstructors.Where(c => c.Parameters.Length > 0 && !(c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, t))).Take(1).SelectMany(c => c.Parameters).Select(Parameter)) + ")" : "";

    public static string Kind(INamedTypeSymbol t)
    {
        var written = SymbolFacts.Syntax(t) switch
        {
            RecordDeclarationSyntax r => "record" + (r.ClassOrStructKeyword.Span.IsEmpty ? "" : " " + r.ClassOrStructKeyword.Text),
            TypeDeclarationSyntax d => d.Keyword.Text,
            EnumDeclarationSyntax => "enum",
            _ => null,
        };
        return written ?? t.TypeKind switch { TypeKind.Interface => "interface", TypeKind.Struct => "struct", TypeKind.Enum => "enum", _ => "class" };
    }
}
