using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace BSharp.Dotnet;

// Members: one entry point in .NET (an Op) and one B# method per .NET signature.
internal sealed partial class DotnetBinder
{
    private sealed class Op(int id, string key, string name)
    {
        public readonly int Id = id;
        public readonly string Key = key, Name = name;
        public readonly List<string> BsParams = [], CTypes = [];
        public bool Console;
        public string Code = "";
        public int Line;
    }
    private readonly List<Op> _ops = [];
    private readonly Dictionary<string, Op> _byKey = [];

    /// <summary>A parameter as .NET declares it. A `CopyBack` array returns to B# with the changes .NET made.</summary>
    private sealed record Arg(string Name, ITypeSymbol Type, RefKind Ref = RefKind.None, bool CopyBack = false)
    {
        public bool ByRef => Ref is RefKind.Ref or RefKind.Out;
    }

    private Op? OpAt(int line) => _ops.LastOrDefault(o => o.Line <= line);

    // ---- .NET side ----

    private static readonly Dictionary<SpecialType, string> s_c = new()
    {
        [SpecialType.System_Boolean] = "bool", [SpecialType.System_Char] = "uint32_t", [SpecialType.System_SByte] = "int8_t", [SpecialType.System_Byte] = "uint8_t", [SpecialType.System_Int16] = "int16_t", [SpecialType.System_UInt16] = "uint16_t",
        [SpecialType.System_Int32] = "int32_t", [SpecialType.System_UInt32] = "uint32_t", [SpecialType.System_Int64] = "int64_t", [SpecialType.System_UInt64] = "uint64_t", [SpecialType.System_IntPtr] = "int64_t", [SpecialType.System_UIntPtr] = "uint64_t",
        [SpecialType.System_Single] = "float", [SpecialType.System_Double] = "double",
    };

    /// <param name="expression">C# expression or statement for the member, given its receiver and arguments.</param>
    private Op? OpFor(string key, string name, List<ITypeParameterSymbol> tps, ITypeSymbol? self, List<Arg> args, ITypeSymbol? ret, Func<string, List<string>, string> expression)
    {
        if (_byKey.TryGetValue(key, out var op)) return op;
        if (_bad.Contains(key)) return null;
        if (tps.Select(p => p.Name).Distinct().Count() != tps.Count) { _why = "its type parameters repeat a name"; return null; }
        op = new Op(_ops.Count + 1, key, name) { Console = self is null && key.Contains(":System.Console.", StringComparison.Ordinal) };

        var ps = new List<string>();
        void Add(string cs, string c, string bs, string n) { ps.Add($"{cs} {n}"); op.CTypes.Add(c); op.BsParams.Add($"{bs} {n}"); }
        StringBuilder pre = new(), post = new();
        var values = new List<string>();
        var target = "";
        if (self != null)
        {
            Add("nint", "int64_t", "long", "self");
            target = self.IsValueType ? $"Bridge.Unbox<{Cs(self)}>(self)" : $"(({Cs(self)})Bridge.Self(self))";
        }
        for (int i = 0; i < args.Count; i++)
        {
            var (a, t, n) = (args[i], args[i].Type, "p" + i);
            var cs = SpanElement(t, out _) is null ? Cs(t) : "";
            if (a.ByRef)
            {
                Add("void*", "void*", "void*", n);
                pre.Append(a.Ref == RefKind.Out ? $"{cs} v{i}; " : $"var v{i} = M<{cs}>.Read({n}); ");
                post.Append($"M<{cs}>.Replace({n}, v{i}); ");
                values.Add($"{(a.Ref == RefKind.Out ? "out" : "ref")} v{i}");
                continue;
            }
            switch (ViaOf(t)!.Value)
            {
                case Via.Plain:
                    Add(t.SpecialType switch { SpecialType.System_Boolean => "byte", SpecialType.System_Char => "uint", _ => cs }, s_c[t.SpecialType], Bs(t)!, n);
                    values.Add(t.SpecialType switch { SpecialType.System_Boolean => $"({n} != 0)", SpecialType.System_Char => $"Bridge.Char({n})", _ => n });
                    break;
                case Via.Enum:
                    var under = ((INamedTypeSymbol)t).EnumUnderlyingType!;
                    Add(Cs(under), s_c[under.SpecialType], Bs(under)!, n);
                    values.Add($"({cs}){n}");
                    break;
                case Via.Text:
                    Add("Str", "bs_str", "string?", n);
                    values.Add(t.SpecialType == SpecialType.System_String ? $"Bridge.Text({n})" : $"((global::System.ReadOnlySpan<char>)Bridge.Text({n}))");
                    break;
                case Via.Object:
                    Add("nint", "int64_t", "long", n);
                    values.Add($"Bridge.Get<{cs}>({n})");
                    break;
                case Via.Slot when a.CopyBack:
                    Add("void*", "void*", "void*", n);
                    pre.Append($"var v{i} = M<{cs}>.Read({n}); ");
                    post.Append($"Bridge.CopyBack({n}, v{i}); ");
                    values.Add("v" + i);
                    break;
                case Via.Slot:
                    Add("void*", "void*", "void*", n);
                    values.Add($"M<{cs}>.Read({n})");
                    break;
                case Via.Span:
                    Add("void*", "void*", "void*", n);
                    values.Add($"Bridge.Span<{Cs(SpanElement(t, out _)!)}>({n})");
                    break;
                case Via.Callback:
                    Add("nint", "int64_t", "long", n);
                    pre.Append($"var c{i} = Bridge.TakeCallback({n}); ");
                    values.Add(CallbackCode((INamedTypeSymbol)t, "c" + i));
                    break;
            }
        }
        var call = expression(target, values);
        string body;
        if (ret is null) body = $"{pre}{call}; {post}";
        else
        {
            Add("void*", "void*", "void*", "ret");
            var write = ViaOf(ret)!.Value switch
            {
                Via.Plain when IsNativeInt(ret) => $"*({Cs(ret)}*)ret = r;",
                Via.Text => $"*(Str*)ret = Bridge.Text({(ret.SpecialType == SpecialType.System_String ? "r" : "r.ToString()")});",
                Via.Object => "*(nint*)ret = Bridge.New(r);",
                Via.Span => $"M<{Cs(SpanElement(ret, out _)!)}[]>.Write(ret, r.ToArray());",
                _ => $"M<{Cs(ret)}>.Write(ret, r);",
            };
            body = $"{pre}{(SpanElement(ret, out _) is null ? "" : "")}var r = {call}; {post}{write}";
        }

        var types = tps.Select((_, i) => "nint t" + i).ToList();
        op.CTypes.InsertRange(0, tps.Select(_ => "void*"));
        op.BsParams.InsertRange(0, tps.Select((_, i) => "void* t" + i));
        string List(IEnumerable<string> xs) => string.Join(", ", xs);
        if (tps.Count == 0) op.Code = $"[UnmanagedCallersOnly] internal static nint F{op.Id}({List(ps)})\n{{ try {{ {body} return 0; }} catch (Exception e) {{ return Bridge.Fail(e); }} }}\n";
        else
        {
            var names = List(tps.Select(p => Cs(p)));
            op.Code = $"abstract class A{op.Id} {{ public abstract void Run({List(ps)}); }}\n"
                + $"sealed class G{op.Id}<{names}> : A{op.Id}{string.Concat(tps.Select(Constraints))}\n{{ public override void Run({List(ps)}) {{ {body} }} }}\n"
                + $"static readonly Site S{op.Id} = new(typeof(G{op.Id}<{new string(',', tps.Count - 1)}>));\n"
                + $"[UnmanagedCallersOnly] internal static nint F{op.Id}({List(types.Concat(ps))})\n{{ try {{ ((A{op.Id})S{op.Id}.Get({List(tps.Select((_, i) => "t" + i))})).Run({List(ps.Select(p => p[(p.LastIndexOf(' ') + 1)..]))}); return 0; }} catch (Exception e) {{ return Bridge.Fail(e); }} }}\n";
        }
        _ops.Add(op);
        return _byKey[key] = op;
    }

