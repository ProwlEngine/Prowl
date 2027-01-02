// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Prowl.Echo;
using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.GUI.SceneView.Editors;
using Prowl.Editor.Importers;
using Prowl.Editor.Prefabs;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;
using Prowl.OrigamiUI;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

using TerrainPageKey = Prowl.Graphite.Rendering.TerrainPageKey;

namespace Prowl.Editor.Inspector;

/// <summary>A ready made stamp offered by the terrain's Stamps tab. Its stamp is made to suit the terrain it is for, where there is one.</summary>
internal sealed record TerrainStampPreset(string Name, string Tooltip, IOrigamiIcon Icon, Func<GameObject, TerrainComponent?, TerrainStampBase> Create)
{
    /// <summary>What a heightmap dropped on the terrain becomes.</summary>
    public static readonly TerrainStampPreset Texture = Pattern("Texture", "Shapes the ground from a grayscale image.", EditorIcons.Image_I, TerrainStampSource.Texture, 30f, 64f);

    /// <summary>What a mesh dropped on the terrain becomes.</summary>
    public static readonly TerrainStampPreset Mesh = new("Mesh", "Projects a 3D mesh's shape onto the terrain.", EditorIcons.Cube_I, (go, _) => go.AddComponent<TerrainMeshStamp>());

    public static readonly TerrainStampPreset Splat = new("Paint", "Paints a patch of one material layer.", EditorIcons.PaintRoller_I, (go, terrain) =>
    {
        TerrainSplatStamp stamp = Sized<TerrainSplatStamp>(go, 24f);
        stamp.LayerIndex = TerrainStampCommands.FindLayer(terrain, 1);
        return stamp;
    });

    public static readonly TerrainStampPreset SlopeCliff = new("Cliff Rule", "Paints rock on every steep slope of the terrain.", EditorIcons.HillRockslide_I, (go, terrain) =>
    {
        TerrainSplatStamp stamp = go.AddComponent<TerrainSplatStamp>();
        stamp.CoverWholeTerrain = true;
        stamp.LayerIndex = TerrainStampCommands.FindLayer(terrain, 1, "rock", "cliff");
        stamp.Mask.UseSlopeFilter = true;
        stamp.Mask.MinSlope = 30f;
        stamp.Mask.MaxSlope = 90f;
        stamp.Mask.SlopeFalloff = 8f;
        return stamp;
    });

    public static readonly TerrainStampPreset AlpineSnow = new("Snow Rule", "Paints snow on all high ground of the terrain.", EditorIcons.Snowflake_I, (go, terrain) =>
    {
        TerrainSplatStamp stamp = go.AddComponent<TerrainSplatStamp>();
        stamp.CoverWholeTerrain = true;
        stamp.LayerIndex = TerrainStampCommands.FindLayer(terrain, 2, "snow");
        stamp.Mask.UseHeightFilter = true;
        TerrainStampCommands.LimitToTop(stamp.Mask, terrain, 0.3f);
        return stamp;
    });

    public static readonly TerrainStampPreset Hole = new("Hole", "Cuts a hole in the ground, such as a cave mouth.", EditorIcons.CircleXmark_I, (go, _) =>
    {
        TerrainHoleStamp stamp = Sized<TerrainHoleStamp>(go, 8f);
        stamp.FalloffShape = TerrainStampFalloff.None;
        return stamp;
    });

    public static readonly TerrainStampPreset Detail = new("Detail", "Grows a patch of grass or details.", EditorIcons.Seedling_I, (go, _) => Sized<TerrainDetailStamp>(go, 24f));

    public static readonly TerrainStampPreset ClearGrass = new("Clear Grass", "Clears all grass and details from a patch, such as under a building.", EditorIcons.Broom_I, (go, _) =>
    {
        TerrainDetailStamp stamp = Sized<TerrainDetailStamp>(go, 16f);
        stamp.Mode = TerrainDetailStampMode.ClearAll;
        return stamp;
    });

    public static readonly TerrainStampPreset Road = new("Road", "Levels a road along a curve, painted and clear of grass.", EditorIcons.Road_I, (go, terrain) =>
    {
        TerrainSplineStamp stamp = Curved(go);
        stamp.PaintLayer = terrain.IsValid() && terrain.Data is { } d && d.IsValid() && d.LayerCount > 1;
        stamp.LayerIndex = TerrainStampCommands.FindLayer(terrain, 1, "road", "gravel");
        stamp.ClearDetails = true;
        return stamp;
    });

    public static readonly TerrainStampPreset River = new("River", "Carves a river bed along a curve, clear of grass.", EditorIcons.Water_I, (go, _) =>
    {
        TerrainSplineStamp stamp = Curved(go);
        stamp.HeightBlendMode = TerrainStampBlendMode.Min;
        stamp.Width = 10f;
        stamp.BankFalloff = 8f;
        stamp.HeightOffset = -4f;
        stamp.ClearDetails = true;
        stamp.ClearDetailsWidth = 12f;
        return stamp;
    });

    /// <summary>Every preset of a built-in height shape, in the order they are offered.</summary>
    public static readonly TerrainStampPreset[] Shapes =
    [
        Shape("Plateau", "Levels the ground into a flat platform.", TerrainStampShape.Plateau, TerrainStampBlendMode.Set, TerrainStampFalloff.Box, 10f, 48f),
        Shape("Dome", "Raises a smooth, rounded hill.", TerrainStampShape.Dome, TerrainStampBlendMode.Add, TerrainStampFalloff.Circular, 20f, 64f),
        Shape("Peak", "Raises a pointed mountain.", TerrainStampShape.Cone, TerrainStampBlendMode.Max, TerrainStampFalloff.Circular, 35f, 64f),
        Shape("Crater", "Sinks a bowl with a raised rim.", TerrainStampShape.Crater, TerrainStampBlendMode.Add, TerrainStampFalloff.Circular, 15f, 64f),
        Shape("Pyramid", "Raises a four-sided peak.", TerrainStampShape.Pyramid, TerrainStampBlendMode.Max, TerrainStampFalloff.Box, 35f, 64f),
        Shape("Ridge", "Raises a sharp crest along its length.", TerrainStampShape.Ridge, TerrainStampBlendMode.Add, TerrainStampFalloff.Circular, 25f, 64f),
        Shape("Slope", "Slopes the ground smoothly from low to high.", TerrainStampShape.Slope, TerrainStampBlendMode.Add, TerrainStampFalloff.Box, 15f, 48f),
    ];

