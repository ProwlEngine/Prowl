// This file is part of the Prowl Game Engine.
// Translated to C# from SPIRV-Cross (https://github.com/KhronosGroup/SPIRV-Cross), spirv_common.hpp.
// Copyright 2015-2021 Arm Limited
// Used under the MIT option of SPIRV-Cross's Apache-2.0 OR MIT license. See THIRD-PARTY-NOTICES.md in the project root.

using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Prowl.Prism.Cross;

internal static partial class CrossFunctions
{
    // ---------------------------------------------------------------- text

    internal static void AppendStream(StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null:
                return;
            case string s:
                sb.Append(s);
                return;
            case char c:
                sb.Append(c);
                return;
            case bool b:
                sb.Append(b ? '1' : '0');
                return;
            case byte u8:
                sb.Append((char)u8);
                return;
            case sbyte s8:
                sb.Append((char)(byte)s8);
                return;
            case float f:
                sb.Append(FormatG(f, 6));
                return;
            case double d:
                sb.Append(FormatG(d, 6));
                return;
            case Enum e:
                sb.Append(Convert.ToInt64(e, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                return;
            case IFormattable fmt:
                sb.Append(fmt.ToString(null, CultureInfo.InvariantCulture));
                return;
            default:
                sb.Append(value);
                return;
        }
    }

    internal static string Join(params object?[] parts)
    {
        var sb = new StringBuilder();
        foreach (var p in parts)
            AppendStream(sb, p);
        return sb.ToString();
    }

    internal static string StrAppend(params object?[] parts) => Join(parts);

    internal static string Merge(List<string> list, string between = ", ") => string.Join(between, list);

    internal static string ConvertToString<T>(T value) where T : IFormattable => value.ToString(null, CultureInfo.InvariantCulture);

    internal static string ConvertToString(int value) => value == int.MinValue ? "int(0x80000000)" : value.ToString(CultureInfo.InvariantCulture);

    internal static string ConvertToString(long value, string int64Type, bool longLongLiteralSuffix)
    {
        if (value == long.MinValue)
            return Join(int64Type, "(0x8000000000000000u", longLongLiteralSuffix ? "ll" : "l", ")");
        return value.ToString(CultureInfo.InvariantCulture) + (longLongLiteralSuffix ? "ll" : "l");
    }

    internal static string ConvertToString(float t, char localeRadixPoint) => EnsureFloatLiteral(FormatG(t, 32));

    internal static string ConvertToString(double t, char localeRadixPoint) => EnsureFloatLiteral(FormatG(t, 32));

    static string EnsureFloatLiteral(string s) => s.Contains('.') || s.Contains('e') ? s : s + ".0";


    /// <summary>printf %.{precision}g over the exact binary value, rounding half to even.</summary>
    internal static string FormatG(double v, int precision)
    {
        if (double.IsNaN(v))
            return BitConverter.DoubleToInt64Bits(v) < 0 ? "-nan" : "nan";
        if (double.IsInfinity(v))
            return v < 0 ? "-inf" : "inf";
        if (precision == 0)
            precision = 1;
        bool negative = BitConverter.DoubleToInt64Bits(v) < 0;
        string sign = negative ? "-" : "";
        if (v == 0)
            return sign + "0";

        long bits = BitConverter.DoubleToInt64Bits(Math.Abs(v));
        int exp = (int)((bits >> 52) & 0x7ff);
        long mant = bits & 0xfffffffffffffL;
        if (exp == 0)
            exp = 1;
        else
            mant |= 1L << 52;
        exp -= 1075;
        BigInteger num = mant;
        BigInteger den = BigInteger.One;
        if (exp > 0)
            num <<= exp;
        else
            den <<= -exp;

        int k = (int)Math.Floor(Math.Log10(Math.Abs(v)));
        while (num * BigInteger.Pow(10, Math.Max(0, -k)) < den * BigInteger.Pow(10, Math.Max(0, k)))
            k--;
        while (num * BigInteger.Pow(10, Math.Max(0, -(k + 1))) >= den * BigInteger.Pow(10, Math.Max(0, k + 1)))
            k++;

        int shift = precision - 1 - k;
        BigInteger n = num, dd = den;
        if (shift >= 0)
            n *= BigInteger.Pow(10, shift);
        else
            dd *= BigInteger.Pow(10, -shift);
        BigInteger q = BigInteger.DivRem(n, dd, out BigInteger r);
        int cmp = (r * 2).CompareTo(dd);
        if (cmp > 0 || (cmp == 0 && !q.IsEven))
            q += 1;
        if (q >= BigInteger.Pow(10, precision))
        {
            q /= 10;
            k++;
        }
        string digits = q.ToString(CultureInfo.InvariantCulture);

        string body;
        if (k < precision && k >= -4)
        {
            if (k >= 0)
            {
                string ip = digits.Substring(0, k + 1);
                string fp = digits.Substring(k + 1);
                body = fp.Length > 0 ? ip + "." + fp : ip;
            }
            else
                body = "0." + new string('0', -k - 1) + digits;
            if (body.Contains('.'))
                body = body.TrimEnd('0').TrimEnd('.');
        }
        else
        {
            string mantissa = digits.Length > 1 ? digits[0] + "." + digits.Substring(1) : digits;
            if (mantissa.Contains('.'))
                mantissa = mantissa.TrimEnd('0').TrimEnd('.');
            body = mantissa + "e" + (k < 0 ? "-" : "+") + Math.Abs(k).ToString("00", CultureInfo.InvariantCulture);
        }
        return sign + body;
    }

    internal static string Substr(string s, int pos, int count = -1)
    {
        if (pos > s.Length)
            throw new ArgumentOutOfRangeException(nameof(pos));
        if (count < 0 || pos + count > s.Length)
            count = s.Length - pos;
        return s.Substring(pos, count);
    }

    internal static string Substr(string s, uint pos, uint count) => Substr(s, (int)pos, (int)count);

    internal static int Find(string s, string what, int pos = 0) => pos > s.Length ? -1 : s.IndexOf(what, pos, StringComparison.Ordinal);
    internal static int Find(string s, char what, int pos = 0) => pos > s.Length ? -1 : s.IndexOf(what, pos);
    internal static int RFind(string s, string what) => s.LastIndexOf(what, StringComparison.Ordinal);
    internal static int RFind(string s, char what) => s.LastIndexOf(what);
    internal static int FindFirstOf(string s, string chars, int pos = 0) => pos >= s.Length ? -1 : s.IndexOfAny(chars.ToCharArray(), pos);
    internal static int FindFirstOf(string s, char c, int pos = 0) => Find(s, c, pos);
    internal static int FindLastOf(string s, string chars) => s.LastIndexOfAny(chars.ToCharArray());
    internal static int FindLastOf(string s, char c) => s.LastIndexOf(c);

    internal static int FindFirstNotOf(string s, string chars, int pos = 0)
    {
        for (int i = pos; i < s.Length; i++)
            if (chars.IndexOf(s[i]) < 0)
                return i;
        return -1;
    }

    internal static string StrInsert(string s, int pos, string what) => s.Insert(pos, what);
    internal static string StrInsert(string s, int pos, int count, char c) => s.Insert(pos, new string(c, count));
    internal static string StrErase(string s, int pos = 0, int count = -1) => count < 0 || pos + count > s.Length ? s.Substring(0, pos) : s.Remove(pos, count);
    internal static string StrResize(string s, int size) => size <= s.Length ? s.Substring(0, size) : s + new string('\0', size - s.Length);
    internal static string StrReplace(string s, int pos, int count, string what) => s.Remove(pos, Math.Min(count, s.Length - pos)).Insert(pos, what);

    // ---------------------------------------------------------------- copy semantics

    internal static T Copy<T>(T value) => CopyCache<T>.Copy(value);

    internal static void CopyInto<T>(T target, T source) where T : class
    {
        switch (target)
        {
            case ICopyable c:
                c.CopyFromObject(source);
                return;
            case System.Collections.IList list when source is System.Collections.IList src:
            {
                if (ReferenceEquals(list, src))
                    return;
                var copy = Copy(source);
                list.Clear();
                foreach (var v in (System.Collections.IList)copy)
                    list.Add(v);
                return;
            }
            case System.Collections.IDictionary map when source is System.Collections.IDictionary src:
            {
                if (ReferenceEquals(map, src))
                    return;
                var copy = (System.Collections.IDictionary)Copy(source);
                map.Clear();
                foreach (System.Collections.DictionaryEntry e in copy)
                    map[e.Key] = e.Value;
                return;
            }
        }
        CopyIntoSet(target, source);
    }

    static void CopyIntoSet<T>(T target, T source)
    {
        var t = typeof(T);
        if (t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(HashSet<>) || t.GetGenericTypeDefinition() == typeof(SortedSet<>)))
        {
            if (ReferenceEquals(target, source))
                return;
            t.GetMethod(nameof(ISet<>.Clear))!.Invoke(target, null);
            t.GetMethod(nameof(ISet<>.UnionWith))!.Invoke(target, [source]);
            return;
        }
        throw new InvalidOperationException($"CopyInto does not support {t}");
    }