    private static string Constraints(ITypeParameterSymbol p)
    {
        var all = new List<string>();
        if (p.HasUnmanagedTypeConstraint) all.Add("unmanaged");
        else if (p.HasValueTypeConstraint) all.Add("struct");
        else if (p.HasReferenceTypeConstraint) all.Add("class");
        else if (p.HasNotNullConstraint) all.Add("notnull");
        all.AddRange(p.ConstraintTypes.Select(Cs));
        if (p.HasConstructorConstraint && !p.HasValueTypeConstraint) all.Add("new()");
        return all.Count == 0 ? "" : $" where {Cs(p)} : {string.Join(", ", all)}";
    }

    /// <summary>A delegate that writes its arguments in B# form, runs the closure and reads the result back.</summary>
    private static string CallbackCode(INamedTypeSymbol t, string callback)
    {
        var m = t.DelegateInvokeMethod!;
        int n = m.Parameters.Length;
        var sb = new StringBuilder($"new {Cs(t)}(({string.Join(", ", Enumerable.Range(0, n).Select(i => "x" + i))}) => {{ void** a = stackalloc void*[{Math.Max(n, 1)}]; ");
        for (int i = 0; i < n; i++)
        {
            var c = $"M<{Cs(m.Parameters[i].Type)}>";
            sb.Append($"byte* s{i} = stackalloc byte[{c}.Size]; {c}.Write(s{i}, x{i}); a[{i}] = s{i}; ");
        }
        if (m.ReturnsVoid) return sb.Append($"{callback}.Invoke(a, null); }})").ToString();
        var r = $"M<{Cs(m.ReturnType)}>";
        return sb.Append($"byte* z = stackalloc byte[{r}.Size]; new Span<byte>(z, {r}.Size).Clear(); {callback}.Invoke(a, z); return {r}.Take(z); }})").ToString();
    }

    private string Glue()
    {
        var sb = new StringBuilder("#nullable disable\n#pragma warning disable\nusing System;\nusing System.Runtime.InteropServices;\nnamespace BSharp;\npublic static unsafe class Entry\n{\n");
        int line = 7;
        foreach (var op in _ops)
        {
            op.Line = line;
            sb.Append(op.Code);
            line += op.Code.Count(c => c == '\n');
        }
        sb.Append("[UnmanagedCallersOnly] public static int Start(NativeApi* native, nint* api)\n{\n");
        sb.Append($"Types.Definitions = new Type[] {{ typeof(object), {string.Concat(_order.Select(b => b.Def.TypeKind == TypeKind.Enum || IsStatic(b.Def) ? "null, " : $"typeof({OpenCs(b.Def)}), "))}}};\n");
        foreach (var b in _order) if (b.Def.TypeKind == TypeKind.Enum) sb.Append($"Types.Enums[\"{b.Def.Name}\"] = typeof({OpenCs(b.Def)});\n");
        sb.Append("var t = native->Table;\n");
        for (int i = 0; i < _ops.Count; i++) sb.Append($"t[{i}] = (nint)(delegate* unmanaged<{Signature(_ops[i])}, nint>)&F{_ops[i].Id};\n".Replace("<, ", "<"));
        return sb.Append("int n = Bridge.Fill(api);\nBridge.Init(native);\nreturn n;\n}\n}\n").ToString();
    }

    // The parameter types of an entry point, from its C types: both sides agree on them.
    private static string Signature(Op op) => string.Join(", ", op.CTypes.Select((c, i) => op.BsParams[i].StartsWith("void* t") && op.BsParams[i][7..].All(char.IsDigit) ? "nint" : c switch
    {
        "void*" => "void*", "bs_str" => "Str", "bool" => "byte", "int8_t" => "sbyte", "uint8_t" => "byte", "int16_t" => "short", "uint16_t" => "ushort", "int32_t" => "int", "uint32_t" => "uint",
        "uint64_t" => op.Code.Contains($"nuint {op.BsParams[i].Split(' ')[^1]}") ? "nuint" : "ulong",
        "int64_t" => op.Code.Contains($"nint {op.BsParams[i].Split(' ')[^1]}") ? "nint" : "long", _ => c,
    }));

    // ---- B# side ----

    private const string Bridge = "global::Dotnet.DotnetBridge", RawName = "global::System.Runtime.CompilerServices.Raw", Failure = "global::Dotnet.DotnetException";

    private enum Kind { Static, Instance, Extension, Adopted, Operator }

