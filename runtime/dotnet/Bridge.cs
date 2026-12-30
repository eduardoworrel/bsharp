// The .NET side of the bridge. The compiler builds it together with the entry points it generates for each program.
#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BSharp;

// ---- representations shared with runtime/bsrt.h ----

[StructLayout(LayoutKind.Sequential)]
public unsafe struct Str { public byte* P; public int Len, Cap; }

[StructLayout(LayoutKind.Sequential)]
public struct Arr { public nint P; public long Len; }

[StructLayout(LayoutKind.Sequential)]
public unsafe struct Obj { public nint Type; public nint Reference; }

[StructLayout(LayoutKind.Sequential)]
public unsafe struct Fn { public nint Code, Drop; }

[StructLayout(LayoutKind.Sequential)]
public unsafe struct NativeApi
{
    public delegate* unmanaged<long, void*> Alloc;
    public delegate* unmanaged<void*, void> Free;
    public delegate* unmanaged<nint, long, Obj*> NewObject;
    public delegate* unmanaged<Obj*, void> DropObject;
    public delegate* unmanaged<Fn*, void> DropClosure;
    public delegate* unmanaged<nint, Str> TypeName;
    public delegate* unmanaged<nint, void*, void> Describe;
    public nint Root;
    public nint* Table;
    public long Count;
}

/// <summary>Reads and writes a .NET type in its B# representation.</summary>
public abstract unsafe class Marshaller
{
    public abstract object? ReadObject(void* p);
    public abstract void WriteObject(void* p, object? value);
    public abstract Type Type { get; }
    private static readonly ConcurrentDictionary<Type, Marshaller> s_all = new();
    public static Marshaller Of(Type t) => s_all.GetOrAdd(t, static t => (Marshaller)typeof(M<>).MakeGenericType(t).GetField("I")!.GetValue(null)!);
}

public abstract unsafe class Marshaller<T> : Marshaller
{
    public abstract int Size { get; }
    /// <summary>Copies the value; the B# side keeps its own.</summary>
    public abstract T Read(void* p);
    /// <summary>Fills an empty place with a value the B# side owns.</summary>
    public abstract void Write(void* p, T value);
    public virtual void Drop(void* p) { }
    public sealed override object? ReadObject(void* p) => Read(p);
    public sealed override void WriteObject(void* p, object? value) => Write(p, value is null && default(T) is null ? default! : (T)value!);
    public sealed override Type Type => typeof(T);
}

public static unsafe class M<T>
{
    public static readonly Marshaller<T> I = (Marshaller<T>)Create();
    public static int Size => I.Size;
    public static T Read(void* p) => I.Read(p);
    public static void Write(void* p, T value) => I.Write(p, value);
    public static void Replace(void* p, T value) { I.Drop(p); I.Write(p, value); }
    public static T Take(void* p) { try { return I.Read(p); } finally { I.Drop(p); } }

    private static object Create()
    {
        var t = typeof(T);
        if (t == typeof(string)) return new TextMarshaller();
        if (t == typeof(char)) return new CharMarshaller();
        if (t.IsPrimitive || t.IsEnum) return new PlainMarshaller<T>();
        if (Nullable.GetUnderlyingType(t) is { } v && (v.IsPrimitive || v.IsEnum)) return Activator.CreateInstance(typeof(NullableMarshaller<>).MakeGenericType(v))!;
        if (t.IsSZArray) return Activator.CreateInstance(typeof(ArrayMarshaller<>).MakeGenericType(t.GetElementType()!))!;
        return new ObjectMarshaller<T>();
    }
}

internal sealed unsafe class PlainMarshaller<T> : Marshaller<T>
{
    public override int Size => Unsafe.SizeOf<T>();
    public override T Read(void* p) => Unsafe.ReadUnaligned<T>(p);
    public override void Write(void* p, T value) => Unsafe.WriteUnaligned(p, value);
}