    // ---------------------------------------------------------------- pointers and iterators

    internal static Ptr<T> PtrOf<T>(T value) => new(new[] { value }, 0);

    internal static T[][] NewArray2<T>(int outer, int inner)
    {
        var result = new T[outer][];
        for (int i = 0; i < outer; i++)
            result[i] = NewArray<T>(inner);
        return result;
    }

    internal static List<T> NewList<T>(int count)
    {
        var result = new List<T>(count);
        for (int i = 0; i < count; i++)
            result.Add(DefaultValue<T>.Create());
        return result;
    }

    internal static List<T> NewList<T>(int count, T value)
    {
        var result = new List<T>(count);
        for (int i = 0; i < count; i++)
            result.Add(CopyCache<T>.Copy(value));
        return result;
    }

    internal static T[] NewArray<T>(int count)
    {
        var result = new T[count];
        for (int i = 0; i < count; i++)
            result[i] = DefaultValue<T>.Create();
        return result;
    }
    internal static Ptr<T> Begin<T>(List<T> list) => new(list, 0);
    internal static Ptr<T> End<T>(List<T> list) => new(list, list.Count);
    internal static Ptr<T> Begin<T>(T[] array) => new(array, 0);
    internal static Ptr<T> End<T>(T[] array) => new(array, array.Length);
    internal static Ptr<T> Data<T>(List<T> list) => new(list, 0);
    internal static Ptr<T> PtrAt<T>(List<T> list, int index) => new(list, index);
    internal static Ptr<T> PtrAt<T>(List<T> list, uint index) => new(list, (int)index);
    internal static Ptr<T> PtrAt<T>(T[] array, int index) => new(array, index);
    internal static Ptr<T> PtrAt<T>(T[] array, uint index) => new(array, (int)index);

