using System.Collections.Generic;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;
namespace Prowl.Networking
{
    public abstract class SceneRegistry<T> : Component
    {
        private static readonly Dictionary<SceneSection, List<T>> _entries = new();

        public abstract T Me();

        public static bool TryGetEntries(SceneSection section, out List<T> entries)
        {
            return _entries.TryGetValue(section, out entries);
        }

        private T _cached;

        public override void OnEnable()
        {
            _cached = Me();

            if (_cached == null)
                return;

            var handle = GameObject.Section;
            if (handle == null)
                return;
            if (_entries.TryGetValue(handle, out var entries))
                entries.Add(_cached);
            else _entries.Add(handle, new List<T> { _cached });
        }

        public override void OnDisable()
        {
            if (_cached == null)
                return;

            var handle = GameObject.Section;
            if (handle != null && _entries.TryGetValue(handle, out var entries))
            {
                if (entries.Remove(_cached) && entries.Count == 0)
                    _entries.Remove(handle);
            }

            _cached = default;
        }
    }
}