internal sealed unsafe class CharMarshaller : Marshaller<char>
{
    public override int Size => 4;
    public override char Read(void* p) => Bridge.Char(*(uint*)p);
    public override void Write(void* p, char value) => *(uint*)p = value;
}

internal sealed unsafe class TextMarshaller : Marshaller<string?>
{
    public override int Size => sizeof(Str);
    public override string? Read(void* p) => Bridge.Text(*(Str*)p);
    public override void Write(void* p, string? value) => *(Str*)p = Bridge.Text(value);
    public override void Drop(void* p) { var s = (Str*)p; if (s->Cap != 0) Bridge.Native.Free(s->P); *s = default; }
}

internal sealed unsafe class NullableMarshaller<T> : Marshaller<T?> where T : struct
{
    // struct { bool hasValue; T value; }
    private static int Offset => M<T>.Size;
    public override int Size => 2 * M<T>.Size;
    public override T? Read(void* p) => *(bool*)p ? M<T>.Read((byte*)p + Offset) : null;
    public override void Write(void* p, T? value)
    {
        new Span<byte>(p, Size).Clear();
        if (value is not { } v) return;
        *(bool*)p = true;
        M<T>.Write((byte*)p + Offset, v);
    }
}

internal sealed unsafe class ArrayMarshaller<T> : Marshaller<T[]?>
{
    public override int Size => sizeof(Arr);
    public override T[]? Read(void* p)
    {
        var a = (Arr*)p;
        if (a->P == 0) return null;
        var r = new T[checked((int)a->Len)];
        if (M<T>.I is PlainMarshaller<T>) Bytes((void*)a->P, r.Length).CopyTo(Bytes(r));
        else for (int i = 0; i < r.Length; i++) r[i] = M<T>.Read((byte*)a->P + (long)i * M<T>.Size);
        return r;
    }
    public override void Write(void* p, T[]? value)
    {
        var a = (Arr*)p;
        *a = default;
        if (value is null) return;
        var data = (byte*)Bridge.Native.Alloc((long)value.Length * M<T>.Size);
        *a = new Arr { P = (nint)data, Len = value.Length };
        if (M<T>.I is PlainMarshaller<T>) Bytes(value).CopyTo(Bytes(data, value.Length));
        else
            try { for (int i = 0; i < value.Length; i++) M<T>.Write(data + (long)i * M<T>.Size, value[i]); }
            catch { Drop(p); throw; }
    }
    /// <summary>Copies the elements over those of a B# array of the same length.</summary>
    public static void CopyBack(void* p, T[] value) => Bytes(value).CopyTo(Bytes((void*)((Arr*)p)->P, value.Length));
    public override void Drop(void* p)
    {
        var a = (Arr*)p;
        if (a->P == 0) return;
        for (long i = 0; i < a->Len; i++) M<T>.I.Drop((byte*)a->P + i * M<T>.Size);
        Bridge.Native.Free((void*)a->P);
        *a = default;
    }
    private static Span<byte> Bytes(T[] a) => MemoryMarshal.CreateSpan(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetArrayDataReference(a)), checked(a.Length * Unsafe.SizeOf<T>()));
    private static Span<byte> Bytes(void* p, int count) => new(p, checked(count * Unsafe.SizeOf<T>()));
}

internal sealed unsafe class ObjectMarshaller<T> : Marshaller<T>
{
    public override int Size => sizeof(nint);
    public override T Read(void* p) { var o = *(Obj**)p; return o == null ? default! : Bridge.Get<T>(o->Reference); }
    public override void Write(void* p, T value)
    {
        *(nint*)p = 0;
        if (value is null) return;
        var type = Types.DescriptorOf(typeof(T));
        *(Obj**)p = Bridge.Native.NewObject(type, Bridge.New(value));
    }
    public override void Drop(void* p) { var o = *(Obj**)p; *(nint*)p = 0; if (o != null) Bridge.Native.DropObject(o); }
}