    /// <summary>Every preset whose heights come from noise, an image or a mesh, in the order they are offered.</summary>
    public static readonly TerrainStampPreset[] Heights =
    [
        Pattern("Noise", "Raises a patch of random, rolling ground.", EditorIcons.WaveSquare_I, TerrainStampSource.Noise, 25f, 96f),
        Texture,
        Mesh,
    ];

    /// <summary>Every surface preset, in the order they are offered.</summary>
    public static readonly TerrainStampPreset[] Surfaces = [Splat, SlopeCliff, AlpineSnow, Hole, Detail, ClearGrass];

    /// <summary>Every path preset, in the order they are offered.</summary>
    public static readonly TerrainStampPreset[] Paths = [Road, River];

    private static TerrainStampPreset Shape(string name, string tooltip, TerrainStampShape shape, TerrainStampBlendMode blendMode, TerrainStampFalloff falloffShape, float height, float size) =>
        new(name, tooltip, TerrainStampCommands.IconOf(shape), (go, _) =>
        {
            TerrainHeightStamp s = Sized<TerrainHeightStamp>(go, size);
            (s.Source, s.Shape, s.BlendMode, s.FalloffShape, s.Height) = (TerrainStampSource.Shape, shape, blendMode, falloffShape, height);
            return s;
        });

    // Raises the ground by noise or an image, fading out in a circle
    private static TerrainStampPreset Pattern(string name, string tooltip, IOrigamiIcon icon, TerrainStampSource source, float height, float size) =>
        new(name, tooltip, icon, (go, _) =>
        {
            TerrainHeightStamp s = Sized<TerrainHeightStamp>(go, size);
            (s.Source, s.BlendMode, s.FalloffShape, s.Height) = (source, TerrainStampBlendMode.Add, TerrainStampFalloff.Circular, height);
            return s;
        });

    // A path with a gentle bend, lying on the ground around its object
    private static TerrainSplineStamp Curved(GameObject go)
    {
        TerrainSplineStamp stamp = go.AddComponent<TerrainSplineStamp>();
        foreach (Float3 at in new[] { new Float3(-24f, 0f, -5f), new Float3(0f, 0f, 5f), new Float3(24f, 0f, -5f) })
            stamp.Points.Add(new TerrainSplinePoint { LocalPosition = at });
        TerrainStampCommands.DropToGround(stamp);
        return stamp;
    }

    private static T Sized<T>(GameObject go, float size) where T : TerrainAreaStamp, new()
    {
        T stamp = go.AddComponent<T>();
        stamp.Size = new Float2(size, size);
        return stamp;
    }
}

/// <summary>The edits the editor makes to terrain stamps, each one undo step.</summary>
internal static class TerrainStampCommands
{
    /// <summary>The terrain an object's stamps apply to: the nearest on it or above it, those turned off included. Null without one.</summary>
    public static TerrainComponent? FindTerrain(GameObject? go) =>
        go.IsValid() ? go.GetComponentInParent<TerrainComponent>(includeSelf: true, includeInactive: true) : null;

    /// <summary>The icon a built-in shape goes by.</summary>
    public static IOrigamiIcon IconOf(TerrainStampShape shape) => shape switch
    {
        TerrainStampShape.Plateau => EditorIcons.Square_I,
        TerrainStampShape.Dome => EditorIcons.Mound_I,
        TerrainStampShape.Cone => EditorIcons.Mountain_I,
        TerrainStampShape.Crater => EditorIcons.CircleDot_I,
        TerrainStampShape.Pyramid => EditorIcons.CaretUp_I,
        TerrainStampShape.Ridge => EditorIcons.MountainSun_I,
        TerrainStampShape.Slope => EditorIcons.ArrowTrendUp_I,
        _ => EditorIcons.Stamp_I,
    };

    /// <summary>The icon a stamp goes by.</summary>
    public static IOrigamiIcon IconOf(TerrainStampBase stamp) => stamp switch
    {
        TerrainHeightStamp height => height.Source switch
        {
            TerrainStampSource.Noise => EditorIcons.WaveSquare_I,
            TerrainStampSource.Texture => EditorIcons.Image_I,
            _ => IconOf(height.Shape),
        },
        TerrainMeshStamp => EditorIcons.Cube_I,
        TerrainSplatStamp => EditorIcons.PaintRoller_I,
        TerrainHoleStamp => EditorIcons.CircleXmark_I,
        TerrainDetailStamp { Mode: TerrainDetailStampMode.ClearAll } => EditorIcons.Broom_I,
        TerrainDetailStamp => EditorIcons.Seedling_I,
        TerrainSplineStamp { HeightBlendMode: TerrainStampBlendMode.Min } => EditorIcons.Water_I,
        TerrainSplineStamp => EditorIcons.Road_I,
        _ => EditorIcons.Stamp_I,
    };

    /// <summary>The point on the ground in the middle of a terrain.</summary>
    public static Float3 CenterOf(TerrainComponent terrain) =>
        terrain.TerrainToWorld(new Float3(terrain.TerrainSize * 0.5f, terrain.GetInterpolatedHeight(0.5f, 0.5f), terrain.TerrainSize * 0.5f));

    /// <summary>Where a new stamp goes: the ground in the middle of the scene view, or the middle of the terrain where that shows none of it.</summary>
    public static Float3 SpawnPointOf(TerrainComponent terrain) =>
        SceneViewPanel.ActiveCamera is { } view ? SpawnPointOf(terrain, new Ray(view.Position, view.Forward)) : CenterOf(terrain);

    /// <summary>As the other overload, for someone looking along a ray.</summary>
    internal static Float3 SpawnPointOf(TerrainComponent terrain, Ray view) =>
        terrain.Raycast(view, out Float3 hit, out _) ? hit : CenterOf(terrain);

    /// <summary>The lowest and highest ground of a terrain with its stamps, in metres above its base. All it can have where the ground is level or there is none.</summary>
    public static (float Low, float High) HeightRangeOf(TerrainComponent? terrain)
    {
        if (terrain.IsNotValid() || terrain.EffectiveTerrain is not { } ground)
            return (0f, 100f);
        double low = double.MaxValue, high = double.MinValue;
        (int pagesX, int pagesZ) = ground.PagesAt(ground.Levels - 1);
        for (int z = 0; z < pagesZ; z++)
            for (int x = 0; x < pagesX; x++)
                if (ground.TryGetPageBounds(new TerrainPageKey(ground.Levels - 1, x, z), out double min, out double max))
                    (low, high) = (Math.Min(low, min), Math.Max(high, max));
        return high - low < 1.0 ? (0f, terrain.TerrainHeight) : ((float)(low - ground.Position.Y), (float)(high - ground.Position.Y));
    }

    #region Mask Filters

    // Past this much bend in a metre nothing counts as gentle ground, and a hundredth of it is barely a ripple
    private const float SharpestCurve = 0.2f, GentlestCurve = 0.002f;

