using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace BSharp;

// MIR: a graph of blocks with explicit places. The checker analyses it and the generator translates it.

public enum ProjKind { Field, Deref, Index, Case, Capture }

/// <summary>One step inside a place. Ty is the type of the result.</summary>
public readonly record struct Proj(ProjKind Kind, string Name, int Index, Ty Ty);

public sealed record Place(int Local, ImmutableArray<Proj> Projs, Ty Ty, IFieldSymbol? Static = null)
{
    public Place With(Proj p) => new(Local, Projs.Add(p), p.Ty, Static);
    public Place Field(string name, Ty ty) => With(new(ProjKind.Field, name, 0, ty));
    public Place Deref() => Ty.Kind is TyKind.Ref or TyKind.Pointer ? With(new(ProjKind.Deref, "*", 0, Ty.Elem!)) : this;
    public Place Case(int i, Ty ty) => With(new(ProjKind.Case, "", i, ty));
    public Place Index(int local, Ty ty) => With(new(ProjKind.Index, "", local, ty));
    public bool IsLocal => Projs.IsEmpty && Static is null;
}

public enum Use
{
    Const,
    /// <summary>Copies the bits of a Copy type.</summary>
    Copy,
    /// <summary>Takes the value out of the place, which becomes empty.</summary>
    Move,
    /// <summary>Borrows: the same bits, without ownership.</summary>
    Share,
    /// <summary>Exclusively borrows an object (class pointer).</summary>
    Mut,
    /// <summary>Address of the place, read-only.</summary>
    RefShare,
    /// <summary>Address of the place, exclusive.</summary>
    RefMut,
}

public sealed record Operand(Use Use, Place? Place, object? Value, Ty Ty)
{
    public static Operand Const(object? v, Ty ty) => new(Use.Const, null, v, ty);
    public static Operand Of(Use use, Place p) => new(use, p, null, use switch
    {
        Use.Share => Ty.ViewOf(p.Ty), Use.Mut => Ty.ViewOf(p.Ty.Bare, true),
        Use.RefShare => Ty.RefTo(p.Ty, false), Use.RefMut => Ty.RefTo(p.Ty, true), _ => p.Ty,
    });
}

/// <summary>Method in its original definition, followed by the type arguments of the container and of the method itself.</summary>
public sealed record MethodRef(IMethodSymbol Def, ImmutableArray<Ty> Args)
{
    public static MethodRef Of(IMethodSymbol m)
    {
        if (m.ReducedFrom is { } red) m = m.TypeArguments.Length > 0 ? red.Construct([.. m.TypeArguments]) : red;
        if (m.PartialImplementationPart is { } impl) m = impl;
        var args = m.ContainingType is { } c ? Ty.FlatArgs(c) : [];
        return new(m.OriginalDefinition, [.. args, .. m.TypeArguments.Select(Ty.Of)]);
    }
    public TyMap Map => new([.. Def.ContainingType is { } c ? Ty.FlatParams(c) : [], .. Def.TypeParameters], Args);
    public MethodRef Subst(TyMap map) => map.IsEmpty ? this : new(Def, [.. Args.Select(a => a.Subst(map))]);
    public bool Equals(MethodRef? o) => o is not null && SymbolEqualityComparer.Default.Equals(Def, o.Def) && Args.SequenceEqual(o.Args);
    public override int GetHashCode() { var h = new HashCode(); h.Add(Def, SymbolEqualityComparer.Default); foreach (var a in Args) h.Add(a.Id); return h.ToHashCode(); }
}

/// <summary>Static: a `static abstract` member of an interface, called on the type in Recv.</summary>
public enum CallKind { Direct, Virtual, Interface, Constrained, Static }