/// <summary>Correspondence between B# type descriptors and .NET types.</summary>
public static unsafe class Types
{
    /// <summary>Bound type definitions, by the number the generated B# class reports.</summary>
    public static Type[] Definitions = [];
    /// <summary>Bound enums, by the name in the descriptor.</summary>
    public static Dictionary<string, Type> Enums = [];
    private static readonly ConcurrentDictionary<nint, Type> s_types = new();
    private static readonly ConcurrentDictionary<Type, nint> s_descriptors = new();
    private static readonly ConcurrentDictionary<string, Type> s_names = new(new Dictionary<string, Type>
    {
        ["bool"] = typeof(bool), ["char"] = typeof(char), ["string"] = typeof(string), ["sbyte"] = typeof(sbyte), ["byte"] = typeof(byte), ["short"] = typeof(short), ["ushort"] = typeof(ushort),
        ["int"] = typeof(int), ["uint"] = typeof(uint), ["long"] = typeof(long), ["ulong"] = typeof(ulong), ["float"] = typeof(float), ["double"] = typeof(double),
    });

    public static Type Resolve(nint descriptor)
    {
        if (s_types.TryGetValue(descriptor, out var t)) return t;
        var sink = new List<nint>();
        var h = GCHandle.Alloc(sink);
        try { Bridge.Native.Describe(descriptor, (void*)GCHandle.ToIntPtr(h)); } finally { h.Free(); }
        var name = Bridge.Text(Bridge.Native.TypeName(descriptor))!;
        if (sink.Count > 0)
        {
            t = Definitions[(int)sink[0]];
            if (sink.Count > 1) t = t.MakeGenericType([.. sink.Skip(1).Select(Resolve)]);
            s_descriptors[t] = descriptor;
            s_names[name] = t;
        }
        else t = Named(name) ?? throw new NotSupportedException($"the B# type `{name}` has no .NET equivalent");
        return s_types[descriptor] = t;
    }

    private static Type? Named(string name)
    {
        if (name.EndsWith("[]")) return Named(name[..^2])?.MakeArrayType();
        if (name.EndsWith('?')) return Named(name[..^1]) is { } v ? v.IsValueType ? typeof(Nullable<>).MakeGenericType(v) : v : null;
        return s_names.GetValueOrDefault(name) ?? Enums.GetValueOrDefault(name);
    }

    public static nint DescriptorOf(Type t) => s_descriptors.TryGetValue(t, out var d) ? d
        : throw new NotSupportedException($"the program has no B# type for `{t}`; name it in the program to bind it");
}

/// <summary>Implementations of one generic entry point, one per combination of type arguments.</summary>
public sealed class Site(Type open)
{
    private sealed record Entry((nint, nint, nint, nint, nint, nint) Key, object Value);
    private readonly ConcurrentDictionary<(nint, nint, nint, nint, nint, nint), Entry> _all = new();
    private Entry? _last;

    public object Get(nint a, nint b = 0, nint c = 0, nint d = 0, nint e = 0, nint f = 0)
    {
        var key = (a, b, c, d, e, f);
        if (_last is { } l && l.Key == key) return l.Value;
        var entry = _all.GetOrAdd(key, k =>
        {
            nint[] ids = [k.Item1, k.Item2, k.Item3, k.Item4, k.Item5, k.Item6];
            return new Entry(k, Activator.CreateInstance(open.MakeGenericType([.. ids.Where(x => x != 0).Select(Types.Resolve)]))!);
        });
        _last = entry;
        return entry.Value;
    }
}

/// <summary>A B# closure held by .NET. Calls run one at a time, because the closure owns what it captured.</summary>
public sealed unsafe class Callback
{
    private readonly State _state;

    /// <summary>Kept apart from the Callback, so that the list of closures in use does not keep the Callback alive.</summary>
    private sealed class State { public Fn* Fn; public State? Previous, Next; public bool Listed; }

