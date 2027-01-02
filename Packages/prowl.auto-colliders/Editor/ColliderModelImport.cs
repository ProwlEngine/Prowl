// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Prowl.Runtime;
using Prowl.Runtime.AssetImporting;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>Which of the fixed limits is used instead of <see cref="ColliderImportSettings.MaxErrorPercent"/>.</summary>
internal enum ErrorLimit { None, Minimum, Maximum }

/// <summary>A mesh drawn by an imported model, with its size in metres for each scale it is drawn at.</summary>
internal readonly record struct ImportedMesh(int Triangles, Double3[] Sizes);

/// <summary>Adds colliders to the objects of an imported model, around the meshes they draw.</summary>
public sealed class ColliderModelImport : IModelImportExtension
{
    public const string SettingsKey = "colliders";

    /// <summary>The least a collider may reach past its mesh, in metres. Any less only makes more of them.</summary>
    internal const double MinError = 0.01;

    /// <summary>The most a collider may reach past its mesh, in metres, so that large meshes keep their doorways.</summary>
    internal const double MaxError = 0.25;

    /// <summary>
    /// The least for hulls, as part of the mesh's longest side, when that is more than <see cref="MinError"/>. CoACD isn't
    /// made for less.
    /// </summary>
    internal const double MinHullError = 0.00625;

    /// <summary>For anything longer, in metres, the least error for hulls is over <see cref="MaxError"/>.</summary>
    private const double MaxHullLength = MaxError / MinHullError;

    /// <summary>With more triangles than this, the budget only lasts for a few cuts.</summary>
    private const int MaxHullTriangles = 50_000;

    /// <summary>
    /// A mesh that can't have the colliders asked for is simplified to this many triangles. A <see cref="MeshCollider"/> logs
    /// a warning about more.
    /// </summary>
    internal const int MaxFallbackTriangles = 5000;

