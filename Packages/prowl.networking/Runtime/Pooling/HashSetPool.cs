using System;
using System.Collections.Generic;

using Prowl.Runtime;
namespace Prowl.Networking.Pooling
{
    public class HashSetPool<T> : GenericPool<HashSet<T>>
    {
        private static HashSetPool<T> _instance;

        static HashSetPool() => _instance = new HashSetPool<T>();

        static HashSet<T> Factory() => new HashSet<T>();

        static void Reset(HashSet<T> list) => list.Clear();

        public HashSetPool() : base(Factory, Reset)
        {
        }

        public static int GetCount() => _instance.count;

        public static HashSet<T> Instantiate()
        {
            return _instance.Allocate();
        }

        public static void Destroy(HashSet<T> list) => _instance.Delete(list);
    }
}
