using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace BSharp;

/// <summary>
/// Numbers for the names of generated C. They come from what a type or function is, not from the order in which it was met, so the code of
/// something that did not change is the same text in every build.
/// </summary>
internal static class Stamps
{
    private static readonly ConcurrentDictionary<string, long> s_numbers = new();
    private static readonly ConcurrentDictionary<long, string> s_owners = new();

    public static long Of(string key) => s_numbers.GetOrAdd(key, static k =>
    {
        ulong h = 14695981039346656037;
        foreach (char c in k) h = (h ^ c) * 1099511628211;
        for (; ; h++)
        {
            h ^= h >> 32; h *= 0xd6e8feb86659fd93; h ^= h >> 32;
            long n = (long)(h % 9_000_000_000_000) + 1_000_000_000_000;
            if (s_owners.GetOrAdd(n, k) == k) return n;
        }
    });

    private static readonly ConcurrentDictionary<long, bool> s_program = new();

    /// <summary>The number of something that exists because of the program: `own` tells it from what belongs only to the library.</summary>
    public static long Of(string key, bool own)
    {
        var n = Of(key);
        if (own) s_program.TryAdd(n, true);
        return n;
    }

    /// <summary>Whether a name of generated C has the number of something of the program.</summary>
    public static bool IsOwn(string name)
    {
        for (int i = 0; i < name.Length; i++)
        {
            if (!char.IsAsciiDigit(name[i])) continue;
            int start = i;
            while (i < name.Length && char.IsAsciiDigit(name[i])) i++;
            if (i - start == 13 && s_program.ContainsKey(long.Parse(name.AsSpan(start, 13), CultureInfo.InvariantCulture))) return true;
        }
        return false;
    }

    public static bool InLibrary(ISymbol s) => s.ContainingAssembly is null or { Name: "bsharp.core" };

    /// <summary>A text that no other symbol of the program has.</summary>
    public static string Key(ISymbol s)
    {
        s = s.OriginalDefinition;
        if (s is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction } or ILocalSymbol)
        {
            var parent = s.ContainingSymbol;
            int at = s.DeclaringSyntaxReferences is [var d, ..] ? d.Span.Start - (parent.DeclaringSyntaxReferences is [var p, ..] && p.SyntaxTree == d.SyntaxTree ? p.Span.Start : 0) : 0;
            return $"{Key(parent)}/{s.Name}@{at.ToString(CultureInfo.InvariantCulture)}";
        }
        var file = s is INamedTypeSymbol { IsFileLocal: true } || s.ContainingType is { IsFileLocal: true } ? s.Locations[0].SourceTree?.FilePath : "";
        return $"{s.ContainingAssembly?.Name}!{file}{s.GetDocumentationCommentId() ?? s.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}";
    }
}
