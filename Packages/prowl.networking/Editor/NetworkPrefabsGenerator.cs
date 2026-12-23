using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor;
using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Networking.Editor
{
    /// <summary>Collects the project's prefabs that hold a NetworkIdentity into a <see cref="NetworkPrefabs"/> list.</summary>
    public static class NetworkPrefabsGenerator
    {
        [InitializeOnLoad]
        static void Install() => NetworkPrefabs.generator = Generate;

        public static void Generate(NetworkPrefabs target)
        {
            var backend = EditorAssetBackend.Instance;
            if (backend == null)
                return;

            string folder = target.folder?.Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(folder) && !target.searchAllIfNoFolder)
                return;

            var existing = target.prefabs.Where(p => p.prefab.IsValid()).ToDictionary(p => p.prefab.AssetID);
            var found = new List<NetworkPrefabs.UserPrefabData>();

            foreach (var entry in backend.FindAssetsOfType<PrefabAsset>().OrderBy(e => e.Path, StringComparer.Ordinal))
            {
                if (!string.IsNullOrEmpty(folder) && !entry.Path.Replace('\\', '/').StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase))
                    continue;

                var prefab = AssetDatabase.Load<PrefabAsset>(entry.Guid);
                if (prefab.IsNotValid() || (target.networkOnly && !HasIdentity(prefab)))
                    continue;

                found.Add(existing.TryGetValue(entry.Guid, out var kept) ? kept : new NetworkPrefabs.UserPrefabData
                {
                    guid = entry.Guid.ToString(),
                    prefab = prefab,
                    pooling = PoolingConfig.Default(target.poolByDefault)
                });
            }

            Undo.RecordObject(target, "Generate Network Prefabs");
            target.prefabs = found;
        }

        static bool HasIdentity(PrefabAsset prefab)
        {
            var template = GameObject.InstantiateDetached(prefab);
            if (template.IsNotValid())
                return false;

            bool has = template.GetComponentsInChildren<NetworkIdentity>(true, true).Any();
            template.Dispose();
            return has;
        }
    }

    [CustomEditor(typeof(NetworkPrefabs))]
    public class NetworkPrefabsEditor : CustomEditor
    {
        public override void OnGUI(Paper paper, string id, object target)
        {
            var prefabs = (NetworkPrefabs)target;

            DrawDefaultInspector(paper, $"{id}_def", target);

            paper.Box($"{id}_sp").Height(6);
            Origami.Button(paper, $"{id}_generate", "Generate From Project", () => prefabs.Generate()).Show();
        }
    }
}