public abstract record Rvalue(Ty Ty);
public sealed record RUse(Operand Value) : Rvalue(Value.Ty);
public sealed record RBin(string Op, Operand A, Operand B, Ty OperandTy, bool Checked, Ty Ty) : Rvalue(Ty);
public sealed record RUn(string Op, Operand A, bool Checked, Ty Ty) : Rvalue(Ty);
public sealed record RCast(Operand A, bool Checked, Ty Ty) : Rvalue(Ty);
/// <summary>Recv is the receiver type for virtual and constrained calls. Services are the contexts passed outside the signature.</summary>
public sealed record RCall(MethodRef Method, CallKind Kind, ImmutableArray<Operand> Args, Ty? Recv, ImmutableArray<Operand> Services, Ty Ty) : Rvalue(Ty);
public sealed record RInvoke(Operand Fn, ImmutableArray<Operand> Args, Ty Ty) : Rvalue(Ty);
public sealed record RNative(string Name, ImmutableArray<Operand> Args, Ty Ty) : Rvalue(Ty);
/// <summary>Operations of the Raw class, resolved per type by the generator.</summary>
public sealed record RRaw(string Name, Ty Elem, ImmutableArray<Operand> Args, Ty Ty) : Rvalue(Ty);
public sealed record RNew(Ty Ty) : Rvalue(Ty);
public sealed record RSum(int Case, Operand Payload, Ty Ty) : Rvalue(Ty);
public sealed record RTag(Place Place, int Case) : Rvalue(Ty.Bool);
public sealed record RArray(Operand Length, Ty Ty) : Rvalue(Ty);
public sealed record RArrayLength(Place Array) : Rvalue(Ty.I32);
/// <summary>
/// Borrowed: lives in the creator's frame. Stored: on the heap, borrows. Owned: on the heap, owns its captures. Task: on the heap, runs once on another
/// task and may borrow, because the task ends before the borrows do. Concurrent: borrowed, but called by several tasks at once.
/// </summary>
public enum ClosureMode { Borrowed, Stored, Owned, Task, Concurrent }
public sealed record RClosure(MirBody Body, ImmutableArray<Operand> Captures, ClosureMode Mode, Place? Frame, Ty Ty) : Rvalue(Ty)
{
    /// <summary>What the type parameters of a generic local function are here.</summary>
    public MethodRef? Instance { get; init; }
    public bool OnHeap => Mode is ClosureMode.Owned or ClosureMode.Stored or ClosureMode.Task;
}
public sealed record RMethodGroup(MethodRef Method, ImmutableArray<Operand> Receiver, Ty Ty) : Rvalue(Ty);
public sealed record RBox(Operand A, Ty Ty) : Rvalue(Ty);
public sealed record RIsType(Operand A, Ty Target) : Rvalue(Ty.Bool);
public sealed record RDefault(Ty Ty) : Rvalue(Ty);

public abstract record Stmt { public SyntaxNode? At; }
/// <summary>Init: the destination is empty, so there is no old value to free.</summary>
public sealed record SAssign(Place? To, Rvalue Value, bool Init) : Stmt;
public sealed record SDrop(Place Place) : Stmt;
/// <summary>The variable goes out of scope (after the SDrop).</summary>
public sealed record SDead(int Local) : Stmt;
/// <summary>The value is about to become refined. Produces no code: <see cref="Refinements"/> proves it, or accepts the check that follows when the conversion is written out.</summary>
public sealed record SRefine(Place Value, Ty Type, bool Explicit) : Stmt;

public abstract record Term { public SyntaxNode? At; }
public sealed record TGoto(Block To) : Term;
public sealed record TBranch(Operand Cond, Block Then, Block Else) : Term;
public sealed record TReturn : Term;
/// <summary>Iterators: local 0 holds the item. The next request goes on at Resume; a sequence dropped here goes to Abandon.
/// The first one, at the entry, has no item: nothing runs before the first request.</summary>
public sealed record TYield(Block Resume, Block Abandon, bool First) : Term;
public sealed record TUnreachable : Term;

public sealed class Block(int id)
{
    public int Id { get; } = id;
    public List<Stmt> Stmts { get; } = [];
    public Term? Term { get; set; }
    public IEnumerable<Block> Successors => Term switch { TGoto g => [g.To], TBranch b => [b.Then, b.Else], TYield y => [y.Resume, y.Abandon], _ => [] };
}

public enum LocalKind { Return, Param, Var, Temp }

public sealed class Local(int index, string name, Ty ty, LocalKind kind)
{
    public int Index { get; } = index;
    public string Name { get; } = name;
    public Ty Ty { get; set; } = ty;
    public LocalKind Kind { get; } = kind;
    public SyntaxNode? At;
    public ISymbol? Symbol;
}

public sealed class MirBody
{
    public required IMethodSymbol Method;
    public required string Name;
    /// <summary>Local 0 is the return value; the parameters follow (this first).</summary>
    public readonly List<Local> Locals = [];
    public int ParamCount;
    public readonly List<Block> Blocks = [];
    /// <summary>Services received as hidden parameters, in order.</summary>
    public ImmutableArray<Ty> Needs = [];
    public readonly List<MirBody> Closures = [];
    /// <summary>Types with parameters whose default value the body uses.</summary>
    public readonly List<(Ty Type, SyntaxNode At)> Defaults = [];
    /// <summary>Local functions that use nothing from around them. They are compiled as functions of their own and checked with this one.</summary>
    public readonly List<MirBody> Functions = [];
    /// <summary>Closure captures: name, type in the environment.</summary>
    public List<(ISymbol Symbol, Ty Ty)> Captures = [];
    public bool IsClosure;
    /// <summary>Iterators: the `Seq&lt;T&gt;` the body feeds. Local 0 is then the item.</summary>
    public Ty? Sequence;
    public bool IsIterator => Sequence is not null;
    /// <summary>Runs at most once, so it may move its captures out.</summary>
    public bool Once;
    public Ty ReturnTy => Locals[0].Ty;
}
