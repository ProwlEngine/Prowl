using System;
using System.Collections.Generic;

using Prowl.Runtime;
namespace Prowl.Networking.Pooling
{
    public class DictionaryPool<TKey, TValue> : GenericPool<Dictionary<TKey, TValue>>
    {
        private static DictionaryPool<TKey, TValue> _instance;

        static DictionaryPool() => _instance = new DictionaryPool<TKey, TValue>();

        static Dictionary<TKey, TValue> Factory() => new ();

        static void Reset(Dictionary<TKey, TValue> dic) => dic.Clear();

        private DictionaryPool() : base(Factory, Reset) { }

        public static Dictionary<TKey, TValue> Instantiate()
        {
            var allocated = _instance.Allocate();
            return allocated;
        }

        public static void Destroy(Dictionary<TKey, TValue> list)
        {
            _instance ??= new DictionaryPool<TKey, TValue>();
            _instance.Delete(list);
        }
    }
}