    internal static MapIter<TK, TV> End<TK, TV>(CppMap<TK, TV> map) where TK : notnull => new(map, default!, false);
    internal static SetIter<T> End<T>(ISet<T> set) => new(default!, false);

    internal static MapIter<TK, TV> FindKey<TK, TV>(CppMap<TK, TV> map, TK key) where TK : notnull => new(map, key, map.ContainsKey(key));
    internal static SetIter<T> FindKey<T>(ISet<T> set, T key) => new(key, set.Contains(key));

    internal static T Deref<T>(Ptr<T> p) => p.Value;
    internal static MapIter<TK, TV> Deref<TK, TV>(MapIter<TK, TV> it) where TK : notnull => it;
    internal static T Deref<T>(SetIter<T> it) => it.Value;

    internal static ref T RefAt<T>(List<T> list, int index) => ref CollectionsMarshal.AsSpan(list)[index];
    internal static ref T RefAt<T>(List<T> list, uint index) => ref CollectionsMarshal.AsSpan(list)[(int)index];

    internal static ref TV RefAt<TK, TV>(CppMap<TK, TV> map, TK key) where TK : notnull
    {
        ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(map, key, out bool exists);
        if (!exists)
            slot = DefaultValue<TV>.Create();
        return ref slot!;
    }

    internal static Ptr<T> Find<T>(Ptr<T> first, Ptr<T> last, T value)
    {
        var cmp = EqualityComparer<T>.Default;
        for (var p = first; p != last; p++)
            if (cmp.Equals(p.Value, value))
                return p;
        return last;
    }

