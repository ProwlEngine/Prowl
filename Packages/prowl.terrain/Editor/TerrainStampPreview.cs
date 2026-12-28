// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;

using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

using TerrainPage = Prowl.Graphite.Rendering.TerrainPage;
using TerrainPageKey = Prowl.Graphite.Rendering.TerrainPageKey;

namespace Prowl.Editor.GUI.SceneView.Editors;

/// <summary>
/// Draws terrain stamps on the ground of one viewport for the scene tools that show them: outlines, the edges of paths,
/// and a label for each. Keep one per viewport in <see cref="SceneToolContext.State{T}"/>, as its labels wait for the overlay.
/// </summary>
internal sealed class TerrainStampPreview
{
    private const int EdgeSegments = 12;
    private const int Segments = EdgeSegments * 4;

    // The border of a whole terrain crosses many more hills than the edge of a stamp
    private const int BorderEdgeSegments = 96;

    // The lines drawn between two points of a path
    private const int Steps = 12;

    // How far lines stand off the ground, in metres, so they never sink into it
    private const float Lift = 0.2f;

    // How far around the middle of a selected object its move handles reach, in pixels
    private const float HandleReach = 90f;

    /// <summary>The half side of the box a mesh stamp without a mesh is shown and picked by, in metres.</summary>
    internal const float NoMeshReach = 2f;

    /// <summary>Dark whatever the editor's theme, as the ground behind can be any color.</summary>
    internal static Color32 LabelBackdrop { get; } = new(14, 16, 22, 205);
    private static readonly Color32 s_labelInk = new(240, 243, 248, 255);

    // How far a label moves from what it names before a line leads back to it, in pixels
    private const float LeaderFrom = 24f;

    // A label and what it names: a run of _anchors, above the highest of them on the screen or else beside the middle one
    private readonly record struct Label(int Start, int Count, bool Above, Float3? Handles, string Text, Color32 Color);

    private readonly List<Label> _labels = [];
    private readonly List<Float3> _anchors = [];
    private readonly List<(Float3 At, int Number)> _badges = [];
    private Float3? _handles;
    private Float3[] _points = [];
    private Float3[] _widths = [];
    private Float3[] _middle = [];
    private Float3[] _sides = [];
    private float[] _scales = [];
    private Float3[] _line = [];
    private (string Name, float Width, string Text) _pathLabel = ("", 0f, "");

    /// <summary>Starts a frame without any labels or badges.</summary>
    public void Begin()
    {
        _labels.Clear();
        _anchors.Clear();
        _badges.Clear();
    }

    /// <summary>Numbers a place in the world, such as a point of a path, beside it on the screen.</summary>
    public void AddBadge(Float3 at, int number) => _badges.Add((at, number));

    /// <summary>
    /// Draws a stamp as it lies on a terrain, or level where it has none. Its label keeps off move handles that stand
    /// at a place in the world, null for none.
    /// </summary>
    public void Draw(SceneDrawList draw, TerrainComponent? terrain, TerrainStampBase stamp, Float3? handles)
    {
        _handles = handles;
        Color32 color = ColorOf(stamp);
        Color32 soft = new(color.R, color.G, color.B, (byte)(color.A / 2));
        if (stamp is TerrainSplineStamp path)
            DrawPath(draw, terrain, path, color, soft);
        else if (stamp is TerrainMeshStamp mesh)
            DrawMesh(draw, terrain, mesh, color, soft);
        else if (stamp.CoversWholeTerrain)
            DrawEverywhere(draw, terrain, stamp, color);
        else if (stamp is TerrainAreaStamp area)
            DrawFootprint(draw, terrain, area, color, soft);
    }

    /// <summary>The color a stamp is drawn in, gray for one turned off.</summary>
    public static Color32 ColorOf(TerrainStampBase stamp) => stamp.EnabledInHierarchy
        ? EditorTheme.WithAlpha(TerrainStampGUI.ColorOf(stamp), 235)
        : EditorTheme.WithAlpha(EditorTheme.Ink400, 220);

