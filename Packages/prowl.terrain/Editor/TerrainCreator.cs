// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Inspector;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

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

    [MenuItem("GameObject/3D Object/Terrain Height Stamp", priority: 26, Icon = EditorIcons.Stamp)]
    static void CreateHeightStamp() => CreateStamp("Height Stamp", TerrainStampPreset.Shapes[1]);

    [MenuItem("GameObject/3D Object/Terrain Paint Stamp", priority: 27, Icon = EditorIcons.PaintRoller)]
    static void CreateSplatStamp() => CreateStamp("Paint Stamp", TerrainStampPreset.Splat);

    [MenuItem("GameObject/3D Object/Terrain Hole Stamp", priority: 28, Icon = EditorIcons.CircleXmark)]
    static void CreateHoleStamp() => CreateStamp("Hole Stamp", TerrainStampPreset.Hole);

    [MenuItem("GameObject/3D Object/Terrain Detail Stamp", priority: 29, Icon = EditorIcons.Seedling)]
    static void CreateDetailStamp() => CreateStamp("Detail Stamp", TerrainStampPreset.Detail);

    [MenuItem("GameObject/3D Object/Terrain Path Stamp", priority: 30, Icon = EditorIcons.Road)]
    static void CreateSplineStamp() => CreateStamp("Path Stamp", TerrainStampPreset.Road);

    [MenuItem("GameObject/3D Object/Terrain Mesh Stamp", priority: 31, Icon = EditorIcons.Cube)]
    static void CreateMeshStamp() => CreateStamp("Mesh Stamp", TerrainStampPreset.Mesh);

    // Beneath the terrain the menu was opened on, where the scene view looks at it, or beneath whatever it was opened on
    // without one
    private static void CreateStamp(string name, TerrainStampPreset preset)
    {
        GameObject? context = MenuContext.ActiveGameObject;
        TerrainComponent? terrain = TerrainStampCommands.FindTerrain(context);
        GameObject go = HierarchyPanel.CreateGameObject(name, terrain.IsValid() ? terrain.GameObject : context);
        go.Transform.Position = terrain.IsValid() ? TerrainStampCommands.SpawnPointOf(terrain) : Float3.Zero;
        preset.Create(go, terrain);
    }
}
