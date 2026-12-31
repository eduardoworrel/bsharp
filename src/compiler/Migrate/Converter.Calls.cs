using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Migrate;

// Calls: what they pass, what they can give back, and .NET members that have another form in B#.
internal sealed partial class Converter
{
    /// <summary>Errors and services that B# has where C# only calls .NET.</summary>
    public static (IEnumerable<INamedTypeSymbol>, IEnumerable<string>)? Effects(SyntaxNode at, SemanticModel model)
    {
        if (model.GetSymbolInfo(at).Symbol is not { ContainingType: not null } s) return null;
        return Library.Name(s) switch
        {
            "System.Int32.Parse" or "System.Int64.Parse" or "System.Double.Parse" or "System.Decimal.Parse" => ([model.Compilation.GetTypeByMetadataName("System.FormatException")!], []),
            "System.DateTime.UtcNow" => ([], ["Clock"]),
            "System.Random.Shared" => ([], ["Random"]),
            _ => null,
        };
    }

    public override void Visit(SyntaxNode? n)
    {
        if (n is null) return;
        // What is used as if it could not be null.
        bool present = facts.Present.Contains(n), fails = facts.ErrorsOf(n).Count > 0;
        if (present) Check("null", n, "this may be null: C# finds out with a `NullReferenceException`, and `!` ends the program");
        if (present && !fails) Edits.After(n, "!");
        if (facts.Moved.Contains(n)) Edits.Before(n, "move ");
        if (facts.Lifted.TryGetValue(n, out var held)) { Edits.Replace(n, held); return; }
        if (facts.Cloned.Contains(n))
        {
            bool loose = n is not (IdentifierNameSyntax or MemberAccessExpressionSyntax or MemberBindingExpressionSyntax or InvocationExpressionSyntax or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax or LiteralExpressionSyntax or ThisExpressionSyntax);
            if (loose) Edits.Before(n, "(");
            Edits.After(n, (loose ? ")" : "") + (facts.Perhaps.Contains(n) ? "?.Clone()" : ".Clone()"));
        }
        if (facts.Iterated.Contains(n)) Edits.After(n, ".Iter()");
        if (n is ExpressionSyntax) Unwrap(n);
        if (present && fails) Edits.After(n, "!");
        base.Visit(n);
    }

