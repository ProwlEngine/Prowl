// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime.Terrain;

/// <summary>A point a <see cref="TerrainSplineStamp"/> passes through.</summary>
[Serializable]
public sealed class TerrainSplinePoint
{
    [Tooltip("Point position relative to the path's object.")]
    public Float3 LocalPosition;

    [Tooltip("Multiplies the road or river width at this point.")]
    public float WidthScale = 1f;
}

/// <summary>The spot of a path nearest to a point: how far off it is, its height and width scale, and where along the path it is from 0 to 1.</summary>
internal readonly record struct SplineHit(float Distance, float Height, float WidthScale, float Along);

/// <summary>
/// A curve cut into short straight pieces, to search on any thread. It never changes, so evaluations holding the same one
/// are alike.
/// </summary>
internal sealed class SplinePath
{
    // Pieces are passed over a run at a time, and long paths take longer runs so neither count gets out of hand
    private const int ShortestRun = 8;

    private readonly record struct Piece(float X, float Y, float Z, float AlongX, float AlongY, float AlongZ, float InverseLengthSquared, float Scale, float Widening);
    private readonly record struct Run(Float2 Min, Float2 Max, float MinY, float MaxY, int Start, int End);

    private readonly Spline _path;
    private readonly Spline _widths;
    private readonly int _samples;
    private readonly Piece[] _pieces;
    private readonly Run[] _runs;

    /// <param name="path">The curve in the terrain's metres.</param>
    /// <param name="widths">Its width scale as X, by the same parameter.</param>
    /// <param name="samples">The pieces each stretch between two points is cut into.</param>
    public SplinePath(Spline path, Spline widths, int samples)
    {
        (_path, _widths, _samples) = (path, widths, samples);
        foreach (Float3 width in widths.ControlPoints)
            WidestScale = MathF.Max(WidestScale, width.X);

        _pieces = new Piece[path.SegmentCount * samples];
        Float3 from = path.Evaluate(0f);
        float scale = widths.Evaluate(0f).X;
        for (int i = 0; i < _pieces.Length; i++)
        {
            float t = (i + 1f) / _pieces.Length;
            Float3 to = path.Evaluate(t), along = to - from;
            float wide = widths.Evaluate(t).X, lengthSquared = along.X * along.X + along.Z * along.Z;
            _pieces[i] = new Piece(from.X, from.Y, from.Z, along.X, along.Y, along.Z, lengthSquared > 1e-12f ? 1f / lengthSquared : 0f, scale, wide - scale);
            (from, scale) = (to, wide);
        }

        int length = Math.Max(ShortestRun, (int)MathF.Sqrt(_pieces.Length));
        _runs = new Run[(_pieces.Length + length - 1) / length];
        Min = new Float2(float.MaxValue, float.MaxValue);
        Max = new Float2(float.MinValue, float.MinValue);
        for (int i = 0; i < _runs.Length; i++)
        {
            int start = i * length, end = Math.Min(start + length, _pieces.Length);
            Float2 min = new(float.MaxValue, float.MaxValue), max = new(float.MinValue, float.MinValue);
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            foreach (ref readonly Piece piece in _pieces.AsSpan(start, end - start))
            {
                min = new Float2(MathF.Min(min.X, MathF.Min(piece.X, piece.X + piece.AlongX)), MathF.Min(min.Y, MathF.Min(piece.Z, piece.Z + piece.AlongZ)));
                max = new Float2(MathF.Max(max.X, MathF.Max(piece.X, piece.X + piece.AlongX)), MathF.Max(max.Y, MathF.Max(piece.Z, piece.Z + piece.AlongZ)));
                float endY = piece.Y + piece.AlongY;
                minY = MathF.Min(minY, MathF.Min(piece.Y, endY));
                maxY = MathF.Max(maxY, MathF.Max(piece.Y, endY));
            }
            _runs[i] = new Run(min, max, minY, maxY, start, end);
            Min = new Float2(MathF.Min(Min.X, min.X), MathF.Min(Min.Y, min.Y));
            Max = new Float2(MathF.Max(Max.X, max.X), MathF.Max(Max.Y, max.Y));
        }
    }

    /// <summary>The largest width scale anywhere along the path.</summary>
    public float WidestScale { get; }

    /// <summary>The lowest x and z the path reaches.</summary>
    public Float2 Min { get; }

    /// <summary>The highest x and z the path reaches.</summary>
    public Float2 Max { get; }