    /// <summary>Turns a mask's height filter on. One nobody has set yet starts at the top of the terrain, where it shows.</summary>
    public static void FilterByHeight(TerrainStampMask mask, TerrainComponent? terrain)
    {
        mask.UseHeightFilter = true;
        if (mask.MinHeight == 0f && mask.MaxHeight == 100f)
            LimitToTop(mask, terrain, 0.4f);
    }

    /// <summary>Turns a mask's slope filter on. One that lets every slope through starts at the steep ones, where it shows.</summary>
    public static void FilterBySlope(TerrainStampMask mask)
    {
        mask.UseSlopeFilter = true;
        if (mask.MinSlope <= 0f && mask.MaxSlope >= 90f)
            mask.MinSlope = 30f;
    }

    /// <summary>Turns a mask's curvature filter on. One that is for neither dips nor bumps starts with dips.</summary>
    public static void FilterByCurve(TerrainStampMask mask)
    {
        mask.UseCurvatureFilter = true;
        if (KeepsToDips(mask) == null)
            LimitToCurve(mask, dips: true, 0.5f);
    }

    /// <summary>Has a mask keep to dips or to bumps in the ground, from only sharp ones at a sensitivity of 0 to gentle ones too at 1.</summary>
    public static void LimitToCurve(TerrainStampMask mask, bool dips, float sensitivity)
    {
        const float Everything = 1000f;
        float bend = SharpestCurve * MathF.Pow(GentlestCurve / SharpestCurve, sensitivity);
        (mask.MinCurvature, mask.MaxCurvature) = dips ? (-Everything, -bend) : (bend, Everything);
        // Fades out just as the ground turns level
        mask.CurvatureFalloff = bend;
    }

    /// <summary>Whether a mask keeps to dips rather than bumps, null for a range of both.</summary>
    public static bool? KeepsToDips(TerrainStampMask mask) => mask.MaxCurvature < 0f ? true : mask.MinCurvature > 0f ? false : null;

    /// <summary>The sensitivity <see cref="LimitToCurve"/> was given for the range a mask has.</summary>
    public static float SensitivityOf(TerrainStampMask mask)
    {
        float bend = KeepsToDips(mask) == true ? -mask.MaxCurvature : mask.MinCurvature;
        return bend > 0f ? Math.Clamp(MathF.Log(bend / SharpestCurve) / MathF.Log(GentlestCurve / SharpestCurve), 0f, 1f) : 1f;
    }

    /// <summary>Has a mask keep to the highest part of a terrain's ground, a share of the range it has now.</summary>
    public static void LimitToTop(TerrainStampMask mask, TerrainComponent? terrain, float share)
    {
        (float low, float high) = HeightRangeOf(terrain);
        mask.MinHeight = MathF.Round(high - (high - low) * share, 1);
        // Past the top, so ground raised later is still in it
        mask.MaxHeight = terrain.IsValid() ? MathF.Max(terrain.TerrainHeight, high) : high;
        mask.HeightFalloff = MathF.Round((high - low) * 0.1f, 1);
    }

    #endregion

    /// <summary>
    /// The terrain's first layer whose texture is named with one of some words, the first word it has any for. Without
    /// one, the layer given, or layer 0 where the terrain has too few.
    /// </summary>
    public static int FindLayer(TerrainComponent? terrain, int otherwise, params ReadOnlySpan<string> words)
    {
        if (terrain.IsNotValid() || terrain.Data is not { } data || data.IsNotValid())
            return 0;
        foreach (string word in words)
            for (int layer = 0; layer < data.LayerCount; layer++)
                if (data.Layers[layer].Albedo is { } texture && texture.IsValid() && texture.Name.Contains(word, StringComparison.OrdinalIgnoreCase))
                    return layer;
        return otherwise < data.LayerCount ? otherwise : 0;
    }

    /// <summary>Adds a preset's stamp beneath a terrain, leaving the scene selection as it is.</summary>
    public static TerrainStampBase Add(TerrainComponent terrain, TerrainStampPreset preset, string name, Float3 position) =>
        preset.Create(CreateObject(terrain, name, position), terrain);

    /// <summary>Adds a preset's stamp beneath a terrain under the preset's name, leaving the scene selection as it is.</summary>
    public static TerrainStampBase Add(TerrainComponent terrain, TerrainStampPreset preset, Float3 position) => Add(terrain, preset, preset.Name, position);

    private static GameObject CreateObject(TerrainComponent terrain, string name, Float3 position)
    {
        GameObject parent = terrain.GameObject;
        GameObject go = HierarchyPanel.CreateGameObject(UniqueNames.ForGameObjectSibling(name, parent, EditorSceneManager.EditedWorld), parent, select: false, beginRename: false);
        go.Transform.Position = position;
        return go;
    }

    /// <summary>Whether the stamp's object can be copied whole: not where it is the terrain itself.</summary>
    public static bool CanDuplicate(TerrainStampBase stamp) => stamp.GameObject.GetComponent<TerrainComponent>().IsNotValid();

    /// <summary>
    /// Copies a stamp's object to just after it and half its width to the side, where the two can be told apart. Leaves the
    /// scene selection as it is. Null when it could not be copied.
    /// </summary>
    public static T? Duplicate<T>(T stamp) where T : TerrainStampBase
    {
        object[] selection = [.. Selection.Selected];
        List<GameObject> copies = GameObjectClipboard.Duplicate([stamp.GameObject]);
        Selection.ReplaceSelection(selection);
        if (copies.Count == 0)
            return null;
        GameObject copy = copies[0];
        copy.SetSiblingIndex(stamp.GameObject.SiblingIndex + 1);
        if (!IsPlaceless(stamp))
        {
            Float3 right = stamp.Transform.Right;
            copy.Transform.Position += new Float3(right.X, 0f, right.Z) * stamp switch
            {
                TerrainSplineStamp path => path.GetReach(),
                TerrainMeshStamp mesh when mesh.TryGetWorldBounds(out AABB box) => (box.Max.X - box.Min.X) * 0.5f,
                TerrainAreaStamp area => area.EffectiveSize.X * 0.5f,
                _ => TerrainStampPreview.NoMeshReach,
            };
        }
        Undo.RegisterCreatedObjectUndo(copy, "Duplicate Stamp");
        // An object can hold several stamps, the copy's in the same order
        List<TerrainStampBase> originals = [.. stamp.GameObject.GetComponents<TerrainStampBase>()];
        return copy.GetComponents<TerrainStampBase>().ElementAtOrDefault(originals.IndexOf(stamp)) as T;
    }

