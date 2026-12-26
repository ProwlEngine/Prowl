// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers;

using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime.Terrain;

/// <summary>Which side of its mesh a <see cref="TerrainMeshStamp"/> shapes the ground to.</summary>
public enum TerrainMeshSurface
{
    /// <summary>The highest surface over each spot, such as for a rock or a ramp.</summary>
    Top,

    /// <summary>The lowest surface over each spot, such as for the underside of a hull.</summary>
    Bottom,
}

/// <summary>
/// Shapes the terrain it is placed under to a mesh seen from straight above, however that is moved, turned or scaled, without
/// altering the terrain's own data. Of what every stamp has, <see cref="TerrainStampBase.Size"/>,
/// <see cref="TerrainStampBase.FalloffShape"/> and <see cref="TerrainStampBase.Falloff"/> do nothing here, as the mesh has its
/// own outline and the skirt its own width. <see cref="TerrainStampBase.FalloffCurve"/> sets how quickly the skirt fades.
/// </summary>
[AddComponentMenu("Terrain/Mesh Stamp")]
[ComponentIcon("\uf1b2")] // Cube
public class TerrainMeshStamp : TerrainStampBase
{
    [Tooltip("Mesh whose shape is projected onto the terrain. Leave empty to use a Mesh Renderer on the same object.")]
    public Mesh? Mesh;

    [Tooltip("Whether the ground follows the highest or lowest surface of the mesh.")]
    public TerrainMeshSurface Surface = TerrainMeshSurface.Top;

    [Tooltip("How the projected mesh heights combine with the terrain underneath.")]
    public TerrainStampBlendMode BlendMode = TerrainStampBlendMode.Max;

    [Tooltip("Raises or lowers the projected surface in metres.")]
    public float HeightOffset;

    [Tooltip("How strongly this stamp changes the terrain, from no effect to full strength.")]
    public float Strength = 1f;

    [Tooltip("Width in metres of the smooth transition blended around the outside of the mesh.")]
    public float SkirtWidth = 4f;

    // The box around a mesh as it stood at one moment, null for one without a vertex to put a box around
    private readonly record struct WorldBox(Mesh Mesh, uint Version, Float4x4 ToWorld, AABB? Box);

    // The lowest and highest place of a projection, null for one over no sample
    private readonly record struct Extremes(MeshProjection Of, (Float3 Lowest, Float3 Highest)? Places);

    // Kept until the mesh or the stamp changes, as all are asked for every frame
    [NonSerialized, NotHeld] private MeshProjection? _projection;
    [NonSerialized, NotHeld] private Extremes? _extremes;
    [NonSerialized, NotHeld] private WorldBox? _worldBox;

    /// <summary>The mesh the stamp projects: its own, else that of a <see cref="MeshRenderer"/> on the same object. Null without either.</summary>
    public Mesh? ResolvedMesh
    {
        get
        {
            if (Mesh.IsValid())
                return Mesh;
            MeshRenderer? renderer = GetComponent<MeshRenderer>();
            return renderer.IsValid() && renderer.Mesh.IsValid() ? renderer.Mesh : null;
        }
    }

    /// <summary>The box around the mesh's vertices as they stand in the world, without its skirt. False while there is no loaded mesh with any.</summary>
    public bool TryGetWorldBounds(out AABB bounds)
    {
        bounds = default;
        Mesh? mesh = ResolvedMesh;
        // Reading anything of a mesh that is not loaded would wait for it to be
        if (mesh.IsNotValid() || !mesh.IsLoaded)
        {
            _worldBox = null;
            return false;
        }
        Float4x4 toWorld = Transform.LocalToWorldMatrix;
        if (_worldBox is not { } kept || !ReferenceEquals(kept.Mesh, mesh) || kept.Version != mesh.Version || kept.ToWorld != toWorld)
            _worldBox = kept = new WorldBox(mesh, mesh.Version, toWorld, MeshProjection.BoxOf(mesh.Vertices, toWorld));
        bounds = kept.Box ?? default;
        return kept.Box.HasValue;
    }