    /// <summary>How many straight-piece runs the path is grouped into.</summary>
    public int RunCount => _runs.Length;

    /// <summary>The terrain samples within <paramref name="reach"/> metres of one run along the path, with its vertical bounds.</summary>
    public CellRect RunCells(int run, in StampGrid grid, float reach, out float minY, out float maxY)
    {
        ref readonly Run r = ref _runs[run];
        (minY, maxY) = (r.MinY, r.MaxY);
        Float2 margin = new(reach, reach);
        return grid.CellsOver(r.Min - margin, r.Max + margin);
    }

    /// <summary>Whether the path is the one a stamp's points make as they stand.</summary>
    public bool IsOf(TerrainSplineStamp stamp, Float3 origin)
    {
        if (_path.ControlPoints.Length != stamp.Points.Count || _path.IsClosed != stamp.IsLoop || _samples != stamp.Samples)
            return false;
        Float4x4 toWorld = stamp.Transform.LocalToWorldMatrix;
        for (int i = 0; i < stamp.Points.Count; i++)
            if (TerrainSplineStamp.Place(stamp.Points[i], toWorld, origin) != _path.ControlPoints[i] || TerrainSplineStamp.WidthOf(stamp.Points[i]) != _widths.ControlPoints[i].X)
                return false;
        return true;
    }

    /// <summary>
    /// Adds the samples of a terrain within reach of the path, leaving out the runs another path has just alike. Whatever
    /// is nearest to one of those there is still nearest unless a run that did change comes closer.
    /// </summary>
    public void AddCells(in StampGrid grid, float reach, SplinePath? shared, CellRegion cells)
    {
        for (int i = 0; i < _runs.Length; i++)
            if (shared == null || !HasRunOf(shared, i))
                cells.Add(RunCells(i, grid, reach, out _, out _));
    }

    private bool HasRunOf(SplinePath other, int run)
    {
        if (run >= other._runs.Length || _runs[run] != other._runs[run])
            return false;
        Run current = _runs[run];
        return _pieces.AsSpan(current.Start, current.End - current.Start).SequenceEqual(other._pieces.AsSpan(current.Start, current.End - current.Start));
    }

    /// <summary>Finds the spot of the path nearest to a point seen from above, false when none is within reach.</summary>
    public bool TryFindNearest(float x, float z, float reach, out SplineHit hit)
    {
        float nearest = reach * reach, foundAlong = 0f;
        int found = -1;
        foreach (ref readonly Run run in _runs.AsSpan())
        {
            float outX = MathF.Max(MathF.Max(run.Min.X - x, x - run.Max.X), 0f), outZ = MathF.Max(MathF.Max(run.Min.Y - z, z - run.Max.Y), 0f);
            if (!(outX * outX + outZ * outZ < nearest))
                continue;
            for (int i = run.Start; i < run.End; i++)
            {
                ref readonly Piece piece = ref _pieces[i];
                float dx = x - piece.X, dz = z - piece.Z;
                float along = Math.Clamp((dx * piece.AlongX + dz * piece.AlongZ) * piece.InverseLengthSquared, 0f, 1f);
                dx -= piece.AlongX * along;
                dz -= piece.AlongZ * along;
                float distance = dx * dx + dz * dz;
                if (distance < nearest)
                    (nearest, found, foundAlong) = (distance, i, along);
            }
        }
        if (found < 0)
        {
            hit = default;
            return false;
        }
        ref readonly Piece on = ref _pieces[found];
        hit = new SplineHit(MathF.Sqrt(nearest), on.Y + on.AlongY * foundAlong, on.Scale + on.Widening * foundAlong, (found + foundAlong) / _pieces.Length);
        return true;
    }
}

/// <summary>
/// Lays a road, track, river or moat along a curve over the terrain it is placed under, without altering the terrain's
/// own data: shapes the ground, paints it and clears the grass from it. Each point's height is the height of the path.
/// </summary>
[AddComponentMenu("Terrain/Path Stamp")]
[ComponentIcon("\uf018")] // Road
public class TerrainSplineStamp : TerrainStampBase
{
    /// <summary>The lowest <see cref="Smoothness"/> that makes a difference.</summary>
    public const int MinSmoothness = 2;

    /// <summary>The highest <see cref="Smoothness"/> that makes a difference.</summary>
    public const int MaxSmoothness = 64;