    // Lists through the states themselves: they shrink as soon as closures go.
    private static readonly object s_lists = new();
    private static State? s_live, s_dead;

    private Callback(State s) => _state = s;

    public static Callback From(nint fn)
    {
        Collect();
        var s = new State { Fn = (Fn*)fn, Listed = true };
        lock (s_lists)
        {
            if (s_live != null) s_live.Previous = s;
            s.Next = s_live;
            s_live = s;
        }
        return new Callback(s);
    }

    ~Callback()
    {
        // Captured values are freed on a B# thread, never on the finalizer's.
        lock (s_lists)
        {
            var s = _state;
            if (!s.Listed) return;
            s.Listed = false;
            if (s.Previous is { } p) p.Next = s.Next; else s_live = s.Next;
            if (s.Next is { } n) n.Previous = s.Previous;
            s.Previous = null;
            s.Next = s_dead;
            s_dead = s;
        }
    }

    public void Invoke(void** args, void* result)
    {
        nint error;
        lock (_state)
        {
            if (_state.Fn == null) throw new ObjectDisposedException("callback", "the B# program already dropped its .NET host");
            error = ((delegate* unmanaged<Fn*, void**, void*, nint>)_state.Fn->Code)(_state.Fn, args, result);
        }
        GC.KeepAlive(this);
        if (error != 0) Bridge.Throw(error);
    }

    private static void Collect() => Drop(ref s_dead);

    public static void DropAll()
    {
        Drop(ref s_live);
        Drop(ref s_dead);
    }

    private static void Drop(ref State? list)
    {
        if (Volatile.Read(ref list) == null) return;
        State? s;
        lock (s_lists) { s = list; list = null; for (var x = s; x != null; x = x.Next) { x.Previous = null; x.Listed = false; } }
        while (s != null)
        {
            Fn* f;
            // Waits for a call in progress.
            lock (s) { f = s.Fn; s.Fn = null; }
            Bridge.Native.DropClosure(f);
            s = s.Next;
        }
    }
}

/// <summary>Cursor of a B# `foreach`.</summary>
public abstract unsafe class Cursor : IDisposable
{
    public abstract bool Next(void* result);
    public abstract void Dispose();
}
internal sealed unsafe class Cursor<T>(IEnumerator<T> source) : Cursor
{
    public override bool Next(void* result)
    {
        if (!source.MoveNext()) { source.Dispose(); return false; }
        M<T>.Write(result, source.Current);
        return true;
    }
    public override void Dispose() => source.Dispose();
}

/// <summary>Members the bindings add to .NET types.</summary>
public static class Added
{
    /// <summary>Blocks the current thread until the task ends.</summary>
    public static void Await(Task task) => task.GetAwaiter().GetResult();
    public static T Await<T>(Task<T> task) => task.GetAwaiter().GetResult();
    public static void Await(ValueTask task) => task.AsTask().GetAwaiter().GetResult();
    public static T Await<T>(ValueTask<T> task) => task.AsTask().GetAwaiter().GetResult();

    public static Cursor Enumerate<T>(IEnumerable<T> source) => new Cursor<T>(source.GetEnumerator());
    public static Cursor EnumerateObjects(IEnumerable source) => new Cursor<object?>(source.Cast<object?>().GetEnumerator());
    public static IList<T> FromArray<T>(T[] items) => items;
}

/// <summary>An event handler in place; `Dispose` removes it.</summary>
public sealed class Subscription(Action remove) : IDisposable
{
    private Action? _remove = remove;
    public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke();
}

public static unsafe class Bridge
{
    public static NativeApi Native;
    private static byte* s_empty;

    internal static void Init(NativeApi* native)
    {
        Native = *native;
        s_empty = (byte*)NativeMemory.AllocZeroed(1);
        // Libraries ask for the program's assembly; a hosted runtime has none of its own.
        Assembly.SetEntryAssembly(typeof(Bridge).Assembly);
        AssemblyLoadContext.Default.Resolving += Find;
        Types.Resolve(Native.Root);
    }

