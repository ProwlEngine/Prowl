// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

public sealed class DecompositionOptions
{
    /// <summary>
    /// Takes the mesh to metres, which <see cref="MaxError"/> and <see cref="MinHalfExtent"/> are in. Usually the scale of
    /// the object it is on. The primitives come out in the mesh's own space, so that the same transform places them.
    /// </summary>
    public Double3x3 Transform = Double3x3.Identity;

    /// <summary>
    /// How far a primitive may reach into open space, in metres. No point of one is over 1.5 times this from the mesh,
    /// unless it is inside solid material. Gaps narrower than about twice this can be filled in.
    /// </summary>
    public double MaxError = 0.1;

    /// <summary>The run fails when it needs more primitives than this.</summary>
    public int MaxPrimitives = 64;

    public ColliderShapes Shapes = ColliderShapes.All;

    /// <summary>Half the least thickness of a box, in metres. The least radius is twice this. As the colliders have it.</summary>
    public double MinHalfExtent = 0.005;

    /// <summary>How much a triangle's longest direction counts next to its normal when choosing a primitive's axes.</summary>
    public double TangentWeight = 0.01;

    /// <summary>
    /// The most times a triangle is halved when even a primitive around it alone reaches too far. Fewer are tried first, as
    /// more take longer.
    /// </summary>
    public int MaxSplitDepth = 8;

    /// <summary>How many of the nearest groups each one that is left tries to merge with when they don't touch.</summary>
    public int PairNeighbours = 8;

    /// <summary>The run fails after this many distance queries. Counted instead of timed, so every machine gives the same result.</summary>
    public int QueryBudget = 500_000;

    /// <summary>
    /// The run fails after fitting primitives to this many points in total, or as soon as it is sure to need more. Every set
    /// of axes that is tried counts as some points too.
    /// </summary>
    public int FitBudget = 200_000_000;
}

public enum DecompositionStatus
{
    Complete,
    /// <summary>It needs more than <see cref="DecompositionOptions.MaxPrimitives"/>. The primitives found are still returned.</summary>
    TooManyPrimitives,
    /// <summary>Some reach farther than <see cref="DecompositionOptions.MaxError"/> allows. The primitives found are still returned.</summary>
    ReachesTooFar,
    /// <summary>
    /// It took more than <see cref="DecompositionOptions.QueryBudget"/> or <see cref="DecompositionOptions.FitBudget"/>. No
    /// primitives are returned.
    /// </summary>
    BudgetReached,
}

public sealed class DecompositionResult
{
    public DecompositionStatus Status { get; internal set; }

    /// <summary>The primitives, largest first.</summary>
    public IReadOnlyList<FittedPrimitive> Primitives { get; internal set; } = [];

    /// <summary>The mesh's vertices once those in the same place are merged, plus any added by splitting triangles.</summary>
    public Double3[] Vertices { get; internal set; } = [];
}

/// <summary>
/// Covers a triangle mesh with a few boxes, spheres, capsules and cylinders. Every triangle ends up inside a primitive.
/// </summary>
/// <remarks>
/// Based on "Convex Primitive Decomposition for Collision Detection" by Knodt and Gao (2026), which merges neighbouring
/// faces into ever larger primitives, cheapest first. The paper stops at a number of primitives chosen by hand. Here
/// everything is merged and the tree of merges is then cut where primitives reach too far into open space, which finds
/// the number and keeps doorways and gaps open.
/// </remarks>
public static class ConvexPrimitiveDecomposition
{
    /// <summary>
    /// Finds the primitives for a mesh. <paramref name="indices"/> holds three per triangle, wound so that normals point
    /// out of solid material. Safe to call from any thread.
    /// </summary>
    public static DecompositionResult Run(ReadOnlySpan<Double3> vertices, ReadOnlySpan<int> indices, DecompositionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!(options.MaxError > 0)) throw new ArgumentOutOfRangeException(nameof(options), "MaxError must be above 0.");