    internal static Ptr<T> FindIf<T>(Ptr<T> first, Ptr<T> last, Func<T, bool> pred)
    {
        for (var p = first; p != last; p++)
            if (pred(p.Value))
                return p;
        return last;
    }

    internal static bool AnyOf<T>(Ptr<T> first, Ptr<T> last, Func<T, bool> pred) => FindIf(first, last, pred) != last;
    internal static bool AllOf<T>(Ptr<T> first, Ptr<T> last, Func<T, bool> pred) => FindIf(first, last, v => !pred(v)) == last;
    internal static bool NoneOf<T>(Ptr<T> first, Ptr<T> last, Func<T, bool> pred) => FindIf(first, last, pred) == last;

    internal static int Count<T>(Ptr<T> first, Ptr<T> last, T value)
    {
        int n = 0;
        var cmp = EqualityComparer<T>.Default;
        for (var p = first; p != last; p++)
            if (cmp.Equals(p.Value, value))
                n++;
        return n;
    }

    internal static Ptr<T> RemoveIf<T>(Ptr<T> first, Ptr<T> last, Func<T, bool> pred)
    {
        var write = first;
        for (var p = first; p != last; p++)
        {
            if (!pred(p.Value))
            {
                write.Data![write.Index] = p.Value;
                write++;
            }
        }
        return write;
    }

    internal static Ptr<T> Remove<T>(Ptr<T> first, Ptr<T> last, T value)
    {
        var cmp = EqualityComparer<T>.Default;
        return RemoveIf(first, last, v => cmp.Equals(v, value));
    }

    internal static Ptr<T> Unique<T>(Ptr<T> first, Ptr<T> last)
    {
        if (first == last)
            return last;
        var cmp = EqualityComparer<T>.Default;
        var write = first;
        for (var p = first + 1; p != last; p++)
        {
            if (!cmp.Equals(write.Value, p.Value))
            {
                write++;
                write.Data![write.Index] = p.Value;
            }
        }
        return write + 1;
    }

    internal static void Reverse<T>(Ptr<T> first, Ptr<T> last)
    {
        int i = first.Index, j = last.Index - 1;
        while (i < j)
        {
            (first.Data![i], first.Data[j]) = (first.Data[j], first.Data[i]);
            i++;
            j--;
        }
    }

    internal static void Sort<T>(Ptr<T> first, Ptr<T> last) => Sort(first, last, (a, b) => Comparer<T>.Default.Compare(a, b) < 0);

    internal static void Sort<T>(Ptr<T> first, Ptr<T> last, Func<T, T, bool> less)
    {
        int count = last.Index - first.Index;
        var items = first.ToArray(count);
        Array.Sort(items, (a, b) => less(a, b) ? -1 : less(b, a) ? 1 : 0);
        for (int i = 0; i < count; i++)
            first.Data![first.Index + i] = items[i];
    }

