// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.CompilerServices;

using Jitter2.Collision;
using Jitter2.LinearMath;

using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// Proxy for terrain heightmap that supports raycasting against the terrain.
/// Implements IDynamicTreeProxy and IRayCastable for Jitter2 physics integration.
/// </summary>
public class TerrainHeightmapProxy : IDynamicTreeProxy, IRayCastable
{
    private readonly ITerrainHeightProvider _heightProvider;

    public int SetIndex { get; set; } = -1;
    public int NodePtr { get; set; }

    public JVector Velocity => JVector.Zero;

    /// <summary>
    /// Read live from the provider, since the terrain can be moved or scaled after registration.
    /// The dynamic tree caches this, so <see cref="PhysicsWorld.RefreshTerrain"/> must be called when
    /// it changes.
    /// </summary>
    public JBoundingBox WorldBoundingBox => _heightProvider.WorldBounds;

    /// <summary>
    /// Creates a new terrain heightmap proxy.
    /// </summary>
    /// <param name="heightProvider">Provider for heightmap data and grid placement.</param>
    public TerrainHeightmapProxy(ITerrainHeightProvider heightProvider)
    {
        _heightProvider = heightProvider;
    }

    /// <summary>
    /// Performs a raycast against the terrain heightmap using grid traversal.
    /// Based on Jitter Physics 2 Demo 25 heightmap raycasting implementation.
    /// </summary>
    public bool RayCast(in JVector origin, in JVector direction, out JVector normal, out float lambda)
    {
        normal = JVector.Zero;
        lambda = 0.0f;

        float cellSize = _heightProvider.CellSize;
        if (cellSize <= 0.0f) return false;

        // Into terrain-local space, where the grid is axis-aligned whatever the terrain's rotation.
        // The direction is transformed as a direction and deliberately NOT renormalized: leaving its
        // length alone is what keeps lambda the same parameter in both spaces, so the hit distance the
        // caller gets back needs no correction even when the terrain is scaled.
        Float4x4 worldToLocal = _heightProvider.WorldToLocal;
        Float3 localOrigin = Float4x4.TransformPoint(origin.ToProwl(), worldToLocal);
        Float3 localDir = Float4x4.TransformNormal(direction.ToProwl(), worldToLocal);

        Float3 gridOrigin = localOrigin / cellSize;

        float dirX = localDir.X;
        float dirZ = localDir.Z;
        float len2 = dirX * dirX + dirZ * dirZ;

        int x = (int)Maths.Floor(gridOrigin.X);
        int z = (int)Maths.Floor(gridOrigin.Z);

        // A ray straight down the grid's own up axis never crosses a cell boundary, so there is nothing
        // to walk: test the single cell it is above. This is the most common terrain query there is -
        // ground height under a point, a grounding check, a suspension ray - and it used to miss outright.
        if (len2 < 1e-12f)
            return RayCastCell(x, z, cellSize, localOrigin, localDir, out normal, out lambda);

        float ilen = 1.0f / Maths.Sqrt(len2);
        float stepDirX = dirX * ilen;
        float stepDirZ = dirZ * ilen;

        int stepX = stepDirX > 0 ? 1 : -1;
        int stepZ = stepDirZ > 0 ? 1 : -1;

        float nextX = stepDirX > 0 ? (x + 1) - gridOrigin.X : gridOrigin.X - x;
        float nextZ = stepDirZ > 0 ? (z + 1) - gridOrigin.Z : gridOrigin.Z - z;

        float tMaxX = stepDirX != 0 ? nextX / Maths.Abs(stepDirX) : float.PositiveInfinity;
        float tMaxZ = stepDirZ != 0 ? nextZ / Maths.Abs(stepDirZ) : float.PositiveInfinity;

        float tDeltaX = stepDirX != 0 ? 1f / Maths.Abs(stepDirX) : float.PositiveInfinity;
        float tDeltaZ = stepDirZ != 0 ? 1f / Maths.Abs(stepDirZ) : float.PositiveInfinity;

        // Bounded by the grid, not just by distance: a ray clipping the terrain's bounds can leave the
        // grid after a cell or two, and without this it would keep stepping to the distance limit.
        int width = _heightProvider.Width;
        int height = _heightProvider.Height;

        // In grid cells, since that is what t counts.
        const float MaxCells = 10000.0f;
        float t = 0f;

        while (t <= MaxCells)
        {
            if (HasLeftGrid(x, z, stepX, stepZ, width, height)) break;

            if (RayCastCell(x, z, cellSize, localOrigin, localDir, out normal, out lambda))
                return true;

            if (tMaxX < tMaxZ)
            {
                x += stepX;
                t = tMaxX;
                tMaxX += tDeltaX;
            }
            else
            {
                z += stepZ;
                t = tMaxZ;
                tMaxZ += tDeltaZ;
            }
        }

        normal = JVector.Zero;
        lambda = 0.0f;
        return false;
    }