    /// <summary>One B# declaration for an entry point.</summary>
    private sealed class Declaration
    {
        public required Kind Kind;
        /// <summary>Method name, or the words between the return type and the parameters of an operator.</summary>
        public required string Name;
        public List<ITypeParameterSymbol> Generics = [];
        /// <summary>What the type parameters of the entry point stand for here.</summary>
        public List<ITypeSymbol> TypeArgs = [];
        /// <summary>Parameters with the types they have here; the first one is the receiver of an extension.</summary>
        public List<Arg> Args = [];
        /// <summary>The same parameters as the entry point declares them.</summary>
        public List<Arg> Original = [];
        public ITypeSymbol? Ret, OriginalRet;
        public bool Params;
        /// <summary>Class to build from a returned reference, when it is not the one of the return type.</summary>
        public string? Wrap;
        /// <summary>Members that cannot declare an error end the program when .NET throws.</summary>
        public bool Fallible = true;
    }

    private static string Plain(string bs, ITypeSymbol t) => IsNullable(t, out var v) && (IsPlain(v) || v.TypeKind == TypeKind.Enum) ? $"global::System.Nullable<{bs[..^1]}>" : bs.TrimEnd('?');

    private void Write(StringBuilder sb, HashSet<string> signatures, Op? op, Declaration d)
    {
        if (op is null) return;
        StringBuilder ps = new(), pre = new();
        var call = d.TypeArgs.Select(t => TypeOf(Bs(t)!)).ToList();
        var signature = new StringBuilder(d.Kind == Kind.Operator ? d.Name : d.Name.TrimStart('@')).Append('`').Append(d.Generics.Count);
        var known = new HashSet<string>();
        if (d.Kind == Kind.Instance) call.Add("DotnetReference");
        for (int i = 0; i < d.Args.Count; i++)
        {
            var (a, via) = (d.Args[i], ViaOf(d.Original[i].Type)!.Value);
            var type = Bs(a.Type)!;
            var name = Parameter(a.Name, i);
            if (d.Kind == Kind.Adopted && i == 0) { call.Add("DotnetReference"); continue; }
            bool mut = a.ByRef || a.CopyBack || via == Via.Span && a.Type.Name == "Span";
            if (a.Ref == RefKind.Out && !a.Type.IsValueType && !type.EndsWith('?')) type += "?";
            ps.Append(ps.Length > 0 ? ", " : "").Append(d.Kind == Kind.Extension && i == 0 ? "this " : d.Params && i == d.Args.Count - 1 ? "params " : "").Append(mut ? "mut " : via == Via.Callback ? "[global::Owned] move " : "").Append(type).Append(' ').Append(name);
            signature.Append(mut ? ",&" : ",").Append(type.Replace("?", ""));
            var enumType = via == Via.Enum ? $"({Bs(((INamedTypeSymbol)a.Type).EnumUnderlyingType!)})" : "";
            if (mut) { call.Add($"(void*){RawName}.AddressOf(mut {name})"); if (a.ByRef) Know(a.Type, known); }
            else switch (via)
            {
                case Via.Object: call.Add($"global::Dotnet.DotnetObject.Reference({name})"); break;
                case Via.Slot or Via.Span:
                    pre.Append($"            view {type} __v{i} = {name};\n");
                    call.Add($"(void*){RawName}.AddressOf(mut __v{i})");
                    break;
                case Via.Callback:
                    pre.Append(Adapter((INamedTypeSymbol)a.Type, name, i, known));
                    call.Add("__c" + i);
                    break;
                default: call.Add(enumType + name); break;
            }
        }
        if (!signatures.Add(signature.ToString())) return;

        string ret = "void", result = "", back = "";
        if (d.Ret != null)
        {
            ret = d.Wrap ?? Bs(d.Ret)!;
            call.Add($"(void*){RawName}.AddressOf(mut __r)");
            if (ViaOf(d.OriginalRet!) == Via.Object)
            {
                result = "            long __r = 0;\n";
                back = (ret.EndsWith('?') ? "            if (__r == 0) return null;\n" : "") + $"            return new {ret.TrimEnd('?')}(new global::Dotnet.DotnetHandle(__r));\n";
            }
            else
            {
                result = $"            {ret} __r = default{(ret.EndsWith('?') ? "" : "!")};\n";
                back = "            return __r;\n";
                Know(d.Ret, known);
            }
        }
        bool capability = d.Kind == Kind.Static || d.Kind == Kind.Extension && ViaOf(d.Original[0].Type) != Via.Object;
        var generics = d.Generics.Count == 0 ? "" : "<" + string.Join(", ", d.Generics.Select(Name)) + ">";
        sb.Append($"        public {(d.Kind is Kind.Instance or Kind.Adopted ? "" : "static ")}{(d.Kind == Kind.Operator ? d.Name.Replace("$", ret) : $"{ret} {d.Name}")}{generics}({ps}){(capability ? " needs DotnetRuntime" : "")}{(d.Fallible ? " fails DotnetException" : "")}\n        {{\n");
        foreach (var k in known) sb.Append($"            {Bridge}.Know({TypeOf(k)});\n");
        sb.Append(pre).Append(result).Append($"            long __e = global::Dotnet.DotnetEntry.F{op.Id}({string.Join(", ", call)});\n");
        sb.Append(d.Fallible ? $"            if (__e != 0) fail new {Failure}(new global::Dotnet.DotnetHandle(__e));\n" : $"            {Bridge}.Check(__e);\n").Append(back).Append("        }\n");
    }

    /// <summary>The classes the .NET side will have to build for a type, besides those in type arguments of the call.</summary>
    private void Know(ITypeSymbol t, HashSet<string> known)
    {
        while (t is IArrayTypeSymbol a) t = a.ElementType;
        if (ViaOf(t) == Via.Object && t.SpecialType != SpecialType.System_Object && t is INamedTypeSymbol) known.Add(Bs(t, false)!.TrimEnd('?'));
    }