    internal static void StableSort<T>(Ptr<T> first, Ptr<T> last, Func<T, T, bool> less)
    {
        int count = last.Index - first.Index;
        var items = first.ToArray(count);
        var sorted = items.Select((v, i) => (v, i)).OrderBy(x => x, Comparer<(T v, int i)>.Create((a, b) => less(a.v, b.v) ? -1 : less(b.v, a.v) ? 1 : a.i.CompareTo(b.i))).ToArray();
        for (int i = 0; i < count; i++)
            first.Data![first.Index + i] = sorted[i].v;
    }

    internal static Ptr<T> Erase<T>(List<T> list, Ptr<T> pos)
    {
        list.RemoveAt(pos.Index);
        return new Ptr<T>(list, pos.Index);
    }

    internal static Ptr<T> Erase<T>(List<T> list, Ptr<T> first, Ptr<T> last)
    {
        list.RemoveRange(first.Index, last.Index - first.Index);
        return new Ptr<T>(list, first.Index);
    }

    internal static Ptr<T> Insert<T>(List<T> list, Ptr<T> pos, T value)
    {
        list.Insert(pos.Index, value);
        return new Ptr<T>(list, pos.Index);
    }

    internal static Ptr<T> Insert<T>(List<T> list, Ptr<T> pos, Ptr<T> first, Ptr<T> last)
    {
        list.InsertRange(pos.Index, first.ToArray(last.Index - first.Index));
        return new Ptr<T>(list, pos.Index);
    }

    internal static Ptr<T> Insert<T>(List<T> list, Ptr<T> pos, int count, T value)
    {
        for (int i = 0; i < count; i++)
            list.Insert(pos.Index, value);
        return new Ptr<T>(list, pos.Index);
    }

    internal static (SetIter<T> first, bool second) Insert<T>(ISet<T> set, T value) => (new SetIter<T>(value, true), set.Add(value));

    internal static void Insert<T>(ISet<T> set, Ptr<T> first, Ptr<T> last)
    {
        for (var p = first; p != last; p++)
            set.Add(p.Value);
    }

    internal static (MapIter<TK, TV> first, bool second) Insert<TK, TV>(CppMap<TK, TV> map, (TK first, TV second) item) where TK : notnull
    {
        bool added = map.TryAdd(item.first, item.second);
        return (new MapIter<TK, TV>(map, item.first, true), added);
    }

    internal static (MapIter<TK, TV> first, bool second) Emplace<TK, TV>(CppMap<TK, TV> map, TK key, TV value) where TK : notnull => Insert(map, (key, value));

    internal static void SwapContents<T>(List<T> a, List<T> b)
    {
        var tmp = new List<T>(a);
        a.Clear();
        a.AddRange(b);
        b.Clear();
        b.AddRange(tmp);
    }

    // ---------------------------------------------------------------- numeric helpers

    internal static T Max<T>(T a, T b) where T : IComparable<T> => a.CompareTo(b) < 0 ? b : a;
    internal static T Min<T>(T a, T b) where T : IComparable<T> => b.CompareTo(a) < 0 ? b : a;

    internal static uint FloatBitsToUint(float f) => BitConverter.SingleToUInt32Bits(f);
}

internal static partial class CrossFunctions
{
    internal static char FirstChar(string? s) => string.IsNullOrEmpty(s) ? '\0' : s[0];

    internal static int StrCompare(string s, string other) => string.CompareOrdinal(s, other);

    internal static int StrCompare(string s, int pos, int count, string other)
    {
        count = Math.Min(count, s.Length - pos);
        return string.CompareOrdinal(s.Substring(pos, count), other);
    }

    internal static int Strcmp(string a, string b) => string.CompareOrdinal(a, b);

    internal static int StdHash<T>(T value) => EqualityComparer<T>.Default.GetHashCode(value!);