    [ThreadStatic] private static bool t_finding;

    /// <summary>The program's libraries live in a load context of their own; a library that .NET itself loads by name looks for them here.</summary>
    private static Assembly? Find(AssemblyLoadContext context, AssemblyName name)
    {
        var bridge = typeof(Bridge).Assembly;
        if (name.Name == bridge.GetName().Name) return bridge;
        // The program's context asks the default one in turn.
        if (t_finding) return null;
        t_finding = true;
        try { return AssemblyLoadContext.GetLoadContext(bridge)?.LoadFromAssemblyName(name); }
        catch (Exception e) when (e is System.IO.IOException or BadImageFormatException) { return null; }
        finally { t_finding = false; }
    }

    // ---- values ----

    public static char Char(uint c) => c <= 0xffff ? (char)c : throw new ArgumentException($"the character U+{c:X} does not fit in a .NET char; pass it as text");
    public static string? Text(Str s) => s.P == null ? null : Encoding.UTF8.GetString(s.P, s.Len);
    public static Str Text(string? s)
    {
        if (s is null) return default;
        if (s.Length == 0) return new Str { P = s_empty };
        int n = Encoding.UTF8.GetByteCount(s);
        var p = (byte*)Native.Alloc(n);
        Encoding.UTF8.GetBytes(s, new Span<byte>(p, n));
        return new Str { P = p, Len = n, Cap = n };
    }

    public static nint New(object? o) => o is null ? 0 : GCHandle.ToIntPtr(GCHandle.Alloc(o));
    public static object? Target(nint reference) => reference == 0 ? null : GCHandle.FromIntPtr(reference).Target;
    public static T Get<T>(nint reference) => reference == 0 ? default! : (T)Target(reference)!;
    public static object Self(nint reference) => Target(reference) ?? throw new NullReferenceException();
    /// <summary>The struct inside its box, so that a method can change it.</summary>
    public static ref T Unbox<T>(nint reference) where T : struct => ref Unsafe.Unbox<T>(Self(reference));

    public static Span<T> Span<T>(void* p) { var a = (Arr*)p; return a->P == 0 ? default : new Span<T>((void*)a->P, checked((int)a->Len)); }
    public static void CopyBack<T>(void* p, T[]? value) { if (value != null) ArrayMarshaller<T>.CopyBack(p, value); }

    public static nint Fail(Exception e)
    {
        while (e is TargetInvocationException { InnerException: { } inner } || e is AggregateException { InnerExceptions: [var only] } && (inner = only) != null) e = inner;
        return New(e);
    }