    /// <summary>Whether it makes no difference where a stamp stands: it is over the whole terrain, without an image to place.</summary>
    public static bool IsPlaceless(TerrainStampBase stamp) =>
        stamp.CoversWholeTerrain && !(stamp is TerrainSurfaceStamp surface && surface.Image.IsValid());

    /// <summary>Changes a stamp as an undo step. Does nothing once it is deleted, which a focused field can outlive.</summary>
    public static void Edit(TerrainStampBase stamp, string name, Action change)
    {
        if (stamp.IsNotValid()) return;
        Undo.RecordObject(stamp, name);
        change();
        PrefabUtility.NotifyEdited(stamp);
    }

    /// <summary>Moves, turns and scales a stamp's object. Keeps the scale as given, as the scale handles go on from the one they gave last.</summary>
    public static void SetTransform(TerrainStampBase stamp, Float3 position, Quaternion rotation, Float3 localScale, string undoName)
    {
        Undo.RecordObject(stamp.GameObject, undoName);
        stamp.Transform.Position = position;
        stamp.Transform.Rotation = rotation;
        stamp.Transform.LocalScale = localScale;
        PrefabUtility.NotifyEdited(stamp.GameObject);
    }

    /// <summary>Whether dropping a stamp to the ground moves its object: not for a path, whose points drop, on the terrain's own object, or where it makes no difference where the stamp stands.</summary>
    public static bool CanDropWhole(TerrainStampBase stamp) => stamp is not TerrainSplineStamp && CanDuplicate(stamp) && !IsPlaceless(stamp);

    /// <summary>Moves a stamp's object up or down onto the ground it applies over, or every point of a path. What is off the terrain stays where it is.</summary>
    public static void SnapToGround(TerrainStampBase stamp)
    {
        if (stamp is TerrainSplineStamp path)
        {
            Edit(path, "Drop Points to Ground", () => DropToGround(path));
            return;
        }
        Float3 at = stamp.Transform.Position, ground = OnGround(FindTerrain(stamp.GameObject), stamp, at);
        if (ground != at)
            SetTransform(stamp, ground, stamp.Transform.Rotation, stamp.Transform.LocalScale, "Drop Stamp to Ground");
    }

    private static bool IsAlone(TerrainStampBase stamp) =>
        stamp.GameObject is { Children.Count: 0 } go && go.GetComponents() is IReadOnlyList<Component> { Count: 1 };

    /// <summary>Whether deleting a stamp would remove a prefab-provided object or component.</summary>
    internal static bool NeedsBreakingToDelete(TerrainStampBase stamp) =>
        stamp.IsValid() && (IsAlone(stamp) ? PrefabUtility.NeedsBreaking([stamp.GameObject]) : PrefabUtility.NeedsBreaking(stamp));

    /// <summary>Runs a structural stamp removal after asking to unpack any prefab instances it would alter.</summary>
    internal static void RunBreakingDelete(IEnumerable<TerrainStampBase> stamps, Action perform)
    {
        GameObject[] touched = [.. stamps.Where(NeedsBreakingToDelete).Select(stamp => stamp.GameObject)];
        if (touched.Length > 0) PrefabUtility.BreakThenRun(touched, perform);
        else perform();
    }

    /// <summary>Removes a stamp, and its object with it where that holds nothing else.</summary>
    public static void Delete(TerrainStampBase stamp) =>
        Undo.DestroyObjectImmediate(IsAlone(stamp) ? stamp.GameObject : stamp);

    /// <summary>
    /// The object a stamp of a stack moves past to apply earlier, for a direction of -1, or later, for 1: the nearest one under
    /// the same parent that is a stamp or has one somewhere beneath it. Null where there is none that way.
    /// </summary>
    public static GameObject? FindSibling(IReadOnlyList<TerrainStampBase> stack, int index, int direction)
    {
        GameObject own = stack[index].GameObject;
        GameObject? parent = own.Parent;
        if (parent.IsNotValid())
            return null;
        for (int i = index + direction; i >= 0 && i < stack.Count; i += direction)
        {
            GameObject? other = stack[i].GameObject;
            while (other.IsValid() && !ReferenceEquals(other.Parent, parent))
                other = other.Parent;
            // The object's own other stamps and those beneath it move along with it
            if (other.IsValid() && !ReferenceEquals(other, own))
                return other;
        }
        return null;
    }

    /// <summary>Moves a stamp's object to the far side of one <see cref="FindSibling"/> gives, so it applies after what followed it or before what it followed.</summary>
    public static void MovePast(TerrainStampBase stamp, GameObject sibling) =>
        Undo.SetSiblingIndex(stamp.GameObject, sibling.SiblingIndex, "Reorder Stamp");

    #region Path Points

    /// <summary>Where a point of a path is in the world.</summary>
    public static Float3 PointOf(TerrainSplineStamp path, int index) => path.Transform.TransformPoint(path.Points[index].LocalPosition);

    /// <summary>As <see cref="SnapToGround"/>, for a path still being made, which is not an undo step of its own.</summary>
    internal static void DropToGround(TerrainSplineStamp path)
    {
        TerrainComponent? terrain = FindTerrain(path.GameObject);
        for (int i = 0; i < path.Points.Count; i++)
            if (TryToLocal(path, OnGround(terrain, path, PointOf(path, i)), out Float3 local))
                path.Points[i].LocalPosition = local;
    }

    // A path scaled to nothing along an axis has no place of its own for a world point
    private static bool TryToLocal(TerrainSplineStamp path, Float3 world, out Float3 local)
    {
        local = path.Transform.InverseTransformPoint(world);
        return float.IsFinite(local.X) && float.IsFinite(local.Y) && float.IsFinite(local.Z);
    }

    // The stamp's own height is left out of the ground, or a river would sink further each time it is put on it
    private static Float3 OnGround(TerrainComponent? terrain, TerrainStampBase stamp, Float3 at) =>
        terrain.IsValid() && terrain.TryGetHeightBeneath(stamp, at, out float height) ? at with { Y = height } : at;

    /// <summary>Turns the order of a path's points around.</summary>
    public static void ReverseOrder(TerrainSplineStamp path) => Edit(path, "Reverse Path Order", path.Points.Reverse);

    /// <summary>Carries a path on past its last point, or halfway back to its first where it is a loop. Returns the new point's index, or -1 when the path is scaled to nothing along an axis.</summary>
    public static int AddPoint(TerrainSplineStamp path)
    {
        int count = path.Points.Count;
        Float3 at = count switch
        {
            0 => path.Transform.Position,
            1 => PointOf(path, 0) + Float3.UnitX * path.Width,
            _ when path.IsLoop => path.GetWorldPath().Evaluate((count - 0.5f) / count),
            _ => PointOf(path, count - 1) * 2f - PointOf(path, count - 2),
        };
        at = OnGround(FindTerrain(path.GameObject), path, at);
        return Insert(path, count, at, path.TryFindNearest(at, out float along, out _) ? along : null);
    }