    /// <summary>Each mesh can take a few hundred megabytes while it is worked on, so there is a limit however many cores there are.</summary>
    private static readonly ParallelOptions s_parallel = new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 4) };

    /// <summary>
    /// How far apart two scales can be and still share colliders, as part of the larger. Exporters and turned parents leave
    /// some rounding in them.
    /// </summary>
    private const float SameStretch = 1e-5f;

    public string Key => SettingsKey;

    public object CreateSettings() => new ColliderImportSettings();

    /// <summary>One mesh at one scale. Every object drawing it like that gets the same colliders.</summary>
    private sealed class Job(Mesh mesh, Float3x3 stretch)
    {
        public readonly Mesh Mesh = mesh;
        public readonly Float3x3 ExactStretch = stretch;
        public readonly Double3x3 Stretch = (Double3x3)stretch;
        public Double3[] Vertices = [];
        public int[] Indices = [];
        public PrimitiveCollider[] Primitives = [];
        public List<ConvexHull> Hulls = [];
        /// <summary>The hulls as assets.</summary>
        public readonly List<Mesh> HullMeshes = [];
        /// <summary>Why the mesh gets a mesh collider, or null when it has the ones asked for.</summary>
        public string? Problem;
        /// <summary>Fewer triangles for a mesh collider, or null to use the mesh itself.</summary>
        public (Float3[] Vertices, uint[] Indices)? Simplified;
    }

    public void OnImported(ModelImportContext context)
    {
        var settings = (ColliderImportSettings)context.Settings;
        if (settings.Mode == ColliderGeneration.None) return;

        // Coarser levels of detail have left the tree
        (List<Job> jobs, List<(GameObject Target, Job Job)> targets) = FindJobs(context.Nodes.Where(node => IsUnder(node, context.Root)));

        if (settings.Mode == ColliderGeneration.Mesh)
        {
            // The limit has nothing to do with the scale, so a mesh only needs to be simplified once
            Job[] meshes = [.. jobs.DistinctBy(job => job.Mesh)];
            if (settings.MaxTriangles > 0)
                Parallel.ForEach(meshes, s_parallel, job => Simplify(job, Double3x3.Identity, settings.MaxTriangles, double.PositiveInfinity));
            Dictionary<Mesh, Mesh> colliderMeshes = [];
            foreach ((Job job, int occurrence) in Numbered(meshes)) colliderMeshes[job.Mesh] = ColliderMesh(job, occurrence, context);
            foreach ((GameObject target, Job job) in targets) AddMeshCollider(target, colliderMeshes[job.Mesh]);
            return;
        }

        Parallel.ForEach(jobs, s_parallel, job =>
        {
            try
            {
                Decompose(job, settings);
            }
            catch (Exception ex)
            {
                // The other meshes can still have the colliders asked for
                job.Problem = $"failed with \"{ex.Message}\"";
            }
            if (job.Problem != null)
                Simplify(job, job.Stretch, MaxFallbackTriangles, ErrorFor(settings.Mode, settings.MaxErrorPercent, Size(job), out _));
        });

        var fallbacks = new Dictionary<Job, Mesh>();
        // Those without hulls are numbered too, or a mesh that starts to fail would pass its keys on to the next one
        foreach ((Job job, int occurrence) in Numbered(jobs))
        {
            if (job.Problem == null)
            {
                AddHullMeshes(job, occurrence, context);
                continue;
            }
            string simplified = job.Simplified is { } simpler ? $", simplified from {job.Indices.Length / 3} triangles to {simpler.Indices.Length / 3}" : "";
            Debug.LogWarning($"[Model] '{job.Mesh.Name}' in '{context.ModelName}' {job.Problem}, so it gets a mesh collider instead{simplified}.");
            fallbacks[job] = ColliderMesh(job, occurrence, context);
        }

        foreach ((GameObject target, Job job) in targets)
        {
            if (job.Problem == null)
            {
                foreach (PrimitiveCollider primitive in job.Primitives) primitive.AddTo(target);
                foreach (Mesh hull in job.HullMeshes) AddMeshCollider(target, hull).Convex = true;
            }
            else
            {
                AddMeshCollider(target, fallbacks[job]);
            }
        }
    }

    /// <summary>Counts the jobs for meshes with the same name from 1, to tell apart the assets made for them.</summary>
    private static IEnumerable<(Job Job, int Occurrence)> Numbered(IEnumerable<Job> jobs)
    {
        var timesNamed = new Dictionary<string, int>();
        foreach (Job job in jobs)
            yield return (job, timesNamed[job.Mesh.Name] = timesNamed.GetValueOrDefault(job.Mesh.Name) + 1);
    }

    private static void Simplify(Job job, Double3x3 stretch, int maxTriangles, double maxError)
    {
        try
        {
            job.Simplified = MeshSimplifier.Simplify(job.Vertices, job.Indices, stretch, maxTriangles, maxError);
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[Model] '{job.Mesh.Name}' couldn't be simplified for its collider: {ex.Message}");
        }
    }

    /// <summary>The mesh for a job's mesh collider, which is an asset of its own if it was simplified.</summary>
    private static Mesh ColliderMesh(Job job, int occurrence, ModelImportContext context)
    {
        if (job.Simplified is not { } simplified) return job.Mesh;
        Mesh mesh = NewMesh($"{job.Mesh.Name} Collider", simplified.Vertices, simplified.Indices);
        context.AddSubAsset(mesh.Name, mesh, $"{SettingsKey}/{job.Mesh.Name}/{occurrence}/simplified");
        return mesh;
    }

    private static Mesh NewMesh(string name, Float3[] vertices, uint[] indices)
    {
        var mesh = new Mesh
        {
            Name = name,
            IndexFormat = vertices.Length > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16,
            Vertices = vertices,
            Indices = indices,
        };
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }

    private static (List<Job> Jobs, List<(GameObject Target, Job Job)> Targets) FindJobs(IEnumerable<GameObject> nodes)
    {
        var jobs = new List<Job>();
        var jobsOf = new Dictionary<Mesh, List<Job>>();
        var targets = new List<(GameObject Target, Job Job)>();
        foreach (GameObject node in nodes)
        {
            // Skinned renderers change shape, so a collider can't follow them.
            MeshRenderer? renderer = node.GetComponent<MeshRenderer>();
            if (renderer.IsNotValid() || renderer.Mesh.IsNotValid()) continue;

            Float3x3 stretch = node.Transform.WorldStretch;
            if (!jobsOf.TryGetValue(renderer.Mesh, out List<Job>? sameMesh)) jobsOf[renderer.Mesh] = sameMesh = [];
            Job? job = sameMesh.Find(j => IsSameStretch(j.ExactStretch, stretch));
            if (job == null)
            {
                job = new Job(renderer.Mesh, stretch);
                ReadTriangles(job);
                sameMesh.Add(job);
                jobs.Add(job);
            }
            if (job.Indices.Length > 0) targets.Add((node, job));
        }
        return (jobs, targets);
    }

    /// <summary>The meshes drawn by an imported model, apart from those that never get colliders.</summary>
    internal static List<ImportedMesh> MeshesIn(GameObject model)
    {
        MeshRenderer[] renderers = [.. model.GetComponentsInChildren<MeshRenderer>(includeInactive: true).Where(r => r.Mesh.IsValid())];
        foreach (MeshRenderer renderer in renderers) renderer.Mesh!.Load();
        return [.. FindJobs(renderers.Select(r => r.GameObject)).Jobs.Where(job => job.Indices.Length > 0).GroupBy(job => job.Mesh)
            .Select(scales => new ImportedMesh(scales.First().Indices.Length / 3, [.. scales.Select(Size)]))];
    }

    /// <summary>How far a collider may reach past a mesh of a size, all in metres.</summary>
    internal static double ErrorFor(ColliderGeneration mode, double percent, Double3 size, out ErrorLimit limit)
    {
        double error = percent / 100.0 * Double3.Length(size);
        double min = mode == ColliderGeneration.ConvexHulls ? Math.Clamp(MinHullError * LongestSide(size), MinError, MaxError) : MinError;
        limit = error < min ? ErrorLimit.Minimum : error > MaxError ? ErrorLimit.Maximum : ErrorLimit.None;
        return limit switch { ErrorLimit.Minimum => min, ErrorLimit.Maximum => MaxError, _ => error };
    }

    /// <summary>Whether a mesh of a size in metres is too long to have convex hulls that keep to <see cref="MaxError"/>.</summary>
    internal static bool IsTooLongForHulls(Double3 size) => LongestSide(size) > MaxHullLength;

    private static double LongestSide(Double3 size) => Math.Max(size.X, Math.Max(size.Y, size.Z));

    private static MeshCollider AddMeshCollider(GameObject target, Mesh mesh)
    {
        MeshCollider collider = target.AddComponent<MeshCollider>();
        collider.Mesh = mesh;
        return collider;
    }

    private static bool IsSameStretch(Float3x3 a, Float3x3 b)
    {
        static float Largest(Float3 v) => Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z)));
        float size = Math.Max(Largest(a.C0), Math.Max(Largest(a.C1), Largest(a.C2)));
        return Math.Max(Largest(a.C0 - b.C0), Math.Max(Largest(a.C1 - b.C1), Largest(a.C2 - b.C2))) <= SameStretch * size;
    }

    /// <summary>
    /// Makes an asset of each hull, back in the space of the mesh. <paramref name="occurrence"/> tells apart the jobs for
    /// meshes with the same name.
    /// </summary>
    private static void AddHullMeshes(Job job, int occurrence, ModelImportContext context)
    {
        if (job.Hulls.Count == 0) return;
        Double3x3 back = job.Stretch.Invert();
        bool isMirrored = Double3x3.Determinant(job.Stretch) < 0;
        foreach (ConvexHull hull in job.Hulls)
        {
            uint[] indices = Array.ConvertAll(hull.Indices, i => (uint)i);
            if (isMirrored) Array.Reverse(indices);
            Mesh mesh = NewMesh($"{job.Mesh.Name} Hull {job.HullMeshes.Count + 1}", Array.ConvertAll(hull.Vertices, v => (Float3)(back * v)), indices);
            job.HullMeshes.Add(mesh);
            // Named after the mesh it is for, so that adding one with another name to the file doesn't change which hull is
            // which. Meshes with the same name only have their order to tell them apart.
            context.AddSubAsset(mesh.Name, mesh, $"{SettingsKey}/{job.Mesh.Name}/{occurrence}/{job.HullMeshes.Count}");
        }
    }

    private static bool IsUnder(GameObject node, GameObject root)
    {
        for (GameObject? at = node; at.IsValid(); at = at.Parent)
            if (at == root) return true;
        return false;
    }

    private static void ReadTriangles(Job job)
    {
        Mesh mesh = job.Mesh;
        uint[] all = mesh.Indices;
        var indices = new List<int>(all.Length);
        for (int i = 0; i < mesh.SubMeshCount; i++)
        {
            SubMeshDescriptor part = mesh.GetSubMesh(i);
            if (part.Topology != Topology.Triangles) continue;
            for (int k = 0; k < part.IndexCount - part.IndexCount % 3; k++) indices.Add((int)all[part.IndexStart + k]);
        }
        job.Indices = [.. indices];
        job.Vertices = Array.ConvertAll(mesh.Vertices, v => (Double3)v);
    }

    private static void Decompose(Job job, ColliderImportSettings settings)
    {
        if (job.Indices.Length == 0) return;

        // Flattened to a plane or a line, it has no volume for a collider to have a size in.
        Double3x3 m = job.Stretch;
        double largest = Math.Max(Double3.Length(m.C0), Math.Max(Double3.Length(m.C1), Double3.Length(m.C2)));
        double volume = Math.Abs(Double3.Dot(m.C0, Double3.Cross(m.C1, m.C2)));
        if (!(volume > 1e-9 * largest * largest * largest))
        {
            job.Problem = "is scaled to nothing on one of its axes";
            return;
        }

        Double3 size = Size(job);
        if (settings.Mode == ColliderGeneration.ConvexHulls && IsTooLongForHulls(size))
        {
            job.Problem = $"is over {MaxHullLength} metres long, which is too large for convex hulls";
            return;
        }

        double maxError = ErrorFor(settings.Mode, settings.MaxErrorPercent, size, out _);
        int maxColliders = Math.Max(1, settings.MaxColliders);
        if (settings.Mode == ColliderGeneration.ConvexHulls)
            FindHulls(job, maxError, maxColliders);
        else
            FindPrimitives(job, maxError, maxColliders);
    }

    private static void FindHulls(Job job, double maxError, int maxColliders)
    {
        if (job.Indices.Length / 3 > MaxHullTriangles)
        {
            job.Problem = $"has {job.Indices.Length / 3} triangles, over the limit of {MaxHullTriangles} for convex hulls";
            return;
        }

        // In metres, as the error is, with any skew or stretch applied.
        Double3[] vertices = Array.ConvertAll(job.Vertices, v => job.Stretch * v);
        if (!CoacdDecomposition.IsWatertight(vertices, job.Indices))
        {
            job.Problem = "isn't watertight, which convex hulls need";
            return;
        }
        job.Hulls = CoacdDecomposition.Run(vertices, job.Indices, new CoacdOptions { Threshold = maxError, ThresholdInMeshUnits = true }, out CoacdStatus status);
        if (status == CoacdStatus.BudgetReached) job.Problem = "is too large or detailed for convex hulls at this accuracy";
        else if (job.Hulls.Count == 0) job.Problem = "is flat, so it has no convex hulls";
        else if (status == CoacdStatus.MissingFlatPiece) job.Problem = "has a flat piece, which can't have a convex hull";
        else if (status == CoacdStatus.ReachesTooFar) job.Problem = "has parts that convex hulls can't follow at this accuracy";
        else if (job.Hulls.Count > maxColliders) job.Problem = $"needs {job.Hulls.Count} convex hulls, over the limit of {maxColliders}";
    }

    private static void FindPrimitives(Job job, double maxError, int maxColliders)
    {
        var options = new DecompositionOptions
        {
            Transform = job.Stretch,
            MaxError = maxError,
            MaxPrimitives = maxColliders,
        };
        DecompositionResult result = ConvexPrimitiveDecomposition.Run(job.Vertices, job.Indices, options);
        job.Problem = result.Status switch
        {
            DecompositionStatus.TooManyPrimitives => $"needs {result.Primitives.Count} primitives, over the limit of {options.MaxPrimitives}",
            DecompositionStatus.ReachesTooFar => "has parts that primitives can't follow at this accuracy",
            DecompositionStatus.BudgetReached => "is too large or detailed for primitives at this accuracy",
            _ => null,
        };
        if (job.Problem == null) job.Primitives = PrimitiveCollider.From(result, options);
    }

    /// <summary>The size of the drawn mesh's bounding box, in metres.</summary>
    private static Double3 Size(Job job)
    {
        var min = new Double3(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
        Double3 max = -min;
        foreach (int index in job.Indices)
        {
            if ((uint)index >= (uint)job.Vertices.Length) continue;
            Double3 v = job.Stretch * job.Vertices[index];
            // As the decompositions do, so that one bad vertex doesn't cost the mesh its colliders
            if (!double.IsFinite(v.X + v.Y + v.Z)) continue;
            min = new Double3(Math.Min(min.X, v.X), Math.Min(min.Y, v.Y), Math.Min(min.Z, v.Z));
            max = new Double3(Math.Max(max.X, v.X), Math.Max(max.Y, v.Y), Math.Max(max.Z, v.Z));
        }
        return max - min;
    }
}