    /// <summary>`?` after a call that can fail.</summary>
    private void Unwrap(SyntaxNode n)
    {
        if (facts.ErrorsOf(n).Count == 0) return;
        if (n is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax)) return;
        if (facts.Owner(n) is (null, _)) { Decide("errors", n, $"{Names(facts.ErrorsOf(n))} can leave this call, and nothing here can receive it", "make the value in a function that can fail"); return; }
        if (n.Ancestors().TakeWhile(x => x is not MemberDeclarationSyntax).OfType<AnonymousFunctionExpressionSyntax>().Any())
        {
            Decide("errors", n, $"{Names(facts.ErrorsOf(n))} can leave this call, and the type of the function around it does not say so", "use a loop, or give back a `Result`");
            return;
        }
        if (facts.Closed(n)) { Closed(n, facts.ErrorsOf(n)); return; }
        SyntaxNode outer = n.Parent is AwaitExpressionSyntax a ? a : n;
        while (outer.Parent is ParenthesizedExpressionSyntax) return_(ref outer);
        // `a?.F()?` asks for the error of the whole; in the middle of a chain there is no way to write it.
        if (outer.AncestorsAndSelf().TakeWhile(x => x is ExpressionSyntax).OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault(c => c.WhenNotNull.Span.Contains(outer.Span) && c.WhenNotNull.Span.Start == outer.SpanStart) is { } chain && (chain.WhenNotNull != outer || chain.Parent is MemberAccessExpressionSyntax or ConditionalAccessExpressionSyntax))
        {
            Decide("errors", n, $"{Names(facts.ErrorsOf(n))} can leave this call, in the middle of a `?.` chain", "test for null first, and then call");
            return;
        }
        bool tight = outer.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax || outer.Parent is ConditionalAccessExpressionSyntax of && of.Expression == outer || outer.Parent is ConditionalExpressionSyntax c && c.WhenFalse != outer || _tight.Contains(outer) || _tight.Contains(n);
        if (tight) Edits.Before(n, "(");
        Edits.After(n, tight ? "?)" : "?");
        static void return_(ref SyntaxNode x) => x = x.Parent!;
    }

    /// <summary>An error that leaves a function whose form .NET settled, such as `ToString`.</summary>
    private void Closed(SyntaxNode at, IEnumerable<INamedTypeSymbol> errors)
    {
        if (facts.Owner(at).Method is { } m && facts.Outside(m) is { } up) Decide("errors", at, $"{Names(errors)} can leave `{m.Name}`, and `{up.ContainingType.Name}.{up.Name}` does not let it fail", "give back something that says so, or check before the call");
    }

    public override void VisitObjectCreationExpression(ObjectCreationExpressionSyntax n) { Creation(n, n.Type); if (!_done.Remove(n)) base.VisitObjectCreationExpression(n); }
    public override void VisitImplicitObjectCreationExpression(ImplicitObjectCreationExpressionSyntax n) { Creation(n, null); base.VisitImplicitObjectCreationExpression(n); }
    /// <summary>Nodes that were rewritten whole.</summary>
    private readonly HashSet<SyntaxNode> _done = [];

    private void Creation(BaseObjectCreationExpressionSyntax n, TypeSyntax? type)
    {
        if (Symbol(n) is not IMethodSymbol m) return;
        var t = m.ContainingType;
        if (type is null) Use(t);
        Pass(n, m);
        if (t.Is("System.Text.StringBuilder") && m.Parameters is [{ Type.SpecialType: SpecialType.System_String }])
        {
            if (n.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Variables.Count: 1, Parent: LocalDeclarationStatementSyntax { Parent: BlockSyntax or GlobalStatementSyntax } made } } v })
            {
                Edits.Replace(n.ArgumentList!, "()");
                Edits.After(made, $" {v.Identifier.Text}.Append(", n.ArgumentList!.Arguments[0].Expression.Span, ");");
            }
            else Decide("library", n, "a B# `StringBuilder` starts empty", "make it first, and then `Append` the text");
            return;
        }
        if (t.Is("System.Text.StringBuilder") && m.Parameters is [{ Type.SpecialType: SpecialType.System_Int32 }] && model.GetConstantValue(n.ArgumentList!.Arguments[0].Expression) is var size && (size.HasValue || n.ArgumentList.Arguments[0].Expression.DescendantNodesAndSelf().All(x => x is not (InvocationExpressionSyntax or AssignmentExpressionSyntax or PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax)))) { DropArgument(n.ArgumentList.Arguments[0]); return; }
        if (Shapes.InSource(m) && facts.Fails(m).Count > 0)
        {
            if (MakerOf(m) is not { } maker) { if (facts.ErrorsOf(n).Count > 0) Decide("constructor", n, $"this constructor can fail with {Names(facts.Fails(m))}, and a constructor cannot give back an error", "call the function that takes its place"); }
            else if (n.Initializer != null) Decide("constructor", n, $"`{t.Name}.{maker}(…)?` takes the place of this constructor, and an initializer cannot follow it", "keep the object in a variable and set the properties after");
            else if (type != null) { Edits.Replace(TextSpan.FromBounds(n.NewKeyword.SpanStart, type.SpanStart), ""); Edits.After(type, "." + maker); }
            else Edits.Replace(n.NewKeyword, $"{t.ToMinimalDisplayString(model, n.SpanStart)}.{maker}");
            return;
        }
        if (Shapes.InSource(m)) return;
        var full = Shapes.Full(t);
        if (Support.IsException(full) || full == "System.Exception")
        {
            if (m.Parameters.Any(p => p.Type.Is("System.Exception"))) Decide("errors", n, "an error in B# has no inner exception", "put what matters of it in the message or in a member of your error type");
            else if (t.Name == "ArgumentOutOfRangeException" && n.ArgumentList is { Arguments: [{ NameColon: null, Expression: var named }, { NameColon: null, Expression: var value }, { NameColon: null, Expression: var why }] } list)
            {
                Edits.Replace(list, "(", named.Span, ", ", why.Span, ", $\"{", value.Span, "}\")");
                Shown(value);
            }
            else if (full == "System.Exception" && m.Parameters.IsEmpty && n.ArgumentList is { } none) Edits.Replace(none, "(\"Exception of type 'System.Exception' was thrown.\")");
            return;
        }
        if (full.StartsWith("System.Collections.Generic.") && m.Parameters is [{ Type: var given }, ..] && n.ArgumentList is { Arguments: [{ Expression: var from }, ..] })
        {
            // Text is compared by its characters in B#, as `Ordinal` does.
            if (m.Parameters is [{ Type.Name: "IEqualityComparer" or "IComparer" }] && Symbol(from)?.Name is "Ordinal" && Symbol(from)!.ContainingType.Is("System.StringComparer")) { DropArgument((ArgumentSyntax)from.Parent!); return; }
            if (m.Parameters.Any(p => p.Type.Name is "IEqualityComparer" or "IComparer")) { Decide("library", n, $"a B# `{t.Name}` compares by the key's own rules, without a comparer", "use a key type of yours that implements `IEquatable` and `IHashable`, or `IComparable` for order"); return; }
            if (given.SpecialType == SpecialType.System_Int32) return;
            if (t.Name is "List" or "HashSet" && type != null && n.Initializer is null && Copies(t.TypeArguments[0], from, n))
            {
                Edits.Replace(n, from.Span, $"{Duplicate(from)}.To{t.Name}()");
                Visit(from);
                _done.Add(n);
            }
            else if (t.Name is not ("List" or "HashSet")) Decide("library", n, $"a B# `{t.Name}` is not made from another collection", "add the items in a loop, or use `.Clone()` for one of the same type");
            return;
        }
        if (!m.Parameters.IsEmpty || Library.Type(t) != null) Listed(n, m);
    }

    /// <summary>Whether giving copies of the items to another collection changes nothing; otherwise it asks who owns them.</summary>
    private bool Copies(ITypeSymbol item, ExpressionSyntax from, SyntaxNode at)
    {
        if (Shapes.Immutable(item) || item is not ITypeParameterSymbol && !Lent(from)) return true;
        Decide("ownership", at, $"both collections would hold the same `{item.Name}` objects, and in B# each one has a single owner", "keep them in one place and give the other a `List<view T>` or their positions");
        return false;
    }

    /// <summary>What follows a sequence to have items of its own.</summary>
    private string Duplicate(ExpressionSyntax from) => !Lent(from) ? "" : Items(Type(from)) is { } t && Shapes.Copied(t) ? ".Select(x => x)" : ".Select(x => x.Clone())";
    private static ITypeSymbol? Items(ITypeSymbol? t) => t switch
    {
        IArrayTypeSymbol a => a.ElementType,
        INamedTypeSymbol n when n is { Name: "IEnumerable", Arity: 1 } => n.TypeArguments[0],
        INamedTypeSymbol n => n.AllInterfaces.FirstOrDefault(i => i is { Name: "IEnumerable", Arity: 1 })?.TypeArguments[0],
        _ => null,
    };

    /// <summary>Whether the items of a sequence are borrowed from a collection, and not made on the way.</summary>
    private bool Lent(ExpressionSyntax e)
    {
        e = Shapes.Bare(e);
        if (e is InvocationExpressionSyntax i && Symbol(i) is IMethodSymbol m)
        {
            if (m.ContainingType.Is("System.Linq.Enumerable"))
                if (m.Name == "Select" && i.ArgumentList.Arguments is [{ Expression: LambdaExpressionSyntax { ExpressionBody: { } part } }] && facts.IsPlace(part)) return !Shapes.Copied(Type(part)!) && Lent(Facts.Receiver(i)!);
            if (m.ContainingType.Is("System.Linq.Enumerable"))
                return m.Name is not ("Select" or "SelectMany" or "GroupBy" or "Zip" or "Chunk" or "Range" or "Repeat" or "Empty" or "ToList" or "ToArray" or "Join" or "Index") ? Facts.Receiver(i) is { } r && Type(r)?.SpecialType != SpecialType.System_String && Lent(r) : m.Name is "ToList" or "ToArray";
            if (Shapes.InSource(m) && m.DeclaringSyntaxReferences[0].GetSyntax() is var d && Sequence(m.ReturnType) != null)
                return !d.DescendantNodes().Any(x => x is YieldStatementSyntax) && Results(d).Any(Lent);
            return m.ContainingType.SpecialType != SpecialType.System_String;
        }
        if (e is IdentifierNameSyntax id && Symbol(id) is ILocalSymbol l && l.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: InvocationExpressionSyntax v } && Sequence(l.Type) != null) return Lent(v);
        return true;
    }

    /// <summary>Words that go with arguments: `mut` where the parameter says so.</summary>
    private void Pass(SyntaxNode call, IMethodSymbol m)
    {
        foreach (var (arg, p) in facts.Arguments(call, m))
        {
            if (arg.Parent is ArgumentSyntax { RefKindKeyword: { RawKind: (int)SyntaxKind.RefKeyword } word }) Edits.Replace(word, "mut");
            else if (arg.Parent is ArgumentSyntax { RefKindKeyword: { RawKind: (int)SyntaxKind.InKeyword } let }) Edits.Remove(let);
            else if (facts.Mut(p) || Library.Changed(m) == p.Ordinal && !Shapes.InSource(m)) Edits.Before(arg, "mut ");
            if (Shapes.InSource(m) && facts.IsStream(p) && !facts.Flows(arg)) Edits.After(arg, ".Iter()");
            // An array given as it is, and names given with a colon, stay as they are.
            if (p.Type.Is("System.Globalization.CultureInfo") || p.Type.Is("System.IFormatProvider"))
            {
                if (Symbol(arg) is IPropertySymbol { Name: "InvariantCulture" }) DropArgument((ArgumentSyntax)arg.Parent!);
                else Decide("culture", arg, "formats and numbers do not depend on a language in B#", "take the culture out: B# always writes the invariant form");
            }
        }
    }

    private void DropArgument(ArgumentSyntax a)
    {
        var list = ((BaseArgumentListSyntax)a.Parent!).Arguments;
        int i = list.IndexOf(a);
        Edits.Replace(i > 0 ? TextSpan.FromBounds(list[i - 1].Span.End, a.Span.End) : list.Count > 1 ? TextSpan.FromBounds(a.SpanStart, list[1].SpanStart) : a.Span, "");
        _dropped.Add(a);
    }
    private readonly HashSet<SyntaxNode> _dropped = [];
    public override void VisitArgument(ArgumentSyntax n) { if (!_dropped.Contains(n)) base.VisitArgument(n); }

    // ---- .NET members ----

    /// <summary>A member of .NET that has no form of its own here: the same in B#, or something to say about it.</summary>
    private void Listed(SyntaxNode at, ISymbol s)
    {
        if (s.ContainingType is not { IsTupleType: false, IsAnonymousType: false } t || t.TypeKind is TypeKind.Array or TypeKind.TypeParameter || t.IsTupleType) return;
        if (Library.Known(s) is { } known)
        {
            if (s.Name is "Contains" or "IndexOf" or "Remove" or "Distinct" or "ToHashSet" or "ContainsKey" or "Union" or "Except" or "Intersect" or "GroupBy" && ((s as IMethodSymbol)?.TypeArguments ?? []).Concat(t.TypeArguments).FirstOrDefault() is { } compared && IsCollection(compared))
                Check("equality", at, "collections are equal in B# when they have the same items; in C# they have to be the same object");
            if (s.Name == "Remove" && t.Name is "Dictionary" or "HashSet" && facts.Walked(t)) Check("order", at, $"after a `Remove`, a new item goes to the end of a B# `{t.Name}`, and in .NET to the freed place: a walk gives them in another order");
            if (known.Differs == 'p') Positions(at is SimpleNameSyntax { Parent: MemberAccessExpressionSyntax m } ? m.Parent is InvocationExpressionSyntax i ? i : m : at);
            else if (known.Differs == 'h' && s.Name == "Enqueue") Check("order", at, "items of the same priority may come out in another order");
            else if (known.Differs is 'c' && Ordered(at, s)) Check("order", at, "text is compared by the code of each character: `Z` comes before `a`; C# follows the rules of a language");
            else if (known.Differs is 's' && s is IMethodSymbol { Parameters: [.., { Type.TypeKind: TypeKind.Delegate }] }) Check("order", at, "items that compare equal keep their order in B#; `Sort` in C# may change it");
            else if (known.Differs is 's' && Ordered(at, s)) Check("order", at, "text is compared by the code of each character: `Z` comes before `a`; C# follows the rules of a language");
            return;
        }
        // What comes out of something that has to be rewritten will be rewritten with it.
        if (Facts.Receiver(at) is { } from && Findings.Any(f => f.Kind == FindingKind.Decision && f.Code == "library" && from.Span.Contains(f.At.Span))) return;
        var name = $"{t.Name}.{(s is IMethodSymbol { MethodKind: MethodKind.Constructor } ? "new" : s.Name)}";
        if (Support.IsException(Shapes.Full(t)) || t.Is("System.Exception")) { Decide("errors", at, $"an error in B# has no `{s.Name}`", "it has `Message`, and the members you give your own type"); return; }
        if (Library.Has(s) && Library.Advice(s) is null) Check("library", at, $"`{name}` exists in B#, but its behaviour was not compared with .NET");
        else Decide("library", at, $"B# has no `{name}`", Library.Advice(s) ?? "look for it in docs/reference, or keep this part in .NET and call it from B#");
    }

    /// <summary>Whether text decides an order.</summary>
    private bool Ordered(SyntaxNode at, ISymbol s)
    {
        if (s.ContainingType.SpecialType == SpecialType.System_String) return at.FirstAncestorOrSelf<InvocationExpressionSyntax>() is not { Parent: BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } };
        var m = s as IMethodSymbol;
        return (m?.TypeArguments ?? []).Concat(s.ContainingType.TypeArguments).LastOrDefault() is { SpecialType: SpecialType.System_String }
            || m is { Name: "Sort", ContainingType.Name: "Array" } && m.Parameters[0].Type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_String };
    }

    private void Member(SimpleNameSyntax n, ISymbol s)
    {
        if (Shapes.InSource(s) || s.ContainingType is null || n.FirstAncestorOrSelf<UsingDirectiveSyntax>() != null || n.FirstAncestorOrSelf<AttributeSyntax>() != null) return;
        if (s is IMethodSymbol && (n.Parent as MemberAccessExpressionSyntax ?? (SyntaxNode)n).Parent is InvocationExpressionSyntax) return;
        var whole = n.Parent is MemberAccessExpressionSyntax m && m.Name == n ? m : (ExpressionSyntax)n;
        switch (Library.Name(s))
        {
            case "System.Collections.Generic.Dictionary.Keys" or "System.Collections.Generic.Dictionary.Values" or "System.Collections.Generic.IDictionary.Keys" or "System.Collections.Generic.IDictionary.Values" or "System.Collections.Generic.IReadOnlyDictionary.Keys" or "System.Collections.Generic.IReadOnlyDictionary.Values":
                Edits.After(n, "()"); return;
            case "System.Collections.Generic.KeyCollection.Count" or "System.Collections.Generic.ValueCollection.Count": case { } k when k.EndsWith("Collection.Count") && k.Contains("Dictionary."):
                Edits.After(n, "()"); return;
            case "System.DateTime.UtcNow": Edits.Replace(whole, "Clock.Now()"); _done.Add(whole); return;
            case "System.Random.Shared": Edits.Replace(whole, "Random"); return;
            case "System.Environment.NewLine": Edits.Replace(whole, "\"\\n\""); return;
            case "System.Threading.Tasks.Task.CompletedTask": return;
        }
        Listed(n, s);
    }

    public override void VisitInvocationExpression(InvocationExpressionSyntax n)
    {
        if (n.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" } && Symbol(n) is null) return;
        if (Symbol(n) is not IMethodSymbol m) { if (Type(n)?.TypeKind != TypeKind.Dynamic) base.VisitInvocationExpression(n); else base.VisitInvocationExpression(n); return; }
        Pass(n, m);
        if (Shapes.InSource(m) || m.MethodKind == MethodKind.DelegateInvoke)
        {
            if ((m.IsAsync || m.MethodKind == MethodKind.DelegateInvoke && IsTask(m.ReturnType)) && !Waited(n)) Decide("async", n, "this task runs while the caller goes on", "`var task = fork F(x);` and later `(move task).Join()`");
        }
        else if (!Known(n, m)) Listed(n, m);
        base.VisitInvocationExpression(n);
    }

    private static bool Waited(SyntaxNode n)
    {
        var p = n.Parent;
        while (p is ParenthesizedExpressionSyntax || p is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } || p is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } }) p = p.Parent;
        // Who gets the task waits for it.
        return p is AwaitExpressionSyntax or ReturnStatementSyntax or ArrowExpressionClauseSyntax { Parent: MethodDeclarationSyntax } or LambdaExpressionSyntax;
    }

    /// <summary>.NET methods with another form in B#. False when the call stays as it is and only has to be looked at.</summary>
    private bool Known(InvocationExpressionSyntax n, IMethodSymbol m)
    {
        var args = n.ArgumentList.Arguments;
        var name = n.Expression switch { MemberAccessExpressionSyntax a => a.Name, MemberBindingExpressionSyntax b => b.Name, SimpleNameSyntax s => s, _ => null };
        if (name is null) return false;
        var on = Facts.Receiver(n);
        var key = Library.Name(m);
        void Rename(string to) => Edits.Replace(name.Identifier, to);
        void Then(string text) => Edits.Suffix(n, text);

        // Overloads that take a rule of comparison.
        if (m.Parameters.FirstOrDefault(p => p.Type.Is("System.StringComparison")) is { } rule && facts.Arguments(n, m).FirstOrDefault(x => x.Parameter.Ordinal == rule.Ordinal).Argument is { } how)
        {
            var which = Symbol(how)?.Name;
            if (which == "Ordinal") DropArgument((ArgumentSyntax)how.Parent!);
            else if (which == "OrdinalIgnoreCase" && m is { Name: "Equals" } && args.Count == (m.IsStatic ? 3 : 2))
            {
                DropArgument((ArgumentSyntax)how.Parent!);
                if (m.IsStatic) { Edits.Replace(n.Expression, args[0].Span, ".EqualsIgnoreCase"); DropArgument(args[0]); Visit(args[0].Expression); } else Rename("EqualsIgnoreCase");
            }
            else { Decide("culture", n, $"B# compares text by its characters, and has no `{which}`", "`a.EqualsIgnoreCase(b)` and `a.CompareIgnoreCase(b)` ignore case in every language alike"); return true; }
            return false;
        }
        if (m.Parameters.Any(p => p.Type.Name is "IEqualityComparer" or "IComparer" or "IFormatProvider" && facts.Arguments(n, m).Any(x => x.Parameter.Ordinal == p.Ordinal && !_dropped.Contains(x.Argument.Parent!))))
        {
            Decide("library", n, $"`{m.Name}` takes no comparer or culture in B#", "order by a key, or use a type of yours that implements `IComparable`");
            return true;
        }

        switch (key)
        {
            case "System.Array.Clone" when Type(on!) is IArrayTypeSymbol { Rank: 1 } cloned && Shapes.Immutable(cloned.ElementType) && n.Parent is CastExpressionSyntax cast:
                Edits.Replace(TextSpan.FromBounds(cast.SpanStart, n.SpanStart), ""); _dropped.Add(cast.Type); return true;
            case "System.Console.Write" or "System.Console.WriteLine":
                if (args.Count > 1) { Edits.Before(args[0], "string.Format("); Edits.After(args[^1], ")"); }
                foreach (var a in args) Shown(a.Expression);
                return true;
            case "System.String.Format" or "System.String.Concat" or "System.String.Join":
                if (m.Name == "Concat" && args is [{ Expression: var parts0 }] && Type(parts0) is { SpecialType: not SpecialType.System_String } and not IArrayTypeSymbol) { Edits.Replace(name.Identifier, "Join"); Edits.Before(args[0], "\"\", "); }
                if (m.Name == "Join" && m.Parameters[0].Type.SpecialType == SpecialType.System_Char) Edits.After(args[0], ".ToString()");
                foreach (var a in args) if (!_dropped.Contains(a))
                    if (Type(a.Expression)?.SpecialType == SpecialType.System_String || Items(Type(a.Expression)) is not { } each) Shown(a.Expression);
                    else if (Reads(each, null) is { } parts) Check("text", a, parts);
                    else if (each.SpecialType == SpecialType.System_Boolean) Check("text", a, "`true` and `false` are written in lower case; C# writes `True` and `False`");
                return true;
            case { } text when m.Name == "ToString" && m.Parameters.Length <= 2 && on != null:
                if (Type(on)?.SpecialType == SpecialType.System_Boolean) { Shown(on); Edits.Replace(TextSpan.FromBounds(on.Span.End, n.Span.End), ""); }
                else if (Type(on) is { } shown && (args.Count == 0 || model.GetConstantValue(args[0].Expression).HasValue) && Reads(shown, args.Count > 0 ? model.GetConstantValue(args[0].Expression).Value as string : null) is { } reads) Check("text", n, reads);
                else if (Type(on) is { TypeKind: TypeKind.TypeParameter }) Check("text-of-any", n, "text made from a value of any type: `true` is written `true` and not `True`, and lists show their items", mark: false);
                return true;
            case "System.Object.Equals" when IsCollection(on is null ? null : Type(on)) || m.IsStatic && IsCollection(Type(args[0].Expression)):
                Decide("equality", n, "`Equals` compares the items in B#, and asks in C# whether both are the same object", "say what you want: `==` for the items, or compare an identifier"); return true;
            case "System.String.ToUpperInvariant": Rename("ToUpper"); return true;
            case "System.String.ToLowerInvariant": Rename("ToLower"); return true;
            case "System.Char.ToUpperInvariant": Rename("ToUpper"); return true;
            case "System.Char.ToLowerInvariant": Rename("ToLower"); return true;
            case "System.String.CompareOrdinal": Rename("Compare"); return true;
            case "System.String.Compare" when args.Count > 2: Decide("culture", n, "`string.Compare` takes only two texts in B#", "`a.CompareIgnoreCase(b)` ignores case"); return true;
            case "System.String.ToCharArray" when args.Count == 0: Edits.Replace(name, "Chars"); Then(".ToArray()"); return true;
            case "System.String.Trim" or "System.String.TrimStart" or "System.String.TrimEnd" when args.Count > 1 || args.Count == 1 && Type(args[0].Expression)?.SpecialType != SpecialType.System_Char:
                Decide("library", n, $"`{m.Name}` takes one character in B#", "call it once for each one, or use `TrimPrefix` and `TrimSuffix`"); return true;
            case "System.String.Replace" when m.Parameters[0].Type.SpecialType == SpecialType.System_Char: foreach (var a in args) AsText(a.Expression); return true;
            case "System.String.Split": Split(n, m, name); return true;
            case "System.String.Equals" when m.IsStatic: Edits.Replace(n, "(", args[0].Span, " == ", args[1].Span, ")"); return true;
            case "System.Text.StringBuilder.Append" or "System.Text.StringBuilder.AppendLine":
                if (args.Count == 2 && m.Parameters[0].Type.SpecialType == SpecialType.System_Char) { Edits.Before(args[0], "new string("); Edits.After(args[1], ")"); }
                else if (args.Count > 1) return false;
                else if (args.Count == 1 && Type(args[0].Expression) is { } added)
                {
                    if (added.SpecialType == SpecialType.System_Boolean) Shown(args[0].Expression);
                    else if (added.SpecialType is not (SpecialType.System_String or SpecialType.System_Char or SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Double) && Type(args[0].Expression)?.SpecialType != null)
                    {
                        Shown(args[0].Expression);
                        Edits.Before(args[0], "$\"{"); Edits.After(args[0], "}\"");
                    }
                }
                return true;
            case "System.Int32.Parse" or "System.Int64.Parse" or "System.Double.Parse" or "System.Decimal.Parse":
                if (args.Count(a => !_dropped.Contains(a)) != 1 || Type(args[0].Expression)?.SpecialType != SpecialType.System_String) return false;
                Support_(n.Expression, "Parse" + Short(m.ContainingType)); return true;
            case "System.Int32.TryParse" or "System.Int64.TryParse" or "System.Double.TryParse" or "System.Decimal.TryParse":
                if (args.Count(a => !_dropped.Contains(a)) != 2 || Type(args[0].Expression)?.SpecialType != SpecialType.System_String) { Decide("library", n, $"`{m.ContainingType.Name}.TryParse` takes only the text in B#", "`Parse(text)` gives a value or an error"); return true; }
                Try(n, args[^1], () => Support_(n.Expression, "Try" + Short(m.ContainingType)), null); return true;
            case "System.Collections.Generic.Dictionary.TryGetValue" or "System.Collections.Generic.IDictionary.TryGetValue" or "System.Collections.Generic.IReadOnlyDictionary.TryGetValue": Try(n, args[1], () => Rename("Get"), "ContainsKey"); return true;
            case "System.Collections.Generic.SortedDictionary.TryGetValue": Try(n, args[1], () => Rename("Get"), "ContainsKey"); return true;
            case "System.Collections.Generic.PriorityQueue.Dequeue": if (n.Parent is not ExpressionStatementSyntax) Expect(n, "\"Queue empty.\""); return true;
            case "System.Collections.Generic.PriorityQueue.TryDequeue":
                if (args[1].Expression is DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax second } && args[0].Expression is DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax one } && (Loose(n.Parent) || n.Parent is BinaryExpressionSyntax))
                {
                    Rename("DequeueEntry"); DropArgument(args[0]); DropArgument(args[1]);
                    Edits.Replace(n.ArgumentList, $"() is Some((var {one.Identifier.Text}, var {second.Identifier.Text}))"); return true;
                }
                if (Discarded(args[1])) { DropArgument(args[1]); Try(n, args[0], () => Rename("Dequeue"), null); return true; }
                Decide("out", n, "B# gives the item and its priority back, and does not write them to variables", "`if (queue.DequeueEntry() is Some((var item, var priority)))`"); return true;
            case "System.Collections.Generic.Queue.TryDequeue": Try(n, args[0], () => Rename("Dequeue"), null); return true;
            case "System.Collections.Generic.Stack.TryPop": Try(n, args[0], () => Rename("Pop"), null); return true;
            case "System.Collections.Generic.Queue.TryPeek" or "System.Collections.Generic.Stack.TryPeek": Try(n, args[0], () => Rename("Peek"), null); return true;
            case "System.Collections.Generic.Queue.Dequeue" or "System.Collections.Generic.Queue.Peek": if (n.Parent is not ExpressionStatementSyntax) Expect(n, "\"Queue empty.\""); return true;
            case "System.Collections.Generic.Stack.Pop" or "System.Collections.Generic.Stack.Peek": if (n.Parent is not ExpressionStatementSyntax) Expect(n, "\"Stack empty.\""); return true;
            case "System.Collections.Generic.List.Find": Rename("First"); OrNothing(n, m.ReturnType); return true;
            case "System.Collections.Generic.List.FindAll": Rename("Where"); Then($"{(Copies(m.ContainingType.TypeArguments[0], on!, n) && !Shapes.Copied(m.ContainingType.TypeArguments[0]) ? ".Select(x => x.Clone())" : "")}.ToList()"); return true;
            case "System.Collections.Generic.List.Exists": Rename("Any"); return true;
            case "System.Collections.Generic.List.TrueForAll": Rename("All"); return true;
            case "System.Collections.Generic.List.AddRange":
                if (Copies(m.ContainingType.TypeArguments[0], args[0].Expression, n)) Edits.After(args[0], Duplicate(args[0].Expression));
                return true;
            case "System.Collections.Generic.List.ToArray":
                if (Copies(m.ContainingType.TypeArguments[0], on!, n)) Edits.Before(name, $"Select(x => x{(Shapes.Copied(m.ContainingType.TypeArguments[0]) ? "" : ".Clone()")}).");
                return true;
            case "System.Collections.Generic.CollectionExtensions.GetValueOrDefault":
                Rename("Get");
                if (args.Count == 1) OrNothing(n, m.ReturnType);
                else { Edits.Replace(args.GetSeparator(0), ") ??"); if (Loose(n.Parent)) Edits.Replace(n.ArgumentList.CloseParenToken, ""); else { Edits.Prefix(n, "("); } }
                return true;
            case "System.Threading.Tasks.Task.Delay": Rename("Sleep"); if (!Waited(n)) Decide("async", n, "this wait runs while the caller goes on", "`Task.Sleep` waits here; `fork` starts something that waits apart"); return true;
            case "System.Threading.Tasks.Task.FromResult": Edits.Replace(n, args[0].Span); return true;
            case "System.ArgumentNullException.ThrowIfNull" when n.Parent is ExpressionStatementSyntax s && Type(args[0].Expression) is { NullableAnnotation: not Microsoft.CodeAnalysis.NullableAnnotation.Annotated }: RemoveLine(s); return true;
        }
        // An array is seen as a span, which has the same questions as a query.
        if (key is "System.MemoryExtensions.Contains" or "System.MemoryExtensions.SequenceEqual" or "System.MemoryExtensions.IndexOf" && on != null && Type(on) is IArrayTypeSymbol)
        {
            if (m.Name == "IndexOf") { Edits.Replace(n.Expression, "Array.IndexOf"); Edits.Before(args[0], on.ToString() + ", "); }
            return true;
        }
        return key.StartsWith("System.Linq.Enumerable.") && Library.Known(m) != null && Query(n, m, name, on, args);

        void Support_(ExpressionSyntax call, string function) { Used.Add(function); Edits.Replace(call, "CSharp." + function); }
        static string Short(INamedTypeSymbol t) => t.SpecialType switch { SpecialType.System_Int32 => "Int", SpecialType.System_Int64 => "Long", _ => t.Name };
    }

    /// <summary>One character where B# takes a text.</summary>
    private void AsText(ExpressionSyntax e)
    {
        if (e is LiteralExpressionSyntax) Edits.Replace(e, SymbolDisplay.FormatLiteral(((char)model.GetConstantValue(e).Value!).ToString(), true));
        else if (e is IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax) Edits.After(e, ".ToString()");
        else { Edits.Before(e, "("); Edits.After(e, ").ToString()"); }
    }

    private static bool Loose(SyntaxNode? p) => p is null or ArgumentSyntax or ParenthesizedExpressionSyntax or StatementSyntax or EqualsValueClauseSyntax or ArrowExpressionClauseSyntax or AssignmentExpressionSyntax or LambdaExpressionSyntax;

    private void Expect(InvocationExpressionSyntax n, string? why = null) { Used.Add("Expect"); Edits.Suffix(n, $".Expect({why})"); }

    /// <summary>C# gives null or zero when there is nothing.</summary>
    private void OrNothing(InvocationExpressionSyntax n, ITypeSymbol t)
    {
        if (!t.IsValueType) { Used.Add("OrNull"); Edits.Suffix(n, ".OrNull()"); return; }
        bool loose = Loose(n.Parent);
        if (!loose) Edits.Prefix(n, "(");
        Edits.Suffix(n, loose ? " ?? default" : " ?? default)");
    }

    /// <summary>`TryX(…, out var y)` is `X(…) is Some(var y)`.</summary>
    private void Try(InvocationExpressionSyntax n, ArgumentSyntax result, Action call, string? test)
    {
        if (Discarded(result))
        {
            DropArgument(result);
            if (test != null) { Edits.Replace(n.Expression is MemberAccessExpressionSyntax a ? a.Name.Identifier : ((SimpleNameSyntax)n.Expression).Identifier, test); return; }
            call();
            Edits.Suffix(n, ".IsSome");
            return;
        }
        if (result.Expression is not DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax v } d) { Decide("out", n, "B# gives the value back, and does not write it to a variable that exists", $"`if (… is Some(var value))`, and assign it there"); return; }
        if (n.Parent is ExpressionStatementSyntax s && Type(d) is { IsValueType: true })
        {
            // Only the value matters: what was not found is zero.
            DropArgument(result); call();
            Edits.Before(s, $"var {v.Identifier.Text} = "); Edits.Suffix(n, " ?? default");
            return;
        }
        DropArgument(result); call();
        if (n.Parent is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } not) { Edits.Remove(not.OperatorToken); Edits.Suffix(n, $" is not Some(var {v.Identifier.Text})"); return; }
        bool open = !(Loose(n.Parent) || n.Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalAndExpression or (int)SyntaxKind.LogicalOrExpression } or ConditionalExpressionSyntax);
        if (open) Edits.Prefix(n, "(");
        Edits.Suffix(n, $" is Some(var {v.Identifier.Text}){(open ? ")" : "")}");
    }

    private bool Discarded(ArgumentSyntax a) => a.Expression is IdentifierNameSyntax { Identifier.ValueText: "_" } && Symbol(a.Expression) is IDiscardSymbol or null || a.Expression is DeclarationExpressionSyntax { Designation: DiscardDesignationSyntax };

    /// <summary>
    /// `if (!map.TryGetValue(key, out var x)) { x = new(); map[key] = x; }`, and `if (map.TryGetValue(key, out var x))` where `x` changes:
    /// the item stays in the dictionary, and the variable is a name for that place.
    /// </summary>
    public override void VisitIfStatement(IfStatementSyntax n)
    {
        if (Guard(n)) return;
        bool not = n.Condition is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression };
        if ((not ? Shapes.Bare(((PrefixUnaryExpressionSyntax)n.Condition).Operand) : Shapes.Bare(n.Condition)) is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: var map } } call
            && call.ArgumentList.Arguments is [{ Expression: var key }, { Expression: DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax v } } result] && facts.Lookup(v) == call
            && model.GetDeclaredSymbol(v) is ILocalSymbol x && !x.Type.IsValueType && Still(key) && Still(map))
        {
            bool mut = facts.MutLocal.Contains(x);
            var made = not && n.Else is null ? Created(n.Statement, x, map, key) : null;
            object[] name = [mut ? "mut var " : "var ", v.Identifier.Text, mut ? " = mut " : " = ", map.Span, "[", key.Span, "];"];
            if (made != null || !not && mut)
            {
                Edits.Replace(((MemberAccessExpressionSyntax)call.Expression).Name, "ContainsKey");
                DropArgument(result);
                Visit(map); Visit(key);
                var nl = Edits.Break + Indent(n);
                if (made != null)
                {
                    Edits.Replace(n.Statement is BlockSyntax ? TextSpan.FromBounds(n.CloseParenToken.Span.End, n.Statement.Span.End) : n.Statement.Span, [n.Statement is BlockSyntax ? " " : "", map.Span, "[", key.Span, "] = ", made.Span, ";"]);
                    Visit(made);
                    Edits.After(n, [nl, .. name]);
                }
                else
                {
                    if (n.Statement is BlockSyntax b) Edits.After(b.OpenBraceToken, [" ", .. name]);
                    else { Edits.Replace(new TextSpan(n.Statement.SpanStart, 0), ["{ ", .. name, " "]); Edits.After(n.Statement, " }"); }
                    Visit(n.Statement);
                    if (n.Else != null) Visit(n.Else);
                }
                return;
            }
        }
        base.VisitIfStatement(n);
    }

    /// <summary>What a missing item starts as, when the statement does nothing but put it there.</summary>
    private ExpressionSyntax? Created(StatementSyntax s, ILocalSymbol x, ExpressionSyntax map, ExpressionSyntax key)
    {
        List<StatementSyntax> all = s is BlockSyntax b ? [.. b.Statements] : [s];
        bool Is(ExpressionSyntax e) => SymbolEqualityComparer.Default.Equals(Symbol(e), x);
        bool Item(ExpressionSyntax e) => e is ElementAccessExpressionSyntax { ArgumentList.Arguments: [var i] } a && SyntaxFactory.AreEquivalent(a.Expression, map) && SyntaxFactory.AreEquivalent(i.Expression, key);
        bool Put(StatementSyntax t, Func<ExpressionSyntax, bool> value) => t is ExpressionStatementSyntax { Expression: var e } && (e is AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } a && Item(a.Left) && value(a.Right)
            || e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Add", Expression: var on }, ArgumentList.Arguments: [var k, var w] } && SyntaxFactory.AreEquivalent(on, map) && SyntaxFactory.AreEquivalent(k.Expression, key) && value(w.Expression));
        ExpressionSyntax? made = null;
        bool Make(ExpressionSyntax e) { if (e is not AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } a || !Is(a.Left)) return false; made = a.Right; return true; }
        bool fits = all is [var only] ? Put(only, Make) || only is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax { Right: AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } inner } outer } && Is(outer.Left) && Item(inner.Left) && (made = inner.Right) != null
            : all is [ExpressionStatementSyntax { Expression: var first }, var second] && Make(first) && Put(second, Is);
        // What `new` in place means depends on the place.
        return fits && made is BaseObjectCreationExpressionSyntax or LiteralExpressionSyntax or ArrayCreationExpressionSyntax ? made : null;
    }

    /// <summary>An expression that gives the same however often it is asked, and does nothing else.</summary>
    private bool Still(ExpressionSyntax e) => Shapes.Bare(e) switch
    {
        LiteralExpressionSyntax or ThisExpressionSyntax => true,
        IdentifierNameSyntax => Symbol(e) is ILocalSymbol or IParameterSymbol or IFieldSymbol,
        MemberAccessExpressionSyntax m => Symbol(m) is IFieldSymbol && Still(m.Expression) || Symbol(m) is IPropertySymbol { SetMethod: null } p && !facts.MutGet.Contains(p) && Still(m.Expression),
        ElementAccessExpressionSyntax { ArgumentList.Arguments: [var i] } a => (Type(a.Expression) is IArrayTypeSymbol || Type(a.Expression)?.SpecialType == SpecialType.System_String) && Still(a.Expression) && Still(i.Expression),
        TupleExpressionSyntax t => t.Arguments.All(a => Still(a.Expression)),
        _ => model.GetConstantValue(e).HasValue,
    };

    private string Indent(SyntaxNode n)
    {
        var text = tree.GetText();
        var before = text.ToString(TextSpan.FromBounds(text.Lines.GetLineFromPosition(n.SpanStart).Start, n.SpanStart));
        return before[..^before.TrimStart().Length];
    }

    private void Split(InvocationExpressionSyntax n, IMethodSymbol m, SimpleNameSyntax name)
    {
        var args = n.ArgumentList.Arguments;
        var options = args.Select(a => a.Expression).FirstOrDefault(e => Type(e).Is("System.StringSplitOptions"));
        var how = options is null ? 0 : model.GetConstantValue(options).Value as int?;
        var separators = args.Where(a => a.Expression != options).ToList();
        bool one = separators is [{ Expression: var e }] && Type(e)?.SpecialType is SpecialType.System_Char or SpecialType.System_String;
        if (separators.Count == 0 && how == 1 || separators.Count == 0 && how == 3) { Edits.Replace(name, "Words"); if (options != null) DropArgument((ArgumentSyntax)options.Parent!); }
        else if (!one || how is null) { Decide("library", n, "`Split` takes one separator in B#", "`Words()` splits at spaces; for several separators, split one after the other or use `Regex`"); return; }
        else
        {
            if (options != null) DropArgument((ArgumentSyntax)options.Parent!);
            if ((how & 2) != 0) Edits.Suffix(n, ".Select(x => x.Trim())");
            if ((how & 1) != 0) Edits.Suffix(n, ".Where(x => x.Length > 0)");
        }
        // Read once where it is made, the parts can stay borrowed. Anywhere else the program expects an array of its own.
        bool read = n.Parent is ForEachStatementSyntax || n.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax q } && Symbol(q) is IMethodSymbol { ContainingType: var on } && on.Is("System.Linq.Enumerable");
        if (!read) Edits.Suffix(n, ".Select(x => x.Clone()).ToArray()");
    }

    private bool Query(InvocationExpressionSyntax n, IMethodSymbol m, SimpleNameSyntax name, ExpressionSyntax? on, SeparatedSyntaxList<ArgumentSyntax> args)
    {
        if (m.ReducedFrom is null) return false;
        var item = Items(Type(on!));
        bool text = Type(on!)?.SpecialType == SpecialType.System_String;
        if (text) Edits.Before(name, "Chars().");
        else if (m.Name == "Reverse" && Sequence(Type(on!)) is null) Edits.Before(name, "Iter().");
        switch (m.Name)
        {
            case "AsEnumerable": Edits.Replace(TextSpan.FromBounds(on!.Span.End, n.Span.End), text || Sequence(Type(on)) != null ? "" : ".Iter()"); return true;
            case "Aggregate" when args.Count != 2: Decide("library", n, "`Aggregate` starts from a value in B#, and gives what it ends with", "give it the value to start from, or use a loop"); return true;
            case "Chunk": Edits.Suffix(n, ".Select(x => (move x).ToArray())"); break;
            // With the position of each item, or from two sequences: B# gives them together.
            case "Select" when m.Parameters[0].Type is INamedTypeSymbol { TypeArguments.Length: 3 }: Pairs(n, name, args[0], true, "Index()"); return true;
            case "Zip" when args.Count == 2: Pairs(n, name, args[1], false, "Zip(", args[0].Span, ")"); return true;
            case "Where" or "TakeWhile" or "SkipWhile" or "SelectMany" when m.Parameters[0].Type is INamedTypeSymbol { Name: "Func", TypeArguments: [_, { SpecialType: SpecialType.System_Int32 }, _] }:
                Decide("library", n, $"`{m.Name}` does not give the position of each item in B#", "`xs.Index()` gives each item with its position, as a tuple"); return true;
            case "ToList" or "ToArray" or "ToHashSet" when item != null && !text:
                if (!Lent(on!) || Shapes.Copied(item)) break;
                if (Shapes.Immutable(item)) Edits.Before(name, "Select(x => x.Clone()).");
                // Another list of the same objects: B# keeps borrows of them, and the compiler says where that is not enough.
                else if (Declaration(n) is { } d && !d.Type.IsVar) Edits.Replace(d.Type, "var");
                break;
            case "First" or "Last" or "Single" or "Min" or "Max" or "MinBy" or "MaxBy" or "FirstOrDefault" or "LastOrDefault":
                bool or = m.Name.EndsWith("OrDefault");
                var plain = or ? m.Name[..^9] : m.Name;
                if (args.Count > 1 || or && args.Count == 1 && m.Parameters[0].Type.TypeKind != TypeKind.Delegate) { Decide("library", n, $"`{m.Name}` takes no other value in B#", $"`{plain}()` gives an `Option<T>`: `xs.{plain}() ?? other`"); return true; }
                if (args.Count == 1 && plain is "Last" or "Single") { Edits.Replace(name.Identifier, "Where"); Edits.Suffix(n, $".{plain}()"); }
                else if (args.Count == 1 && plain is "Min" or "Max") { Edits.Replace(name, "Select"); Edits.Suffix(n, $".{plain}()"); }
                else if (or) Edits.Replace(name.Identifier, plain);
                if (or || plain is "MinBy" or "MaxBy" && !m.ReturnType.IsValueType) OrNothing(n, m.ReturnType);
                else if (n.Parent is not ExpressionStatementSyntax) Expect(n, plain == "Single" ? "\"Sequence contains no elements, or more than one\"" : null);
                break;
            case "Average":
                if (m.ReturnType.SpecialType != SpecialType.System_Double) { Decide("library", n, "`Average` gives a `double?` in B#", "for other numbers, divide the sum by the count"); break; }
                Used.Add("ExpectNumber"); Edits.Suffix(n, ".Expect()");
                break;
        }
        // The order that text gives, and anything else that differs, is said by the list.
        return Library.Known(m)!.Differs == ' ';
    }

    /// <summary>A function of two values, given both in one.</summary>
    private void Pairs(InvocationExpressionSyntax n, SimpleNameSyntax name, ArgumentSyntax function, bool swap, params object[] pairs)
    {
        var args = n.ArgumentList;
        if (function.Expression is not ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters: [var a, var b], ExpressionBody: { } body } f) { Decide("library", n, $"`{name.Identifier.ValueText}` gives a pair to its function in B#", "take the two values out of it: `p => { var (a, b) = p; … }`"); return; }
        var pair = "pair";
        while (f.DescendantTokens().Any(t => t.ValueText == pair)) pair += "_";
        var (x, y) = swap ? (b, a) : (a, b);
        Edits.Replace(name.Identifier.Span, [.. pairs, ".Select"]);
        Edits.Replace(TextSpan.FromBounds(args.OpenParenToken.Span.End, body.SpanStart), $"{pair} => {{ var ({x.Identifier.Text}, {y.Identifier.Text}) = {pair}; return ");
        Edits.After(body, "; }");
    }

    private static VariableDeclarationSyntax? Declaration(SyntaxNode n) => n.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } d } } ? d : null;

    public override void VisitAwaitExpression(AwaitExpressionSyntax n)
    {
        var work = n.Expression;
        if (work is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ConfigureAwait" } c } configured) { Edits.Replace(TextSpan.FromBounds(c.Expression.Span.End, configured.Span.End), ""); work = c.Expression; }
        Edits.Remove(n.AwaitKeyword);
        if (Shapes.Bare(work) is not InvocationExpressionSyntax call || Symbol(call) is not IMethodSymbol m) Decide("async", n, "this waits for a task that started before", "`var task = fork F(x);` starts it and `(move task).Join()` waits for it");
        else if (!Shapes.InSource(m) && m.MethodKind != MethodKind.DelegateInvoke && !m.ContainingType.Is("System.Threading.Tasks.Task")) Decide("async", n, $"`{m.ContainingType.Name}.{m.Name}` is not in B#", Library.Advice(m) ?? "a call in B# waits for its result: look for the same method without `Async`");
        Visit(work);
    }

    public override void VisitMemberAccessExpression(MemberAccessExpressionSyntax n)
    {
        if (Symbol(n) is IPropertySymbol or IFieldSymbol && Symbol(n) is { ContainingType: not null } s && !Shapes.InSource(s) && Library.Name(s) is "System.DateTime.UtcNow" or "System.Random.Shared" or "System.Environment.NewLine") { Member(n.Name, Symbol(n)!); return; }
        base.VisitMemberAccessExpression(n);
    }

    // ---- statements ----

    private void Throw(SyntaxToken word, ExpressionSyntax? e, SyntaxNode at)
    {
        var clause = at.FirstAncestorOrSelf<CatchClauseSyntax>();
        // Both send on the error that was caught, with the type it has.
        if (e is null) { }
        else if (clause != null && e is IdentifierNameSyntax again && again.Identifier.ValueText == clause.Declaration?.Identifier.ValueText) { Edits.Replace(TextSpan.FromBounds(word.Span.End, e.Span.End), ""); _dropped.Add(e); }
        else Edits.Replace(word, "fail");
        if (e is null || _dropped.Contains(e)) { }
        else if (e is IdentifierNameSyntax && Symbol(e) is ILocalSymbol && !facts.Moved.Contains(e)) Edits.Before(e, "move ");
        if (at.Ancestors().TakeWhile(x => x is not MemberDeclarationSyntax and not LocalFunctionStatementSyntax).OfType<AnonymousFunctionExpressionSyntax>().Any())
            Decide("errors", at, "the type of this function does not say that it can fail", "give back a `Result`, or do it in a loop");
        else if (facts.Closed(at)) Closed(at, facts.Thrown(at));
    }
    public override void VisitThrowStatement(ThrowStatementSyntax n) { Throw(n.ThrowKeyword, n.Expression, n); if (n.Expression is null || !_dropped.Contains(n.Expression)) base.VisitThrowStatement(n); }
    public override void VisitThrowExpression(ThrowExpressionSyntax n) { Throw(n.ThrowKeyword, n.Expression, n); base.VisitThrowExpression(n); }

    private static readonly string[] s_bugs = ["IndexOutOfRangeException", "NullReferenceException", "DivideByZeroException", "InvalidCastException", "KeyNotFoundException", "OverflowException", "ArithmeticException", "StackOverflowException", "OutOfMemoryException"];

    public override void VisitCatchClause(CatchClauseSyntax n)
    {
        var type = n.Declaration is { } d ? Type(d.Type) as INamedTypeSymbol : null;
        var reach = facts.Caught.GetValueOrDefault(n)?.OrderBy(t => t.Name, StringComparer.Ordinal).ToList() ?? [];
        bool any = type is null || type.Is("System.Exception") || type.Is("System.SystemException");
        if (type != null && s_bugs.Contains(type.Name) && reach.Count == 0)
            Decide("errors", n, $"nothing gives a `{type.Name}` in B#: it is a mistake in the program, and ends it", "test for it before: `Get`, `Check`, or a comparison");
        else if (any) Check("errors", n, "an index out of range, an overflow, a missing key and the like end the program in B#, and do not get here");
        else if (reach.Count == 0 && !Shapes.InSource(type!)) Check("errors", n, $"no call here gives a `{type!.Name}` in B#");
        base.VisitCatchClause(n);
    }

    public override void VisitForEachStatement(ForEachStatementSyntax n)
    {
        if (n.AwaitKeyword.RawKind != 0) Decide("async", n, "B# has no `await foreach`", "read from a `Channel<T>`, or from a `Seq<T>`");
        if (model.GetDeclaredSymbol(n) is { } l)
        {
            if (Type(n.Type) is { } t && Shapes.Full(t) == "System.Collections.Generic.KeyValuePair" && !n.Type.IsVar) { Edits.Replace(n.Type, "var"); _dropped.Add(n.Type); }
            if (facts.MutLocal.Contains(l)) Edits.Before(n.Type, "mut ");
        }
        if (!_dropped.Contains(n.Type)) Visit(n.Type);
        Visit(n.Expression); Visit(n.Statement);
    }

    public override void VisitVariableDeclaration(VariableDeclarationSyntax n)
    {
        if (n.Parent is LocalDeclarationStatementSyntax && Type(n.Type) is INamedTypeSymbol { Name: "IEnumerable" or "IOrderedEnumerable" } && n.Variables is [{ Initializer: not null }] && !n.Type.IsVar) { Edits.Replace(n.Type, "var"); _dropped.Add(n.Type); }
        foreach (var v in n.Variables) if (model.GetDeclaredSymbol(v) is ILocalSymbol x && facts.IsNullable(x) && !n.Type.IsVar && n.Type is not NullableTypeSyntax) { Edits.After(n.Type, "?"); break; }
        if (n.Variables is [var only] && model.GetDeclaredSymbol(only) is ILocalSymbol l && facts.MutLocal.Contains(l) && only.Initializer is { } from)
        {
            Edits.Before(n.Type, "mut ");
            Edits.Before(from.Value, "mut ");
            // `var` would be the type with `?`, and then no other place without it fits.
            if (n.Type.IsVar && (Symbol(from.Value) switch { IFieldSymbol f => f.Type, IPropertySymbol p => p.Type, ILocalSymbol v => v.Type, IParameterSymbol p => p.Type, _ => null }) is { NullableAnnotation: Microsoft.CodeAnalysis.NullableAnnotation.NotAnnotated } && model.GetTypeInfo(from.Value).Type is { } exact
                && n.Parent!.Parent!.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => a.Left is IdentifierNameSyntax i && SymbolEqualityComparer.Default.Equals(Symbol(i), l)))
                Edits.Replace(n.Type, exact.WithNullableAnnotation(Microsoft.CodeAnalysis.NullableAnnotation.NotAnnotated).ToMinimalDisplayString(model, Microsoft.CodeAnalysis.NullableFlowState.NotNull, n.SpanStart));
        }
        if (!_dropped.Contains(n.Type)) Visit(n.Type);
        foreach (var v in n.Variables) Visit(v);
    }

    public override void VisitReturnStatement(ReturnStatementSyntax n)
    {
        if (n.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "CompletedTask" } done && Type(done) is { } t && IsTask(t)) { Edits.Replace(TextSpan.FromBounds(n.ReturnKeyword.Span.End, done.Span.End), ""); return; }
        // The function gives nothing back in B#, so the call stands alone.
        if (n.Expression is InvocationExpressionSyntax call && facts.Owner(n) is ({ IsAsync: false, ReturnType: INamedTypeSymbol { Arity: 0 } own }, false) && IsTask(own) && n.Parent is BlockSyntax block)
        {
            Edits.Replace(TextSpan.FromBounds(n.ReturnKeyword.SpanStart, call.SpanStart), "");
            if (block.Statements[^1] != n || block.Parent is not MethodDeclarationSyntax) Edits.After(n, " return;");
        }
        base.VisitReturnStatement(n);
    }

    public override void VisitBinaryExpression(BinaryExpressionSyntax n)
    {
        if (facts.Guards.Contains(n.Right)) { Edits.Replace(TextSpan.FromBounds(n.Left.Span.End, n.Span.End), ""); Visit(n.Left); return; }
        Binary(n);
    }

    public override void VisitExpressionStatement(ExpressionStatementSyntax n)
    {
        if (Guard(n)) return;
        foreach (var (place, held) in facts.Lifted)
            if (n.Span.Contains(place.Span) && place.SyntaxTree == tree)
            {
                var line = tree.GetText().Lines.GetLineFromPosition(n.SpanStart);
                Edits.Before(n, $"var {held} = System.Runtime.CompilerServices.Memory.Replace(mut {place}, null);{Edits.Break}{tree.GetText().ToString(TextSpan.FromBounds(line.Start, n.SpanStart))}");
            }
        // `a.Append(x).Append(y);` becomes one statement for each call.
        var calls = new List<InvocationExpressionSyntax>();
        var e = n.Expression;
        while (e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: var inner } } i && Symbol(i) is IMethodSymbol m && m.ContainingType.Is("System.Text.StringBuilder") && m.ReturnType.Is("System.Text.StringBuilder")) { calls.Insert(0, i); e = inner; }
        if (calls.Count > 1 && e is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax })
        {
            bool block = n.Parent is BlockSyntax or SwitchSectionSyntax or GlobalStatementSyntax;
            if (!block) { Edits.Before(n, "{ "); Edits.After(n, " }"); }
            foreach (var c in calls.Skip(1)) Edits.Replace(((MemberAccessExpressionSyntax)c.Expression).OperatorToken, $"; {e}.");
        }
        base.VisitExpressionStatement(n);
    }

    public override void VisitLockStatement(LockStatementSyntax n)
    {
        Decide("threads", n, "B# has no `lock`: the data itself belongs to a lock", "keep what it protects in a `Mutex<T>`, and `var data = _mutex.Lock();`");
        base.VisitLockStatement(n);
    }
    public override void VisitUnsafeStatement(UnsafeStatementSyntax n) => Decide("unsafe", n, "`unsafe` belongs only to the base library in B#", "use arrays and `view T[]`");
    public override void VisitFixedStatement(FixedStatementSyntax n) => Decide("unsafe", n, "`fixed` belongs only to the base library in B#", "use arrays and `view T[]`");
    public override void VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax n) { Decide("function", n, "B# has no `delegate { }`", "write a lambda, `(x) => { … }`"); base.VisitAnonymousMethodExpression(n); }
    public override void VisitStackAllocArrayCreationExpression(StackAllocArrayCreationExpressionSyntax n) => Decide("unsafe", n, "B# has no `stackalloc`", "use an array");

    public override void VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax n) { Async(n); base.VisitSimpleLambdaExpression(n); }
    public override void VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax n) { Async(n); base.VisitParenthesizedLambdaExpression(n); }
    private void Async(LambdaExpressionSyntax n)
    {
        if (n.AsyncKeyword.RawKind == 0) return;
        if (model.GetTypeInfo(n).ConvertedType.Is("System.Func")) Edits.Remove(n.AsyncKeyword);
        else Decide("async", n, "a function that waits is an ordinary function in B#, and `Task` is not its result", "take `async` out, and start it with `fork` where it should run apart");
    }
}