    /// <summary>Draws the frame's labels and badges over everything else the viewport's tools have drawn.</summary>
    public void DrawLabels(SceneToolContext ctx, Quill.Canvas canvas)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null || _labels.Count + _badges.Count == 0)
            return;

        // Lines wait in the draw list until after the overlays, and would run across the text
        ctx.Draw.Replay(canvas);
        float fontSize = EditorTheme.FontSizeSmall;
        foreach (Label label in _labels)
        {
            Float2 ink = canvas.MeasureText(label.Text, fontSize, font);
            Float2 size = new(MathF.Ceiling(ink.X) + 32f, MathF.Ceiling(ink.Y) + 8f);
            Float2? handles = label.Handles is { } middle ? ctx.Handles.WorldToScreen(middle) : null;
            if (FindAnchor(ctx.Handles, label, size, handles) is not { } anchor)
                continue;
            Float2 corner = PlaceLabel(anchor, size, handles);
            Color32 color = new(label.Color.R, label.Color.G, label.Color.B, 255);
            if (Float2.Length(corner - CornerOver(anchor, size)) > LeaderFrom)
            {
                DrawLeader(canvas, corner + new Float2(size.X * 0.5f, size.Y), anchor, LabelBackdrop, 3f);
                DrawLeader(canvas, corner + new Float2(size.X * 0.5f, size.Y), anchor, color, 1f);
            }
            canvas.RoundedRectFilled(corner.X, corner.Y, size.X, size.Y, size.Y * 0.5f, LabelBackdrop);
            canvas.CircleFilled(corner.X + 13f, corner.Y + size.Y * 0.5f, 4f, color);
            canvas.DrawText(label.Text, corner.X + 22f, corner.Y + 4f, s_labelInk, fontSize, font);
        }

        // To the right of what they number, just low enough to clear a label over it
        foreach ((Float3 at, int number) in _badges)
        {
            if (ctx.Handles.WorldToScreen(at) is not { } point)
                continue;
            string text = number.ToString(CultureInfo.InvariantCulture);
            Float2 ink = canvas.MeasureText(text, fontSize, font);
            Float2 corner = new(MathF.Round(point.X + 11f), MathF.Round(point.Y - 11f)), size = new(MathF.Ceiling(ink.X) + 10f, MathF.Ceiling(ink.Y) + 2f);
            canvas.RoundedRectFilled(corner.X, corner.Y, size.X, size.Y, size.Y * 0.5f, LabelBackdrop);
            canvas.DrawText(text, corner.X + 5f, corner.Y + 1f, s_labelInk, fontSize, font);
        }
    }

    private static void DrawLeader(Quill.Canvas canvas, Float2 from, Float2 to, Color32 color, float thickness)
    {
        canvas.SetStrokeColor(color);
        canvas.SetStrokeWidth(thickness);
        canvas.BeginPath();
        canvas.MoveTo(from.X, from.Y);
        canvas.LineTo(to.X, to.Y);
        canvas.Stroke();
    }

    // Where on the screen a label points at. Beside a path that is its middle, unless the label would lie on the move
    // handles or out of view there: then it is the spot in view farthest from the handles. Null when none of it is in front.
    private Float2? FindAnchor(HandleContext view, in Label label, Float2 size, Float2? handles)
    {
        Float2? middle = view.WorldToScreen(_anchors[label.Start + label.Count / 2]);
        if (!label.Above && middle is { } at && IsInView(at) && !IsOnHandles(at, size, handles))
            return at;
        Float2? found = null;
        float best = float.MinValue;
        for (int i = label.Start; i < label.Start + label.Count; i++)
        {
            if (view.WorldToScreen(_anchors[i]) is not { } point || !IsInView(point))
                continue;
            float score = label.Above ? -point.Y : handles is { } away ? Float2.Length(point - away) : 0f;
            if (score > best)
                (found, best) = (point, score);
        }
        return found ?? middle;

        bool IsInView(Float2 point)
        {
            Float2 corner = CornerOver(point, size);
            return corner.X >= view.Viewport.Min.X && corner.Y >= view.Viewport.Min.Y && corner.X + size.X <= view.Viewport.Max.X && point.Y <= view.Viewport.Max.Y;
        }
    }

    /// <summary>The corner of a label centered over a place on the screen, moved above the move handles it would cover.</summary>
    internal static Float2 PlaceLabel(Float2 anchor, Float2 size, Float2? handles)
    {
        Float2 corner = CornerOver(anchor, size);
        return handles is { } middle && IsOnHandles(anchor, size, handles) ? corner with { Y = MathF.Round(middle.Y - HandleReach - size.Y) } : corner;
    }

    private static Float2 CornerOver(Float2 anchor, Float2 size) => new(MathF.Round(anchor.X - size.X * 0.5f), MathF.Round(anchor.Y - size.Y - 12f));

    private static bool IsOnHandles(Float2 anchor, Float2 size, Float2? handles) => handles is { } middle
        && MathF.Abs(anchor.X - middle.X) < size.X * 0.5f + HandleReach
        && MathF.Abs(CornerOver(anchor, size).Y + size.Y * 0.5f - middle.Y) < size.Y * 0.5f + HandleReach;

    private void AddLabel(ReadOnlySpan<Float3> anchors, bool above, string text, Color32 color)
    {
        _labels.Add(new Label(_anchors.Count, anchors.Length, above, _handles, text, color));
        _anchors.AddRange(anchors);
    }

    /// <summary>Draws a line over a dark one a pixel wider to either side, which sets it off from snow, fog and anything else as bright.</summary>
    internal static void DrawLine(SceneDrawList draw, ReadOnlySpan<Float3> points, Color32 color, float thickness, bool closed)
    {
        draw.Polyline(points, new Color32(LabelBackdrop.R, LabelBackdrop.G, LabelBackdrop.B, (byte)(color.A * 2 / 3)), thickness + 2f, closed);
        draw.Polyline(points, color, thickness, closed);
    }

    #region Footprints

    private void DrawEverywhere(SceneDrawList draw, TerrainComponent? terrain, TerrainStampBase stamp, Color32 color)
    {
        Float3 at = stamp.Transform.Position;
        if (terrain.IsValid())
        {
            Span<Float3> border = stackalloc Float3[BorderEdgeSegments * 4];
            for (int i = 0; i < border.Length; i++)
            {
                Float2 along = (BoxPoint(i, BorderEdgeSegments) + Float2.One) * (terrain.TerrainSize * 0.5f);
                border[i] = OnGround(terrain, terrain.TerrainToWorld(new Float3(along.X, 0f, along.Y)));
            }
            DrawLine(draw, border, color, 2f, closed: true);
        }
        AddLabel([OnGround(terrain, at)], above: false, $"{stamp.GameObject.Name}  whole terrain", color);
    }

    private void DrawFootprint(SceneDrawList draw, TerrainComponent? terrain, TerrainAreaStamp stamp, Color32 color, Color32 soft)
    {
        Span<Float3> outline = stackalloc Float3[Segments], inner = stackalloc Float3[Segments];
        FillOutline(terrain, stamp, 1f, outline);
        if (stamp is TerrainHoleStamp hole)
        {
            // The ground is cut only as far out as the fade leaves the stamp strong enough
            DrawLine(draw, outline, EditorTheme.WithAlpha(color, 80), 1f, closed: true);
            FillOutline(terrain, stamp, hole.GetCutScale(), inner);
            DrawLine(draw, inner, color, 2.5f, closed: true);
        }
        else
        {
            DrawLine(draw, outline, color, 2f, closed: true);
            if (stamp.FalloffShape != TerrainStampFalloff.None && stamp.Falloff > 0.01f && stamp.Falloff < 0.99f)
            {
                FillOutline(terrain, stamp, 1f - stamp.Falloff, inner);
                DrawLine(draw, inner, soft, 1.5f, closed: true);
            }
        }

        Float2 size = stamp.EffectiveSize;
        string label = $"{stamp.GameObject.Name}  {size.X:0} × {size.Y:0} m";
        Float3 head;
        if (stamp is TerrainHeightStamp height)
        {
            (Float3 foot, head) = Stem(terrain, height);
            DrawLine(draw, [foot, head], soft, 1.5f, closed: false);
            label += Describe(height);
        }
        else
        {
            head = OnGround(terrain, stamp.Transform.Position);
        }
        draw.Dot(head, color, 7f, HandleCap.Circle);
        AddLabel(outline, above: true, label, color);
    }

    // The box around the mesh rather than its outline, which the shaped ground itself shows
    private void DrawMesh(SceneDrawList draw, TerrainComponent? terrain, TerrainMeshStamp stamp, Color32 color, Color32 soft)
    {
        Span<Float3> outline = stackalloc Float3[Segments];
        AABB box = BoxOf(stamp, out bool found);
        if (found && stamp.SkirtWidth > 0.01f)
        {
            FillBox(terrain, box.Expanded(new Float3(stamp.SkirtWidth, 0f, stamp.SkirtWidth)), outline);
            DrawLine(draw, outline, soft, 1.5f, closed: true);
        }
        FillBox(terrain, box, outline);
        DrawLine(draw, outline, color, 2f, closed: true);
        draw.Dot(OnGround(terrain, box.Center), color, 7f, HandleCap.Circle);
        AddLabel(outline, above: true, found
            ? $"{stamp.GameObject.Name}  {box.Max.X - box.Min.X:0.#} × {box.Max.Z - box.Min.Z:0.#} m  {stamp.BlendMode}"
            : $"{stamp.GameObject.Name}  No mesh", color);
    }

    private static void FillBox(TerrainComponent? terrain, AABB box, Span<Float3> points)
    {
        for (int i = 0; i < points.Length; i++)
        {
            Float2 at = (BoxPoint(i, EdgeSegments) + Float2.One) * 0.5f;
            points[i] = OnGround(terrain, new Float3(box.Min.X + (box.Max.X - box.Min.X) * at.X, box.Center.Y, box.Min.Z + (box.Max.Z - box.Min.Z) * at.Y));
        }
    }

    // The box around a stamp's mesh, a small one where it stands without a mesh
    private static AABB BoxOf(TerrainMeshStamp stamp, out bool found)
    {
        found = stamp.TryGetWorldBounds(out AABB box);
        if (found)
            return box;
        Float3 at = stamp.Transform.Position, reach = new(NoMeshReach, 0f, NoMeshReach);
        return new AABB(at - reach, at + reach);
    }

    /// <summary>What a stamp does to the height of the ground, to end its label with.</summary>
    internal static string Describe(TerrainHeightStamp stamp)
    {
        float lift = stamp.BlendMode == TerrainStampBlendMode.Subtract ? -stamp.GetMiddleHeight() : stamp.GetMiddleHeight();
        return stamp.BlendMode switch
        {
            TerrainStampBlendMode.Add or TerrainStampBlendMode.Subtract => $"  {MathF.Abs(stamp.EffectiveHeight):0.#} m {(lift < 0f ? "deep" : "high")}",
            TerrainStampBlendMode.Multiply => "  Multiply",
            _ => $"  {stamp.BlendMode} {stamp.EffectiveHeight:0.#} m",
        };
    }

    private static void FillOutline(TerrainComponent? terrain, TerrainAreaStamp stamp, float scale, Span<Float3> points)
    {
        float level = stamp.Transform.Position.Y;
        for (int i = 0; i < points.Length; i++)
        {
            Float2 at = OutlinePoint(stamp, i, scale);
            points[i] = OnGround(terrain, new Float3(at.X, level, at.Y));
        }
    }

    /// <summary>Whether a place in the world is over the ground a stamp reaches, never for one over the whole terrain.</summary>
    internal static bool IsOver(TerrainStampBase stamp, Float3 at)
    {
        if (stamp.CoversWholeTerrain)
            return false;
        if (stamp is TerrainSplineStamp path)
            return path.TryFindNearest(at, out _, out float distance) && distance <= path.GetReach();
        if (stamp is TerrainMeshStamp)
            return ReachOf(stamp) is { } box && at.X >= box.Min.X && at.X <= box.Max.X && at.Z >= box.Min.Z && at.Z <= box.Max.Z;
        if (stamp is not TerrainAreaStamp area)
            return false;
        (float sin, float cos) = MathF.SinCos(area.YawRadians);
        Float3 away = at - area.Transform.Position;
        Float2 unit = new Float2(away.X * cos - away.Z * sin, away.X * sin + away.Z * cos) / (area.EffectiveSize * 0.5f);
        return area.FalloffShape == TerrainStampFalloff.Circular ? Float2.Length(unit) <= 1f : MathF.Abs(unit.X) <= 1f && MathF.Abs(unit.Y) <= 1f;
    }

    /// <summary>A point of the stamp's edge across the world's x and z, scaled about its middle: an ellipse where it fades in a circle, else a box.</summary>
    internal static Float2 OutlinePoint(TerrainAreaStamp stamp, int index, float scale)
    {
        Float2 unit;
        if (stamp.FalloffShape == TerrainStampFalloff.Circular)
        {
            (float y, float x) = MathF.SinCos(index * MathF.Tau / Segments);
            unit = new Float2(x, y);
        }
        else
        {
            unit = BoxPoint(index, EdgeSegments);
        }

        Float2 local = unit * stamp.EffectiveSize * (0.5f * scale);
        (float sin, float cos) = MathF.SinCos(stamp.YawRadians);
        Float3 center = stamp.Transform.Position;
        return new Float2(center.X + local.X * cos + local.Y * sin, center.Z - local.X * sin + local.Y * cos);
    }

    // A point around a box from -1 to 1, by so many to each of its sides
    private static Float2 BoxPoint(int index, int side)
    {
        float along = index % side * 2f / side - 1f;
        return (index / side) switch
        {
            0 => new Float2(along, -1f),
            1 => new Float2(1f, along),
            2 => new Float2(-along, 1f),
            _ => new Float2(-1f, -along),
        };
    }

    /// <summary>
    /// From the ground a stamp applies over, with the stamps before it, to the height the middle of its shape reaches for, no
    /// lower than the terrain goes. Starts at the stamp itself off the terrain.
    /// </summary>
    internal static (Float3 Foot, Float3 Head) Stem(TerrainComponent? terrain, TerrainHeightStamp stamp)
    {
        Float3 center = stamp.Transform.Position;
        float ground = terrain.IsValid() && terrain.TryGetHeightBeneath(stamp, center, out float beneath) ? beneath : center.Y;
        float head = stamp.BlendMode switch
        {
            TerrainStampBlendMode.Add => ground + stamp.GetMiddleHeight(),
            TerrainStampBlendMode.Subtract => ground - stamp.GetMiddleHeight(),
            TerrainStampBlendMode.Multiply => GroundAt(terrain, center.X, center.Z) ?? ground,
            _ => center.Y + stamp.GetMiddleHeight(),
        };
        if (terrain.IsValid())
            head = MathF.Max(head, terrain.Transform.Position.Y);
        return (new Float3(center.X, ground + Lift, center.Z), new Float3(center.X, head + Lift, center.Z));
    }

    #endregion

    #region Paths

    private void DrawPath(SceneDrawList draw, TerrainComponent? terrain, TerrainSplineStamp path, Color32 color, Color32 soft)
    {
        Spline middle = path.GetWorldPath(ref _points);
        if (middle.SegmentCount == 0)
            return;
        int count = Sample(middle, path.GetWidthScales(ref _widths));
        float half = path.Width * 0.5f;
        if (path.PaintLayer && Shows(TerrainTab.Paint))
            DrawSides(draw, terrain, count, middle.IsClosed, path.PaintWidth * 0.5f, path.PaintFalloff, EditorTheme.WithAlpha(EditorTheme.Amber400, 200), 1.5f);
        if (path.ClearDetails && Shows(TerrainTab.Details))
            DrawSides(draw, terrain, count, middle.IsClosed, path.ClearDetailsWidth * 0.5f, path.ClearDetailsFalloff, EditorTheme.WithAlpha(EditorTheme.Green400, 200), 1.5f);
        if (path.AffectHeight)
        {
            DrawSides(draw, terrain, count, middle.IsClosed, half, path.BankFalloff, soft, 1.5f);
            DrawSides(draw, terrain, count, middle.IsClosed, half, 0f, color, 2f);
        }
        DrawSide(draw, terrain, count, middle.IsClosed, 0f, 0f, color, 1.5f);

        if (_pathLabel.Name != path.GameObject.Name || _pathLabel.Width != path.Width)
            _pathLabel = (path.GameObject.Name, path.Width, $"{path.GameObject.Name}  {path.Width:0.#} m wide");
        AddLabel(_line.AsSpan(0, count), above: false, _pathLabel.Text, color);

        // A path that shapes no ground has no other edges to show how wide it is
        bool Shows(TerrainTab part) => !path.AffectHeight || TerrainStampGUI.HoveredPart == (path.Identifier, part);
    }

    // Fills the path's places, the level direction to its side and its width scales, returning how many there are
    private int Sample(Spline middle, Spline scales)
    {
        int lines = middle.SegmentCount * Steps, count = middle.IsClosed ? lines : lines + 1;
        if (_middle.Length < count)
            (_middle, _sides, _scales, _line) = (new Float3[count], new Float3[count], new float[count], new Float3[count]);
        Float3 side = Float3.Zero;
        for (int i = 0; i < count; i++)
        {
            float t = i / (float)lines;
            Float3 along = middle.EvaluateDerivative(t) with { Y = 0f };
            float length = Float3.Length(along);
            if (length > 1e-4f)
                side = new Float3(along.Z / length, 0f, -along.X / length);
            (_middle[i], _sides[i], _scales[i]) = (middle.Evaluate(t), side, scales.Evaluate(t).X);
        }
        return count;
    }

    private void DrawSides(SceneDrawList draw, TerrainComponent? terrain, int count, bool closed, float half, float beyond, Color32 color, float thickness)
    {
        DrawSide(draw, terrain, count, closed, half, beyond, color, thickness);
        DrawSide(draw, terrain, count, closed, -half, -beyond, color, thickness);
    }

    // A line along the path over the ground, off to its side by a width that scales with it and some metres that do not
    private void DrawSide(SceneDrawList draw, TerrainComponent? terrain, int count, bool closed, float half, float beyond, Color32 color, float thickness)
    {
        for (int i = 0; i < count; i++)
            _line[i] = OnGround(terrain, _middle[i] + _sides[i] * (half * _scales[i] + beyond));
        DrawLine(draw, _line.AsSpan(0, count), color, thickness, closed);
    }

    #endregion

    #region Bounds

    /// <summary>The box around a terrain's ground as it is drawn, null without data.</summary>
    public static AABB? BoundsOf(TerrainComponent? terrain)
    {
        if (terrain.IsNotValid() || terrain.Data.IsNotValid())
            return null;
        Float3 corner = terrain.Transform.Position;
        return OverGround(terrain, corner, corner + new Float3(terrain.TerrainSize, 0f, terrain.TerrainSize));
    }

    /// <summary>The box around the ground a stamp reaches, null for one that reaches none.</summary>
    public static AABB? BoundsOf(TerrainComponent? terrain, TerrainStampBase stamp)
    {
        if (stamp.CoversWholeTerrain)
            return BoundsOf(terrain);
        return ReachOf(stamp) is { } box ? OverGround(terrain, box.Min, box.Max) : null;
    }

    /// <summary>The box around where a stamp reaches seen from above, at the height it stands, null for a path without a stretch to run along.</summary>
    public static AABB? ReachOf(TerrainStampBase stamp)
    {
        if (stamp is TerrainSplineStamp path)
        {
            AABB? reach = null;
            Spline middle = path.GetWorldPath();
            float margin = path.GetReach();
            Float3 around = new(margin, 0f, margin);
            for (int i = 0, lines = middle.SegmentCount * Steps; i <= lines && lines > 0; i++)
            {
                Float3 at = middle.Evaluate(i / (float)lines);
                AABB spot = new(at - around, at + around);
                reach = reach is { } held ? held.Encapsulating(spot) : spot;
            }
            return reach;
        }
        if (stamp is TerrainMeshStamp mesh)
        {
            AABB box = BoxOf(mesh, out bool found);
            float skirt = MathF.Max(mesh.SkirtWidth, 0f);
            return found ? box.Expanded(new Float3(skirt, 0f, skirt)) : box;
        }
        if (stamp is not TerrainAreaStamp area)
            return null;

        // How far each side of the stamp, turned as it is, goes along the world's x and z
        (float sin, float cos) = MathF.SinCos(area.YawRadians);
        Float2 half = area.EffectiveSize * 0.5f;
        Float2 x = new(MathF.Abs(cos) * half.X, MathF.Abs(sin) * half.Y), z = new(MathF.Abs(sin) * half.X, MathF.Abs(cos) * half.Y);
        Float3 center = area.Transform.Position;
        Float3 extent = area.FalloffShape == TerrainStampFalloff.Circular ? new Float3(Float2.Length(x), 0f, Float2.Length(z)) : new Float3(x.X + x.Y, 0f, z.X + z.Y);
        return new AABB(center - extent, center + extent);
    }

    // As tall as the ground under a box seen from above, or as the box where there is none. Reads the finest samples for
    // small boxes so nearby hills do not widen framing, and falls back to quarter-page bounds for large ones.
    private static AABB OverGround(TerrainComponent? terrain, Float3 min, Float3 max)
    {
        const int ExactSampleLimit = 16384;
        if (terrain.IsNotValid() || terrain.EffectiveTerrain is not { } ground)
            return new AABB(min, max);
        Float3 from = terrain.WorldToTerrain(min), to = terrain.WorldToTerrain(max);
        float side = terrain.TerrainSize;
        if (to.X < 0f || to.Z < 0f || from.X > side || from.Z > side)
            return new AABB(min, max);

        double spacing = ground.Header.Spacing;
        int i0 = Math.Clamp((int)Math.Floor(from.X / spacing), 0, ground.Header.QuadsX);
        int i1 = Math.Clamp((int)Math.Ceiling(to.X / spacing), i0, ground.Header.QuadsX);
        int j0 = Math.Clamp((int)Math.Floor(from.Z / spacing), 0, ground.Header.QuadsZ);
        int j1 = Math.Clamp((int)Math.Ceiling(to.Z / spacing), j0, ground.Header.QuadsZ);
        long count = (long)(i1 - i0 + 1) * (j1 - j0 + 1);
        if (count <= ExactSampleLimit)
        {
            int length = (int)count;
            ushort[] buffer = ArrayPool<ushort>.Shared.Rent(length);
            try
            {
                ground.ReadHeightRegion(i0, j0, i1, j1, buffer.AsSpan(0, length));
                ushort minSample = ushort.MaxValue, maxSample = ushort.MinValue;
                foreach (ushort sample in buffer.AsSpan(0, length))
                {
                    if (sample < minSample) minSample = sample;
                    if (sample > maxSample) maxSample = sample;
                }
                double originY = terrain.Transform.Position.Y + ground.Header.Bottom;
                double unit = ground.Header.Range / 65535.0;
                return new AABB(min with { Y = (float)(originY + minSample * unit) }, max with { Y = (float)(originY + maxSample * unit) });
            }
            finally
            {
                ArrayPool<ushort>.Shared.Return(buffer);
            }
        }

        (int pagesX, int pagesZ) = ground.PagesAt(0);
        (int x0, int x1) = Quarters(from.X, to.X, pagesX);
        (int z0, int z1) = Quarters(from.Z, to.Z, pagesZ);
        // The ground only moves to where the terrain stands as it next updates
        double lift = terrain.Transform.Position.Y - ground.Position.Y;
        double low = double.MaxValue, high = double.MinValue;
        for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
                if (ground.TryGetQuarterBounds(new TerrainPageKey(0, x >> 1, z >> 1), ((z & 1) << 1) | (x & 1), out double bottom, out double top))
                    (low, high) = (Math.Min(low, bottom + lift), Math.Max(high, top + lift));
        return low > high ? new AABB(min, max) : new AABB(min with { Y = (float)low }, max with { Y = (float)high });

        // The first and last quarter page between two places along a side, counted from the terrain's corner
        (int First, int Last) Quarters(float start, float end, int pages)
        {
            double size = TerrainPage.Quads / 2 * ground.Header.Spacing;
            int first = Math.Clamp((int)Math.Floor(start / size), 0, pages * 2 - 1);
            return (first, Math.Clamp((int)Math.Ceiling(end / size) - 1, first, pages * 2 - 1));
        }
    }

    #endregion

    #region Ground

    // Just over the ground as it is drawn, or over the point itself off the terrain
    private static Float3 OnGround(TerrainComponent? terrain, Float3 at) => at with { Y = (GroundAt(terrain, at.X, at.Z) ?? at.Y) + Lift };

    /// <summary>The height of the ground as it is drawn at a place in the world, null off the terrain.</summary>
    internal static float? GroundAt(TerrainComponent? terrain, float x, float z) =>
        Locate(terrain, x, z) is { } uv ? terrain.Transform.Position.Y + terrain.GetInterpolatedHeight(uv.X, uv.Y) : null;

    // Where a world position lies across the terrain from 0 to 1, null off it or without data
    private static Float2? Locate(TerrainComponent? terrain, float x, float z)
    {
        if (terrain.IsNotValid() || terrain.Data.IsNotValid())
            return null;
        Float3 local = terrain.WorldToTerrain(new Float3(x, 0f, z)) / terrain.TerrainSize;
        return local.X >= 0f && local.X <= 1f && local.Z >= 0f && local.Z <= 1f ? new Float2(local.X, local.Z) : null;
    }

    #endregion
}