    /// <summary>
    /// Adds a point to a path at a place in the world: between the two points it is nearest to the path between, or past an
    /// end that is nearer than the rest of the path. Returns the new point's index, or -1 when the path is scaled to nothing
    /// along an axis.
    /// </summary>
    public static int InsertPoint(TerrainSplineStamp path, Float3 at)
    {
        int count = path.Points.Count, segments = path.IsLoop ? count : count - 1;
        if (!path.TryFindNearest(at, out float along, out _))
            return Insert(path, count, at, null);
        int index = path.IsLoop || along > 0f && along < 1f ? Math.Min((int)(along * segments), segments - 1) + 1 : along <= 0f ? 0 : count;
        return Insert(path, index, at, along);
    }

    // Takes on the width the path has at the spot nearest to the point, so its edges stay where they are
    private static int Insert(TerrainSplineStamp path, int index, Float3 at, float? along)
    {
        if (!TryToLocal(path, at, out Float3 local))
            return -1;
        float width = along is { } nearest ? path.GetWidthScales().Evaluate(nearest).X : 1f;
        Edit(path, "Add Path Point", () =>
            path.Points.Insert(index, new TerrainSplinePoint { LocalPosition = local, WidthScale = width }));
        return index;
    }

    /// <summary>Moves a point of a path to a place in the world.</summary>
    public static void MovePoint(TerrainSplineStamp path, int index, Float3 at)
    {
        if (TryToLocal(path, at, out Float3 local) && local != path.Points[index].LocalPosition)
            Edit(path, "Move Path Point", () => path.Points[index].LocalPosition = local);
    }

    /// <summary>Removes a point of a path, false when that would leave it with fewer than two.</summary>
    public static bool RemovePoint(TerrainSplineStamp path, int index)
    {
        if (path.Points.Count <= 2)
            return false;
        Edit(path, "Remove Path Point", () => path.Points.RemoveAt(index));
        return true;
    }

    #endregion

    /// <summary>
    /// How many metres of a stamp's shape are lost under the lowest ground its terrain can have, at the points of a path
    /// or else in its middle, where the shapes dig deepest, and for a mesh where it is lowest and highest. 0 without a terrain.
    /// </summary>
    public static float DepthCutOff(TerrainStampBase stamp)
    {
        TerrainComponent? terrain = FindTerrain(stamp.GameObject);
        if (terrain.IsNotValid())
            return 0f;
        Float3[] places = stamp switch
        {
            TerrainSplineStamp path => path.GetWorldPath().ControlPoints,
            TerrainMeshStamp mesh => mesh.TryGetExtremes(terrain, out Float3 lowest, out Float3 highest) ? [lowest, highest] : [],
            _ => [stamp.Transform.Position],
        };
        return terrain.GetDepthCutOff(stamp, places);
    }

    /// <summary>Turns stamps on or off.</summary>
    public static void SetEnabled(IReadOnlyList<TerrainStampBase> stamps, bool enabled)
    {
        Undo.RecordObjects(stamps, enabled ? "Turn Stamps On" : "Turn Stamps Off");
        foreach (TerrainStampBase stamp in stamps)
        {
            stamp.Enabled = enabled;
            PrefabUtility.NotifyEdited(stamp);
        }
    }

    #region Removing Layers

    /// <summary>
    /// Removes a material layer, the terrain's stamps keeping to the layers they use now. Those that use the one removed are
    /// turned off, rather than going on with the one that takes its number. A path only stops painting, and keeps its shape.
    /// False for the last layer and for one there is not.
    /// </summary>
    public static bool RemoveLayer(TerrainComponent terrain, int layer)
    {
        if (terrain.Data is not { } data || data.IsNotValid() || data.LayerCount < 2 || (uint)layer >= (uint)data.LayerCount)
            return false;
        int layerCount = data.LayerCount;
        Remove(terrain, data, "Remove Layer", () => data.RemoveLayer(layer), stamp =>
        {
            if (stamp is TerrainSplatStamp splat && ShiftOrRemoved(ref splat.LayerIndex, layer, layerCount))
                splat.Enabled = false;
            else if (stamp is TerrainSplineStamp path && ShiftOrRemoved(ref path.LayerIndex, layer, layerCount))
                path.PaintLayer = false;
            else if (stamp is TerrainDetailStamp detail && ShiftOrRemoved(ref detail.RequiredLayerIndex, layer, layerCount) && detail.OnlyOnLayer)
                detail.Enabled = false;
        });
        return true;
    }

    /// <summary>Removes a detail prototype as <see cref="RemoveLayer"/> does a layer, false for one there is not.</summary>
    public static bool RemoveDetail(TerrainComponent terrain, int prototype)
    {
        if (terrain.Data is not { } data || data.IsNotValid() || (uint)prototype >= (uint)data.DetailPrototypes.Count)
            return false;
        int detailCount = data.DetailPrototypes.Count;
        Remove(terrain, data, "Remove Detail", () => data.RemoveDetailPrototype(prototype), stamp =>
        {
            if (stamp is TerrainDetailStamp detail && ShiftOrRemoved(ref detail.PrototypeIndex, prototype, detailCount) && detail.Mode != TerrainDetailStampMode.ClearAll)
                detail.Enabled = false;
        });
        return true;
    }

    // Moves a stamp's index down with those past the one removed, true where it is the one removed. One out of range goes by
    // the nearest of the count there are, as the stamp does.
    private static bool ShiftOrRemoved(ref int index, int removed, int count)
    {
        if (count <= 0)
            return false;
        int clamped = Math.Clamp(index, 0, count - 1);
        if (clamped <= removed)
            return clamped == removed;
        index = clamped - 1;
        return false;
    }

    private static void Remove(TerrainComponent terrain, TerrainData data, string name, Action remove, Action<TerrainStampBase> follow)
    {
        // Changed before the data, whose new package they are put over as it is made
        List<TerrainStampBase> stamps = [];
        terrain.GetStamps(stamps);
        Undo.RecordObjects(stamps, name);
        foreach (TerrainStampBase stamp in stamps)
        {
            follow(stamp);
            PrefabUtility.NotifyEdited(stamp);
        }
        EditBuild(terrain, data, name, remove);
    }

    #endregion

