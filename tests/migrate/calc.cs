using System;
using System.Collections.Generic;
using System.Globalization;

enum TokenKind { Number, Plus, Minus, Star, Slash, Open, Close, End }

readonly struct Token
{
    public readonly TokenKind Kind;
    public readonly double Value;
    public Token(TokenKind kind, double value = 0) { Kind = kind; Value = value; }
}

class ParseException : Exception
{
    public int Position { get; }
    public ParseException(string message, int position) : base(message) { Position = position; }
}

class Lexer
{
    private readonly string text;
    private int pos;
    public Lexer(string text) { this.text = text; }

    public List<Token> Tokens()
    {
        var result = new List<Token>();
        while (pos < text.Length)
        {
            char c = text[pos];
            if (c == ' ') { pos++; continue; }
            if (char.IsDigit(c))
            {
                int start = pos;
                while (pos < text.Length && (char.IsDigit(text[pos]) || text[pos] == '.')) pos++;
                result.Add(new Token(TokenKind.Number, double.Parse(text.Substring(start, pos - start), CultureInfo.InvariantCulture)));
                continue;
            }
            switch (c)
            {
                case '+': result.Add(new Token(TokenKind.Plus)); break;
                case '-': result.Add(new Token(TokenKind.Minus)); break;
                case '*': result.Add(new Token(TokenKind.Star)); break;
                case '/': result.Add(new Token(TokenKind.Slash)); break;
                case '(': result.Add(new Token(TokenKind.Open)); break;
                case ')': result.Add(new Token(TokenKind.Close)); break;
                default: throw new ParseException($"unexpected '{c}'", pos);
            }
            pos++;
        }
        result.Add(new Token(TokenKind.End));
        return result;
    }
}

class Parser
{
    private readonly List<Token> tokens;
    private int at;
    public Parser(List<Token> tokens) { this.tokens = tokens; }

    private Token Current => tokens[at];
    private Token Next() { var t = tokens[at]; at++; return t; }

    public double Parse()
    {
        double v = Sum();
        if (Current.Kind != TokenKind.End) throw new ParseException("extra input", at);
        return v;
    }

    private double Sum()
    {
        double left = Product();
        while (Current.Kind == TokenKind.Plus || Current.Kind == TokenKind.Minus)
        {
            var op = Next();
            double right = Product();
            left = op.Kind == TokenKind.Plus ? left + right : left - right;
        }
        return left;
    }

    private double Product()
    {
        double left = Factor();
        while (Current.Kind is TokenKind.Star or TokenKind.Slash)
        {
            if (Next().Kind == TokenKind.Star) left *= Factor();
            else left /= Factor();
        }
        return left;
    }

    private double Factor()
    {
        var t = Next();
        switch (t.Kind)
        {
            case TokenKind.Number: return t.Value;
            case TokenKind.Minus: return -Factor();
            case TokenKind.Open:
                double v = Sum();
                if (Next().Kind != TokenKind.Close) throw new ParseException("missing )", at);
                return v;
            default: throw new ParseException("expected a number", at);
        }
    }
}

class Program
{
    static double Evaluate(string s) => new Parser(new Lexer(s).Tokens()).Parse();

    static void Main()
    {
        string[] inputs = { "1 + 2 * 3", "(1 + 2) * 3", "10 / 4 - 1", "-(2 + 3) * 2.5", "2 * (3", "4 $ 4" };
        foreach (var input in inputs)
        {
            try { Console.WriteLine($"{input} = {Evaluate(input)}"); }
            catch (ParseException e) { Console.WriteLine($"{input}: {e.Message} at {e.Position}"); }
        }
    }
}