    /// <summary>
    /// Whether the walk has left the grid for good: outside its bounds and stepping further away. A ray
    /// that starts outside and is heading in still has cells ahead of it, so only the receding case ends
    /// the walk.
    /// </summary>
    private static bool HasLeftGrid(int x, int z, int stepX, int stepZ, int width, int height)
        => (x < 0 && stepX <= 0) || (z < 0 && stepZ <= 0) || (x >= width - 1 && stepX >= 0) || (z >= height - 1 && stepZ >= 0);

    /// <summary>
    /// Intersects a terrain-local ray with one cell's two triangles, nearest hit winning. The normal
    /// comes back in world space, since that is what a caller wants; lambda is already shared between
    /// the two spaces.
    /// </summary>
    private bool RayCastCell(int x, int z, float cellSize, in Float3 localOrigin, in Float3 localDir,
        out JVector normal, out float lambda)
    {
        normal = JVector.Zero;
        lambda = 0.0f;

        if (!_heightProvider.IsValidCell(x, z) || _heightProvider.IsCellHole(x, z)) return false;

        if (!_heightProvider.TryGetHeight(x + 0, z + 0, out float h00) ||
            !_heightProvider.TryGetHeight(x + 1, z + 0, out float h10) ||
            !_heightProvider.TryGetHeight(x + 1, z + 1, out float h11) ||
            !_heightProvider.TryGetHeight(x + 0, z + 1, out float h01))
            return false;

        var a = new JVector((x + 0) * cellSize, h00, (z + 0) * cellSize);
        var b = new JVector((x + 1) * cellSize, h10, (z + 0) * cellSize);
        var c = new JVector((x + 1) * cellSize, h11, (z + 1) * cellSize);
        var d = new JVector((x + 0) * cellSize, h01, (z + 1) * cellSize);

        //  a ----- b
        //  | \     |
        //  |  \    |
        //  |   \   |
        //  |    \  |
        //  d ----- c

        JVector rayOrigin = localOrigin.ToJitter();
        JVector rayDir = localDir.ToJitter();

        RayTriangle(a, c, b, rayOrigin, rayDir, out JVector normal0, out float lambda0);
        RayTriangle(a, d, c, rayOrigin, rayDir, out JVector normal1, out float lambda1);

        if (lambda0 >= float.MaxValue && lambda1 >= float.MaxValue) return false;

        bool first = lambda0 <= lambda1;
        JVector localNormal = first ? normal0 : normal1;
        lambda = first ? lambda0 : lambda1;

        // A normal is a direction, and under a scaled transform it needs the inverse transpose. The
        // terrain matrix has no shear, so transforming by the inverse's transpose is just this.
        Float3 worldNormal = Float4x4.TransformNormal(
            localNormal.ToProwl(),
            Float4x4.Transpose(_heightProvider.WorldToLocal));

        worldNormal = Float3.Normalize(worldNormal);
        normal = worldNormal.ToJitter();
        return true;
    }
    /// <summary>
    /// Intersects a ray with the front of one triangle. Its edges and corners count as part of it, so a ray
    /// landing exactly on the seam between two triangles hits one of them rather than slipping between.
    /// </summary>
    private static void RayTriangle(in JVector v0, in JVector v1, in JVector v2, in JVector origin, in JVector direction,
        out JVector normal, out float lambda)
    {
        const float Edge = -1e-5f;

        JVector u = v0 - v1;
        JVector v = v0 - v2;
        normal = u % v;
        float inverse = 1.0f / normal.LengthSquared();
        float denominator = JVector.Dot(direction, normal);
        lambda = JVector.Dot(v0 - origin, normal);

        if (Maths.Abs(denominator) >= 1e-06f && lambda <= 0.0f)
        {
            lambda /= denominator;
            JVector at = v0 - (origin + lambda * direction);
            float gamma = JVector.Dot(u % at, normal) * inverse;
            float beta = JVector.Dot(at % v, normal) * inverse;
            if (gamma >= Edge && beta >= Edge && 1.0f - gamma - beta >= Edge)
            {
                normal *= -Maths.Sign(denominator) * Maths.Sqrt(inverse);
                return;
            }
        }

        lambda = float.MaxValue;
        normal = JVector.Zero;
    }
}

/// <summary>
/// Supplies the height grid and where it sits in the world.
/// <para/>
/// The grid itself is defined in terrain-local space: cell (x,z) sits at <c>(x, height, z) * CellSize</c>
/// with no rotation, scale or offset baked in. <see cref="LocalToWorld"/> carries all of that, which is
/// what lets terrain be rotated arbitrarily - queries are brought into local space, walked on the
/// axis-aligned grid there, and their results taken back out.
/// </summary>
public interface ITerrainHeightProvider
{
    /// <summary>
    /// Height at integer grid coordinates, in terrain-local units. Scale and world offset are not
    /// applied here; they come from <see cref="LocalToWorld"/>.
    /// </summary>
    /// <returns>True if the coordinates are valid and height was retrieved.</returns>
    bool TryGetHeight(int x, int z, out float height);

    /// <summary>Whether a cell exists. Cells are indexed 0..Width-2 and 0..Height-2, one per quad.</summary>
    bool IsValidCell(int x, int z);