    /// <summary>
    /// Where in the world the mesh is lowest and highest over the height samples of a terrain, without the height offset. Goes
    /// by its skirt where only that reaches the terrain. False where neither is over a sample, so the stamp changes nothing.
    /// </summary>
    public bool TryGetExtremes(TerrainComponent terrain, out Float3 lowest, out Float3 highest)
    {
        lowest = highest = default;
        TerrainData? data = terrain.Data;
        if (data.IsNotValid())
            return false;
        StampGrid grid = TerrainStampStack.GridOf(data, terrain.Transform.Position);
        MeshProjection? projection = Project(grid);
        if (projection == null)
            return false;
        if (_extremes is not { } kept || !ReferenceEquals(kept.Of, projection))
            _extremes = kept = new Extremes(projection, projection.FindExtremes());
        if (kept.Places is not { } places)
            return false;
        Float3 corner = grid.Origin with { Y = Transform.Position.Y };
        (lowest, highest) = (corner + places.Lowest, corner + places.Highest);
        return true;
    }

    internal override Texture2D? PatternImage => null;

    internal override void EnsureAssetsLoaded()
    {
        Mesh? mesh = ResolvedMesh;
        if (mesh.IsValid())
            mesh.Load();
    }

    internal override bool Snapshot(in StampGrid grid, StampSet set)
    {
        MeshProjection? projection = Project(grid);
        if (projection == null)
            return false;
        CellRect bounds = projection.Bounds.Intersect(grid.Cells);
        if (bounds.IsEmpty)
            return false;

        set.Heights.Add(new HeightEval
        {
            Footprint = s_everywhere with { Bounds = bounds },
            Source = TerrainStampSource.Plateau,
            BlendMode = BlendMode,
            Elevation = Transform.Position.Y - grid.Origin.Y,
            Height = HeightOffset,
            Strength = Math.Clamp(Strength, 0f, 1f),
            Mesh = projection,
        });
        return true;
    }

    // The mesh over a terrain's samples, null while there is none loaded. How high the stamp and the terrain stand is left out
    // of it, so lifting either projects nothing anew.
    private MeshProjection? Project(in StampGrid grid)
    {
        Mesh? mesh = ResolvedMesh;
        if (mesh.IsNotValid())
        {
            _projection = null;
            return null;
        }
        if (!mesh.IsLoaded)
        {
            mesh.RequestLoad();
            return null;
        }

        Float4x4 toWorld = Transform.LocalToWorldMatrix;
        toWorld.C3.Y = 0f;
        MeshProjection.Inputs inputs = new(mesh, mesh.Version, toWorld, grid with { Origin = grid.Origin with { Y = 0f } }, Surface, MathF.Max(SkirtWidth, 0f), Math.Clamp(FalloffCurve, 0.25f, 4f));
        if (_projection == null || !_projection.IsOf(inputs))
            _projection = new MeshProjection(inputs);
        return _projection;
    }
}

/// <summary>
/// The heights of a mesh seen from straight above at the samples of a terrain, and how strongly each applies: in full under
/// the mesh, fading out over the skirt around it. In metres from the terrain's corner and above the stamp's object. Never
/// changes once made, so any thread may read it.
/// </summary>
internal sealed class MeshProjection
{
    /// <summary>Everything a projection is worked out from. Two that are equal give the same one.</summary>
    public readonly record struct Inputs(Mesh Mesh, uint Version, Float4x4 ToWorld, StampGrid Grid, TerrainMeshSurface Surface, float SkirtWidth, float FalloffCurve);

    // How far past a triangle's edge, as a share of the triangle, still counts as inside, so none is lost between two that share it
    private const float EdgeSlack = 1e-5f;

    // How far from a sample still counts as on it, in samples, as metres do not divide back into whole ones exactly
    private const float SampleSlack = 1e-3f;

    // An offset not known yet
    private const int Unset = int.MinValue;

    private readonly Inputs _inputs;
    private readonly float[] _heights = [];
    private readonly float[] _weights = [];

    /// <summary>
    /// The samples the mesh and its skirt can reach, empty where the mesh is over none. Goes past the terrain's own by as much
    /// as the skirt is wide, as a mesh out there still has one that reaches in.
    /// </summary>
    public CellRect Bounds { get; }

    /// <summary>The height of the lowest corner of the mesh's triangles.</summary>
    public float MinY { get; }