    /// <summary>Makes a change that builds the terrain's package again as an undo step. Undoing it brings the package from before back, to which earlier steps still apply.</summary>
    internal static void EditBuild(TerrainComponent terrain, TerrainData data, string name, Action change)
    {
        TerrainBuild before = data.CaptureBuild();
        change();
        TerrainBuild after = data.CaptureBuild();
        TerrainDataUndo.RegisterWithScene(name, terrain, data, d => d.RestoreBuild(before), d => d.RestoreBuild(after));
    }

    #region Whether A Stamp Does Anything

    /// <summary>
    /// Why a stamp leaves the terrain as it is however it is placed in the stack, as a sentence that says what to do about
    /// it. Null for one that has an effect, though it may be turned off.
    /// </summary>
    public static string? WhyNoEffect(TerrainStampBase stamp)
    {
        TerrainComponent? terrain = FindTerrain(stamp.GameObject);
        if (terrain.IsNotValid())
            return "Place this stamp as a child of a Terrain to apply it.";
        TerrainData? data = terrain.Data;
        if (data.IsNotValid())
            return "The terrain has no Terrain Data yet, so there is no ground to change.";

        switch (stamp)
        {
            case TerrainHeightStamp { Source: TerrainStampSource.Texture } height when height.Heightmap.IsNotValid():
                return "Pick a heightmap image for this stamp to shape the ground from.";
            case TerrainHeightStamp { Source: TerrainStampSource.Texture } height when height.Heightmap.IsValid() && height.Heightmap.IsMissing:
                return "This stamp's heightmap image is missing. Pick another one.";
            case TerrainMeshStamp shaped when shaped.ResolvedMesh.IsNotValid():
                return "Pick a mesh for this stamp, or add a Mesh Renderer with one on the same object.";
            case TerrainMeshStamp shaped when shaped.ResolvedMesh.IsValid() && shaped.ResolvedMesh.IsMissing:
                return "This stamp's mesh is missing. Pick another one.";
            case TerrainMeshStamp { BlendMode: TerrainStampBlendMode.Multiply }:
                return "A mesh leaves the ground as it is with the Multiply blend mode. Pick another blend mode.";
            case TerrainSurfaceStamp surface when surface.Image.IsValid() && surface.Image.IsMissing:
                return "This stamp's mask image is missing. Pick another one, or none.";
            case TerrainSplineStamp { Points.Count: < 2 }:
                return "Add at least two points for the path to run between.";
            case TerrainSplineStamp path when !path.AffectHeight && (!path.PaintLayer || data.LayerCount < 2) && (!path.ClearDetails || data.DetailPrototypes.Count == 0):
                return !path.AffectHeight && !path.PaintLayer && !path.ClearDetails
                    ? "Turn on shaping, painting or clearing grass for this path to change anything."
                    : path.PaintLayer && data.LayerCount < 2 && (!path.ClearDetails || data.DetailPrototypes.Count == 0)
                        ? "The terrain has only one material layer, so there is nothing to paint over it. Add another in its Paint tab."
                        : "The terrain has no grass or details to clear. Add one in its Details tab.";
            case TerrainSplatStamp when data.LayerCount < 2:
                return "The terrain has only one material layer, so there is nothing to paint over it. Add another in its Paint tab.";
            case TerrainDetailStamp when data.DetailPrototypes.Count == 0:
                return "The terrain has no grass or details to change. Add one in its Details tab.";
            case TerrainHeightStamp { Source: TerrainStampSource.Shape, Shape: TerrainStampShape.Plateau, BlendMode: TerrainStampBlendMode.Multiply, Invert: false }
                or TerrainHeightStamp { Source: TerrainStampSource.Shape, Shape: TerrainStampShape.Plateau, BlendMode: TerrainStampBlendMode.Add or TerrainStampBlendMode.Subtract, Invert: true }:
                return "A Plateau leaves the ground as it is with this blend mode and Invert setting. Change one of them.";
        }

        if (stamp.CoversWholeTerrain)
            return null;
        const string OffTheTerrain = "This stamp is off the terrain. Move it over the ground to apply it.";
        if (TerrainStampPreview.ReachOf(stamp) is not { } reach || !IsOverTerrain(reach))
            return OffTheTerrain;
        // A mesh still loading has no box yet, and one beside the terrain can have a skirt that ends just short of it
        if (stamp is not TerrainMeshStamp mesh || !mesh.TryGetWorldBounds(out AABB box) || mesh.TryGetExtremes(terrain, out _, out _))
            return null;
        return IsOverTerrain(box) ? "This mesh is smaller than the gaps between the terrain's height samples. Make it larger or raise the terrain's resolution." : OffTheTerrain;

        bool IsOverTerrain(AABB b)
        {
            Float3 c = terrain.Transform.Position;
            float s = terrain.TerrainSize;
            return b.Max.X >= c.X && b.Max.Z >= c.Z && b.Min.X <= c.X + s && b.Min.Z <= c.Z + s;
        }
    }

    /// <summary>The terrain of the edited scene an object could be placed under: the one it stands over, else the first. Null without any.</summary>
    public static TerrainComponent? FindTerrainFor(GameObject go)
    {
        Scene scene = EditorSceneManager.EditedWorld;
        if (scene.IsNotValid())
            return null;
        Float3 at = go.Transform.Position;
        TerrainComponent? first = null;
        foreach (TerrainComponent terrain in scene.GetAll<TerrainComponent>())
        {
            if (first.IsNotValid()) first = terrain;
            if (TerrainStampPreview.GroundAt(terrain, at.X, at.Z) != null)
                return terrain;
        }
        return first;
    }

    /// <summary>Places a stamp's object under a terrain, where it is in the world.</summary>
    public static void PlaceUnder(TerrainStampBase stamp, TerrainComponent terrain) =>
        Undo.SetTransformParent(stamp.GameObject, terrain.GameObject, worldPositionStays: true, "Place Under Terrain");

    #endregion

    private static (Guid AssetId, int ContentVersion, DateTime MetaWritten, TextureImportType Type) s_heightmapMeta;

    private static (AssetEntry Entry, string MetaPath)? ResolveTextureMeta(Texture2D? texture)
    {
        if (texture.IsNotValid() || texture.IsMissing || !texture.IsFromDatabase || Project.Current == null)
            return null;
        AssetEntry? entry = EditorAssetBackend.Instance?.GetEntry(texture.AssetID);
        if (entry == null || entry.ImporterType != nameof(TextureImporter))
            return null;
        string metaPath = MetaFile.GetMetaPath(Project.Current.GetAbsolutePath(entry.Path));
        return File.Exists(metaPath) ? (entry, metaPath) : null;
    }