        (List<Double3> welded, List<int> triangles) = Weld(vertices, indices);
        return triangles.Count == 0 ? new DecompositionResult() : new Decomposer(welded, triangles, options).Run();
    }

    /// <summary>
    /// Merges vertices in the same place, which an importer splits where normals or UVs differ, and drops triangles that
    /// have no area or repeat another.
    /// </summary>
    internal static (List<Double3> Vertices, List<int> Triangles) Weld(ReadOnlySpan<Double3> vertices, ReadOnlySpan<int> indices)
    {
        (List<Double3> welded, int[] remap, double diagonal) = VertexWelder.Weld(vertices, indices);
        var triangles = new List<int>();
        var seen = new HashSet<(int, int, int)>();
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            int a = indices[i], b = indices[i + 1], c = indices[i + 2];
            if ((uint)a >= (uint)vertices.Length || (uint)b >= (uint)vertices.Length || (uint)c >= (uint)vertices.Length) continue;
            (a, b, c) = (remap[a], remap[b], remap[c]);
            if (a < 0 || b < 0 || c < 0 || a == b || b == c || c == a) continue;
            if (Double3.Length(Double3.Cross(welded[b] - welded[a], welded[c] - welded[a])) <= 1e-14 * diagonal * diagonal) continue;

            int low = Math.Min(a, Math.Min(b, c)), high = Math.Max(a, Math.Max(b, c));
            if (!seen.Add((low, a + b + c - low - high, high))) continue;
            triangles.AddRange([a, b, c]);
        }
        return (welded, triangles);
    }

    /// <summary>
    /// The direction a triangle runs in: that of its middle-length edge, which is a side of the rectangle that a triangle
    /// is usually half of.
    /// </summary>
    private static Double3 Tangent(Double3 a, Double3 b, Double3 c)
    {
        Double3 x = b - a, y = c - b, z = a - c;
        double lx = Double3.LengthSquared(x), ly = Double3.LengthSquared(y), lz = Double3.LengthSquared(z);
        if ((lx <= ly && ly <= lz) || (lz <= ly && ly <= lx)) return Double3.Normalize(y);
        if ((ly <= lx && lx <= lz) || (lz <= lx && lx <= ly)) return Double3.Normalize(x);
        return Double3.Normalize(z);
    }

    private sealed class Decomposer
    {
        /// <summary>A set of triangles and the primitive around them. Those made by merging two others keep both.</summary>
        private sealed class Node
        {
            public required SymmetricMatrix Directions;
            public required int[] Vertices;
            public required FittedPrimitive Primitive;
            /// <summary>The lowest of the triangles, and the only one unless there are children.</summary>
            public required int Triangle;
            public Node? Left, Right;
        }

        /// <summary>A node that is still being merged with those around it.</summary>
        private sealed class Group(Node node)
        {
            public Node Node = node;
            public HashSet<int> Neighbours = [];
            /// <summary>Raised by each merge, so that queued merges from before it can be told apart.</summary>
            public int Version;
            public bool Alive = true;
        }

        /// <summary>Holds no more than it has to, as millions can be waiting.</summary>
        private readonly record struct Merge(int A, int B, int VersionA, int VersionB, FittedPrimitive Primitive);

        /// <summary>How many times triangles are halved at first, and how many more each time that isn't enough.</summary>
        private const int FirstSplitDepth = 4, SplitDepthStep = 2;

        /// <summary>What trying a set of axes takes besides the points, as a number of them.</summary>
        private const int PointsPerFrame = 40;

        /// <summary>About what a smooth mesh takes of the budget for each triangle. Others take more.</summary>
        private const int LeastFitsPerTriangle = 1333;

        /// <summary>Two pieces of a triangle have at least four corners, and are fitted along three sets of axes.</summary>
        private const int LeastFitsPerMerge = 3 * (4 + PointsPerFrame);

        private readonly DecompositionOptions _options;
        private readonly List<Double3> _vertices;
        private readonly List<int> _triangles;
        private readonly PrimitiveFitter _fitter;
        private readonly TriangleTree _tree;
        private readonly double _largestStretch;
        private readonly Queue<(Double3 Center, Double3 Half)> _cells = new();
        // Ordered by cost, then by both groups. Equal costs are common, and the queue alone gives those no fixed order.
        private readonly PriorityQueue<Merge, (double Cost, int A, int B)> _merges = new();

        private List<Group> _groups = [];
        private int _alive;
        private int _queries;
        private long _fitted;
        private int _splitDepth;

        private bool OverBudget => _queries > _options.QueryBudget || _fitted > _options.FitBudget;

        public Decomposer(List<Double3> vertices, List<int> triangles, DecompositionOptions options)
        {
            _options = options;
            _vertices = vertices;
            _triangles = triangles;
            _fitter = new PrimitiveFitter(options.Transform, options.MinHalfExtent, options.Shapes);

            Double3x3 m = options.Transform;
            var squared = new SymmetricMatrix(
                Double3.Dot(m.C0, m.C0), Double3.Dot(m.C1, m.C1), Double3.Dot(m.C2, m.C2),
                Double3.Dot(m.C0, m.C1), Double3.Dot(m.C0, m.C2), Double3.Dot(m.C1, m.C2));
            squared.Eigenvectors(out Double3 values);
            _largestStretch = Math.Sqrt(Math.Max(0, values.X));

            // A mirroring transform turns the triangles inside out.
            bool mirrored = Double3.Dot(m.C0, Double3.Cross(m.C1, m.C2)) < 0;
            int[] wound = [.. triangles];
            if (mirrored)
                for (int i = 0; i < wound.Length; i += 3) (wound[i], wound[i + 1]) = (wound[i + 1], wound[i]);
            _tree = new TriangleTree(vertices.ConvertAll(v => m * v).ToArray(), wound);
        }

        public DecompositionResult Run()
        {
            if ((long)_triangles.Count / 3 * LeastFitsPerTriangle > _options.FitBudget) return OutOfBudget();

            Dictionary<(int, int), List<int>> edges = TrianglesByEdge();
            List<Node> roots = MergeEverything(edges);
            int unsplit = _vertices.Count;
            for (_splitDepth = Math.Min(FirstSplitDepth, _options.MaxSplitDepth); ; _splitDepth = Math.Min(_splitDepth + SplitDepthStep, _options.MaxSplitDepth))
            {
                _vertices.RemoveRange(unsplit, _vertices.Count - unsplit);
                CutTrees(roots, edges);
                MergeAllowed();
                if (OverBudget) return OutOfBudget();

                List<FittedPrimitive> primitives = RemoveContained();
                DecompositionStatus status = primitives.Count > _options.MaxPrimitives ? DecompositionStatus.TooManyPrimitives
                    : primitives.TrueForAll(KeepsToLimit) ? DecompositionStatus.Complete
                    : DecompositionStatus.ReachesTooFar;
                if (OverBudget) return OutOfBudget();
                if (status == DecompositionStatus.ReachesTooFar && _splitDepth < _options.MaxSplitDepth) continue;
                return new DecompositionResult { Status = status, Primitives = primitives, Vertices = [.. _vertices] };
            }
        }

        private DecompositionResult OutOfBudget() => new() { Status = DecompositionStatus.BudgetReached, Vertices = [.. _vertices] };

        // ---- merging -----------------------------------------------------------------------------

        /// <summary>Merges triangles until each connected part of the mesh is one node, whatever its primitive covers.</summary>
        private List<Node> MergeEverything(Dictionary<(int, int), List<int>> edges)
        {
            int count = _triangles.Count / 3;
            for (int i = 0; i < count; i++)
                _groups.Add(new Group(TriangleNode(_triangles[3 * i], _triangles[3 * i + 1], _triangles[3 * i + 2], i)));
            _alive = count;

            foreach (List<int> sharing in edges.Values)
                foreach (int a in sharing)
                    foreach (int b in sharing)
                        if (a != b) _groups[a].Neighbours.Add(b);

            QueueNeighbours();
            Drain(limited: false);
            return [.. _groups.Where(g => g.Alive).Select(g => g.Node)];
        }

        /// <summary>Merges what is still allowed after cutting, first between groups that touch and then with those nearby.</summary>
        private void MergeAllowed()
        {
            QueueNeighbours();
            Drain(limited: true);

            if (OverBudget) return;

            int[] live = [.. Enumerable.Range(0, _groups.Count).Where(i => _groups[i].Alive)];
            var centers = new PointTree(Array.ConvertAll(live, i => _options.Transform * _groups[i].Node.Primitive.Center));
            for (int i = 0; i < live.Length; i++)
            {
                int a = live[i];
                HashSet<int> neighbours = _groups[a].Neighbours;
                foreach (int found in centers.Nearest(i, _options.PairNeighbours, other => neighbours.Contains(live[other])))
                {
                    int b = live[found];
                    neighbours.Add(b);
                    _groups[b].Neighbours.Add(a);
                    QueueMerge(a, b);
                }
            }
            Drain(limited: true);
        }

        private void QueueNeighbours()
        {
            for (int a = 0; a < _groups.Count && !OverBudget; a++)
                foreach (int b in _groups[a].Neighbours)
                    if (b > a) QueueMerge(a, b);
        }

        private void QueueMerge(int a, int b)
        {
            if (a > b) (a, b) = (b, a);
            Group first = _groups[a], second = _groups[b];
            FittedPrimitive merged = FitBoth(first.Node, second.Node);
            double cost = PrimitiveFitter.WeightedVolume(merged)
                - PrimitiveFitter.WeightedVolume(first.Node.Primitive) - PrimitiveFitter.WeightedVolume(second.Node.Primitive);
            _merges.Enqueue(new Merge(a, b, first.Version, second.Version, merged), (cost, a, b));
        }

        private void Drain(bool limited)
        {
            while (!OverBudget && _alive > 1 && _merges.TryDequeue(out Merge merge, out _))
            {
                Group kept = _groups[merge.A], gone = _groups[merge.B];
                if (!kept.Alive || !gone.Alive || kept.Version != merge.VersionA || gone.Version != merge.VersionB) continue;
                if (limited && !Allowed(merge.Primitive)) continue;

                kept.Node = Merged(kept.Node, gone.Node, merge.Primitive);
                kept.Version++;
                gone.Alive = false;
                _alive--;

                foreach (int neighbour in gone.Neighbours)
                {
                    _groups[neighbour].Neighbours.Remove(merge.B);
                    if (neighbour == merge.A) continue;
                    _groups[neighbour].Neighbours.Add(merge.A);
                    kept.Neighbours.Add(neighbour);
                }
                gone.Neighbours.Clear();
                foreach (int neighbour in kept.Neighbours) QueueMerge(merge.A, neighbour);
            }
            _merges.Clear();
        }

        // The eigenvectors of a symmetric shape such as a cube can point anywhere, so the axes of both parts are tried too.
        private FittedPrimitive FitBoth(Node left, Node right) => Fit(Union(left.Vertices, right.Vertices),
            [(left.Directions + right.Directions).Eigenvectors(out _), left.Primitive.Axes, right.Primitive.Axes]);

        private static Node Merged(Node left, Node right, FittedPrimitive primitive) => new()
        {
            Directions = left.Directions + right.Directions,
            Vertices = Union(left.Vertices, right.Vertices),
            Primitive = primitive,
            Triangle = Math.Min(left.Triangle, right.Triangle),
            Left = left,
            Right = right,
        };

        private Node TriangleNode(int a, int b, int c, int triangle)
        {
            Double3 pa = _vertices[a], pb = _vertices[b], pc = _vertices[c];
            Double3 normal = Double3.Cross(pb - pa, pc - pa);
            double area = Double3.Length(normal) / 2;
            SymmetricMatrix directions = SymmetricMatrix.Outer(Double3.Normalize(normal), area)
                + SymmetricMatrix.Outer(Tangent(pa, pb, pc), area * _options.TangentWeight);

            int[] vertices = [a, b, c];
            Array.Sort(vertices);
            return new Node
            {
                Directions = directions,
                Vertices = vertices,
                Primitive = Fit(vertices, [directions.Eigenvectors(out _)]),
                Triangle = triangle,
            };
        }

        private FittedPrimitive Fit(int[] vertices, ReadOnlySpan<Double3x3> frames)
        {
            _fitted += (long)(vertices.Length + PointsPerFrame) * frames.Length;
            _fitter.SetPoints(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_vertices), vertices);
            return _fitter.Best(frames);
        }

        // Both are sorted and hold no duplicates, as does the result.
        private static int[] Union(int[] a, int[] b)
        {
            int[] result = new int[a.Length + b.Length];
            int i = 0, j = 0, count = 0;
            while (i < a.Length && j < b.Length)
            {
                int x = a[i], y = b[j];
                result[count++] = Math.Min(x, y);
                if (x <= y) i++;
                if (y <= x) j++;
            }
            while (i < a.Length) result[count++] = a[i++];
            while (j < b.Length) result[count++] = b[j++];
            return count == result.Length ? result : result[..count];
        }

        private Dictionary<(int, int), List<int>> TrianglesByEdge()
        {
            var edges = new Dictionary<(int, int), List<int>>();
            for (int i = 0; i < _triangles.Count; i++)
            {
                int a = _triangles[i], b = _triangles[i % 3 == 2 ? i - 2 : i + 1];
                (int, int) edge = a < b ? (a, b) : (b, a);
                if (!edges.TryGetValue(edge, out List<int>? sharing)) edges[edge] = sharing = [];
                sharing.Add(i / 3);
            }
            return edges;
        }

        // ---- cutting -----------------------------------------------------------------------------

        /// <summary>Goes down from each root to the largest nodes that don't reach too far, which become the new groups.</summary>
        private void CutTrees(List<Node> roots, Dictionary<(int, int), List<int>> edges)
        {
            _groups = [];
            var groupsOf = new List<int>[_triangles.Count / 3];
            for (int i = 0; i < groupsOf.Length; i++) groupsOf[i] = [];

            long fitsToCome = 0;
            var pending = new Stack<Node>();
            for (int i = roots.Count - 1; i >= 0; i--) pending.Push(roots[i]);
            while (pending.TryPop(out Node? node) && !OverBudget)
            {
                bool allowed = Allowed(node.Primitive);
                if (!allowed && node.Left != null)
                {
                    pending.Push(node.Right!);
                    pending.Push(node.Left);
                    continue;
                }

                if (!allowed && Split(node, groupsOf[node.Triangle]))
                {
                    // Every two of the pieces will be fitted together, so this is caught before they are all in memory.
                    long pieces = groupsOf[node.Triangle].Count;
                    fitsToCome += pieces * (pieces - 1) / 2 * LeastFitsPerMerge;
                    if (_fitted + fitsToCome > _options.FitBudget)
                    {
                        _fitted += fitsToCome;
                        return;
                    }
                    continue;
                }
                foreach (int triangle in TrianglesOf(node)) groupsOf[triangle].Add(_groups.Count);
                _groups.Add(new Group(node));
            }
            _alive = _groups.Count;

            foreach (List<int> pieces in groupsOf) Connect(pieces, pieces);
            foreach (List<int> sharing in edges.Values)
                foreach (int s in sharing)
                    foreach (int t in sharing)
                        if (s != t) Connect(groupsOf[s], groupsOf[t]);

            void Connect(List<int> from, List<int> to)
            {
                foreach (int a in from)
                    foreach (int b in to)
                        if (a != b) _groups[a].Neighbours.Add(b);
            }
        }

        private static IEnumerable<int> TrianglesOf(Node node)
        {
            var pending = new Stack<Node>();
            pending.Push(node);
            while (pending.TryPop(out Node? next))
            {
                if (next.Left == null) { yield return next.Triangle; continue; }
                pending.Push(next.Left);
                pending.Push(next.Right!);
            }
        }

        /// <summary>
        /// Halves a lone triangle until the rectangle around each piece keeps to the limit, or it has been halved as often as
        /// allowed, and adds the pieces as groups. Returns false if there is nothing to halve.
        /// </summary>
        private bool Split(Node node, List<int> pieces)
        {
            int first = 3 * node.Triangle;
            (int A, int B, int C, int Depth) whole = (_triangles[first], _triangles[first + 1], _triangles[first + 2], 0);
            if (_splitDepth <= 0 || Overhang(whole.A, whole.B, whole.C) <= _options.MaxError) return false;

            var pending = new Stack<(int A, int B, int C, int Depth)>();
            pending.Push(whole);
            while (pending.TryPop(out (int A, int B, int C, int Depth) piece))
            {
                (int a, int b, int c, int depth) = piece;
                if (depth >= _splitDepth || Overhang(a, b, c) <= _options.MaxError)
                {
                    pieces.Add(_groups.Count);
                    _groups.Add(new Group(TriangleNode(a, b, c, node.Triangle)));
                    continue;
                }

                // Turned so that a to b is the longest edge.
                double ab = EdgeLength(a, b), bc = EdgeLength(b, c), ca = EdgeLength(c, a);
                if (bc >= ab && bc >= ca) (a, b, c) = (b, c, a);
                else if (ca >= ab && ca >= bc) (a, b, c) = (c, a, b);

                int middle = _vertices.Count;
                _vertices.Add((_vertices[a] + _vertices[b]) * 0.5);
                pending.Push((a, middle, c, depth + 1));
                pending.Push((middle, b, c, depth + 1));
            }
            return true;

            double EdgeLength(int from, int to) => Double3.LengthSquared(_options.Transform * (_vertices[to] - _vertices[from]));
        }

        /// <summary>How far the rectangle around a triangle reaches past it, in metres.</summary>
        private double Overhang(int a, int b, int c)
        {
            Double3 pa = _vertices[a], ab = _vertices[b] - pa, ac = _vertices[c] - pa;
            Double3 along = Tangent(pa, _vertices[b], _vertices[c]);
            Double3 across = Double3.Cross(Double3.Normalize(Double3.Cross(ab, ac)), along);

            (double low, double high) Range(Double3 axis)
            {
                double x = Double3.Dot(ab, axis), y = Double3.Dot(ac, axis);
                return (Math.Min(0, Math.Min(x, y)), Math.Max(0, Math.Max(x, y)));
            }
            (double u0, double u1) = Range(along);
            (double v0, double v1) = Range(across);

            Double3x3 m = _options.Transform;
            double farthest = 0;
            foreach (double u in (ReadOnlySpan<double>)[u0, u1])
                foreach (double v in (ReadOnlySpan<double>)[v0, v1])
                {
                    Double3 corner = m * (along * u + across * v);
                    farthest = Math.Max(farthest, Double3.Length(TriangleTree.ClosestPoint(corner, Double3.Zero, m * ab, m * ac) - corner));
                }
            return farthest;
        }

        // ---- the limit ---------------------------------------------------------------------------

        /// <summary>Whether merging and cutting may leave a primitive as it is.</summary>
        private bool Allowed(FittedPrimitive primitive) => StaysWithin(primitive, _options.MaxError, _options.MaxError / 2);

        /// <summary>
        /// Whether a primitive does what <see cref="DecompositionOptions.MaxError"/> promises. Leaves more room than
        /// <see cref="Allowed"/>, as the least thickness can take a triangle that was just within the limit past it.
        /// </summary>
        private bool KeepsToLimit(FittedPrimitive primitive) => StaysWithin(primitive, 1.25 * _options.MaxError, 0.25 * _options.MaxError);

        /// <summary>
        /// Returns false if part of a primitive is found over <paramref name="limit"/> from the mesh in open space, and true
        /// if none is by more than <paramref name="tolerance"/>. In between, it can be either.
        /// </summary>
        private bool StaysWithin(FittedPrimitive primitive, double limit, double tolerance)
        {
            // Halves the volume until each cell is clearly near the mesh, clearly in solid material, or too small to matter.
            // Distance can't change faster than position, so no opening is missed.
            Double3x3 m = _options.Transform;
            Double3 center = m * primitive.Center;
            Double3 x = m * primitive.Axes.C0, y = m * primitive.Axes.C1, z = m * primitive.Axes.C2;
            double lengthX = Double3.Length(x), lengthY = Double3.Length(y), lengthZ = Double3.Length(z);

            _cells.Clear();
            _cells.Enqueue((Double3.Zero, primitive.Bounds));
            while (_cells.TryDequeue(out (Double3 Center, Double3 Half) cell))
            {
                (Double3 at, Double3 half) = cell;

                Double3 hx = x * half.X, hy = y * half.Y, hz = z * half.Z;
                double reach = Math.Sqrt(Math.Max(
                    Math.Max(Double3.LengthSquared(hx + hy + hz), Double3.LengthSquared(hx + hy - hz)),
                    Math.Max(Double3.LengthSquared(hx - hy + hz), Double3.LengthSquared(hx - hy - hz))));

                // A cell can stick out of a round shape, and only the part inside counts. When the centre is outside, the
                // nearest point of the shape stands in for it. The part inside is no farther from that than from the
                // centre, but only before the transform, so afterwards the reach is the lower of two safe estimates.
                Double3 nearest = primitive.ClosestLocal(at);
                double gap = Double3.Length(nearest - at), halfDiagonal = Double3.Length(half);
                if (gap > halfDiagonal) continue;
                if (gap > 0)
                {
                    Double3 moved = nearest - at;
                    reach = Math.Min(halfDiagonal * _largestStretch, reach + Double3.Length(x * moved.X + y * moved.Y + z * moved.Z));
                    at = nearest;
                }

                if (++_queries > _options.QueryBudget) return false;
                Double3 point = center + x * at.X + y * at.Y + z * at.Z;
                double distance = _tree.Distance(point);
                if (distance <= limit - reach) continue;
                if (distance > limit || (distance >= reach && reach > tolerance))
                {
                    bool inside = _tree.IsInside(point);
                    if (!inside && distance > limit) return false;
                    if (inside && distance >= reach) continue;
                }
                if (reach <= tolerance) continue;

                double sizeX = half.X * lengthX, sizeY = half.Y * lengthY, sizeZ = half.Z * lengthZ;
                Double3 step = sizeX >= sizeY && sizeX >= sizeZ ? new Double3(half.X / 2, 0, 0)
                    : sizeY >= sizeZ ? new Double3(0, half.Y / 2, 0)
                    : new Double3(0, 0, half.Z / 2);
                _cells.Enqueue((cell.Center - step, half - step));
                _cells.Enqueue((cell.Center + step, half - step));
            }
            return true;
        }

        // ---- clean-up ----------------------------------------------------------------------------

        /// <summary>Drops the primitives whose contents are all inside another, and puts the rest largest first.</summary>
        private List<FittedPrimitive> RemoveContained()
        {
            var kept = new List<FittedPrimitive>();
            foreach (Group group in _groups)
            {
                if (!group.Alive) continue;
                group.Node.Primitive.Vertices = group.Node.Vertices;
                group.Node.Primitive._firstTriangle = group.Node.Triangle;
                kept.Add(group.Node.Primitive);
            }
            kept.Sort((a, b) => a.Volume != b.Volume ? b.Volume.CompareTo(a.Volume) : a._firstTriangle.CompareTo(b._firstTriangle));

            // A sphere around each, slightly larger than it has to be. With many primitives, most are ruled out by it alone.
            var reaches = kept.ConvertAll(p => (p.Center, Radius: 1.000001 * Double3.Length(p.Bounds)));
            for (int i = kept.Count - 1; i >= 0; i--)
            {
                FittedPrimitive small = kept[i];
                Double3 first = _vertices[small.Vertices[0]];
                double tolerance = 1e-9 * Double3.Length(small.Bounds);
                for (int k = 0; k < kept.Count; k++)
                {
                    double reach = reaches[k].Radius + 2 * tolerance;
                    if (Double3.LengthSquared(first - reaches[k].Center) > reach * reach) continue;

                    FittedPrimitive large = kept[k];
                    if (large == small || !Array.TrueForAll(small.Vertices, v => large.Outside(_vertices[v]) <= tolerance)) continue;

                    // The larger one now has to cover these too, so it can't be dropped in turn for one that doesn't.
                    large.Vertices = Union(large.Vertices, small.Vertices);
                    kept.RemoveAt(i);
                    reaches.RemoveAt(i);
                    break;
                }
            }
            return kept;
        }
    }
}
