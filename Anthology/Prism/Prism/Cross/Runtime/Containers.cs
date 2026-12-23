// This file is part of the Prowl Game Engine.
// Translated to C# from SPIRV-Cross (https://github.com/KhronosGroup/SPIRV-Cross), spirv_cross_containers.hpp.
// Copyright 2019-2021 Hans-Kristian Arntzen
// Used under the MIT option of SPIRV-Cross's Apache-2.0 OR MIT license. See THIRD-PARTY-NOTICES.md in the project root.

using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Prowl.Prism.Cross;

public sealed class CompilerError(string message) : Exception(message);

/// <summary>Deep copy contract for converted value-semantic classes.</summary>
public interface ICopyable
{
    object CloneObject();
    void CopyFromObject(object other);
}

/// <summary>A position inside a list or array, standing in for raw element pointers and iterators.</summary>
public readonly struct Ptr<T> : IEquatable<Ptr<T>>
{
    public readonly IList<T>? Data;
    public readonly int Index;

    public Ptr(IList<T>? data, int index)
    {
        Data = data;
        Index = index;
    }

    public bool IsNull => Data == null;

    /// <summary>True while the position is inside its list, matching a not-equal-to-end test.</summary>
    public bool Found => Data != null && Index < Data.Count;

    public T this[int i]
    {
        get => Data![Index + i];
        set => Data![Index + i] = value;
    }

    public T this[uint i]
    {
        get => Data![Index + (int)i];
        set => Data![Index + (int)i] = value;
    }

    public T Value
    {
        get => Data![Index];
        set => Data![Index] = value;
    }

    public static Ptr<T> operator +(Ptr<T> p, int n) => new(p.Data, p.Index + n);
    public static Ptr<T> operator +(Ptr<T> p, uint n) => new(p.Data, p.Index + (int)n);
    public static Ptr<T> operator -(Ptr<T> p, int n) => new(p.Data, p.Index - n);
    public static Ptr<T> operator -(Ptr<T> p, uint n) => new(p.Data, p.Index - (int)n);
    public static int operator -(Ptr<T> a, Ptr<T> b) => a.Index - b.Index;
    public static Ptr<T> operator ++(Ptr<T> p) => new(p.Data, p.Index + 1);
    public static Ptr<T> operator --(Ptr<T> p) => new(p.Data, p.Index - 1);
    public static bool operator ==(Ptr<T> a, Ptr<T> b) => a.Equals(b);
    public static bool operator !=(Ptr<T> a, Ptr<T> b) => !a.Equals(b);
    public static bool operator <(Ptr<T> a, Ptr<T> b) => a.Index < b.Index;
    public static bool operator >(Ptr<T> a, Ptr<T> b) => a.Index > b.Index;
    public static bool operator <=(Ptr<T> a, Ptr<T> b) => a.Index <= b.Index;
    public static bool operator >=(Ptr<T> a, Ptr<T> b) => a.Index >= b.Index;

    public bool Equals(Ptr<T> other) => ReferenceEquals(Data, other.Data) && Index == other.Index;
    public override bool Equals(object? obj) => obj is Ptr<T> p && Equals(p);
    public override int GetHashCode() => HashCode.Combine(Data, Index);

    public T[] ToArray(int count)
    {
        var result = new T[count];
        for (int i = 0; i < count; i++)
            result[i] = Data![Index + i];
        return result;
    }
}

/// <summary>Hash map with the default-inserting indexer of std::unordered_map.</summary>
public class CppMap<TKey, TValue> : Dictionary<TKey, TValue> where TKey : notnull
{
    public CppMap() { }

    public CppMap(IEnumerable<(TKey first, TValue second)> items)
    {
        foreach (var (k, v) in items)
            base[k] = v;
    }

    public new TValue this[TKey key]
    {
        get
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(this, key, out bool exists);
            if (!exists)
                slot = DefaultValue<TValue>.Create();
            return slot!;
        }
        set => base[key] = value;
    }

    public void Add((TKey first, TValue second) item) => TryAdd(item.first, item.second);

    public new IEnumerator<(TKey first, TValue second)> GetEnumerator()
    {
        foreach (var kv in (Dictionary<TKey, TValue>)this)
            yield return (kv.Key, kv.Value);
    }
}

/// <summary>Hash map that enumerates in key order, standing in for std::map.</summary>
public sealed class CppSortedMap<TKey, TValue> : CppMap<TKey, TValue> where TKey : notnull
{
    public new IEnumerator<(TKey first, TValue second)> GetEnumerator()
    {
        var keys = new List<TKey>(Keys);
        keys.Sort(Comparer<TKey>.Default);
        foreach (var k in keys)
            yield return (k, base[k]);
    }
}

/// <summary>Iterator over a map entry, or the end sentinel when not found.</summary>
public struct MapIter<TKey, TValue> where TKey : notnull
{
    public readonly CppMap<TKey, TValue>? Map;
    public readonly bool Found;
    public readonly TKey First;

    public MapIter(CppMap<TKey, TValue>? map, TKey key, bool found)
    {
        Map = map;
        First = key;
        Found = found;
    }

    public TValue Second
    {
        get => Map![First];
        set => Map![First] = value;
    }
}

public struct SetIter<T>
{
    public readonly bool Found;
    public readonly T Value;

