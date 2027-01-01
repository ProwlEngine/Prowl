using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Prowl.Networking.Modules;
using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    [UsedByIL]
    public static class NetworkEquality
    {
        [UsedByIL]
        public static void Override<D>() where D : INetworkEquatable<D>
        {
            NetworkEquality<D>.OverrideDefault(new NetworkEqualityComparer<D>());
        }

        private sealed class NetworkEqualityComparer<D> : IEqualityComparer<D> where D : INetworkEquatable<D>
        {
            public bool Equals(D x, D y)
            {
                if (!typeof(D).IsValueType)
                {
                    if (x is null) return y is null;
                    if (y is null) return false;
                }
                return x!.NetworkEquals(y);
            }

            public int GetHashCode(D obj) => EqualityComparer<D>.Default.GetHashCode(obj);
        }
    }

    public static class NetworkEquality<T>
    {
        public static IEqualityComparer<T> Default;

        static NetworkEquality()
        {
            Default = EqualityComparer<T>.Default;
        }

        public static void OverrideDefault(IEqualityComparer<T> comparer)
        {
            Default = comparer;
        }

        /// <summary>Bitwise comparison of <paramref name="count"/> consecutive elements, for T without references.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool MemEquals(ref T a, ref T b, int count = 1)
        {
            int length = count * Unsafe.SizeOf<T>();
            return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T, byte>(ref a), length)
                .SequenceEqual(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T, byte>(ref b), length));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining), UsedByIL]
        public static bool Equals(T a, T b)
        {
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                return MemEquals(ref a, ref b);
            return Default.Equals(a, b);
        }
    }
}