    [Tooltip("The points the path runs through, in order. It needs at least two.")]
    public List<TerrainSplinePoint> Points = [];

    [Tooltip("Joins the end of the path back to its start, such as for a race track or a moat. Needs at least three points.")]
    public bool Loop;

    [Tooltip("How smoothly the path bends between two points. Higher is smoother.")]
    public int Smoothness = 16;

    [Tooltip("Shapes the ground to the height of the path.")]
    public bool AffectHeight = true;

    [Tooltip("How the path combines its height with the ground underneath it.")]
    public TerrainStampBlendMode HeightBlendMode = TerrainStampBlendMode.Set;

    [Tooltip("Width in metres of the level middle of the road or river bed.")]
    public float Width = 8f;

    [Tooltip("How many metres the slope on each side takes to meet the ground around it.")]
    public float BankFalloff = 6f;

    [Tooltip("Raises or lowers the path from its points, in metres. Below zero sinks it, such as for a river bed.")]
    public float HeightOffset;

    [Tooltip("How strongly the path changes the height of the ground, from no effect to full strength.")]
    public float Strength = 1f;

    [Tooltip("Paints a material layer along the path.")]
    public bool PaintLayer;

    [Tooltip("The material layer to paint.")]
    public int LayerIndex;

    [Tooltip("Width in metres of the fully painted strip.")]
    public float PaintWidth = 8f;

    [Tooltip("How many metres the paint takes to fade out on each side.")]
    public float PaintFalloff = 3f;

    [Tooltip("How strongly the layer covers what is painted beneath it, from not at all to completely.")]
    public float PaintStrength = 1f;

    [Tooltip("Clears all grass and details along the path.")]
    public bool ClearDetails;

    [Tooltip("Width in metres of the fully cleared strip.")]
    public float ClearDetailsWidth = 9f;

    [Tooltip("How many metres the grass takes to grow back in on each side.")]
    public float ClearDetailsFalloff = 2f;

    // Kept until the path changes, as it is asked for every frame, along with the place it is measured from
    [NonSerialized] private SplinePath? _path;
    [NonSerialized] private Float3 _pathOrigin;

    internal override Texture2D? PatternImage => null;

    /// <summary>Whether the path joins back up with its start, which takes three points.</summary>
    public bool IsLoop => Loop && Points.Count > 2;

    internal int Samples => Math.Clamp(Smoothness, MinSmoothness, MaxSmoothness);

    /// <summary>The path in the world, running along its parameter from 0 to 1. Without any segments for fewer than two points.</summary>
    public Spline GetWorldPath() { Float3[] p = []; return GetWorldPath(ref p); }

    /// <summary>As <see cref="GetWorldPath()"/>, held in an array to pass again so that asking every frame allocates nothing. The next call changes it.</summary>
    public Spline GetWorldPath(ref Float3[] points) => GetPath(Float3.Zero, ref points);

    /// <summary>What the widths are multiplied by along the path, as X by the parameter <see cref="GetWorldPath()"/> goes by.</summary>
    public Spline GetWidthScales() { Float3[] s = []; return GetWidthScales(ref s); }

    /// <summary>As <see cref="GetWidthScales()"/>, held in an array to pass again so that asking every frame allocates nothing. The next call changes it.</summary>
    public Spline GetWidthScales(ref Float3[] scales)
    {
        if (scales.Length != Points.Count)
            scales = new Float3[Points.Count];
        for (int i = 0; i < scales.Length; i++)
            scales[i] = new Float3(WidthOf(Points[i]), 0f, 0f);
        // At full tension each stretch eases from one point to the next, so the path is never wider than its points make it
        return Spline.CreateCatmullRom(scales, IsLoop, tension: 1f);
    }

    /// <summary>
    /// Finds where along the path, from 0 to 1, is nearest to a point in the world seen from above, and how many metres
    /// off that is. False for fewer than two points.
    /// </summary>
    public bool TryFindNearest(Float3 worldPoint, out float along, out float distance)
    {
        along = distance = 0f;
        // Measured from wherever the path is kept from, as another place would have the terrain make its own anew
        Float3 at = worldPoint - _pathOrigin;
        if (Points.Count < 2 || !PathFrom(_pathOrigin).TryFindNearest(at.X, at.Z, float.PositiveInfinity, out SplineHit hit))
            return false;
        (along, distance) = (hit.Along, hit.Distance);
        return true;
    }