    public MeshProjection(in Inputs inputs)
    {
        _inputs = inputs;
        Bounds = CellRect.Empty;
        Float3[] source = inputs.Mesh.Vertices;
        Float3[] vertices = ArrayPool<Float3>.Shared.Rent(source.Length);
        try
        {
            Float3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
            for (int i = 0; i < source.Length; i++)
            {
                Float3 at = Float4x4.TransformPoint(source[i], inputs.ToWorld) - inputs.Grid.Origin;
                vertices[i] = at;
                if (IsFinite(at))
                    (min, max) = (Maths.Min(min, at), Maths.Max(max, at));
            }
            if (min.X > max.X)
                return;
            // No further out than the terrain is wide, which the widest skirt would take without end
            CellRect cells = inputs.Grid.Cells;
            int reach = (int)MathF.Min(MathF.Ceiling(inputs.SkirtWidth / inputs.Grid.Spacing), Math.Max(cells.Width, cells.Depth));
            StampGrid around = inputs.Grid with { Cells = new CellRect(cells.I0 - reach, cells.J0 - reach, cells.I1 + reach, cells.J1 + reach) };
            Float2 margin = new(inputs.SkirtWidth, inputs.SkirtWidth);
            CellRect bounds = around.CellsOver(new Float2(min.X, min.Z) - margin, new Float2(max.X, max.Z) + margin);
            if (bounds.IsEmpty)
                return;

            float[] heights = new float[bounds.Width * bounds.Depth], weights = new float[heights.Length];
            if (!RasterizeMesh(inputs, vertices.AsSpan(0, source.Length), bounds, heights, weights, out float minY))
                return;
            if (inputs.SkirtWidth > 1e-4f)
                AddSkirt(inputs, bounds, heights, weights);
            (Bounds, MinY, _heights, _weights) = (bounds, minY, heights, weights);
        }
        finally
        {
            ArrayPool<Float3>.Shared.Return(vertices);
        }
    }

    public bool IsOf(in Inputs inputs) => _inputs == inputs;

    /// <summary>The box around some vertices once they are moved, null where none of them is anywhere.</summary>
    public static AABB? BoxOf(ReadOnlySpan<Float3> vertices, Float4x4 toWorld)
    {
        Float3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (Float3 vertex in vertices)
        {
            Float3 at = Float4x4.TransformPoint(vertex, toWorld);
            if (IsFinite(at))
                (min, max) = (Maths.Min(min, at), Maths.Max(max, at));
        }
        return min.X > max.X ? null : new AABB(min, max);
    }

    /// <summary>
    /// The height of the mesh at a point in metres from the terrain's corner, blended between the samples around it that have
    /// one, and how strongly it applies there. A weight of 0 is off the mesh and its skirt.
    /// </summary>
    public void Sample(float localX, float localZ, out float height, out float weight)
    {
        height = weight = 0f;
        float x = localX / _inputs.Grid.Spacing - Bounds.I0, z = localZ / _inputs.Grid.Spacing - Bounds.J0;
        int width = Bounds.Width, depth = Bounds.Depth;

        // The ground is worked out at the samples themselves, all but where something asks for a place in between
        float nearestX = MathF.Round(x), nearestZ = MathF.Round(z);
        if (MathF.Abs(x - nearestX) < SampleSlack && MathF.Abs(z - nearestZ) < SampleSlack)
        {
            int i = (int)nearestX, j = (int)nearestZ;
            if ((uint)i < (uint)width && (uint)j < (uint)depth)
                (height, weight) = (_heights[j * width + i], _weights[j * width + i]);
            return;
        }

        int i0 = (int)MathF.Floor(x), j0 = (int)MathF.Floor(z);
        float alongX = x - i0, alongZ = z - j0, covered = 0f;
        for (int corner = 0; corner < 4; corner++)
        {
            int i = i0 + (corner & 1), j = j0 + (corner >> 1);
            if ((uint)i >= (uint)width || (uint)j >= (uint)depth || _weights[j * width + i] <= 0f)
                continue;
            float share = ((corner & 1) == 0 ? 1f - alongX : alongX) * (corner >> 1 == 0 ? 1f - alongZ : alongZ);
            height += _heights[j * width + i] * share;
            weight += _weights[j * width + i] * share;
            covered += share;
        }
        if (covered > 0f)
            height /= covered;
    }