    /// <summary>Warning text when a texture used as a heightmap is not imported with <see cref="TextureImportType.Heightmap"/>.</summary>
    internal static string? HeightmapImportWarning(Texture2D? texture, out bool canFix)
    {
        canFix = false;
        if (texture.IsNotValid() || ResolveTextureMeta(texture) is not (AssetEntry entry, string metaPath))
            return null;
        DateTime written = File.GetLastWriteTimeUtc(metaPath);
        if (s_heightmapMeta.AssetId != texture.AssetID || s_heightmapMeta.ContentVersion != texture.ContentVersion || s_heightmapMeta.MetaWritten != written)
        {
            MetaFileData meta = MetaFile.Read(metaPath);
            TextureImportType type = TextureImportSettings.Read(meta.Settings, entry.Path).Type;
            s_heightmapMeta = (texture.AssetID, texture.ContentVersion, written, type);
        }
        if (s_heightmapMeta.Type == TextureImportType.Heightmap)
            return null;
        canFix = !EditorAssetBackend.RefusesWrite(entry.Path);
        return $"Imported as {texture.Format}{(texture.Srgb ? " sRGB" : "")} — set Texture Type to Heightmap for full linear precision.";
    }

    /// <summary>Switches a texture's import type to <see cref="TextureImportType.Heightmap"/>, clears type defaults, records undo, and reimports.</summary>
    internal static bool SetAsHeightmap(Texture2D? texture)
    {
        if (ResolveTextureMeta(texture) is not (AssetEntry entry, string metaPath) || EditorAssetBackend.RefusesWrite(entry.Path))
            return false;
        MetaFileData meta = MetaFile.Read(metaPath);
        EchoObject? before = meta.Settings?.Clone();
        EchoObject after = meta.Settings?.Clone() ?? EchoObject.NewCompound();
        TextureImportSettings.ResetTypeDefaults(after, TextureImportType.Heightmap);
        ApplyMeta(entry.Guid, after);
        Undo.RegisterOperation(new HeightmapMetaUndo(entry.Guid, before, after));
        return true;
    }

    private static void ApplyMeta(Guid guid, EchoObject? settings)
    {
        if (EditorAssetBackend.Instance is not EditorAssetBackend assets || Project.Current == null
            || assets.GetEntry(guid) is not AssetEntry entry)
            return;
        string metaPath = MetaFile.GetMetaPath(Project.Current.GetAbsolutePath(entry.Path));
        if (!File.Exists(metaPath))
            return;
        MetaFileData meta = MetaFile.Read(metaPath);
        meta.Settings = settings?.Clone();
        MetaFile.Write(metaPath, meta);
        ImportSettingsEditor.Forget(guid);
        AssetImporterEditor.ForgetBaseline(guid);
        if (settings != null)
            SpriteEditRegistry.SetSettings(guid, TextureSpriteMeta.ReadFrom(settings));
        s_heightmapMeta = default;
        assets.Reimport(guid);
    }

    private sealed class HeightmapMetaUndo(Guid guid, EchoObject? before, EchoObject after) : IUndoOperation
    {
        public string Name => "Set Texture as Heightmap";
        public IReadOnlyList<UndoOwner> Owners { get; } = [UndoOwner.OfAssetFile(guid)];
        public void Undo() => ApplyMeta(guid, before);
        public void Redo() => ApplyMeta(guid, after);
    }

    private const string BakedSuffix = " - Baked";

    private readonly record struct BakedAssetTarget(string Path, Guid OverwriteGuid, bool InMemory);

    /// <summary>
    /// Bakes a terrain and its active stamps into a standalone <c>&lt;Name&gt; - Baked</c> terrain and <see cref="TerrainData"/> asset,
    /// deactivating the source terrain and selecting the baked one. Updates an existing baked sibling and asset in place when present.
    /// Returns the baked terrain, or null in Play mode or when the source cannot be baked or saved.
    /// </summary>
    public static TerrainComponent? BakeTerrain(TerrainComponent terrain)
    {
        if (Application.IsPlaying || terrain.IsNotValid() || terrain.Data is not { } sourceData || sourceData.IsNotValid())
            return null;
        GameObject sourceGo = terrain.GameObject;
        Scene? scene = sourceGo.Scene;
        if (scene.IsNotValid())
            return null;

        string sourceName = string.IsNullOrWhiteSpace(sourceGo.Name)
            ? (string.IsNullOrWhiteSpace(sourceData.Name) ? "Terrain" : sourceData.Name)
            : sourceGo.Name;
        string bakedName = $"{sourceName}{BakedSuffix}";
        TerrainComponent? existingTerrain = FindBakedSibling(sourceGo, scene, bakedName);
        TerrainData? existingBakedData = existingTerrain.IsValid() ? existingTerrain.Data : null;

        if (!TryResolveBakedAssetTarget(sourceData, existingBakedData, sourceName, out BakedAssetTarget target))
            return null;

        TerrainData? bakedData = terrain.BakeToData();
        if (bakedData.IsNotValid())
            return null;

        TerrainData? savedData = SaveBakedAsset(bakedData, target);
        if (savedData.IsNotValid())
            return null;

        const string UndoName = "Bake Terrain";
        bool isExisting = existingTerrain.IsValid();
        GameObject bakedGo;
        TerrainComponent bakedTerrain;
        if (existingTerrain.IsValid())
        {
            bakedTerrain = existingTerrain;
            bakedGo = existingTerrain.GameObject;
            Undo.RecordObject(bakedGo, UndoName);
            Undo.RecordObject(bakedTerrain, UndoName);
            bakedGo.Enabled = true;
        }
        else
        {
            bakedGo = new GameObject(bakedName);
            scene.Add(bakedGo, sourceGo.Section);
            if (sourceGo.Parent.IsValid())
                bakedGo.SetParent(sourceGo.Parent, worldPositionStays: false);
            bakedGo.SetSiblingIndex(sourceGo.SiblingIndex + 1);
            bakedTerrain = bakedGo.AddComponent<TerrainComponent>();
        }

        CopyObjectProperties(sourceGo, bakedGo);
        CopyTerrainSettings(terrain, bakedTerrain, savedData);
        SyncBakedCollider(sourceGo, bakedGo, isExisting, UndoName);

        if (isExisting)
        {
            PrefabUtility.NotifyEdited(bakedGo);
            PrefabUtility.NotifyEdited(bakedTerrain);
        }
        else
        {
            Undo.RegisterCreatedObjectUndo(bakedGo, UndoName);
        }

        Undo.RecordObject(sourceGo, UndoName);
        sourceGo.Enabled = false;
        PrefabUtility.NotifyEdited(sourceGo);
        Selection.Select(bakedGo);
        return bakedTerrain;
    }