    public SetIter(T value, bool found)
    {
        Value = value;
        Found = found;
    }
}

static class DefaultValue<T>
{
    static readonly Func<T>? s_factory = BuildFactory();

    static Func<T>? BuildFactory()
    {
        var t = typeof(T);
        if (t == typeof(string))
            return () => (T)(object)"";
        if (t.IsValueType || t.IsAbstract || t.IsInterface || typeof(Delegate).IsAssignableFrom(t) || t.IsArray)
            return null;
        if (t.GetConstructor(Type.EmptyTypes) == null)
            return null;
        return Activator.CreateInstance<T>;
    }

    public static T Create() => s_factory != null ? s_factory() : default!;
}

static class CopyCache<T>
{
    public static readonly Func<T, T> Copy = Build();

    static Func<T, T> Build()
    {
        var t = typeof(T);
        if (t.IsPrimitive || t.IsEnum || t == typeof(string) || typeof(Delegate).IsAssignableFrom(t))
            return v => v;
        if (typeof(ICopyable).IsAssignableFrom(t) && !t.IsValueType)
            return v => v == null ? v : (T)((ICopyable)v!).CloneObject();
        if (t.IsArray)
        {
            var elem = t.GetElementType()!;
            var m = typeof(CopyCache<T>).GetMethod(nameof(CopyArray), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MakeGenericMethod(elem);
            return (Func<T, T>)Delegate.CreateDelegate(typeof(Func<T, T>), m);
        }
        if (t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition();
            var args = t.GetGenericArguments();
            string? name = def == typeof(List<>) ? nameof(CopyList)
                : def == typeof(CppMap<,>) ? nameof(CopyMap)
                : def == typeof(CppSortedMap<,>) ? nameof(CopySortedMap)
                : def == typeof(HashSet<>) ? nameof(CopySet)
                : def == typeof(SortedSet<>) ? nameof(CopySortedSet)
                : null;
            if (name != null)
            {
                var m = typeof(CopyCache<T>).GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MakeGenericMethod(args);
                return (Func<T, T>)Delegate.CreateDelegate(typeof(Func<T, T>), m);
            }
        }
        return v => v;
    }

    static TE[] CopyArray<TE>(TE[] src)
    {
        if (src == null)
            return src!;
        var dst = new TE[src.Length];
        for (int i = 0; i < src.Length; i++)
            dst[i] = CopyCache<TE>.Copy(src[i]);
        return dst;
    }

    static List<TE> CopyList<TE>(List<TE> src)
    {
        if (src == null)
            return src!;
        var dst = new List<TE>(src.Count);
        foreach (var v in src)
            dst.Add(CopyCache<TE>.Copy(v));
        return dst;
    }

    static CppMap<TK, TV> CopyMap<TK, TV>(CppMap<TK, TV> src) where TK : notnull
    {
        if (src == null)
            return src!;
        var dst = new CppMap<TK, TV>();
        foreach (var (k, v) in src)
            dst[k] = CopyCache<TV>.Copy(v);
        return dst;
    }

    static HashSet<TE> CopySet<TE>(HashSet<TE> src) => src == null ? src! : new HashSet<TE>(src);

    static SortedSet<TE> CopySortedSet<TE>(SortedSet<TE> src) => src == null ? src! : new SortedSet<TE>(src);

    static CppSortedMap<TK, TV> CopySortedMap<TK, TV>(CppSortedMap<TK, TV> src) where TK : notnull
    {
        if (src == null)
            return src!;
        var dst = new CppSortedMap<TK, TV>();
        foreach (var (k, v) in src)
            dst[k] = CopyCache<TV>.Copy(v);
        return dst;
    }
}

/// <summary>Restores a value when disposed, standing in for a scoped saver.</summary>
public sealed class ValueSaver<T>(Func<T> get, Action<T> set) : IDisposable
{
    readonly T _saved = get();

    public void Release() => set(_saved);

    public void Dispose() => Release();
}

public static class ListExtensions
{
    public static void PopBack<T>(this List<T> list) => list.RemoveAt(list.Count - 1);

    public static void Resize<T>(this List<T> list, int size)
    {
        if (size < list.Count)
            list.RemoveRange(size, list.Count - size);
        else
            while (list.Count < size)
                list.Add(DefaultValue<T>.Create());
    }

    public static void Resize<T>(this List<T> list, uint size) => list.Resize((int)size);

    public static void Resize<T>(this List<T> list, int size, T value)
    {
        if (size < list.Count)
            list.RemoveRange(size, list.Count - size);
        else
            while (list.Count < size)
                list.Add(CopyCache<T>.Copy(value));
    }

    public static void EnsureCapacity<T>(this List<T> list, uint size) => list.EnsureCapacity((int)size);
}

/// <summary>Growable text buffer with stream insertion semantics.</summary>
public sealed class StringStream
{
    readonly System.Text.StringBuilder _sb = new();

    public StringStream Append(object? value)
    {
        CrossFunctions.AppendStream(_sb, value);
        return this;
    }

    public string Str() => _sb.ToString();

    public void Reset() => _sb.Clear();

    public override string ToString() => _sb.ToString();
}

/// <summary>Custom float literal formatting hook.</summary>
public abstract class FloatFormatter
{
    public abstract string FormatFloat(float value);
    public abstract string FormatDouble(double value);
}
