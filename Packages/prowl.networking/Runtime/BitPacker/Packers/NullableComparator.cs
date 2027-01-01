using Prowl.Runtime;
﻿using System.Collections.Generic;

namespace Prowl.Networking.Packing
{
    internal readonly struct NullableComparator<T> : IEqualityComparer<T?> where T : struct
    {
        public bool Equals(T? x, T? y)
        {
            if (x.HasValue != y.HasValue)
                return false;

            if (!x.HasValue)
                return true;

            return NetworkEquality<T>.Equals(x.Value, y.Value);
        }

        public int GetHashCode(T? obj)
        {
            return obj.GetHashCode();
        }
    }
}