    internal static bool Isnan(float v) => float.IsNaN(v);
    internal static bool Isnan(double v) => double.IsNaN(v);
    internal static bool Isinf(float v) => float.IsInfinity(v);
    internal static bool Isinf(double v) => double.IsInfinity(v);
    internal static int Isdigit(int c) => c >= '0' && c <= '9' ? 1 : 0;
    internal static int Isalpha(int c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ? 1 : 0;
    internal static int Isalnum(int c) => Isalpha(c) | Isdigit(c);

    internal static int StrCompare(string s, int pos, int count, string other, int otherCount)
    {
        count = Math.Min(count, s.Length - pos);
        otherCount = Math.Min(otherCount, other.Length);
        return string.CompareOrdinal(s.Substring(pos, count), other.Substring(0, otherCount));
    }

    internal static int FindLastOf(string s, char c, int pos) => pos < 0 ? -1 : s.LastIndexOf(c, Math.Min(pos, s.Length - 1));

    internal static string CppToString(int v) => v.ToString(CultureInfo.InvariantCulture);
    internal static string CppToString(uint v) => v.ToString(CultureInfo.InvariantCulture);
    internal static string CppToString(long v) => v.ToString(CultureInfo.InvariantCulture);
    internal static string CppToString(ulong v) => v.ToString(CultureInfo.InvariantCulture);
    internal static string CppToString(float v) => v.ToString("F6", CultureInfo.InvariantCulture);
    internal static string CppToString(double v) => v.ToString("F6", CultureInfo.InvariantCulture);

    internal static List<T> ListFromRange<T>(Ptr<T> first, Ptr<T> last) => new(first.ToArray(last.Index - first.Index));

    internal static void Transform<T>(Ptr<T> first, Ptr<T> last, Ptr<T> dest, Func<T, T> op)
    {
        for (int i = 0; i < last.Index - first.Index; i++)
            dest[i] = op(first[i]);
    }
}

public partial class SPIRConstant
{
    public static float F16ToF32(ushort u16Value) => (float)BitConverter.UInt16BitsToHalf(u16Value);

    public static float Fe4m3ToF32(byte v)
    {
        if ((v & 0x7f) == 0x7f)
            return BitConverter.UInt32BitsToSingle((v & 0x80) != 0 ? 0xffffffffu : 0x7fffffffu);
        return F16ToF32((ushort)(((ushort)(sbyte)v << 7) & (0xffff ^ 0x4000))) * 256.0f;
    }
}

internal static partial class CrossFunctions
{
    internal static MapIter<TK, TV> Begin<TK, TV>(CppMap<TK, TV> map) where TK : notnull => new(map, default!, false);

    internal static MapIter<TK, TV> FindIf<TK, TV>(MapIter<TK, TV> first, MapIter<TK, TV> last, Func<(TK first, TV second), bool> pred) where TK : notnull
    {
        var map = first.Map!;
        foreach (var entry in map)
            if (pred(entry))
                return new MapIter<TK, TV>(map, entry.first, true);
        return last;
    }