    /// <summary>
    /// The lowest and highest place of the mesh over the terrain, or of its skirt where only that is over it. Null where
    /// neither is. Goes through every sample each time.
    /// </summary>
    public (Float3 Lowest, Float3 Highest)? FindExtremes() => FindExtremes(1f) ?? FindExtremes(float.Epsilon);

    // Of the samples that apply at least so much. Among those as high as each other the one that applies most, as a skirt is
    // as high as the edge it starts from.
    private (Float3 Lowest, Float3 Highest)? FindExtremes(float atLeast)
    {
        CellRect cells = Bounds.Intersect(_inputs.Grid.Cells);
        int lowest = -1, highest = -1;
        for (int j = cells.J0; j <= cells.J1; j++)
        {
            int row = (j - Bounds.J0) * Bounds.Width - Bounds.I0;
            for (int at = row + cells.I0; at <= row + cells.I1; at++)
            {
                if (_weights[at] < atLeast)
                    continue;
                if (lowest < 0 || _heights[at] < _heights[lowest] || _heights[at] == _heights[lowest] && _weights[at] > _weights[lowest])
                    lowest = at;
                if (highest < 0 || _heights[at] > _heights[highest] || _heights[at] == _heights[highest] && _weights[at] > _weights[highest])
                    highest = at;
            }
        }
        return lowest < 0 ? null : (PlaceOf(lowest), PlaceOf(highest));

        Float3 PlaceOf(int at) => new((Bounds.I0 + at % Bounds.Width) * _inputs.Grid.Spacing, _heights[at], (Bounds.J0 + at / Bounds.Width) * _inputs.Grid.Spacing);
    }

    // Puts the mesh's triangles over the samples, false when they are over none. A mesh that is being edited can have indices
    // past its vertices for a moment, and one without indices has its vertices three by three. The lowest corner is that of
    // any triangle, walls included, but not of vertices no triangle uses.
    private static bool RasterizeMesh(in Inputs inputs, ReadOnlySpan<Float3> vertices, CellRect bounds, float[] heights, float[] weights, out float minY)
    {
        minY = float.PositiveInfinity;
        Mesh mesh = inputs.Mesh;
        uint[] indices = mesh.Indices;
        bool any = false;
        for (int s = 0; s < mesh.SubMeshCount; s++)
        {
            SubMeshDescriptor part = mesh.GetSubMesh(s);
            if (part.Topology != Topology.Triangles)
                continue;
            int corners = indices.Length > 0 ? indices.Length : vertices.Length;
            int count = indices.Length == 0 && part.IndexCount == 0 ? corners : part.IndexCount;
            for (int i = part.IndexStart, end = Math.Min(part.IndexStart + count, corners); i + 2 < end; i += 3)
            {
                (uint ia, uint ib, uint ic) = indices.Length > 0 ? (indices[i], indices[i + 1], indices[i + 2]) : ((uint)i, (uint)i + 1, (uint)i + 2);
                if (Math.Max(ia, Math.Max(ib, ic)) >= (uint)vertices.Length)
                    continue;
                (Float3 a, Float3 b, Float3 c) = (vertices[(int)ia], vertices[(int)ib], vertices[(int)ic]);
                if (!IsFinite(a) || !IsFinite(b) || !IsFinite(c))
                    continue;
                minY = MathF.Min(minY, MathF.Min(a.Y, MathF.Min(b.Y, c.Y)));
                any |= RasterizeTriangle(a, b, c, inputs, bounds, heights, weights);
            }
        }
        return any;
    }