    /// <summary>Turns a closure of any signature into the one the bridge calls.</summary>
    private string Adapter(INamedTypeSymbol t, string name, int i, HashSet<string> known)
    {
        var m = t.DelegateInvokeMethod!;
        var sb = new StringBuilder($"            global::Dotnet.DotnetCallback __f{i} = move (__a, __z) => {{ ");
        for (int k = 0; k < m.Parameters.Length; k++)
        {
            var type = Bs(m.Parameters[k].Type)!;
            Know(m.Parameters[k].Type, known);
            sb.Append($"{type} __p{k} = {RawName}.Take(({Plain(type, m.Parameters[k].Type)}*)__a[{k}]); ");
        }
        var call = $"{name}({string.Join(", ", Enumerable.Range(0, m.Parameters.Length).Select(k => "__p" + k))})";
        if (m.ReturnsVoid) sb.Append(call + "; ");
        else if (ReturnsResult(m))
        {
            var ret = Bs(m.ReturnType)!;
            sb.Append($"global::System.Result<{ret}, {Failure}> __q = {call}; if (__q.IsError) return {Bridge}.Share(__q.Error.DotnetReference); {Bridge}.Give((long)__z, (long){RawName}.AddressOf(mut __q.Value), {RawName}.SizeOf<{Plain(ret, m.ReturnType)}>()); ");
        }
        else
        {
            var ret = Bs(m.ReturnType)!;
// Through numbers: the checker cannot know that a type parameter never stands for a borrow here (Types.Resolve refuses those).
            sb.Append($"{ret} __q = {call}; {Bridge}.Give((long)__z, (long){RawName}.AddressOf(mut __q), {RawName}.SizeOf<{Plain(ret, m.ReturnType)}>()); ");
        }
        return sb.Append($"return 0L; }};\n            long __c{i} = {Bridge}.Callback(move __f{i});\n").ToString();
    }

    // ---- choosing members ----

    private bool Wanted(string name) => _words.Contains(name);
    private void Skip(string name, string why) => _skipped.TryAdd(name, why);

    private static bool IsUsable(ISymbol m) => m.DeclaredAccessibility == Accessibility.Public
        && !m.GetAttributes().Any(a => a.AttributeClass?.Name == "ObsoleteAttribute" && a.ConstructorArguments.Length == 2 && a.ConstructorArguments[1].Value is true);

    private void Members(Bound b)
    {
        var t = b.Def;
        foreach (var m in t.GetMembers()) if (IsUsable(m)) Member(b, m);
        // An interface is a class here, so what it inherits is repeated in it.
        if (t.TypeKind == TypeKind.Interface)
            foreach (var i in t.AllInterfaces)
                foreach (var m in i.GetMembers()) if (IsUsable(m)) Member(b, m);
        if (Wanted("Implement") && Wanted(t.Name) && t.IsAbstract && !IsStatic(t))
        {
            if (t.TypeKind == TypeKind.Interface) Implement(b, null);
            else foreach (var c in t.InstanceConstructors.Where(c => c.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal)) Implement(b, c);
        }
    }

