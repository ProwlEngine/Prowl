// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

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
    // The share of its height a new terrain's ground starts at, which leaves room to dig craters and rivers below it
    private const float StartingHeight = 0.25f;

    [MenuItem("GameObject/3D Object/Terrain", priority: 25, Icon = EditorIcons.Mountain, Separator = true)]
    static void CreateTerrain() => CreateTerrain(MenuContext.ActiveGameObject);

    /// <summary>Makes a terrain of level ground at world height 0, saved as a new asset where a project is open.</summary>
    internal static TerrainComponent CreateTerrain(GameObject? parent)
    {
        GameObject go = HierarchyPanel.CreateGameObject("Terrain", parent);
        TerrainComponent terrain = go.AddComponent<TerrainComponent>();
        go.AddComponent<TerrainCollider>();

        var terrainData = new TerrainData();
        float[] level = new float[terrainData.HeightmapResolution * terrainData.HeightmapResolution];
        Array.Fill(level, StartingHeight);
        terrainData.SetHeights(level);
        terrain.Data = terrainData;
        go.Transform.Position = go.Transform.Position with { Y = -terrainData.GetHeight(0, 0) };

        EditorAssetBackend? db = EditorAssetBackend.Instance;
        if (db != null)
        {
            string name = AssetCreateMenu.FindUniqueName(Project.Current.AssetsPath, "New Terrain Data", ".terraindata");
            db.CreateAsset(terrainData, name);
        }
        return terrain;
    }

    [MenuItem("GameObject/3D Object/Terrain Height Stamp", priority: 26, Icon = EditorIcons.Stamp)]
    static void CreateHeightStamp() => CreateStampObject("Height Stamp", out _).AddComponent<TerrainHeightStamp>();

    [MenuItem("GameObject/3D Object/Terrain Paint Stamp", priority: 27, Icon = EditorIcons.PaintRoller)]
    static void CreateSplatStamp() => CreateSurfaceStamp("Paint Stamp", TerrainStampPreset.Splat);

    [MenuItem("GameObject/3D Object/Terrain Hole Stamp", priority: 28, Icon = EditorIcons.CircleXmark)]
    static void CreateHoleStamp() => CreateSurfaceStamp("Hole Stamp", TerrainStampPreset.Hole);

    [MenuItem("GameObject/3D Object/Terrain Detail Stamp", priority: 29, Icon = EditorIcons.Seedling)]
    static void CreateDetailStamp() => CreateSurfaceStamp("Detail Stamp", TerrainStampPreset.Detail);

    [MenuItem("GameObject/3D Object/Terrain Path Stamp", priority: 30, Icon = EditorIcons.Road)]
    static void CreateSplineStamp() => CreateSurfaceStamp("Path Stamp", TerrainStampPreset.Road);

    [MenuItem("GameObject/3D Object/Terrain Mesh Stamp", priority: 31, Icon = EditorIcons.Cube)]
    static void CreateMeshStamp() => CreateSurfaceStamp("Mesh Stamp", TerrainStampPreset.Mesh);

    private static void CreateSurfaceStamp(string name, TerrainStampPreset preset)
    {
        GameObject go = CreateStampObject(name, out TerrainComponent? terrain);
        preset.Create(go, terrain);
    }

    // Beneath the terrain the menu was opened on, where the scene view looks at it, or beneath whatever it was opened on
    // without one
    private static GameObject CreateStampObject(string name, out TerrainComponent? terrain)
    {
        GameObject? context = MenuContext.ActiveGameObject;
        terrain = TerrainStampCommands.FindTerrain(context);
        GameObject go = HierarchyPanel.CreateGameObject(name, terrain.IsValid() ? terrain.GameObject : context);
        go.Transform.Position = terrain.IsValid() ? TerrainStampCommands.SpawnPointOf(terrain) : Float3.Zero;
        return go;
    }
}