    /// <summary>printf subset used by the converted code: d, i, u, x, X, s, c, ll and l length, zero pad and width.</summary>
    internal static string CFormat(string format, params object?[] args)
    {
        var sb = new StringBuilder();
        int ai = 0;
        for (int i = 0; i < format.Length; i++)
        {
            char ch = format[i];
            if (ch != '%')
            {
                sb.Append(ch);
                continue;
            }
            i++;
            if (format[i] == '%')
            {
                sb.Append('%');
                continue;
            }
            bool zero = false;
            if (format[i] == '0')
            {
                zero = true;
                i++;
            }
            int width = 0;
            while (char.IsDigit(format[i]))
                width = width * 10 + (format[i++] - '0');
            while (format[i] == 'l' || format[i] == 'h' || format[i] == 'z')
                i++;
            object? arg = args[ai++];
            string text = format[i] switch
            {
                'x' => Convert.ToUInt64(arg is Enum ? Convert.ToInt64(arg, CultureInfo.InvariantCulture) : arg, CultureInfo.InvariantCulture).ToString("x", CultureInfo.InvariantCulture),
                'X' => Convert.ToUInt64(arg is Enum ? Convert.ToInt64(arg, CultureInfo.InvariantCulture) : arg, CultureInfo.InvariantCulture).ToString("X", CultureInfo.InvariantCulture),
                'u' => Convert.ToUInt64(arg, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                'd' or 'i' => Convert.ToInt64(arg, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                'c' => ((char)Convert.ToInt32(arg, CultureInfo.InvariantCulture)).ToString(),
                's' => arg as string ?? "",
                _ => throw new NotSupportedException($"printf conversion %{format[i]}"),
            };
            if (text.Length < width)
                text = new string(zero ? '0' : ' ', width - text.Length) + text;
            sb.Append(text);
        }
        return sb.ToString();
    }
}

internal static partial class CrossFunctions
{
    internal static Ptr<T> RefPtr<T>(Func<T> get, Action<T> set) => new(new AccessorRef<T>(get, set), 0);

    internal static void Insert<T, TU>(ISet<T> set, Ptr<TU> first, Ptr<TU> last)
    {
        for (var p = first; p != last; p++)
            set.Add((T)Convert.ChangeType(p.Value, typeof(T), CultureInfo.InvariantCulture)!);
    }
}

/// <summary>IList view of one storage location reached through accessors.</summary>
sealed class AccessorRef<T>(Func<T> get, Action<T> set) : IList<T>
{
    public T this[int index]
    {
        get => get();
        set => set(value);
    }

    public int Count => 1;
    public bool IsReadOnly => false;
    public int IndexOf(T item) => EqualityComparer<T>.Default.Equals(get(), item) ? 0 : -1;
    public bool Contains(T item) => IndexOf(item) == 0;
    public void CopyTo(T[] array, int arrayIndex) => array[arrayIndex] = get();
    public IEnumerator<T> GetEnumerator() { yield return get(); }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    public void Add(T item) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, T item) => throw new NotSupportedException();
    public bool Remove(T item) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
}

/// <summary>Lexicographic tuple of comparable values, standing in for std::tie comparisons.</summary>
public readonly struct Tie<TA, TB>(TA a, TB b) : IComparable<Tie<TA, TB>>
{
    readonly TA _a = a;
    readonly TB _b = b;

    public int CompareTo(Tie<TA, TB> other)
    {
        int c = Comparer<TA>.Default.Compare(_a, other._a);
        return c != 0 ? c : Comparer<TB>.Default.Compare(_b, other._b);
    }

    public static bool operator <(Tie<TA, TB> l, Tie<TA, TB> r) => l.CompareTo(r) < 0;
    public static bool operator >(Tie<TA, TB> l, Tie<TA, TB> r) => l.CompareTo(r) > 0;
}

internal static partial class CrossFunctions
{
    internal static Tie<TA, TB> Tie<TA, TB>(TA a, TB b) => new(a, b);

    internal static string StrSet(string s, int index, char c)
    {
        var chars = s.ToCharArray();
        chars[index] = c;
        return new string(chars);
    }

    internal static string StrSet(string s, uint index, char c) => StrSet(s, (int)index, c);

    internal static Ptr<char> Begin(string s) => new(s.ToCharArray(), 0);
    internal static Ptr<char> End(string s) => new(s.ToCharArray(), s.Length);
    internal static string StrErase(string s, Ptr<char> first, Ptr<char> last) => s.Remove(first.Index, last.Index - first.Index);

    internal static void Iota<T, TV>(Ptr<T> first, Ptr<T> last, TV start) where T : INumber<T> where TV : INumber<TV>
    {
        T value = T.CreateChecked(start);
        for (var p = first; p != last; p++)
        {
            p.Data![p.Index] = value;
            value++;
        }
    }

    internal static void InsertRange<T, TU>(ISet<T> set, IEnumerable<TU> items)
    {
        foreach (var item in items)
            set.Add(item is T same ? same : (T)Convert.ChangeType(item, typeof(T), CultureInfo.InvariantCulture)!);
    }
}
