using System;
using System.Collections.Generic;
using System.Linq;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    [CreateAssetMenu("Networking/Network Assets")]
    public class NetworkAssets : Asset
    {
        public bool autoGenerate;
        public EngineObject folder;

        [Tooltip("When no folder is set, search all of Assets/ instead of doing nothing.")]
        public bool searchAllIfNoFolder = true;

        [Tooltip("Will also get assets from these linked NetworkAssets. This is to allow further organization.")]
        public List<NetworkAssets> linkedNetworkAssets = new();

        [SerializeField] private List<string> _enabledTypeNames = new();
        private HashSet<string> _enabledTypeLookup;

        public HashSet<string> enabledTypeNames
        {
            get
            {
                return _enabledTypeLookup ??= new HashSet<string>(_enabledTypeNames);
            }
        }

        public List<EngineObject> assets = new();

        [SerializeField, HideInInspector]
        private List<string> _availableTypeNames = new();
        public IReadOnlyList<string> AvailableTypeNames => _availableTypeNames;

        /// <summary>
        /// GUIDs for each asset in the assets list, used for persistent ID lookup.
        /// Populated during GenerateAssets() in editor.
        /// </summary>
        [SerializeField, HideInInspector] private List<string> _assetGuids = new();

        private readonly Dictionary<int, EngineObject> idToAsset = new();
        private readonly Dictionary<int, int> objectIdToId = new();
        private readonly Dictionary<string, EngineObject> persistentIdToAsset = new();
        private readonly Dictionary<string, int> persistentIdToId = new();
        private readonly Dictionary<int, string> idToPersistentId = new();
        private readonly Dictionary<int, string> objectIdToPersistentId = new();

        private const int AmbiguousMarker = -2;
        private readonly Dictionary<(Type, string), int> typeNameToId = new();
        private HashSet<(Type, string)> _warnedAmbiguous;
        private HashSet<int> _warnedUnresolved;
        private bool _lookupBuilt;

        [SerializeField, HideInInspector] private List<int> _bakedIds = new();
        [SerializeField, HideInInspector] private List<EngineObject> _bakedAssets = new();
        [SerializeField, HideInInspector] private List<string> _bakedPersistentIds = new();

        public EngineObject GetAsset(int index)
        {
            EnsureLookup();
            return idToAsset.GetValueOrDefault(index);
        }

        public EngineObject GetAssetByPersistentId(string persistentId)
        {
            EnsureLookup();
            return !string.IsNullOrEmpty(persistentId) &&
                   persistentIdToAsset.TryGetValue(persistentId, out var obj)
                ? obj
                : null;
        }

        public int GetIndex(EngineObject obj)
        {
            if (obj.IsNotValid()) return -1;

            if (TryGetIndex(obj, out int id))
                return id;

            WarnUnresolvedOnce(obj, GetObjectId(obj));
            return -1;
        }

        /// <summary>
        /// Same lookup as GetIndex but silent — no warning when the asset isn't registered.
        /// Use this to probe registration of assets that are allowed to be unregistered.
        /// </summary>
        public bool TryGetIndex(EngineObject obj, out int id)
        {
            id = -1;
            if (obj.IsNotValid()) return false;

            EnsureLookup();
            int objectId = GetObjectId(obj);
            if (objectIdToId.TryGetValue(objectId, out id))
                return true;

            if (TryResolveDuplicate(obj, out id))
            {
                objectIdToId[objectId] = id;
                return true;
            }

            id = -1;
            return false;
        }

        public bool TryGetPersistentId(EngineObject obj, out string persistentId)
        {
            persistentId = null;
            if (obj.IsNotValid()) return false;

            EnsureLookup();
            int objectId = GetObjectId(obj);
            if (objectIdToPersistentId.TryGetValue(objectId, out persistentId))
                return true;

            if (!TryResolveDuplicate(obj, out int id))
                return false;

            return TryGetPersistentId(id, out persistentId);
        }

        public bool TryGetPersistentId(int id, out string persistentId)
        {
            EnsureLookup();
            return idToPersistentId.TryGetValue(id, out persistentId);
        }

        public bool TryGetAssetByPersistentId(string persistentId, out EngineObject obj)
        {
            EnsureLookup();
            if (!string.IsNullOrEmpty(persistentId) &&
                persistentIdToAsset.TryGetValue(persistentId, out obj))
                return true;

            obj = null;
            return false;
        }

        public bool TryGetIdByPersistentId(string persistentId, out int id)
        {
            EnsureLookup();
            if (!string.IsNullOrEmpty(persistentId) &&
                persistentIdToId.TryGetValue(persistentId, out id))
                return true;

            id = -1;
            return false;
        }

        private bool TryResolveDuplicate(EngineObject obj, out int id)
        {
            if (typeNameToId.TryGetValue((obj.GetType(), obj.Name), out id))
            {
                if (id == AmbiguousMarker)
                {
                    WarnAmbiguousOnce(obj);
                    id = -1;
                    return false;
                }
                return true;
            }
            id = -1;
            return false;
        }

        public bool TryGetCanonical(EngineObject maybeDuplicate, out EngineObject canonical)
        {
            canonical = null;
            int id = GetIndex(maybeDuplicate);
            if (id < 0) return false;
            return idToAsset.TryGetValue(id, out canonical);
        }

        private void WarnAmbiguousOnce(EngineObject obj)
        {
            _warnedAmbiguous ??= new HashSet<(Type, string)>();
            var key = (obj.GetType(), obj.Name);
            if (_warnedAmbiguous.Add(key))
            {
                Debug.LogWarning(
                    $"NetworkAssets: cannot resolve duplicate managed instance of '{obj.Name}' " +
                    $"({obj.GetType().Name}) — multiple registered assets share the same (Type, name). " +
                    $"Returning -1.");
            }
        }

        private void WarnUnresolvedOnce(EngineObject obj, int objectId)
        {
            _warnedUnresolved ??= new HashSet<int>();
            if (_warnedUnresolved.Add(objectId))
            {
                Debug.LogWarning(
                    $"NetworkAssets: could not resolve '{obj.Name}' ({obj.GetType().Name}, " +
                    $"id={objectId}) - not registered and no (Type, name) fallback matched.");
            }
        }


        private void EnsureLookup()
        {
            if (_lookupBuilt)
                return;

            _lookupBuilt = true;
            ClearLookups();

            if (_bakedAssets.Count == 0 &&
                (assets.Count > 0 || linkedNetworkAssets is { Count: > 0 }))
            {
                Refresh();
                return;
            }

            for (int i = 0; i < _bakedAssets.Count; i++)
            {
                var obj = _bakedAssets[i];
                int id = _bakedIds[i];
                string persistentId = i < _bakedPersistentIds.Count ? _bakedPersistentIds[i] : null;
                if (obj.IsNotValid()) continue;

                try
                {
                    idToAsset[id] = obj;
                    _count = Math.Max(_count, id + 1);
                    objectIdToId[GetObjectId(obj)] = id;
                    RegisterTypeNameFallback(obj, id);
                    RegisterPersistentId(obj, id, persistentId);
                }
                catch
                {
                    idToAsset.Remove(id);
                }
            }

            if (IsBakeStale() || _bakedPersistentIds.Count != _bakedAssets.Count)
                Refresh();
        }

        private void ClearLookups()
        {
            _count = 0;
            idToAsset.Clear();
            objectIdToId.Clear();
            persistentIdToAsset.Clear();
            persistentIdToId.Clear();
            idToPersistentId.Clear();
            objectIdToPersistentId.Clear();
            typeNameToId.Clear();
            _warnedAmbiguous?.Clear();
            _warnedUnresolved?.Clear();
        }

        private void RegisterPersistentId(EngineObject obj, int id, string persistentId)
        {
            if (obj.IsNotValid() || string.IsNullOrEmpty(persistentId))
                return;

            if (!persistentIdToAsset.ContainsKey(persistentId))
            {
                persistentIdToAsset.Add(persistentId, obj);
                persistentIdToId.Add(persistentId, id);
            }

            idToPersistentId[id] = persistentId;
            objectIdToPersistentId[GetObjectId(obj)] = persistentId;
        }

        private void RegisterTypeNameFallback(EngineObject obj, int id)
        {
            var key = (obj.GetType(), obj.Name);
            if (typeNameToId.TryGetValue(key, out int existing))
            {
                if (existing != id)
                    typeNameToId[key] = AmbiguousMarker;
            }
            else
            {
                typeNameToId[key] = id;
            }
        }

        private bool IsBakeStale()
        {
            var visited = new HashSet<NetworkAssets>();
            return Check(this);

            bool Check(NetworkAssets na)
            {
                if (na.IsNotValid() || !visited.Add(na)) return false;

                for (int i = 0; i < na.assets.Count; i++)
                {
                    var obj = na.assets[i];
                    if (obj.IsValid() && !objectIdToId.ContainsKey(GetObjectId(obj)))
                        return true;
                }

                if (na.linkedNetworkAssets == null) return false;
                for (int i = 0; i < na.linkedNetworkAssets.Count; i++)
                {
                    if (Check(na.linkedNetworkAssets[i]))
                        return true;
                }

                return false;
            }
        }

        public IReadOnlyList<EngineObject> AllAssets => assets;
        public IReadOnlyDictionary<int, EngineObject> IndexToAsset
        {
            get
            {
                EnsureLookup();
                return idToAsset;
            }
        }

        public IReadOnlyDictionary<string, EngineObject> PersistentIdToAsset
        {
            get
            {
                EnsureLookup();
                return persistentIdToAsset;
            }
        }

        public void Refresh()
        {
            _lookupBuilt = true;
            ClearLookups();
            _bakedIds.Clear();
            _bakedAssets.Clear();
            _bakedPersistentIds.Clear();

            var visited = new HashSet<NetworkAssets>();
            var seenObjectIds = new HashSet<int>();
            var buffer = new List<(EngineObject asset, string guid)>();

            Collect(this);

            for (int i = 0; i < buffer.Count; i++)
            {
                var obj = buffer[i].asset;
                int objectId = GetObjectId(obj);
                if (objectIdToId.ContainsKey(objectId)) continue;

                idToAsset[i] = obj;
                _count = Math.Max(_count, i + 1);
                objectIdToId[objectId] = i;

                RegisterTypeNameFallback(obj, i);
                RegisterPersistentId(obj, i, buffer[i].guid);

                _bakedIds.Add(i);
                _bakedAssets.Add(obj);
                _bakedPersistentIds.Add(buffer[i].guid);
            }

            return;

            void Collect(NetworkAssets na)
            {
                if (na.IsNotValid() || !visited.Add(na)) return;


                for (int i = 0; i < na.assets.Count; i++)
                {
                    var obj = na.assets[i];
                    if (obj.IsNotValid() || !seenObjectIds.Add(GetObjectId(obj))) continue;

                    string guid = (i < na._assetGuids.Count) ? na._assetGuids[i] : null;
                    buffer.Add((obj, guid));
                }

                if (na.linkedNetworkAssets == null) return;
                for (int i = 0; i < na.linkedNetworkAssets.Count; i++)
                {
                    var link = na.linkedNetworkAssets[i];
                    if (link.IsValid()) Collect(link);
                }
            }
        }

        public void AddAsset(EngineObject obj, bool logIfDuplicate = true)
        {
            if (obj.IsNotValid()) return;

            EnsureLookup();
            if (objectIdToId.ContainsKey(GetObjectId(obj)))
            {
                if (logIfDuplicate)
                    Debug.LogWarning($"Asset already exists in NetworkAssets: {obj.Name}");
                return;
            }

            assets.Add(obj);
            Refresh();
        }

        public void CacheAvailableTypes(IEnumerable<Type> types)
        {
            _availableTypeNames = types.Select(t => t.AssemblyQualifiedName).Distinct().ToList();
        }

        public void SetEnabledType(string typeName, bool enable)
        {
            if (enable)
            {
                if (!_enabledTypeNames.Contains(typeName))
                    _enabledTypeNames.Add(typeName);
            }
            else
            {
                _enabledTypeNames.Remove(typeName);
            }

            _enabledTypeLookup = null;
        }


        private int _count;

        /// <summary>
        /// Number of ids this registry hands out; the highest id is count - 1.
        /// </summary>
        public int count
        {
            get
            {
                EnsureLookup();
                return _count;
            }
        }

        public bool TryGetAsset(int id, out EngineObject obj)
        {
            EnsureLookup();
            return idToAsset.TryGetValue(id, out obj);
        }

        public bool TryGetId(EngineObject obj, out int id)
        {
            id = GetIndex(obj);
            return id >= 0;
        }

        private static int GetObjectId(EngineObject obj) => obj.InstanceID;
    }

}