    // Both sides of a triangle count, so a sheet can lie either way up and a mirrored mesh keeps its shape
    private static bool RasterizeTriangle(Float3 a, Float3 b, Float3 c, in Inputs inputs, CellRect bounds, float[] heights, float[] weights)
    {
        // Measured from a corner of the triangle, as places far from the terrain's corner leave a float too little to work with
        Float3 ab = b - a, ac = c - a;
        // Twice the area seen from above, below 0 for a triangle wound the other way, which dividing by it evens out
        float area = ab.X * ac.Z - ab.Z * ac.X;
        if (!(MathF.Abs(area) >= 1e-8f))
            return false;

        float spacing = inputs.Grid.Spacing, perArea = 1f / area;
        CellRect under = new CellRect(
            (int)MathF.Ceiling(MathF.Min(a.X, MathF.Min(b.X, c.X)) / spacing - SampleSlack),
            (int)MathF.Ceiling(MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) / spacing - SampleSlack),
            (int)MathF.Floor(MathF.Max(a.X, MathF.Max(b.X, c.X)) / spacing + SampleSlack),
            (int)MathF.Floor(MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) / spacing + SampleSlack)).Intersect(bounds);
        bool top = inputs.Surface == TerrainMeshSurface.Top, any = false;
        for (int j = under.J0; j <= under.J1; j++)
        {
            float z = j * spacing - a.Z;
            for (int i = under.I0; i <= under.I1; i++)
            {
                float x = i * spacing - a.X;
                float towardB = (x * ac.Z - z * ac.X) * perArea, towardC = (z * ab.X - x * ab.Z) * perArea;
                if (towardB < -EdgeSlack || towardC < -EdgeSlack || towardB + towardC > 1f + EdgeSlack)
                    continue;
                float y = a.Y + ab.Y * towardB + ac.Y * towardC;
                int at = (j - bounds.J0) * bounds.Width + i - bounds.I0;
                if (weights[at] == 0f || (top ? y > heights[at] : y < heights[at]))
                    (heights[at], weights[at]) = (y, 1f);
                any = true;
            }
        }
        return any;
    }

    // Carries the height at the mesh's edge outward, fading. The nearest sample under the mesh is found by passing the offset
    // to it from neighbor to neighbor, down over the samples and back up, which takes as long however wide the skirt is.
    private static void AddSkirt(in Inputs inputs, CellRect bounds, float[] heights, float[] weights)
    {
        int width = bounds.Width, depth = bounds.Depth;
        int[] offsetsX = ArrayPool<int>.Shared.Rent(heights.Length), offsetsZ = ArrayPool<int>.Shared.Rent(heights.Length);
        try
        {
            for (int at = 0; at < heights.Length; at++)
                offsetsX[at] = offsetsZ[at] = weights[at] > 0f ? 0 : Unset;
            for (int j = 0; j < depth; j++)
                PassAlong(j, -1);
            for (int j = depth - 1; j >= 0; j--)
                PassAlong(j, 1);

            for (int at = 0; at < heights.Length; at++)
            {
                (int x, int z) = (offsetsX[at], offsetsZ[at]);
                if (weights[at] > 0f || x == Unset)
                    continue;
                float distance = MathF.Sqrt(x * x + z * z) * inputs.Grid.Spacing;
                if (distance < inputs.SkirtWidth)
                    (heights[at], weights[at]) = (heights[at + z * width + x], StampFootprint.ComputeFade(distance / inputs.SkirtWidth, 1f, inputs.FalloffCurve));
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(offsetsX);
            ArrayPool<int>.Shared.Return(offsetsZ);
        }

        // Takes on what the row before a row knows, then passes it along the row both ways. Samples under the mesh are at it already.
        void PassAlong(int j, int before)
        {
            for (int i = 0; i < width; i++)
            {
                if (weights[j * width + i] > 0f)
                    continue;
                Take(i, j, -1, before);
                Take(i, j, 0, before);
                Take(i, j, 1, before);
                Take(i, j, -1, 0);
            }
            for (int i = width - 1; i >= 0; i--)
                if (weights[j * width + i] <= 0f)
                    Take(i, j, 1, 0);
        }

        void Take(int i, int j, int aside, int before)
        {
            if ((uint)(i + aside) >= (uint)width || (uint)(j + before) >= (uint)depth)
                return;
            int at = j * width + i, from = at + before * width + aside;
            if (offsetsX[from] == Unset)
                return;
            int x = offsetsX[from] + aside, z = offsetsZ[from] + before;
            if (offsetsX[at] == Unset || x * x + z * z < offsetsX[at] * offsetsX[at] + offsetsZ[at] * offsetsZ[at])
                (offsetsX[at], offsetsZ[at]) = (x, z);
        }
    }

    private static bool IsFinite(Float3 at) => float.IsFinite(at.X) && float.IsFinite(at.Y) && float.IsFinite(at.Z);
}
