// B#: a syntax layer of its own on top of Roslyn's parser. See docs/architecture.md.
//
// The C# lexer produces the tokens; here the B# constructs become the equivalent C# form before the parser.
// Inserted tokens have zero width and replaced tokens keep text and trivia, so the tree still
// reproduces the file byte for byte and every diagnostic position points at the original source.

#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace Microsoft.CodeAnalysis.CSharp.Syntax.InternalSyntax
{
    internal sealed class BSharpTokenRewriter
    {
        internal const string FeatureName = "bsharp";

        private enum Region : byte { None, Namespace, Type, Enum, Code }

        private readonly List<SyntaxToken> _src;
        private readonly SyntaxToken?[] _replace;
        private readonly List<SyntaxToken>?[] _before;
        private readonly List<SyntaxToken>?[] _after;
        private readonly int[] _match;
        private readonly int[] _parent;
        private readonly Region[] _region; // with '{'
        private readonly HashSet<int> _hidden = new();
        private int _tests;

        private BSharpTokenRewriter(List<SyntaxToken> src)
        {
            _src = src;
            int n = src.Count;
            _replace = new SyntaxToken?[n];
            _before = new List<SyntaxToken>?[n];
            _after = new List<SyntaxToken>?[n];
            _match = new int[n];
            _parent = new int[n];
            _region = new Region[n];
        }

        internal static bool IsEnabled(CSharpParseOptions options) => options.Features.ContainsKey(FeatureName);

        internal static List<SyntaxToken> Rewrite(List<SyntaxToken> tokens)
        {
            var r = new BSharpTokenRewriter(tokens);
            r.MatchBrackets();
            r.Annotate();
            return r.Build();
        }

        // ---- token factory ----

        private static SyntaxToken Syn(SyntaxKind kind) => SyntaxToken.WithValue(kind, null, "", SyntaxFacts.GetText(kind), null);
        private static SyntaxToken Id(string value) => SyntaxToken.Identifier(SyntaxKind.IdentifierToken, null, "", value, null);
        private static SyntaxToken Contextual(SyntaxKind kind) => SyntaxToken.Identifier(kind, null, "", SyntaxFacts.GetText(kind), null);

        private static SyntaxToken As(SyntaxToken t, SyntaxKind kind)
            => SyntaxToken.WithValue(kind, t.LeadingTrivia.Node, t.Text, SyntaxFacts.GetText(kind), t.TrailingTrivia.Node);

        private static SyntaxToken AsId(SyntaxToken t, string value, SyntaxKind contextual = SyntaxKind.IdentifierToken)
            => SyntaxToken.Identifier(contextual, t.LeadingTrivia.Node, t.Text, value, t.TrailingTrivia.Node);

        /// <summary>Zero-width copy, used when the same name must appear in two places.</summary>
        private static SyntaxToken Ghost(SyntaxToken t) => t.Kind == SyntaxKind.IdentifierToken
            ? SyntaxToken.Identifier(t.ContextualKind, null, "", t.ValueText, null)
            : SyntaxToken.WithValue(t.Kind, null, "", t.ValueText, null);

        private static SyntaxToken[] Qualified(string typeName) =>
            new[] { Contextual(SyntaxKind.GlobalKeyword), Syn(SyntaxKind.ColonColonToken), Id("System"), Syn(SyntaxKind.DotToken), Id(typeName) };

        private void Before(int i, params SyntaxToken[] t) => (_before[i] ??= new()).AddRange(t);
        private void After(int i, params SyntaxToken[] t) => (_after[i] ??= new()).InsertRange(0, t);

        // ---- navigation ----

        private int Count => _src.Count;
        private SyntaxKind K(int i) => i >= 0 && i < Count ? _src[i].Kind : SyntaxKind.None;
        private string T(int i) => i >= 0 && i < Count ? _src[i].Text : "";
        private bool IsId(int i) => K(i) == SyntaxKind.IdentifierToken;
        private bool IsWord(int i, string w) => IsId(i) && _src[i].Text == w;
        private static bool IsOpen(SyntaxKind k) => k is SyntaxKind.OpenParenToken or SyntaxKind.OpenBraceToken or SyntaxKind.OpenBracketToken;
        private static bool IsClose(SyntaxKind k) => k is SyntaxKind.CloseParenToken or SyntaxKind.CloseBraceToken or SyntaxKind.CloseBracketToken;

        private void MatchBrackets()
        {
            var stack = new Stack<int>();
            for (int i = 0; i < Count; i++)
            {
                _match[i] = -1;
                var k = K(i);
                if (IsClose(k))
                {
                    var open = k switch { SyntaxKind.CloseParenToken => SyntaxKind.OpenParenToken, SyntaxKind.CloseBraceToken => SyntaxKind.OpenBraceToken, _ => SyntaxKind.OpenBracketToken };
                    if (stack.Any(o => K(o) == open))
                    {
                        while (K(stack.Peek()) != open) stack.Pop();
                        int o = stack.Pop();
                        _match[o] = i;
                        _match[i] = o;
                    }
                }
                _parent[i] = stack.Count > 0 ? stack.Peek() : -1;
                if (IsOpen(k))
                {
                    if (k == SyntaxKind.OpenBraceToken) _region[i] = Classify(i);
                    stack.Push(i);
                }
            }
        }

        /// <summary>First token of the item (declaration or statement) that contains <paramref name="i"/>.</summary>
        private int ItemStart(int i)
        {
            int j = i - 1;
            while (j >= 0)
            {
                var k = K(j);
                if (k is SyntaxKind.SemicolonToken or SyntaxKind.CloseBraceToken || IsOpen(k)) break;
                if (IsClose(k) && _match[j] >= 0) j = _match[j];
                j--;
            }
            return j + 1;
        }

        private Region Classify(int brace)
        {
            for (int j = ItemStart(brace); j < brace; j++)
            {
                if (IsOpen(K(j)) && _match[j] > j) { j = _match[j]; continue; }
                var prev = K(j - 1);
                if (prev is SyntaxKind.ColonToken or SyntaxKind.CommaToken) continue; // generic constraint `where T : class`
                switch (K(j))
                {
                    case SyntaxKind.NamespaceKeyword: return Region.Namespace;
                    case SyntaxKind.EnumKeyword: return Region.Enum;
                    case SyntaxKind.ClassKeyword:
                    case SyntaxKind.StructKeyword:
                    case SyntaxKind.InterfaceKeyword: return Region.Type;
                    case SyntaxKind.EqualsToken:
                    case SyntaxKind.EqualsGreaterThanToken: return Region.Code;
                    case SyntaxKind.IdentifierToken when T(j) is "record" or "union" or "extension" && (IsId(j + 1) || K(j + 1) is SyntaxKind.OpenParenToken or SyntaxKind.LessThanToken):
                    case SyntaxKind.IdentifierToken when IsServiceOrLayer(j): return Region.Type;
                }
            }
            return Region.Code;
        }

        private bool IsServiceOrLayer(int i) => T(i) is "service" or "layer" && IsId(i) && IsId(i + 1)
            && K(i + 2) is SyntaxKind.OpenBraceToken or SyntaxKind.LessThanToken or SyntaxKind.ColonToken or SyntaxKind.OpenParenToken
            && K(i - 1) is not (SyntaxKind.DotToken or SyntaxKind.OpenParenToken or SyntaxKind.CommaToken);

        /// <summary>Region of the item: that of the innermost '{', or None when inside () or [].</summary>
        private Region RegionOf(int i)
        {
            int p = _parent[i];
            return p < 0 ? Region.Namespace : K(p) == SyntaxKind.OpenBraceToken ? _region[p] : Region.None;
        }

        private bool AtItemStart(int i) => K(i - 1) is SyntaxKind.None or SyntaxKind.SemicolonToken or SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken
            or SyntaxKind.CloseBracketToken or SyntaxKind.CloseParenToken or SyntaxKind.ElseKeyword or SyntaxKind.DoKeyword or SyntaxKind.ColonToken
            || SyntaxFacts.IsAccessibilityModifier(K(i - 1)) || K(i - 1) == SyntaxKind.StaticKeyword;

        /// <summary>Index right after the type that starts at <paramref name="i"/>, or -1.</summary>
        private int ScanType(int i)
        {
            if (IsWord(i, "view")) i++;
            if (K(i) == SyntaxKind.OpenParenToken) { if (_match[i] < 0) return -1; i = _match[i] + 1; }
            else if (SyntaxFacts.IsPredefinedType(K(i))) i++;
            else
            {
                while (true)
                {
                    if (!IsId(i)) return -1;
                    i++;
                    if (K(i) == SyntaxKind.LessThanToken) { i = ScanAngles(i); if (i < 0) return -1; }
                    if (K(i) is SyntaxKind.DotToken or SyntaxKind.ColonColonToken) { i++; continue; }
                    break;
                }
            }
            while (true)
            {
                if (K(i) == SyntaxKind.QuestionToken || K(i) == SyntaxKind.AsteriskToken) i++;
                else if (K(i) == SyntaxKind.OpenBracketToken && _match[i] >= 0 && AllCommas(i + 1, _match[i])) i = _match[i] + 1;
                else return i;
            }
        }

        private bool AllCommas(int from, int to) { for (; from < to; from++) if (K(from) != SyntaxKind.CommaToken) return false; return true; }

        private int ScanAngles(int i)
        {
            int depth = 0;
            for (; i < Count; i++)
            {
                switch (K(i))
                {
                    case SyntaxKind.LessThanToken: depth++; break;
                    case SyntaxKind.GreaterThanToken: if (--depth == 0) return i + 1; break;
                    case SyntaxKind.OpenParenToken: case SyntaxKind.OpenBracketToken: if (_match[i] < 0) return -1; i = _match[i]; break;
                    case SyntaxKind.IdentifierToken: case SyntaxKind.CommaToken: case SyntaxKind.DotToken: case SyntaxKind.ColonColonToken: case SyntaxKind.QuestionToken: case SyntaxKind.AsteriskToken: break;
                    default: if (!SyntaxFacts.IsPredefinedType(K(i))) return -1; break;
                }
            }
            return -1;
        }

        /// <summary>End (exclusive) of the expression that starts at i: stops at , ; ) ] } on the same level.</summary>
        private int ExpressionEnd(int i)
        {
            for (; i < Count; i++)
            {
                var k = K(i);
                if (IsOpen(k)) { if (_match[i] < 0) return i; i = _match[i]; continue; }
                if (IsClose(k) || k is SyntaxKind.CommaToken or SyntaxKind.SemicolonToken or SyntaxKind.EndOfFileToken) return i;
            }
            return i;
        }

        /// <summary>End (exclusive) of an operand with suffixes: a.b(c)[d].</summary>
        private int OperandEnd(int i)
        {
            if (LambdaStart(i)) return ExpressionEnd(i);
            if (K(i) == SyntaxKind.NewKeyword)
            {
                i++;
                if (K(i) is not (SyntaxKind.OpenParenToken or SyntaxKind.OpenBracketToken or SyntaxKind.OpenBraceToken)) { int e = ScanType(i); if (e > 0) i = e; }
                if (K(i) == SyntaxKind.OpenBracketToken && _match[i] >= 0) i = _match[i] + 1;
                if (K(i) == SyntaxKind.OpenParenToken && _match[i] >= 0) i = _match[i] + 1;
                if (K(i) == SyntaxKind.OpenBraceToken && _match[i] >= 0) i = _match[i] + 1;
            }
            else if (IsOpen(K(i))) i = _match[i] < 0 ? i + 1 : _match[i] + 1;
            else i++;
            while (true)
            {
                if (K(i) == SyntaxKind.DotToken && IsId(i + 1)) { i += 2; if (K(i) == SyntaxKind.LessThanToken && ScanAngles(i) is > 0 and var g && K(g) == SyntaxKind.OpenParenToken) i = g; }
                else if (K(i) is SyntaxKind.OpenParenToken or SyntaxKind.OpenBracketToken && _match[i] >= 0) i = _match[i] + 1;
                else if (K(i) == SyntaxKind.ExclamationToken || K(i) == SyntaxKind.QuestionToken && IsPropagation(i)) i++;
                else return i;
            }
        }

        private bool LambdaStart(int i) => K(i) == SyntaxKind.OpenParenToken && _match[i] >= 0 && K(_match[i] + 1) == SyntaxKind.EqualsGreaterThanToken
            || IsId(i) && K(i + 1) == SyntaxKind.EqualsGreaterThanToken;

        private SyntaxToken[] Ghosts(int from, int to)
        {
            // Replacements already recorded (e.g. `view T`) go into the copy.
            var r = new List<SyntaxToken>();
            for (int i = from; i < to; i++)
            {
                if (_before[i] is { } b) r.AddRange(b.Select(Ghost));
                r.Add(Ghost(_replace[i] ?? _src[i]));
                if (_after[i] is { } a) r.AddRange(a.Select(Ghost));
            }
            return r.ToArray();
        }

        // ---- rules ----

        private void Annotate()
        {
            Functions();
            // `view T` first, because other rules copy types.
            for (int i = 0; i < Count; i++) if (IsWord(i, "view")) View(i);
            for (int i = 0; i < Count; i++)
            {
                if (K(i) == SyntaxKind.QuestionToken) { if (IsPropagation(i)) Propagate(i); continue; }
                if (K(i) == SyntaxKind.EnumKeyword) { SumType(i); continue; }
                if (!IsId(i) || K(i - 1) == SyntaxKind.DotToken && K(i - 2) != SyntaxKind.DotToken) continue; // `..` is still two tokens here
                switch (T(i))
                {
                    case "mut": Mut(i); break;
                    case "move": Move(i); break;
                    case "fail" when K(i + 1) is not (SyntaxKind.EqualsToken or SyntaxKind.DotToken or SyntaxKind.CommaToken or SyntaxKind.CloseParenToken or SyntaxKind.SemicolonToken):
                        _replace[i] = As(_src[i], SyntaxKind.ThrowKeyword); break;
                    case "needs" or "fails" when IsClause(i): Clause(i); break;
                    case "provide" when K(i + 1) == SyntaxKind.OpenParenToken && _match[i + 1] >= 0 && K(_match[i + 1] + 1) == SyntaxKind.OpenBraceToken: Provide(i); break;
                    case "defer" or "errdefer" when AtItemStart(i) && K(i + 1) is not (SyntaxKind.DotToken or SyntaxKind.EqualsToken): Defer(i); break;
                    case "scope" when AtItemStart(i) && K(i + 1) == SyntaxKind.OpenBraceToken: _replace[i] = As(_src[i], SyntaxKind.UnsafeKeyword); break;
                    case "scope" when AtItemStart(i) && K(i + 1) == SyntaxKind.OpenParenToken && _match[i + 1] > 0 && K(_match[i + 1] + 1) == SyntaxKind.OpenBraceToken: LimitedScope(i); break;
                    case "all" or "race" or "any" when K(i + 1) == SyntaxKind.OpenBraceToken && _match[i + 1] > 0 && K(i - 1) is not (SyntaxKind.IsKeyword or SyntaxKind.NewKeyword or SyntaxKind.ClassKeyword or SyntaxKind.StructKeyword) && !IsId(i - 1): Together(i); break;
                    case "shareable" when IsServiceOrLayer(i + 1): _replace[i] = As(_src[i], SyntaxKind.UnsafeKeyword); break;
                    case "fork" when IsId(i + 1) || K(i + 1) is SyntaxKind.OpenBraceToken or SyntaxKind.ThisKeyword or SyntaxKind.NewKeyword: Fork(i); break;
                    case "service" when IsServiceOrLayer(i): _replace[i] = As(_src[i], SyntaxKind.InterfaceKeyword); break;
                    case "layer" when IsServiceOrLayer(i): _replace[i] = As(_src[i], SyntaxKind.ClassKeyword); break;
                    case "type" when IsId(i + 1) && K(i + 2) == SyntaxKind.EqualsToken && RegionOf(i) is Region.Namespace or Region.Type: Refinement(i); break;
                    case "test" when K(i + 1) == SyntaxKind.StringLiteralToken && RegionOf(i) is Region.Namespace or Region.Type: Test(i); break;
                    case "@derive" when K(i + 1) == SyntaxKind.OpenParenToken && _match[i + 1] >= 0: Derive(i); break;
                }
            }
        }

        /// <summary>
        /// File-level functions and constants become members of the global static class `Globals`, visible from every file, type and test.
        /// Functions without `static` stay local (and may capture) when the file also has top-level statements.
        /// </summary>
        private void Functions()
        {
            var found = new List<(int start, int end, bool isStatic)>();
            bool statements = false;
            for (int i = 0; i < Count && K(i) != SyntaxKind.EndOfFileToken;)
            {
                int end = ItemEnd(i);
                if (ConstantAt(i)) found.Add((i, end, true));
                else if (FunctionAt(i, out bool isStatic)) found.Add((i, end, isStatic));
                else if (!IsDeclarationItem(i, end)) statements = true;
                i = end;
            }
            foreach (var (start, end, isStatic) in found)
            {
                if (!isStatic && statements) continue;
                Before(start, Syn(SyntaxKind.InternalKeyword), Syn(SyntaxKind.StaticKeyword), Contextual(SyntaxKind.PartialKeyword), Syn(SyntaxKind.ClassKeyword), Id("Globals"), Syn(SyntaxKind.OpenBraceToken));
                int m = start;
                while (K(m) == SyntaxKind.OpenBracketToken && _match[m] > m) m = _match[m] + 1;
                bool access = SyntaxFacts.IsAccessibilityModifier(K(m)) && K(m) != SyntaxKind.PrivateKeyword;
                if (!access) Before(m, Syn(SyntaxKind.InternalKeyword));
                if (!isStatic) { if (access) After(m, Syn(SyntaxKind.StaticKeyword)); else Before(m, Syn(SyntaxKind.StaticKeyword)); }
                After(end - 1, Syn(SyntaxKind.CloseBraceToken));
            }
        }

        /// <summary>End (exclusive) of the file-level item that starts at i.</summary>
        private int ItemEnd(int i)
        {
            bool value = false;
            for (; i < Count && K(i) != SyntaxKind.EndOfFileToken; i++)
            {
                var k = K(i);
                if (k == SyntaxKind.SemicolonToken) return i + 1;
                if (k is SyntaxKind.EqualsToken or SyntaxKind.EqualsGreaterThanToken) value = true;
                if (!IsOpen(k) || _match[i] < 0) continue;
                bool brace = k == SyntaxKind.OpenBraceToken;
                i = _match[i];
                if (brace && !value && K(i + 1) != SyntaxKind.SemicolonToken) return i + 1;
            }
            return i;
        }

        private bool ConstantAt(int i)
        {
            while (K(i) == SyntaxKind.OpenBracketToken && _match[i] > i || SyntaxFacts.IsAccessibilityModifier(K(i))) i = K(i) == SyntaxKind.OpenBracketToken ? _match[i] + 1 : i + 1;
            return K(i) == SyntaxKind.ConstKeyword;
        }

        private bool FunctionAt(int i, out bool isStatic)
        {
            isStatic = false;
            while (true)
            {
                if (K(i) == SyntaxKind.OpenBracketToken && _match[i] > i) { i = _match[i] + 1; continue; }
                if (T(i) == "@derive") return false;
                if (K(i) == SyntaxKind.StaticKeyword) { isStatic = true; i++; continue; }
                if (SyntaxFacts.IsAccessibilityModifier(K(i)) || K(i) == SyntaxKind.ExternKeyword) { i++; continue; }
                break;
            }
            int e = K(i) == SyntaxKind.VoidKeyword ? i + 1 : ScanType(i);
            if (e < 0 || !IsId(e) || T(i) is "await" or "fork" or "fail" or "move" or "defer" or "type" or "service" or "layer" or "record" or "union") return false;
            int p = K(e + 1) == SyntaxKind.LessThanToken ? ScanAngles(e + 1) : e + 1;
            if (p < 0 || K(p) != SyntaxKind.OpenParenToken || _match[p] < 0) return false;
            int n = _match[p] + 1;
            return K(n) is SyntaxKind.OpenBraceToken or SyntaxKind.EqualsGreaterThanToken || K(n) == SyntaxKind.SemicolonToken && isStatic || T(n) is "needs" or "fails" or "where";
        }

        private bool IsDeclarationItem(int i, int end)
        {
            if (K(i) == SyntaxKind.UsingKeyword) return K(i + 1) != SyntaxKind.OpenParenToken && !IsWord(i + 1, "var");
            if (T(i) is "test" or "global" && IsId(i)) return true;
            for (int j = i; j < end; j++)
            {
                var k = K(j);
                if (k is SyntaxKind.NamespaceKeyword or SyntaxKind.ClassKeyword or SyntaxKind.StructKeyword or SyntaxKind.InterfaceKeyword or SyntaxKind.EnumKeyword or SyntaxKind.DelegateKeyword) return true;
                if (T(j) is "record" or "service" or "layer" or "union" or "type" && IsId(j) && IsId(j + 1)) return true;
                if (IsOpen(k) && _match[j] > j) { j = _match[j]; if (K(j) == SyntaxKind.CloseBracketToken || T(i) == "@derive") continue; return false; }
                if (k == SyntaxKind.EqualsToken) return false;
            }
            return false;
        }

        private void View(int i)
        {
            // `view (string, int) pair`, and not a call of a function named `view`.
            bool tuple = K(i + 1) == SyntaxKind.OpenParenToken;
            if (K(i - 1) == SyntaxKind.DotToken || !(tuple || IsId(i + 1) || SyntaxFacts.IsPredefinedType(K(i + 1)))) return;
            int end = ScanType(i + 1);
            if (end < 0 || tuple && !IsId(end) && !(K(end) == SyntaxKind.GreaterThanToken && K(i - 1) == SyntaxKind.LessThanToken)) return;
            var q = Qualified("View");
            Before(i, q.Take(4).ToArray());
            _replace[i] = AsId(_src[i], "View");
            After(i, Syn(SyntaxKind.LessThanToken));
            After(end - 1, Syn(SyntaxKind.GreaterThanToken));
        }

        private void Wrap(int i, string _)
        {
            int end = OperandEnd(i + 1);
            _replace[i] = As(_src[i], SyntaxKind.CheckedKeyword);
            After(i, Syn(SyntaxKind.OpenParenToken));
            After(end - 1, Syn(SyntaxKind.CloseParenToken));
        }

        /// <summary>`mut` or `move` before a method, not inside a member's initialiser or body.</summary>
        private bool IsModifier(int i) => RegionOf(i) == Region.Type && (AtItemStart(i) || K(i - 1) is SyntaxKind.OverrideKeyword or SyntaxKind.VirtualKeyword or SyntaxKind.AbstractKeyword or SyntaxKind.SealedKeyword or SyntaxKind.NewKeyword or SyntaxKind.ExternKeyword);

        /// <summary>`mut get => ...` or `mut set { }` in a property.</summary>
        private bool BeforeAccessor(int i) => T(i + 1) is "get" or "set" or "init" && K(i + 2) is SyntaxKind.OpenBraceToken or SyntaxKind.SemicolonToken or SyntaxKind.EqualsGreaterThanToken
            && K(i - 1) is SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken or SyntaxKind.SemicolonToken or SyntaxKind.CloseBracketToken or SyntaxKind.PrivateKeyword or SyntaxKind.ProtectedKeyword or SyntaxKind.InternalKeyword;

        private void Mut(int i)
        {
            if (IsModifier(i) || BeforeAccessor(i)) _replace[i] = As(_src[i], SyntaxKind.UnsafeKeyword);
            else if (K(i - 1) == SyntaxKind.InKeyword) Wrap(i, "mut");
            else _replace[i] = As(_src[i], SyntaxKind.RefKeyword);
        }

        private void Move(int i)
        {
            if (IsModifier(i)) { _replace[i] = As(_src[i], SyntaxKind.UnsafeKeyword); return; }
            if (_parent[i] >= 0 && K(_parent[i]) == SyntaxKind.OpenParenToken && K(i - 1) is SyntaxKind.OpenParenToken or SyntaxKind.CommaToken or SyntaxKind.CloseBracketToken)
            {
                // Parameter: `move T x` becomes the [move] attribute; `move` comes before this/params.
                int e = ScanType(K(i + 1) is SyntaxKind.ThisKeyword or SyntaxKind.ParamsKeyword ? i + 2 : i + 1);
                if (e > 0 && IsId(e) && !(T(e) is "is" or "as") && K(e + 1) is SyntaxKind.CommaToken or SyntaxKind.CloseParenToken or SyntaxKind.EqualsToken)
                {
                    Before(i, Syn(SyntaxKind.OpenBracketToken));
                    _replace[i] = AsId(_src[i], "move");
                    After(i, Syn(SyntaxKind.CloseBracketToken));
                    return;
                }
            }
            Wrap(i, "move");
        }

        private bool IsClause(int i) => (IsId(i + 1) || SyntaxFacts.IsPredefinedType(K(i + 1))) && RegionOf(i) != Region.None && ClauseHead(i) >= 0;

        /// <summary>Index of the ')' of the parameter list before the needs/fails clauses, or -1.</summary>
        private int ClauseHead(int i)
        {
            int j = i - 1;
            while (j >= 0)
            {
                if (K(j) == SyntaxKind.CloseParenToken) return _match[j] >= 0 ? j : -1;
                if (IsId(j) || SyntaxFacts.IsPredefinedType(K(j)) || K(j) is SyntaxKind.CommaToken or SyntaxKind.DotToken or SyntaxKind.LessThanToken or SyntaxKind.GreaterThanToken or SyntaxKind.QuestionToken) { j--; continue; }
                return -1;
            }
            return -1;
        }

        private void Clause(int i)
        {
            int head = ClauseHead(i);
            _replace[i] = AsId(_src[i], T(i), SyntaxKind.WhereKeyword);
            var errors = new List<(int from, int to)>();
            int j = i + 1;
            while (true)
            {
                int e = ScanType(j);
                if (e < 0) return;
                errors.Add((j, e));
                j = e;
                if (K(j) != SyntaxKind.CommaToken) break;
                j++;
            }
            if (T(i) == "needs" && !IsSpecialMember(head)) return;
            if (IsSpecialMember(head)) { ClauseOfSpecialMember(i, j, errors); return; }

            // Return type: between the modifiers and the name.
            int name = _match[head] - 1;
            if (K(name) == SyntaxKind.GreaterThanToken)
            {
                int depth = 0;
                for (; name >= 0; name--) { if (K(name) == SyntaxKind.GreaterThanToken) depth++; else if (K(name) == SyntaxKind.LessThanToken && --depth == 0) break; }
                name--;
            }
            while (K(name - 1) == SyntaxKind.DotToken)
            {
                name -= 2;
                if (K(name) != SyntaxKind.GreaterThanToken) continue;
                int depth = 0;
                for (; name > 0; name--) { if (K(name) == SyntaxKind.GreaterThanToken) depth++; else if (K(name) == SyntaxKind.LessThanToken && --depth == 0) break; }
                name--;
            }
            int start = ItemStart(i);
            while (start < name)
            {
                if (K(start) == SyntaxKind.OpenBracketToken && _match[start] > 0) { start = _match[start] + 1; continue; }
                if (T(start) == "@derive") { start = _match[start + 1] + 1; continue; }
                if (T(start) is "mut" or "move" or "async" or "partial" && IsId(start) || SyntaxFacts.GetText(K(start)) != "" && !SyntaxFacts.IsPredefinedType(K(start)) && !IsId(start) && K(start) != SyntaxKind.OpenParenToken) { start++; continue; }
                break;
            }
            if (start >= name) return; // constructor: the binder reports it

            bool isVoid = K(start) == SyntaxKind.VoidKeyword;
            // `view T` already inserted its own qualifier here, and the result goes around it.
            var before = _before[start] ??= new();
            before.InsertRange(T(start) == "view" && before.Count >= 4 ? before.Count - 4 : before.Count, Qualified("Result").Append(Syn(SyntaxKind.LessThanToken)));
            if (isVoid)
            {
                Before(start, Qualified("Unit").Take(4).ToArray());
                _replace[start] = AsId(_src[start], "Unit");
            }
            var tail = new List<SyntaxToken> { Syn(SyntaxKind.CommaToken) };
            if (errors.Count == 1) tail.AddRange(Ghosts(errors[0].from, errors[0].to));
            else
            {
                tail.AddRange(Qualified("OneOf"));
                tail.Add(Syn(SyntaxKind.LessThanToken));
                for (int n = 0; n < errors.Count; n++) { if (n > 0) tail.Add(Syn(SyntaxKind.CommaToken)); tail.AddRange(Ghosts(errors[n].from, errors[n].to)); }
                tail.Add(Syn(SyntaxKind.GreaterThanToken));
            }
            tail.Add(Syn(SyntaxKind.GreaterThanToken));
            (_after[name - 1] ??= new()).AddRange(tail);

            if (!isVoid) return;
            while (j < Count && K(j) is not (SyntaxKind.OpenBraceToken or SyntaxKind.SemicolonToken or SyntaxKind.EqualsGreaterThanToken)) j++;
            if (K(j) == SyntaxKind.OpenBraceToken && _match[j] > j) CompleteVoidBody(j, _match[j]);
        }

        /// <summary>Constructor or operator: C# has no place for clauses there.</summary>
        private bool IsSpecialMember(int head)
        {
            int open = _match[head];
            for (int j = ItemStart(open); j < open; j++) if (K(j) == SyntaxKind.OperatorKeyword) return true;
            if (!IsId(open - 1) || RegionOf(open) != Region.Type) return false;
            int before = open - 2;
            return SyntaxFacts.IsAccessibilityModifier(K(before)) || K(before) is SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken or SyntaxKind.SemicolonToken or SyntaxKind.CloseBracketToken && K(_match[before] - 1) is SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken or SyntaxKind.SemicolonToken
                || K(before) == SyntaxKind.UnsafeKeyword;
        }

        /// <summary>`C() needs Log { }` becomes `[needsAttribute(typeof(Log))] C() { }`, and the text of the clause stays as trivia.</summary>
        private void ClauseOfSpecialMember(int i, int end, List<(int from, int to)> types)
        {
            int start = ItemStart(_match[ClauseHead(i)]);
            var t = new List<SyntaxToken> { Syn(SyntaxKind.OpenBracketToken), Id(T(i) + "Attribute"), Syn(SyntaxKind.OpenParenToken) };
            foreach (var (from, to) in types)
            {
                if (t.Count > 3) t.Add(Syn(SyntaxKind.CommaToken));
                t.Add(Syn(SyntaxKind.TypeOfKeyword));
                t.Add(Syn(SyntaxKind.OpenParenToken));
                t.AddRange(Ghosts(from, to));
                t.Add(Syn(SyntaxKind.CloseParenToken));
            }
            t.Add(Syn(SyntaxKind.CloseParenToken));
            t.Add(Syn(SyntaxKind.CloseBracketToken));
            Before(start, t.ToArray());
            for (int k = i; k < end; k++) _hidden.Add(k);
        }

        private void CompleteVoidBody(int open, int close)
        {
            for (int k = open + 1; k < close; k++)
            {
                if (K(k) == SyntaxKind.OpenBraceToken && _match[k] > k && IsNestedFunctionBody(k)) { k = _match[k]; continue; }
                if (K(k) == SyntaxKind.ReturnKeyword && K(k + 1) == SyntaxKind.SemicolonToken) After(k, Syn(SyntaxKind.DefaultKeyword));
            }
            Before(close, Syn(SyntaxKind.ReturnKeyword), Syn(SyntaxKind.DefaultKeyword), Syn(SyntaxKind.SemicolonToken));
        }

        private bool IsNestedFunctionBody(int brace)
        {
            if (K(brace - 1) == SyntaxKind.EqualsGreaterThanToken) return true;
            // local function: `T Name(...) [clauses] {`
            int h = K(brace - 1) == SyntaxKind.CloseParenToken ? brace - 1 : ClauseHead(brace);
            if (h < 0) return false;
            int name = _match[h] - 1;
            return IsId(name) && (IsId(name - 1) || SyntaxFacts.IsPredefinedType(K(name - 1)) || K(name - 1) is SyntaxKind.GreaterThanToken or SyntaxKind.CloseBracketToken) && ItemStart(brace) < name;
        }

        private void Provide(int i)
        {
            _replace[i] = As(_src[i], SyntaxKind.LockKeyword);
            int close = _match[i + 1];
            for (int j = i + 2; j < close; j++)
            {
                if (IsOpen(K(j)) && _match[j] > j) { j = _match[j]; continue; }
                if (K(j) != SyntaxKind.CommaToken) continue;
                _replace[j] = As(_src[j], SyntaxKind.CloseParenToken);
                After(j, SyntaxToken.WithValue(SyntaxKind.LockKeyword, null, "", "provide", null), Syn(SyntaxKind.OpenParenToken));
            }
        }

        private void Defer(int i)
        {
            _replace[i] = As(_src[i], SyntaxKind.UnsafeKeyword);
            if (K(i + 1) == SyntaxKind.OpenBraceToken) return;
            int end = ExpressionEnd(i + 1);
            while (K(end) == SyntaxKind.CommaToken) end = ExpressionEnd(end + 1);
            if (K(end) != SyntaxKind.SemicolonToken) return;
            After(i, Syn(SyntaxKind.OpenBraceToken));
            After(end, Syn(SyntaxKind.CloseBraceToken));
        }

        private SyntaxToken[] TaskMember() => new[] { Contextual(SyntaxKind.GlobalKeyword), Syn(SyntaxKind.ColonColonToken), Id("System"), Syn(SyntaxKind.DotToken), Id("Threading"), Syn(SyntaxKind.DotToken), Id("Tasks"), Syn(SyntaxKind.DotToken), Id("Task"), Syn(SyntaxKind.DotToken) };

        /// <summary>`scope (n) { }`: `unsafe { Task.Limit(n); { } }`.</summary>
        private void LimitedScope(int i)
        {
            int close = _match[i + 1];
            _replace[i] = As(_src[i], SyntaxKind.UnsafeKeyword);
            After(i, new[] { Syn(SyntaxKind.OpenBraceToken) }.Concat(TaskMember()).Append(Id("Limit")).ToArray());
            After(close, Syn(SyntaxKind.SemicolonToken));
            After(_match[close + 1], Syn(SyntaxKind.CloseBraceToken));
        }

        /// <summary>`all { a, b }`, `race { a, b }`, `any { a, b }`: `Task.All(() => a, () => b)`.</summary>
        private void Together(int i)
        {
            int open = i + 1, close = _match[open];
            Before(i, TaskMember());
            _replace[i] = AsId(_src[i], T(i) switch { "all" => "All", "race" => "Race", _ => "Any" });
            _replace[open] = As(_src[open], SyntaxKind.OpenParenToken);
            _replace[close] = As(_src[close], SyntaxKind.CloseParenToken);
            for (int j = open + 1; j < close;)
            {
                Before(j, Syn(SyntaxKind.OpenParenToken), Syn(SyntaxKind.CloseParenToken), Syn(SyntaxKind.EqualsGreaterThanToken));
                while (j < close && K(j) != SyntaxKind.CommaToken) j = IsOpen(K(j)) && _match[j] > j ? _match[j] + 1 : j + 1;
                j++;
            }
        }

        private void Fork(int i)
        {
            int end = K(i + 1) == SyntaxKind.OpenBraceToken ? _match[i + 1] + 1 : OperandEnd(i + 1);
            if (end <= i) return;
            Before(i, TaskMember());
            _replace[i] = AsId(_src[i], "Fork");
            After(i, Syn(SyntaxKind.OpenParenToken), Syn(SyntaxKind.OpenParenToken), Syn(SyntaxKind.CloseParenToken), Syn(SyntaxKind.EqualsGreaterThanToken));
            After(end - 1, Syn(SyntaxKind.CloseParenToken));
        }

        /// <summary>An enum with payload becomes a `union` with one nested record per case.</summary>
        private void SumType(int i)
        {
            if (!IsId(i + 1)) return;
            int j = i + 2;
            bool generic = K(j) == SyntaxKind.LessThanToken;
            while (j < Count && K(j) is not (SyntaxKind.OpenBraceToken or SyntaxKind.SemicolonToken or SyntaxKind.EndOfFileToken)) j++;
            if (K(j) != SyntaxKind.OpenBraceToken || _match[j] < 0) return;
            int open = j, close = _match[j], casesEnd = close;
            bool payload = generic;
            for (int k = open + 1; k < close; k++)
            {
                if (K(k) == SyntaxKind.OpenParenToken && IsId(k - 1)) payload = true;
                if (K(k) == SyntaxKind.SemicolonToken) { payload = true; casesEnd = k; break; }
                if (IsOpen(K(k)) && _match[k] > k) k = _match[k];
            }
            if (!payload) return;

            _replace[i] = AsId(_src[i], "union", SyntaxKind.UnionKeyword);
            _region[open] = Region.Type;
            var list = new List<SyntaxToken> { Syn(SyntaxKind.OpenParenToken) };
            bool first = true;
            for (int k = open + 1; k < casesEnd; k++)
            {
                while (K(k) == SyntaxKind.OpenBracketToken && _match[k] > k) k = _match[k] + 1;
                if (!IsId(k)) break;
                if (!first) list.Add(Syn(SyntaxKind.CommaToken));
                first = false;
                list.Add(Ghost(_src[k]));
                Before(k, Syn(SyntaxKind.PublicKeyword), Syn(SyntaxKind.SealedKeyword), Contextual(SyntaxKind.RecordKeyword));
                int e = k + 1;
                if (K(e) == SyntaxKind.OpenParenToken && _match[e] > e) e = _match[e] + 1;
                if (K(e) == SyntaxKind.CommaToken) _replace[e] = As(_src[e], SyntaxKind.SemicolonToken);
                else if (K(e) != SyntaxKind.SemicolonToken) { After(e - 1, Syn(SyntaxKind.SemicolonToken)); }
                k = e;
            }
            list.Add(Syn(SyntaxKind.CloseParenToken));
            // The case list comes before `:` or `where`, right after the name.
            int nameEnd = generic ? ScanAngles(i + 2) : i + 2;
            (_before[nameEnd] ??= new()).InsertRange(0, list);
        }

        /// <summary>type Name = Base where value &lt;predicate&gt;;</summary>
        private void Refinement(int i)
        {
            int eq = i + 2, baseEnd = ScanType(eq + 1);
            if (baseEnd < 0 || !IsWord(baseEnd, "where")) return;
            int semi = ExpressionEnd(baseEnd + 1);
            if (K(semi) != SyntaxKind.SemicolonToken) return;
            // struct Name { public readonly Base Value; conversions; public static bool Check(Base value) => predicate; }
            // The base type as written is Check's parameter: inserted copies all sit before the body, so
            // position-based lookups never land inside it.
            var name = Ghost(_src[i + 1]);
            SyntaxToken[] Base() => Ghosts(eq + 1, baseEnd);
            _replace[i] = As(_src[i], SyntaxKind.StructKeyword);
            _replace[eq] = As(_src[eq], SyntaxKind.OpenBraceToken);
            var m = new List<SyntaxToken> { Syn(SyntaxKind.PublicKeyword), Syn(SyntaxKind.ReadOnlyKeyword) };
            m.AddRange(Base());
            m.Add(Id("Value"));
            m.Add(Syn(SyntaxKind.SemicolonToken));
            void Conv(SyntaxToken[] to, SyntaxToken[] from)
            {
                m.AddRange(new[] { Syn(SyntaxKind.PublicKeyword), Syn(SyntaxKind.StaticKeyword), Syn(SyntaxKind.ExternKeyword), Syn(SyntaxKind.ImplicitKeyword), Syn(SyntaxKind.OperatorKeyword) });
                m.AddRange(to); m.Add(Syn(SyntaxKind.OpenParenToken)); m.AddRange(from); m.Add(Id("value")); m.Add(Syn(SyntaxKind.CloseParenToken)); m.Add(Syn(SyntaxKind.SemicolonToken));
            }
            Conv(Base(), new[] { name });
            Conv(new[] { name }, Base());
            // Text and collections can be lent as what they are. A `view int` is an `int`, which the first conversion gives.
            if (K(baseEnd - 1) is SyntaxKind.StringKeyword or SyntaxKind.CloseBracketToken or SyntaxKind.GreaterThanToken)
                Conv(Qualified("View").Append(Syn(SyntaxKind.LessThanToken)).Concat(Base()).Append(Syn(SyntaxKind.GreaterThanToken)).ToArray(), new[] { name });
            m.AddRange(new[] { Syn(SyntaxKind.PublicKeyword), Syn(SyntaxKind.StaticKeyword), Syn(SyntaxKind.BoolKeyword), Id("Check"), Syn(SyntaxKind.OpenParenToken) });
            After(eq, m.ToArray());
            Before(baseEnd, Id("value"), Syn(SyntaxKind.CloseParenToken));
            _replace[baseEnd] = As(_src[baseEnd], SyntaxKind.EqualsGreaterThanToken);
            After(semi, Syn(SyntaxKind.CloseBraceToken));
        }

        private void Test(int i)
        {
            int n = _tests++;
            bool wrap = RegionOf(i) == Region.Namespace;
            if (wrap) Before(i, Contextual(SyntaxKind.FileKeyword), Syn(SyntaxKind.StaticKeyword), Syn(SyntaxKind.ClassKeyword), Id("__Tests" + n), Syn(SyntaxKind.OpenBraceToken));
            Before(i, Syn(SyntaxKind.OpenBracketToken));
            _replace[i] = AsId(_src[i], "test");
            After(i, Syn(SyntaxKind.OpenParenToken));
            var sig = new List<SyntaxToken> { Syn(SyntaxKind.CloseParenToken), Syn(SyntaxKind.CloseBracketToken), Syn(SyntaxKind.PublicKeyword), Syn(SyntaxKind.StaticKeyword), Syn(SyntaxKind.VoidKeyword), Id("__test" + n) };
            int body = i + 2;
            if (K(body) == SyntaxKind.OpenParenToken && _match[body] > 0) body = _match[body] + 1;
            else sig.AddRange(new[] { Syn(SyntaxKind.OpenParenToken), Syn(SyntaxKind.CloseParenToken) });
            After(i + 1, sig.ToArray());
            while (body < Count && K(body) is not (SyntaxKind.OpenBraceToken or SyntaxKind.EndOfFileToken)) body++;
            if (wrap && K(body) == SyntaxKind.OpenBraceToken && _match[body] > 0) After(_match[body], Syn(SyntaxKind.CloseBraceToken));
        }

        private void Derive(int i)
        {
            int close = _match[i + 1];
            Before(i, Syn(SyntaxKind.OpenBracketToken));
            _replace[i] = AsId(_src[i], "deriveAttribute"); // the `@` in the text makes C# look for the exact name
            for (int j = i + 2; j < close; j++)
            {
                int e = ExpressionEnd(j);
                Before(j, Syn(SyntaxKind.TypeOfKeyword), Syn(SyntaxKind.OpenParenToken));
                // The language's own traits are not in scope by name, so `Hash` or `Show` stay free for programs.
                if (e == j + 1 && T(j) is "Eq" or "Ord" or "Hash" or "Show" or "Clone") Before(j, Qualified("Traits").Append(Syn(SyntaxKind.DotToken)).ToArray());
                After(e - 1, Syn(SyntaxKind.CloseParenToken));
                j = e;
            }
            After(close, Syn(SyntaxKind.CloseBracketToken));
        }

        private bool IsPropagation(int i)
        {
            int p = i - 1;
            switch (K(p))
            {
                case SyntaxKind.CloseParenToken: break;
                case SyntaxKind.CloseBraceToken:
                    if (_match[p] < 1 || T(_match[p] - 1) is not ("all" or "race" or "any")) return false;
                    break;
                case SyntaxKind.CloseBracketToken:
                    if (K(p - 1) is SyntaxKind.OpenBracketToken or SyntaxKind.CommaToken) return false;
                    break;
                case SyntaxKind.IdentifierToken: break;
                default: return false;
            }
            switch (K(i + 1))
            {
                case SyntaxKind.SemicolonToken: return true;
                case SyntaxKind.CloseParenToken:
                case SyntaxKind.CommaToken:
                case SyntaxKind.CloseBracketToken:
                case SyntaxKind.CloseBraceToken:
                    // An uppercase `Foo?` is a nullable type; use (Foo)? to propagate.
                    return K(p) != SyntaxKind.IdentifierToken || !char.IsUpper(T(p)[0]) || K(p - 1) == SyntaxKind.DotToken && K(i + 1) == SyntaxKind.CloseBraceToken;
                case SyntaxKind.AsteriskToken:
                case SyntaxKind.SlashToken:
                case SyntaxKind.PercentToken:
                case SyntaxKind.EqualsEqualsToken:
                case SyntaxKind.ExclamationEqualsToken:
                case SyntaxKind.LessThanToken:
                case SyntaxKind.LessThanEqualsToken:
                case SyntaxKind.GreaterThanEqualsToken:
                case SyntaxKind.AmpersandAmpersandToken:
                case SyntaxKind.BarBarToken:
                case SyntaxKind.QuestionQuestionToken:
                case SyntaxKind.AsKeyword:
                case SyntaxKind.IsKeyword:
                case SyntaxKind.EndOfFileToken:
                    return true;
                case SyntaxKind.GreaterThanToken:
                    return K(p) != SyntaxKind.IdentifierToken;
                case SyntaxKind.SwitchKeyword: return true;
                case SyntaxKind.PlusToken:
                case SyntaxKind.MinusToken:
                    for (int j = i + 1; j < Count; j++)
                    {
                        if (IsOpen(K(j)) && _match[j] > j) { j = _match[j]; continue; }
                        if (K(j) == SyntaxKind.ColonToken) return false;
                        if (IsClose(K(j)) || K(j) is SyntaxKind.SemicolonToken or SyntaxKind.CommaToken) return true;
                    }
                    return true;
                default: return false;
            }
        }

        private void Propagate(int i)
        {
            Before(i, Syn(SyntaxKind.DotToken));
            _replace[i] = AsId(_src[i], "Propagate");
            After(i, Syn(SyntaxKind.OpenParenToken), Syn(SyntaxKind.CloseParenToken));
        }

        private List<SyntaxToken> Build()
        {
            var r = new List<SyntaxToken>(Count + 64);
            var hidden = new List<GreenNode>();
            for (int i = 0; i < Count; i++)
            {
                if (_hidden.Contains(i))
                {
                    if (_src[i].LeadingTrivia.Node is { } lead) hidden.Add(lead);
                    hidden.Add(SyntaxTrivia.Create(SyntaxKind.MultiLineCommentTrivia, _src[i].Text));
                    if (_src[i].TrailingTrivia.Node is { } trail) hidden.Add(trail);
                    continue;
                }
                if (hidden.Count > 0)
                {
                    if (_src[i].LeadingTrivia.Node is { } own) hidden.Add(own);
                    var next = _replace[i] ?? _src[i];
                    r.Add(next.TokenWithLeadingTrivia(Microsoft.CodeAnalysis.Syntax.InternalSyntax.SyntaxList.List(hidden.ToArray())));
                    hidden.Clear();
                    if (_after[i] is { } more) r.AddRange(more);
                    continue;
                }
                if (_before[i] is { } b) r.AddRange(b);
                r.Add(_replace[i] ?? _src[i]);
                if (_after[i] is { } a) r.AddRange(a);
            }
            return r;
        }
    }
}