    /// <summary>`IThing.Implement(closures…)`: a .NET object whose abstract members run B# closures, one parameter for each.</summary>
    private void Implement(Bound b, IMethodSymbol? ctor)
    {
        const string name = "Implement";
        _renamed.Clear();
        _fallible = true;
        var t = b.Def;
        bool isInterface = t.TypeKind == TypeKind.Interface;
        var members = new List<ISymbol>();
        if (isInterface) foreach (var i in t.AllInterfaces.Prepend(t)) members.AddRange(i.GetMembers().Where(m => m.IsAbstract));
        else
        {
            var done = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            for (var c = t; c != null; c = c.BaseType)
                foreach (var m in c.GetMembers())
                {
                    if (m.IsAbstract && done.Add(m)) members.Add(m);
                    // An override in between settles the member it overrides.
                    for (var o = Base(m); o != null; o = Base(o)) done.Add(o);
                }
            static ISymbol? Base(ISymbol m) => m switch { IMethodSymbol x => x.OverriddenMethod, IPropertySymbol x => x.OverriddenProperty, IEventSymbol x => x.OverriddenEvent, _ => null };
        }

        List<Arg> args = ctor is null ? [] : ArgsOf(ctor.Parameters, ctor.Parameters.Length);
        if (ctor != null) foreach (var p in ctor.Parameters) if (!CanPass(p, p) || p.RefKind != RefKind.None || ViaOf(p.Type) == Via.Span) { Skip(name, _why); return; }
        int own = args.Count;
        StringBuilder fields = new(), body = new();
        var names = new HashSet<string>(args.Select(a => a.Name));
        var signatures = new HashSet<string>();
        bool ok = true;

        // The field that holds the closure of one method or accessor.
        string? Closure(string member, IMethodSymbol m)
        {
            if (m.IsGenericMethod || m.Parameters.Any(p => p.RefKind != RefKind.None) || m.RefKind != RefKind.None) { _why = $"its member `{m.ToDisplayString()}` cannot be written as a closure"; return null; }
            var types = m.Parameters.Select(p => p.Type.WithNullableAnnotation(p.NullableAnnotation)).ToList();
            if (!m.ReturnsVoid) types.Add(m.ReturnType.WithNullableAnnotation(m.ReturnNullableAnnotation));
            var open = _net.GetTypeByMetadataName($"System.{(m.ReturnsVoid ? "Action" : "Func")}{(types.Count == 0 ? "" : "`" + types.Count)}");
            if (open is null) { _why = $"its member `{m.ToDisplayString()}` has too many parameters"; return null; }
            var d = types.Count == 0 ? open : open.Construct([.. types], [.. types.Select(x => x.NullableAnnotation)]);
            if (types.Any(x => x.IsRefLikeType || x is IPointerTypeSymbol)) { _why = $"its member `{m.ToDisplayString()}` cannot be written as a closure"; return null; }
            if (Bs(d) is null) return null;
            var n = member;
            for (int k = 2; !names.Add(n); k++) n = member + k;
            args.Add(new(n, d));
            fields.Append($"{(fields.Length > 0 ? ", " : "")}{Cs(d)} f{args.Count}");
            return "f" + args.Count;
        }
        static string Camel(string s) => char.ToLowerInvariant(s[0]) + s[1..];
        foreach (var m in members)
        {
            var home = isInterface ? Cs(m.ContainingType) + ".@" : "";
            var access = isInterface ? "" : m.DeclaredAccessibility switch { Accessibility.Public => "public override ", Accessibility.Protected or Accessibility.ProtectedOrInternal => "protected override ", _ => "" };
            if (!isInterface && access.Length == 0) { _why = $"its member `{m.ToDisplayString()}` is not accessible"; ok = false; break; }
            switch (m)
            {
                case IMethodSymbol { MethodKind: MethodKind.Ordinary } f:
                    var ps = string.Join(", ", f.Parameters.Select((p, i) => $"{Cs(p.Type)} a{i}"));
                    var pass = string.Join(", ", f.Parameters.Select((_, i) => "a" + i));
                    var head = $"{access}{Cs(f.ReturnType)} {(isInterface ? home : "@")}{f.Name}({ps}) => ";
                    // IEnumerable.GetEnumerator beside IEnumerable<T>.GetEnumerator: the general one uses the other.
                    if (!signatures.Add($"{f.Name}({string.Join(",", f.Parameters.Select(p => Cs(p.Type)))})"))
                    {
                        var first = (IMethodSymbol)members.First(x => x.Name == f.Name && x is IMethodSymbol y && y.Parameters.Select(p => Cs(p.Type)).SequenceEqual(f.Parameters.Select(p => Cs(p.Type))));
                        body.Append($"{head}(({Cs(first.ContainingType)})this).@{f.Name}({pass}); ");
                        break;
                    }
                    if (Closure(Camel(f.Name), f) is { } c) body.Append($"{head}{c}({pass}); "); else ok = false;
                    break;
                case IPropertySymbol p:
                    var get = p.GetMethod is { } g ? Closure("get" + p.MetadataName, g) : "";
                    var set = p.SetMethod is { } s ? Closure("set" + p.MetadataName, s) : "";
                    if (get is null || set is null) { ok = false; break; }
                    var index = string.Join(", ", p.Parameters.Select((_, i) => "a" + i));
                    var place = p.IsIndexer ? $"{home.TrimEnd('@')}this[{string.Join(", ", p.Parameters.Select((x, i) => $"{Cs(x.Type)} a{i}"))}]" : (isInterface ? home : "@") + p.Name;
                    body.Append($"{access}{Cs(p.Type)} {place} {{ {(get.Length > 0 ? $"get => {get}({index}); " : "")}{(set.Length > 0 ? $"{(p.SetMethod!.IsInitOnly ? "init" : "set")} => {set}({(index.Length > 0 ? index + ", " : "")}value); " : "")}}} ");
                    break;
                case IEventSymbol e: _why = $"it has the event `{e.Name}`"; ok = false; break;
            }
            if (!ok) break;
        }
        if (!ok) { Skip(name, _why); return; }

        var tps = FlatParams(t);
        var generics = tps.Count == 0 ? "" : "<" + string.Join(", ", tps.Select(Cs)) + ">";
        var key = (ctor is null ? KeyOf(t) : KeyOf(ctor)) + "/implement";
        bool made = _byKey.ContainsKey(key);
        var op = OpFor(key, name, tps, null, args, t, (_, a) => $"({Cs(t)})new I{_ops.Count + 1}{generics}({string.Join(", ", a)})");
        if (op != null && !made)
        {
            var ctorPs = string.Join(", ", args.Take(own).Select((a, i) => $"{Cs(a.Type)} b{i}"));
            op.Code = $"sealed class I{op.Id}{generics}({ctorPs}{(own > 0 && fields.Length > 0 ? ", " : "")}{fields}) : {Cs(t)}{(isInterface ? "" : $"({string.Join(", ", Enumerable.Range(0, own).Select(i => "b" + i))})")}{string.Concat(tps.Select(Constraints))} {{ {body}}}\n" + op.Code;
        }
        Write(b.Members, b.Signatures, op, new() { Kind = Kind.Static, Name = name, TypeArgs = [.. tps], Args = args, Original = args, Ret = t, OriginalRet = t });
    }

    private void Member(Bound b, ISymbol m)
    {
        if (IsStatic(b.Def) && !m.IsStatic || m.IsStatic && m.IsAbstract || m.IsStatic && m.ContainingType.TypeKind == TypeKind.Interface && !SymbolEqualityComparer.Default.Equals(m.ContainingType, b.Def)) return;
        switch (m)
        {
            case IMethodSymbol { MethodKind: MethodKind.Constructor } c when Wanted("New") && Wanted(b.Def.Name) && !b.Def.IsAbstract:
                Method(b, c, "New");
                break;
            case IMethodSymbol { MethodKind: MethodKind.Ordinary } f when Wanted(f.Name):
                if (f.IsOverride && Overridden(f) || f.Name == "GetEnumerator" && f.Parameters.IsEmpty && Wanted("foreach") || f.Name == "Dispose" && f.Parameters.IsEmpty && IsDisposable(b.Def)) break;
                Method(b, f, f.Name);
                break;
            case IPropertySymbol p:
                if (p.IsOverride && p.OverriddenProperty is { } o && Inherited(o.ContainingType)) break;
                if (p.GetMethod is { DeclaredAccessibility: Accessibility.Public } && Wanted(p.MetadataName)) Access(b, p, p.Parameters, p.Type, p.RefKind, false);
                if (p.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false } && Wanted("Set" + p.MetadataName)) Access(b, p, p.Parameters, p.Type, p.RefKind, true);
                break;
            case IFieldSymbol f when b.Def.TypeKind != TypeKind.Enum:
                if (Wanted(f.Name))
                {
                    if (f.HasConstantValue && (IsPlain(f.Type) && f.Type.SpecialType is not (SpecialType.System_Single or SpecialType.System_Double) || f.Type.SpecialType == SpecialType.System_String && f.ConstantValue != null))
                        b.Members.Append($"        public const {Bs(f.Type, false)} {Id(f.Name)} = {SymbolDisplay.FormatPrimitive(f.ConstantValue!, true, false)};\n");
                    else Access(b, f, [], f.Type, RefKind.None, false);
                }
                if (!f.IsConst && !f.IsReadOnly && Wanted("Set" + f.Name)) Access(b, f, [], f.Type, RefKind.None, true);
                break;
            case IEventSymbol e when Wanted("Add" + e.Name) && (e.IsStatic || !b.Def.IsValueType) && !e.IsOverride:
                Event(b, e);
                break;
        }
    }

    private bool Inherited(INamedTypeSymbol t) => t.SpecialType != SpecialType.System_Object && _types.ContainsKey(t.OriginalDefinition);
    /// <summary>The bound base class already has it, and the call is virtual on the .NET side.</summary>
    private bool Overridden(IMethodSymbol m)
    {
        for (var o = m.OverriddenMethod; o != null; o = o.OverriddenMethod)
            if (o.ContainingType.SpecialType == SpecialType.System_Object || Inherited(o.ContainingType) && SymbolEqualityComparer.IncludeNullability.Equals(o.ReturnType, m.ReturnType)) return true;
        return m.Name is "ToString" && m.Parameters.IsEmpty;
    }

    private static List<Arg> ArgsOf(ImmutableArray<IParameterSymbol> ps, int count, bool copyBack = false)
        => [.. ps.Take(count).Select(p => new Arg(p.Name, p.Type, p.RefKind is RefKind.Ref or RefKind.Out ? p.RefKind : RefKind.None, copyBack && IsChangeable(p.Type)))];
    private static bool IsChangeable(ITypeSymbol t) => t is IArrayTypeSymbol { IsSZArray: true } a && IsPlain(a.ElementType) && a.ElementType.SpecialType != SpecialType.System_Char;

    private bool CanPass(IParameterSymbol p, IParameterSymbol here)
    {
        if (p.RefKind is RefKind.Ref or RefKind.Out && ViaOf(p.Type) is Via.Callback or Via.Span || p.RefKind is RefKind.Ref or RefKind.Out && (IsNativeInt(p.Type) || SpanElement(p.Type, out _) != null)) { _why = $"it takes `{p.ToDisplayString()}`"; return false; }
        return ViaOf(p.Type) != null && Bs(here.Type) != null;
    }
    private bool CanReturn(ITypeSymbol t, ITypeSymbol here)
    {
        if (ViaOf(t) is not { } via || Bs(here) is null) return false;
        if (via != Via.Callback) return true;
        _why = "it returns a delegate";
        return false;
    }

    private static string KeyOf(ISymbol s) => s.OriginalDefinition.GetDocumentationCommentId() ?? s.ToDisplayString();
    private static string Static(INamedTypeSymbol t) => Cs(t);
    private static string TypeList(IMethodSymbol m) => m.Arity == 0 ? "" : "<" + string.Join(", ", m.TypeParameters.Select(Cs)) + ">";

    /// <summary>Gives new names to the method's type parameters that its type already uses.</summary>
    private void Rename(IEnumerable<string> taken, IEnumerable<ITypeParameterSymbol> generics)
    {
        _renamed.Clear();
        var used = taken.ToHashSet();
        foreach (var g in generics) { var n = Id(g.Name); while (!used.Add(n)) n += "_"; if (n != Id(g.Name)) _renamed[g.OriginalDefinition] = n; }
    }

    private void Method(Bound b, IMethodSymbol m, string name, StringBuilder? to = null, HashSet<string>? signatures = null, Kind? kind = null, List<ITypeParameterSymbol>? generics = null)
    {
        var def = m.OriginalDefinition;
        _fallible = CanFail(def);
        bool ctor = def.MethodKind == MethodKind.Constructor;
        generics ??= [.. m.TypeParameters];
        Rename(FlatParams(b.Def).Select(p => Id(p.Name)), generics);
        var home = def.ContainingType;
        ITypeSymbol? ret = ctor ? home : def.ReturnsVoid ? null : def.ReturnType, here = ctor ? m.ContainingType : def.ReturnsVoid ? null : m.ReturnType;
        if (ret != null && !CanReturn(ret, here!)) { Skip(name, _why); return; }
        int usable = 0;
        while (usable < def.Parameters.Length && CanPass(def.Parameters[usable], m.Parameters[usable])) usable++;
        int required = def.Parameters.Count(p => !p.IsOptional && !p.IsParams);
        if (usable < required) { Skip(name, _why); return; }
        var tps = FlatParams(home).Concat(def.TypeParameters).ToList();
        var targs = FlatArgs(m.ContainingType).Concat(m.TypeArguments).ToList();
        foreach (var t in targs) if (Bs(t) is null) { Skip(name, _why); return; }
        kind ??= def.IsExtensionMethod && home.ContainingType is null ? Kind.Extension : def.IsStatic || ctor ? Kind.Static : Kind.Instance;
        for (int k = usable; k >= required; k--)
            foreach (var copyBack in def.Parameters.Take(k).Any(p => p.RefKind == RefKind.None && !p.IsParams && IsChangeable(p.Type)) ? new[] { false, true } : [false])
            {
                var original = ArgsOf(def.Parameters, k, copyBack);
                var receiver = def.IsStatic || ctor ? null : home;
                var op = OpFor($"{KeyOf(def)}/{k}{(copyBack ? "&" : "")}", name, tps, receiver, original, ret,
                    (self, a) => ctor ? $"new {Cs(home)}({string.Join(", ", a)})" : $"{(receiver is null ? Static(home) : self)}.@{def.Name}{TypeList(def)}({string.Join(", ", a)})");
                Write(to ?? b.Members, signatures ?? b.Signatures, op, new()
                {
                    Kind = kind.Value, Name = Id(name), Generics = generics, TypeArgs = targs, Args = ArgsOf(m.Parameters, k, copyBack), Original = original,
                    Ret = here, OriginalRet = ret, Params = k == def.Parameters.Length && def.Parameters is [.., { IsParams: true, Type: IArrayTypeSymbol }],
                });
            }
    }

    /// <summary>Reading (`X()`) or changing (`SetX(value)`) a property, an indexer or a field.</summary>
    private void Access(Bound b, ISymbol m, ImmutableArray<IParameterSymbol> index, ITypeSymbol type, RefKind refKind, bool set)
    {
        _renamed.Clear();
        _fallible = true;
        var def = m.OriginalDefinition;
        var (name, original, originalType) = def switch { IPropertySymbol p => (p.MetadataName, p.Parameters, p.Type), IFieldSymbol f => (f.Name, [], f.Type), _ => throw new InvalidOperationException() };
        var shown = set ? "Set" + name : name;
        var args = ArgsOf(original, original.Length);
        var here = ArgsOf(index, index.Length);
        for (int i = 0; i < index.Length; i++) if (!CanPass(original[i], index[i])) { Skip(shown, _why); return; }
        if (set ? ViaOf(originalType) is null || Bs(type) is null : !CanReturn(originalType, type)) { Skip(shown, _why); return; }
        if (set) { args.Add(new("item", originalType)); here.Add(new("item", type)); }
        var home = def.ContainingType;
        var op = OpFor(KeyOf(def) + (set ? "/set" : "/get"), shown, FlatParams(home), def.IsStatic ? null : home, args, set ? null : originalType, (self, a) =>
        {
            var target = def.IsStatic ? Static(home) : self;
            var place = original.Length > 0 ? $"{target}[{string.Join(", ", a.Take(original.Length))}]" : $"{target}.@{def.Name}";
            return set ? $"{place} = {a[^1]}" : place;
        });
        Write(b.Members, b.Signatures, op, new()
        {
            Kind = def.IsStatic ? Kind.Static : Kind.Instance, Name = Id(shown), TypeArgs = FlatArgs(m.ContainingType), Args = here, Original = args, Ret = set ? null : type, OriginalRet = set ? null : originalType,
        });
    }

    /// <summary>`AddX(handler)`: the result removes the handler when disposed.</summary>
    private void Event(Bound b, IEventSymbol e)
    {
        _renamed.Clear();
        _fallible = true;
        var def = e.OriginalDefinition;
        var name = "Add" + def.Name;
        if (Bs(e.Type) is null) { Skip(name, _why); return; }
        var ret = _net.GetTypeByMetadataName("BSharp.Subscription")!;
        Bs(ret);
        var home = def.ContainingType;
        var op = OpFor(KeyOf(def) + "/add", name, FlatParams(home), def.IsStatic ? null : home, [new("handler", def.Type)], ret, (self, a) =>
            $"((Func<{Cs(def.Type)}, Subscription>)(h => {{ {(def.IsStatic ? "" : $"var o = {self}; ")}{(def.IsStatic ? Static(home) : "o")}.@{def.Name} += h; return new Subscription(() => {(def.IsStatic ? Static(home) : "o")}.@{def.Name} -= h); }}))({a[0]})");
        Write(b.Members, b.Signatures, op, new() { Kind = def.IsStatic ? Kind.Static : Kind.Instance, Name = name, TypeArgs = FlatArgs(e.ContainingType), Args = [new("handler", e.Type)], Original = [new("handler", def.Type)], Ret = ret, OriginalRet = ret });
    }

    // ---- what depends on the other bound types ----

    private INamedTypeSymbol Added => _net.GetTypeByMetadataName("BSharp.Added")!;

    private bool Ready(ITypeSymbol t) => ViaOf(t) is { } v && v is not (Via.Span or Via.Callback) && SpanElement(t, out _) is null && t switch
    {
        IArrayTypeSymbol a => Ready(a.ElementType) && a.ElementType is not IArrayTypeSymbol,
        ITypeParameterSymbol or IDynamicTypeSymbol => true,
        INamedTypeSymbol n => IsPlain(n) || IsNativeInt(n) || n.SpecialType is SpecialType.System_String or SpecialType.System_Object || (IsNullable(n, out var x) ? Ready(x) : _types.ContainsKey(n.OriginalDefinition) && FlatArgs(n).All(Ready)),
        _ => false,
    };

    private void Links(Bound b)
    {
        _renamed.Clear();
        var t = b.Def;
        var self = SelfText(t);
        var parent = ParentOf(t);
        foreach (var i in t.AllInterfaces)
        {
            if (!_types.ContainsKey(i.OriginalDefinition) || parent != null && parent.AllInterfaces.Contains(i, SymbolEqualityComparer.Default) || Bs(i, false) is not { } to || !b.LinkSignatures.Add("implicit " + to)) continue;
            b.Links.Append($"        public static implicit operator {to}({self} source) => new {to}(new global::Dotnet.DotnetHandle({Bridge}.Share(global::Dotnet.DotnetObject.Reference(source))));\n");
        }

        // B# arrays go where .NET takes a sequence.
        if (t.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T or SpecialType.System_Collections_Generic_IList_T or SpecialType.System_Collections_Generic_ICollection_T or SpecialType.System_Collections_Generic_IReadOnlyList_T or SpecialType.System_Collections_Generic_IReadOnlyCollection_T)
        {
            var from = Added.GetMembers("FromArray").OfType<IMethodSymbol>().First();
            var array = _net.CreateArrayTypeSymbol(t.TypeParameters[0]);
            var op = OpFor("FromArray", "FromArray", [.. from.TypeParameters], null, [new("items", from.Parameters[0].Type)], from.ReturnType, (_, a) => $"Added.FromArray({a[0]})");
            Write(b.Links, b.LinkSignatures, op, new() { Kind = Kind.Operator, Name = "implicit operator $", TypeArgs = [t.TypeParameters[0]], Args = [new("items", array)], Original = [new("items", from.Parameters[0].Type)], Ret = from.ReturnType, OriginalRet = from.ReturnType, Wrap = self, Fallible = false });
        }

        foreach (var m in Added.GetMembers("Await").OfType<IMethodSymbol>())
            if (SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type.OriginalDefinition, t))
                Method(b, m.Arity == 0 ? m : m.Construct([.. t.TypeParameters]), "Await", b.Links, b.LinkSignatures, Kind.Adopted, []);

        if (Wanted("foreach"))
        {
            var sources = t.AllInterfaces.Prepend(t).Where(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T).ToList();
            bool plain = t.AllInterfaces.Prepend(t).Any(i => i.SpecialType == SpecialType.System_Collections_IEnumerable);
            if ((sources.Count > 0 || plain) && (sources.Count == 0 || Bs(sources[0].TypeArguments[0]) != null))
            {
                var m = Added.GetMembers(sources.Count > 0 ? "Enumerate" : "EnumerateObjects").OfType<IMethodSymbol>().First();
                var arg = new Arg("source", m.Parameters[0].Type);
                var op = OpFor(m.Name, "GetEnumerator", [.. m.TypeParameters], null, [arg], m.ReturnType, (_, a) => $"Added.{m.Name}({a[0]})");
                List<ITypeSymbol> targs = sources.Count > 0 ? [sources[0].TypeArguments[0]] : [];
                Write(b.Links, b.LinkSignatures, op, new() { Kind = Kind.Adopted, Name = "GetEnumerator", TypeArgs = targs, Args = [arg], Original = [arg], Ret = m.ReturnType, OriginalRet = m.ReturnType, Fallible = false,
                    Wrap = $"{Prefix}.DotnetEnumerator<{(targs.Count > 0 ? Bs(targs[0]) : Prefix + ".DotnetObject")}>" });
            }
        }

        foreach (var m in t.GetMembers().OfType<IMethodSymbol>())
            if (m.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion && IsUsable(m)) Operator(b, m);
    }

    private static readonly Dictionary<string, string> s_pairs = new() { ["op_Equality"] = "op_Inequality", ["op_LessThan"] = "op_GreaterThan", ["op_LessThanOrEqual"] = "op_GreaterThanOrEqual" };

    private static readonly Dictionary<string, string> s_opposite = new() { ["=="] = "!=", ["!="] = "==", ["<"] = ">", [">"] = "<", ["<="] = ">=", [">="] = "<=" };

    private void Operator(Bound b, IMethodSymbol m)
    {
        bool conversion = m.MethodKind == MethodKind.Conversion;
        if (m.IsAbstract || m.Name.Contains("Checked") || m.Name is "op_True" or "op_False" or "op_Increment" or "op_Decrement" or "op_UnsignedRightShift" || !m.Parameters.All(p => p.RefKind is RefKind.None or RefKind.In && Ready(p.Type)) || !Ready(m.ReturnType)) return;
        var sign = conversion ? "" : SyntaxFacts.GetText(SyntaxFacts.GetOperatorKind(m.Name));
        if (!conversion && (sign.Length == 0 || !Wanted(sign) && !Wanted(sign + "=") && !(s_opposite.TryGetValue(sign, out var twin) && Wanted(twin)))) return;
        // C# wants these in pairs: when the .NET side rejects one, the other goes too.
        foreach (var (x, y) in s_pairs)
            if (m.Name == x || m.Name == y)
            {
                var other = m.Name == x ? y : x;
                if (!m.ContainingType.GetMembers(other).OfType<IMethodSymbol>().Any(o => o.Parameters.Select(p => p.Type).SequenceEqual(m.Parameters.Select(p => p.Type), SymbolEqualityComparer.Default) && !_bad.Contains(KeyOf(o) + "~"))) return;
            }
        var args = ArgsOf(m.Parameters, m.Parameters.Length);
        var word = m.Name == "op_Implicit" ? "implicit" : "explicit";
        // Text and the numbers convert to DotnetObject already; a second way would be ambiguous only for that class.
        var op = OpFor(KeyOf(m) + "~", m.Name, FlatParams(b.Def), null, args, m.ReturnType, (_, a) => conversion ? $"({Cs(m.ReturnType)}){a[0]}" : a.Count == 1 ? $"({sign}{a[0]})" : $"({a[0]} {sign} {a[1]})");
        Write(b.Links, b.LinkSignatures, op, new() { Kind = Kind.Operator, Name = conversion ? $"{word} operator $" : $"$ operator {sign}", TypeArgs = [.. FlatParams(b.Def)], Args = args, Original = args, Ret = m.ReturnType, OriginalRet = m.ReturnType, Fallible = false });
    }

    /// <summary>Extension methods over an interface, repeated for the bound types that implement it: C# does not apply user conversions to a receiver.</summary>
    private void Extensions(Bound b)
    {
        foreach (var m in b.Def.GetMembers().OfType<IMethodSymbol>())
        {
            if (!m.IsExtensionMethod || !IsUsable(m) || !Wanted(m.Name) || m.Parameters[0].Type is not INamedTypeSymbol { TypeKind: TypeKind.Interface } receiver) continue;
            foreach (var c in _order.ToArray())
            {
                if (IsStatic(c.Def) || c.Def.TypeKind is TypeKind.Enum || SymbolEqualityComparer.Default.Equals(c.Def, receiver.OriginalDefinition)) continue;
                if (c.Def.AllInterfaces.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, receiver.OriginalDefinition)) is not { } found) continue;
                var map = new Dictionary<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default);
                if (!Unify(receiver, found, map)) continue;
                var made = m.Arity == 0 ? m : m.Construct([.. m.TypeParameters.Select(p => map.GetValueOrDefault(p) ?? p)]);
                ReceiverMethod(b, m, made, c.Def, [.. FlatParams(c.Def), .. m.TypeParameters.Where(p => !map.ContainsKey(p))]);
            }
        }
    }

    private static bool Unify(ITypeSymbol pattern, ITypeSymbol actual, Dictionary<ITypeParameterSymbol, ITypeSymbol> map)
    {
        if (pattern is ITypeParameterSymbol p) return map.TryAdd(p, actual) || SymbolEqualityComparer.Default.Equals(map[p], actual);
        if (pattern is INamedTypeSymbol { Arity: > 0 } a && actual is INamedTypeSymbol b && SymbolEqualityComparer.Default.Equals(a.OriginalDefinition, b.OriginalDefinition))
            return a.TypeArguments.Zip(b.TypeArguments).All(x => Unify(x.First, x.Second, map));
        return SymbolEqualityComparer.Default.Equals(pattern, actual);
    }

    private void ReceiverMethod(Bound b, IMethodSymbol def, IMethodSymbol made, INamedTypeSymbol receiver, List<ITypeParameterSymbol> generics)
    {
        Rename([], generics);
        _fallible = CanFail(def);
        if (def.ReturnType is var r && !def.ReturnsVoid && !CanReturn(r, made.ReturnType)) return;
        int usable = 1;
        while (usable < def.Parameters.Length && CanPass(def.Parameters[usable], made.Parameters[usable])) usable++;
        int required = def.Parameters.Count(p => !p.IsOptional && !p.IsParams);
        if (made.TypeArguments.Any(t => Bs(t) is null)) return;
        for (int k = usable; k >= required; k--)
        {
            var original = ArgsOf(def.Parameters, k);
            var args = ArgsOf(made.Parameters, k);
            args[0] = args[0] with { Type = receiver };
            var op = OpFor($"{KeyOf(def)}/{k}", def.Name, [.. def.TypeParameters], null, original, def.ReturnsVoid ? null : def.ReturnType, (_, a) => $"{Static(def.ContainingType)}.@{def.Name}{TypeList(def)}({string.Join(", ", a)})");
            Write(b.Links, b.LinkSignatures, op, new()
            {
                Kind = Kind.Extension, Name = Id(def.Name), Generics = generics, TypeArgs = [.. made.TypeArguments], Args = args, Original = original,
                Ret = def.ReturnsVoid ? null : made.ReturnType, OriginalRet = def.ReturnsVoid ? null : def.ReturnType, Params = k == def.Parameters.Length && def.Parameters is [.., { IsParams: true, Type: IArrayTypeSymbol }],
            });
        }
    }
}