    /// <summary>Check if a cell is a hole (should skip collision). Default false.</summary>
    bool IsCellHole(int x, int z) => false;

    /// <summary>Number of height samples along X.</summary>
    int Width { get; }

    /// <summary>Number of height samples along Z.</summary>
    int Height { get; }

    /// <summary>Spacing between height samples, in terrain-local units.</summary>
    float CellSize { get; }

    /// <summary>
    /// Terrain-local to world, carrying position, rotation and scale. Read per query, so the terrain can
    /// be moved, turned or scaled after registration; cached on the main thread by the implementation,
    /// because the broad phase samples it from worker threads.
    /// </summary>
    Float4x4 LocalToWorld { get; }

    /// <summary>The inverse of <see cref="LocalToWorld"/>, for bringing world queries into the grid.</summary>
    Float4x4 WorldToLocal { get; }

    /// <summary>World-space bounds enclosing the terrain at its full height range, rotation included.</summary>
    JBoundingBox WorldBounds { get; }

    /// <summary>
    /// The range of cells a world-space bounding box could touch, clamped to the grid. Upper bounds are
    /// exclusive, so callers iterate <c>x &lt; maxX</c>.
    /// <para/>
    /// The box is brought into local space corner by corner and re-bounded there, because a rotated
    /// terrain turns an axis-aligned world box into an oriented one. Re-bounding is conservative, which
    /// is what a broad-phase range has to be.
    /// </summary>
    /// <returns>False when the box cannot touch the grid at all.</returns>
    bool TryGetCellRange(in JBoundingBox worldBounds, out int minX, out int minZ, out int maxX, out int maxZ)
    {
        minX = minZ = maxX = maxZ = 0;

        float cellSize = CellSize;
        if (cellSize <= 0.0f) return false;

        Float4x4 worldToLocal = WorldToLocal;
        Float3 min = new(float.MaxValue), max = new(float.MinValue);

        for (int i = 0; i < 8; i++)
        {
            var corner = new Float3(
                (i & 1) == 0 ? worldBounds.Min.X : worldBounds.Max.X,
                (i & 2) == 0 ? worldBounds.Min.Y : worldBounds.Max.Y,
                (i & 4) == 0 ? worldBounds.Min.Z : worldBounds.Max.Z);

            Float3 local = Float4x4.TransformPoint(corner, worldToLocal);
            min = Maths.Min(min, local);
            max = Maths.Max(max, local);
        }

        minX = Maths.Max(0, (int)Maths.Floor(min.X / cellSize));
        minZ = Maths.Max(0, (int)Maths.Floor(min.Z / cellSize));
        maxX = Maths.Min(Width - 1, (int)Maths.Ceiling(max.X / cellSize));
        maxZ = Maths.Min(Height - 1, (int)Maths.Ceiling(max.Z / cellSize));

        return minX < maxX && minZ < maxZ;
    }

    /// <summary>
    /// The four world-space corners of one cell, laid out as
    /// <c>a</c>=(x,z), <c>b</c>=(x+1,z), <c>c</c>=(x+1,z+1), <c>d</c>=(x,z+1).
    /// </summary>
    /// <returns>False when any corner has no height, so the cell should be skipped.</returns>
    bool TryGetWorldCorners(int x, int z, out JVector a, out JVector b, out JVector c, out JVector d)
    {
        a = b = c = d = JVector.Zero;

        if (!TryGetHeight(x + 0, z + 0, out float h00) ||
            !TryGetHeight(x + 1, z + 0, out float h10) ||
            !TryGetHeight(x + 1, z + 1, out float h11) ||
            !TryGetHeight(x + 0, z + 1, out float h01))
            return false;

        float cellSize = CellSize;
        Float4x4 localToWorld = LocalToWorld;

        a = ToWorld(new Float3((x + 0) * cellSize, h00, (z + 0) * cellSize), localToWorld);
        b = ToWorld(new Float3((x + 1) * cellSize, h10, (z + 0) * cellSize), localToWorld);
        c = ToWorld(new Float3((x + 1) * cellSize, h11, (z + 1) * cellSize), localToWorld);
        d = ToWorld(new Float3((x + 0) * cellSize, h01, (z + 1) * cellSize), localToWorld);
        return true;
    }

    /// <summary>The two world-space triangles of a solid cell, wound so their normals face out of the surface.</summary>
    /// <returns>False for a missing cell, a hole, or a corner with no height.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetCellTriangles(ITerrainHeightProvider terrain, int x, int z, out CollisionTriangle first, out CollisionTriangle second)
    {
        first = second = default;
        if (!terrain.IsValidCell(x, z) || terrain.IsCellHole(x, z) ||
            !terrain.TryGetWorldCorners(x, z, out JVector a, out JVector b, out JVector c, out JVector d))
            return false;

        first.A = a; first.B = c; first.C = b;
        second.A = a; second.B = d; second.C = c;
        return true;
    }

    private static JVector ToWorld(Float3 local, in Float4x4 localToWorld) => Float4x4.TransformPoint(local, localToWorld).ToJitter();
}
