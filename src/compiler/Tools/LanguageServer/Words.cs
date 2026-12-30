using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp.Tools;

/// <summary>The words B# adds to C#, and what each means.</summary>
internal static class Words
{
    private static readonly Dictionary<string, string> s_help = new()
    {
        ["move"] = "`move` transfers ownership. The source cannot be used afterwards, until it gets a new value.",
        ["mut"] = "`mut` borrows exclusively and allows changes. It is written both in the declaration and at the call. Before a method, it says that the method changes `this`.",
        ["view"] = "`view T` is a read-only borrow of a `T`. It never frees the value and cannot outlive it.",
        ["needs"] = "`needs A, B` lists the services a function uses. Callers must declare them too, or supply them with `provide`.",
        ["fails"] = "`fails E` lists the errors a function can return. Callers use `?`, `??`, `catch` or `switch`.",
        ["fail"] = "`fail e` returns the error `e` from the function, or goes to the enclosing `catch`.",
        ["provide"] = "`provide (x) { }` supplies the services that `x` implements to everything called in the block.",
        ["service"] = "`service` declares a capability that functions ask for with `needs`.",
        ["layer"] = "`layer` implements a service.",
        ["defer"] = "`defer` runs a statement when the scope ends, on every path.",
        ["errdefer"] = "`errdefer` runs a statement when the scope ends with an error.",
        ["scope"] = "`scope { }` waits for every task started inside it. No task outlives its scope.",
        ["fork"] = "`fork e` starts `e` as a task of the enclosing scope.",
        ["all"] = "`all` runs its parts at the same time and waits for every one.",
        ["race"] = "`race` runs its parts at the same time, keeps the first result and cancels the others.",
        ["any"] = "`any` keeps the first part that succeeds and cancels the others.",
        ["shareable"] = "`shareable` marks a service that several tasks can use at the same time. Its methods are never `mut`.",
        ["type"] = "`type P = T where value …;` declares a refinement: a `T` for which the condition holds.",
        ["test"] = "`test \"name\" { }` declares a test, run by `bsharp test`.",
        ["@derive"] = "`@derive(…)` generates implementations at compile time.",
    };

    /// <summary>Traits the compiler writes. The others are classes marked `[ShapeTrait]`.</summary>
    public static readonly string[] Traits = ["Eq", "Ord", "Hash", "Show", "Clone"];

    public static bool Contains(string word) => word is "move" or "mut" or "view" or "needs" or "fails" or "fail" or "provide" or "defer" or "errdefer" or "fork";

    /// <summary>The token plays the role of a B# keyword here, rather than being a name.</summary>
    public static bool IsKeyword(SyntaxToken t)
    {
        if (!s_help.ContainsKey(t.Text)) return false;
        if (!t.IsKind(SyntaxKind.IdentifierToken)) return t.Text != SyntaxFacts.GetText(t.Kind());
        if (t.Text != t.ValueText) return true; // replaced by the rewriter
        return t.Text switch
        {
            "move" or "test" => t.Parent is IdentifierNameSyntax { Parent: AttributeSyntax },
            "@derive" => true,
            _ => false,
        };
    }

    public static string? Help(SyntaxToken t)
    {
        if (t.Text == "?" && t.ValueText == "Propagate") return "`e?` gives the value of `e`, or returns its error (or `None`) from the function.";
        return IsKeyword(t) ? s_help[t.Text] : null;
    }
}
