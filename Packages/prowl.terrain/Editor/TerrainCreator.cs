// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.Terrain;

namespace Prowl.Editor;

public static class TerrainCreator
{
    [MenuItem("GameObject/3D Object/Terrain", priority: 25, Icon = EditorIcons.Mountain, Separator = true)]
    static void CreateTerrain()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Terrain", MenuContext.ActiveGameObject);
        TerrainComponent terrain = go.AddComponent<TerrainComponent>();
        go.AddComponent<TerrainCollider>();

        var terrainData = new TerrainData();
        terrain.Data = terrainData;

        EditorAssetBackend? db = EditorAssetBackend.Instance;
        if (db != null)
        {
            string name = AssetCreateMenu.FindUniqueName(Project.Current.AssetsPath, "New Terrain Data", ".terraindata");
            db.CreateAsset(terrainData, name);
        }
    }
}
