using System;
using System.Collections.Generic;

using Prowl.Echo;
using Prowl.Graphite.Rendering;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Editor.Importers;

/// <summary>
/// The signed distance fields imported meshes are saved with: the project's settings, which a model or mesh
/// importer can override under its "sdf" settings block.
/// </summary>
public static class MeshSDFImport
{
    private const int GeneratorVersion = 7;

    public const string Key = "sdf";
    public const string OverrideKey = "override";
    public const string GenerateKey = "generate";
    public const string VoxelSizeKey = "voxelSize";
    public const string MaxResolutionKey = "maxResolution";

    /// <summary>Whether meshes get an SDF. Set from the project's asset settings.</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>How every mesh's SDF is built. Set from the project's asset settings.</summary>
    public static SdfOptions Options { get; set; } = SdfOptions.Default;

    /// <summary>
    /// Added to the mesh importers' versions, so changing the generator or the project's settings reimports every mesh,
    /// including those that turn SDFs on for themselves.
    /// </summary>
    public static int Version => unchecked(GeneratorVersion + (Enabled
        ? BitConverter.SingleToInt32Bits(Options.VoxelSize) * 31 + Options.MaxResolution * 7919 + 1
        : 0));

    /// <summary>Writes an importer's SDF block, following the project until overridden.</summary>
    public static void PopulateDefaults(EchoObject settings)
    {
        var sdf = EchoObject.NewCompound();
        sdf[OverrideKey] = new EchoObject(false);
        sdf[GenerateKey] = new EchoObject(true);
        sdf[VoxelSizeKey] = new EchoObject(Options.VoxelSize);
        sdf[MaxResolutionKey] = new EchoObject(Options.MaxResolution);
        settings[Key] = sdf;
    }

    /// <summary>Whether to generate and with what options, from the importer's override or else the project.</summary>
    public static bool Resolve(EchoObject? settings, out SdfOptions options)
    {
        options = Options;
        if (settings == null || !settings.TryGet(Key, out EchoObject? sdf) || !sdf.TryGet(OverrideKey, out EchoObject? over) || !over.BoolValue)
            return Enabled;

        if (sdf.TryGet(VoxelSizeKey, out EchoObject? voxel)) options.VoxelSize = MathF.Max(0.001f, voxel.FloatValue);
        if (sdf.TryGet(MaxResolutionKey, out EchoObject? max)) options.MaxResolution = Math.Max(SdfOptions.MinResolution, max.IntValue);
        return !sdf.TryGet(GenerateKey, out EchoObject? generate) || generate.BoolValue;
    }

    /// <summary>
    /// Gives every mesh its SDF, or clears it when the settings turn them off. With the imported <paramref name="root"/>,
    /// voxels are sized in world units by how much the renderers under it scale each mesh.
    /// </summary>
    public static void Generate(IReadOnlyList<Mesh> meshes, EchoObject? settings, GameObject? root = null)
    {
        if (Resolve(settings, out SdfOptions options))
        {
            Mesh.GenerateSDFs(meshes, options, readBack: true, root.IsValid() ? WorldScales(meshes, root) : null);
            return;
        }
        foreach (Mesh mesh in meshes)
            mesh.SDF = null;
    }

    // The largest scale any renderer under the root draws each mesh at, 1 for a mesh none draws
    private static float[] WorldScales(IReadOnlyList<Mesh> meshes, GameObject root)
    {
        var largest = new Dictionary<Mesh, float>();
        void Note(Mesh? mesh, Transform transform)
        {
            if (mesh.IsNotValid()) return;
            Float3 lossy = transform.LossyScale;
            float scale = MathF.Max(MathF.Abs(lossy.X), MathF.Max(MathF.Abs(lossy.Y), MathF.Abs(lossy.Z)));
            largest[mesh] = MathF.Max(largest.GetValueOrDefault(mesh), scale);
        }
        foreach (MeshRenderer renderer in root.GetComponentsInChildren<MeshRenderer>())
            Note(renderer.Mesh, renderer.Transform);
        foreach (SkinnedMeshRenderer renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>())
            Note(renderer.SharedMesh, renderer.Transform);

        var scales = new float[meshes.Count];
        for (int i = 0; i < meshes.Count; i++)
            scales[i] = largest.TryGetValue(meshes[i], out float scale) && scale > 0f ? scale : 1f;
        return scales;
    }
}