    /// <summary>Throws the exception a B# closure failed with, keeping its original stack.</summary>
    public static void Throw(nint reference)
    {
        var e = (Exception)Target(reference)!;
        GCHandle.FromIntPtr(reference).Free();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e);
    }

    // ---- fixed entry points, in the order of `api` in runtime/bsdotnet.c ----

    internal static int Fill(nint* a)
    {
        int n = 0;
        a[n++] = (nint)(delegate* unmanaged<void>)&Stop;
        a[n++] = (nint)(delegate* unmanaged<Str*, void>)&Version;
        a[n++] = (nint)(delegate* unmanaged<nint, void>)&Free;
        a[n++] = (nint)(delegate* unmanaged<nint, nint>)&Share;
        a[n++] = (nint)(delegate* unmanaged<nint, Str*, nint>)&ToText;
        a[n++] = (nint)(delegate* unmanaged<nint, int, Str*, void>)&ErrorText;
        a[n++] = (nint)(delegate* unmanaged<nint, nint, int>)&Equal;
        a[n++] = (nint)(delegate* unmanaged<nint, nint, int>)&Same;
        a[n++] = (nint)(delegate* unmanaged<nint, nint, int>)&Is;
        a[n++] = (nint)(delegate* unmanaged<nint, nint, void*, nint>)&To;
        a[n++] = (nint)(delegate* unmanaged<nint, void*, nint*, nint>)&Box;
        a[n++] = (nint)(delegate* unmanaged<nint, void*, byte*, nint>)&Next;
        a[n++] = (nint)(delegate* unmanaged<nint, nint>)&Dispose;
        a[n++] = (nint)(delegate* unmanaged<nint, nint>)&NewCallback;
        a[n++] = (nint)(delegate* unmanaged<nint, void>)&Know;
        a[n++] = (nint)(delegate* unmanaged<nint, int, void>)&TypeId;
        a[n++] = (nint)(delegate* unmanaged<nint, nint, void>)&TypeArg;
        return n;
    }

    [UnmanagedCallersOnly] private static void Stop() => Callback.DropAll();
    [UnmanagedCallersOnly] private static void Version(Str* s) => *s = Text(Environment.Version.ToString());
    [UnmanagedCallersOnly] private static void Free(nint r) => GCHandle.FromIntPtr(r).Free();
    [UnmanagedCallersOnly] private static nint Share(nint r) => New(Target(r));
    [UnmanagedCallersOnly] private static nint ToText(nint r, Str* s) { try { *s = Text(Target(r)?.ToString() ?? ""); return 0; } catch (Exception e) { return Fail(e); } }
    [UnmanagedCallersOnly]
    private static void ErrorText(nint r, int part, Str* s)
    {
        var e = Target(r) as Exception;
        string t;
        try { t = part switch { 0 => e?.Message, 1 => e?.GetType().FullName, _ => e?.ToString() } ?? ""; } catch (Exception x) { t = x.GetType().FullName!; }
        *s = Text(t);
    }
    [UnmanagedCallersOnly] private static int Equal(nint a, nint b) { try { return Equals(Target(a), Target(b)) ? 1 : 0; } catch { return 0; } }
    [UnmanagedCallersOnly] private static int Same(nint a, nint b) => ReferenceEquals(Target(a), Target(b)) ? 1 : 0;
    [UnmanagedCallersOnly] private static int Is(nint r, nint type) { try { return Types.Resolve(type).IsInstanceOfType(Target(r)) ? 1 : 0; } catch (NotSupportedException) { return 0; } }
    [UnmanagedCallersOnly]
    private static nint To(nint r, nint type, void* result)
    {
        try { Marshaller.Of(Types.Resolve(type)).WriteObject(result, Target(r)); return 0; } catch (Exception e) { return Fail(e); }
    }
    [UnmanagedCallersOnly]
    private static nint Box(nint type, void* value, nint* result)
    {
        try { *result = New(Marshaller.Of(Types.Resolve(type)).ReadObject(value)); return 0; } catch (Exception e) { return Fail(e); }
    }
    [UnmanagedCallersOnly] private static nint Next(nint r, void* result, byte* more) { try { *more = ((Cursor)Self(r)).Next(result) ? (byte)1 : (byte)0; return 0; } catch (Exception e) { return Fail(e); } }
    [UnmanagedCallersOnly] private static nint Dispose(nint r) { try { ((IDisposable)Self(r)).Dispose(); return 0; } catch (Exception e) { return Fail(e); } }
    [UnmanagedCallersOnly] private static nint NewCallback(nint f) => New(Callback.From(f));
    [UnmanagedCallersOnly] private static void Know(nint type) => Types.Resolve(type);
    [UnmanagedCallersOnly] private static void TypeId(nint sink, int id) => ((List<nint>)Target(sink)!).Add(id);
    [UnmanagedCallersOnly] private static void TypeArg(nint sink, nint type) => ((List<nint>)Target(sink)!).Add(type);

    /// <summary>The closure behind a reference made by NewCallback, which this call releases.</summary>
    public static Callback TakeCallback(nint reference) { var h = GCHandle.FromIntPtr(reference); var c = (Callback)h.Target!; h.Free(); return c; }
}