    // The path as it stands, measured from a place in the world. It needs two points.
    private SplinePath PathFrom(Float3 origin)
    {
        if (_path == null || !_path.IsOf(this, origin))
        {
            Float3[] points = [];
            (_path, _pathOrigin) = (new SplinePath(GetPath(origin, ref points), GetWidthScales(), Samples), origin);
        }
        return _path;
    }

    // Without tension the curve passes smoothly through its points
    private Spline GetPath(Float3 origin, ref Float3[] points)
    {
        if (points.Length != Points.Count)
            points = new Float3[Points.Count];
        Float4x4 toWorld = Transform.LocalToWorldMatrix;
        for (int i = 0; i < points.Length; i++)
            points[i] = Place(Points[i], toWorld, origin);
        return Spline.CreateCatmullRom(points, IsLoop, tension: 0f);
    }

    internal static Float3 Place(TerrainSplinePoint point, Float4x4 toWorld, Float3 origin) => Float4x4.TransformPoint(point.LocalPosition, toWorld) - origin;

    internal static float WidthOf(TerrainSplinePoint point) => MathF.Max(point.WidthScale, 0f);

    /// <summary>The most metres to either side of its middle the path changes the ground, its paint or its grass.</summary>
    public float GetReach()
    {
        float widest = 0f, reach = 0f;
        foreach (TerrainSplinePoint point in Points)
            widest = MathF.Max(widest, WidthOf(point));
        if (AffectHeight)
            reach = GetReach(HalfOf(Width), widest, FadeOf(BankFalloff));
        if (PaintLayer)
            reach = MathF.Max(reach, GetReach(HalfOf(PaintWidth), widest, FadeOf(PaintFalloff)));
        if (ClearDetails)
            reach = MathF.Max(reach, GetReach(HalfOf(ClearDetailsWidth), widest, FadeOf(ClearDetailsFalloff)));
        return reach;
    }

    internal static float GetReach(float half, float widest, float fade) => half * widest + fade;

    private static float HalfOf(float width) => FadeOf(width) * 0.5f;
    private static float FadeOf(float fade) => MathF.Max(fade, 0f);

    internal override bool Snapshot(in StampGrid grid, StampSet set)
    {
        if (Points.Count < 2)
            return false;

        SplinePath path = PathFrom(grid.Origin);
        bool changes = false;
        if (AffectHeight && TryGetStrip(grid, path, Width, BankFalloff, ClampedFalloffCurve, out StampFootprint bed))
        {
            set.Heights.Add(new HeightEval
            {
                Footprint = bed,
                BlendMode = HeightBlendMode,
                Elevation = 0f,
                Height = HeightOffset,
                Strength = Math.Clamp(Strength, 0f, 1f),
            });
            changes = true;
        }
        if (PaintLayer && grid.Layers > 1 && TryGetStrip(grid, path, PaintWidth, PaintFalloff, 1f, out StampFootprint paint))
        {
            set.Splats.Add(new SplatEval(Cover(paint), Math.Clamp(LayerIndex, 0, grid.Layers - 1), Math.Clamp(PaintStrength, 0f, 1f)));
            changes = true;
        }
        if (ClearDetails && grid.Details > 0 && TryGetStrip(grid, path, ClearDetailsWidth, ClearDetailsFalloff, 1f, out StampFootprint cleared))
        {
            set.Details.Add(new DetailEval(Cover(cleared), TerrainDetailStampMode.ClearAll, Prototype: 0, Density: 0f, Strength: 1f, RequiredLayer: -1));
            changes = true;
        }
        return changes;

        static StampCoverage Cover(StampFootprint strip) => new() { Footprint = strip, Mask = default, Image = null, InvertImage = false };
    }

    // The ground within a width of the path and the fade either side of it, false when none of it is on the terrain
    private static bool TryGetStrip(in StampGrid grid, SplinePath path, float width, float fade, float curve, out StampFootprint strip)
    {
        float half = HalfOf(width);
        fade = FadeOf(fade);
        float reach = GetReach(half, path.WidestScale, fade);
        Float2 margin = new(reach, reach);
        strip = s_everywhere with
        {
            Everywhere = false,
            FalloffShape = TerrainStampFalloff.Box,
            Falloff = 1f,
            FalloffCurve = curve,
            Path = path,
            PathHalfWidth = half,
            PathFade = fade,
            Bounds = grid.CellsOver(path.Min - margin, path.Max + margin),
        };
        return !strip.Bounds.IsEmpty;
    }
}