    private static bool TryResolveBakedAssetTarget(TerrainData sourceData, TerrainData? existingBakedData, string sourceName, out BakedAssetTarget target)
    {
        string safeBase = $"{EditorUtils.SafeFileName(sourceName, "Terrain").Replace(':', '_')}{BakedSuffix}";
        if (EditorAssetBackend.Instance is not { } assets || Project.Current == null)
        {
            target = new BakedAssetTarget(safeBase, Guid.Empty, InMemory: true);
            return true;
        }

        // Reuse the baked sibling's own writable database asset in place (even if moved or uniquely suffixed)
        if (existingBakedData.IsValid() && existingBakedData.IsFromDatabase && existingBakedData.AssetID != sourceData.AssetID
            && assets.GetEntry(existingBakedData.AssetID) is { } existingBakedEntry
            && !Project.IsPackagePath(existingBakedEntry.Path)
            && !FolderLock.IsLocked(existingBakedEntry.Path, out _))
        {
            target = new BakedAssetTarget(existingBakedEntry.Path, existingBakedEntry.Guid, InMemory: false);
            return true;
        }

        string relativeFolder = "";
        if (sourceData.IsFromDatabase && assets.GetEntry(sourceData.AssetID) is { } sourceEntry && !Project.IsPackagePath(sourceEntry.Path))
            relativeFolder = Path.GetDirectoryName(sourceEntry.Path)?.Replace('\\', '/') ?? "";

        string fileName = $"{safeBase}.terraindata";
        string relativePath = EditorAssetBackend.NormalizePath(string.IsNullOrEmpty(relativeFolder) ? fileName : $"{relativeFolder}/{fileName}");
        if (FolderLock.IsLocked(relativePath, out _))
        {
            relativeFolder = "";
            relativePath = EditorAssetBackend.NormalizePath(fileName);
            if (FolderLock.IsLocked(relativePath, out _))
            {
                target = default;
                return false;
            }
        }

        AssetEntry? existingEntry = assets.GetEntry(relativePath);
        if (existingEntry != null)
        {
            if (existingEntry.Guid != sourceData.AssetID && existingEntry.ImporterType == nameof(TerrainDataImporter))
            {
                target = new BakedAssetTarget(existingEntry.Path, existingEntry.Guid, InMemory: false);
                return true;
            }
            string uniqueFile = AssetCreateMenu.FindUniqueName(AssetCreateMenu.GetAbsoluteFolder(relativeFolder), safeBase, ".terraindata");
            relativePath = EditorAssetBackend.NormalizePath(string.IsNullOrEmpty(relativeFolder) ? uniqueFile : $"{relativeFolder}/{uniqueFile}");
        }

        target = new BakedAssetTarget(relativePath, Guid.Empty, InMemory: false);
        return true;
    }

    private static TerrainData? SaveBakedAsset(TerrainData bakedData, BakedAssetTarget target)
    {
        if (target.InMemory || EditorAssetBackend.Instance is not { } assets)
        {
            bakedData.Name = target.Path;
            return bakedData;
        }

        bakedData.Name = Path.GetFileNameWithoutExtension(target.Path);
        if (target.OverwriteGuid != Guid.Empty)
        {
            EchoObject serialized = Serializer.Serialize(typeof(object), bakedData);
            if (!assets.SaveAsset(target.OverwriteGuid, serialized))
                return null;
            EditorUtility.ClearAssetDirty(target.OverwriteGuid);
            TerrainData? reloaded = AssetDatabase.Load<TerrainData>(target.OverwriteGuid);
            if (reloaded.IsNotValid())
                return null;
            // Invalidate pre-rebake snapshots so Ctrl+Z cannot restore stale sculpts over the re-baked asset
            reloaded.InvalidateCaptures();
            return reloaded;
        }

        assets.CreateAsset(bakedData, target.Path);
        return bakedData.IsFromDatabase ? bakedData : null;
    }

    private static void SyncBakedCollider(GameObject sourceGo, GameObject bakedGo, bool isExisting, string undoName)
    {
        TerrainCollider? sourceCollider = sourceGo.GetComponent<TerrainCollider>();
        if (sourceCollider.IsNotValid())
            return;

        TerrainCollider? existingCollider = isExisting ? bakedGo.GetComponent<TerrainCollider>() : null;
        if (existingCollider.IsValid())
        {
            Undo.RecordObject(existingCollider, undoName);
            existingCollider.Enabled = sourceCollider.Enabled;
            // Re-register immediately so resolution or dimension changes apply in Edit mode too
            if (existingCollider.Enabled)
                existingCollider.OnValidate();
            PrefabUtility.NotifyEdited(existingCollider);
        }
        else
        {
            TerrainCollider added = isExisting ? Undo.AddComponent<TerrainCollider>(bakedGo) : bakedGo.AddComponent<TerrainCollider>();
            added.Enabled = sourceCollider.Enabled;
        }
    }

    private static TerrainComponent? FindBakedSibling(GameObject sourceGo, Scene scene, string bakedName)
    {
        GameObject? parent = sourceGo.Parent;
        if (parent.IsValid())
        {
            foreach (GameObject child in parent.Children)
                if (MatchBakedSibling(child, sourceGo, bakedName) is { } found)
                    return found;
            return null;
        }
        Scene.RootObjects roots = sourceGo.Section is { } section ? section.Roots : scene.Roots;
        foreach (GameObject root in roots)
            if (MatchBakedSibling(root, sourceGo, bakedName) is { } found)
                return found;
        return null;
    }

    private static TerrainComponent? MatchBakedSibling(GameObject candidate, GameObject sourceGo, string bakedName) =>
        !ReferenceEquals(candidate, sourceGo) && candidate.IsValid() && candidate.Name == bakedName
            && candidate.GetComponent<TerrainComponent>() is { } terrain && terrain.IsValid()
            ? terrain
            : null;

    private static void CopyObjectProperties(GameObject source, GameObject target)
    {
        target.Transform.LocalPosition = source.Transform.LocalPosition;
        target.Transform.LocalRotation = source.Transform.LocalRotation;
        target.Transform.LocalScale = source.Transform.LocalScale;
        target.LayerIndex = source.LayerIndex;
        target.TagIndex = source.TagIndex;
        target.IsStatic = source.IsStatic;
    }

    private static void CopyTerrainSettings(TerrainComponent source, TerrainComponent target, TerrainData data)
    {
        target.Data = data;
        target.Material = source.Material;
        target.LODQuality = source.LODQuality;
        target.DetailDistance = source.DetailDistance;
        target.TreeDistance = source.TreeDistance;
        target.ShadowCasting = source.ShadowCasting;
        target.ReceiveShadows = source.ReceiveShadows;
    }
}
