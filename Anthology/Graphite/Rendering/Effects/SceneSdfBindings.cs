using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>Binds a world's scene SDF as Graphite/SceneSdf.glsl reads it.</summary>
internal static class SceneSdfBindings
{
    private static readonly PropertyID s_distance = "SceneSdf_DistanceTexture", s_ids = "SceneSdf_IdTexture", s_instances = "SceneSdf_Instances",
        s_cascades = "SceneSdf_Cascades", s_materials = "SceneSdf_Materials", s_shape = "SceneSdf_Shape";

    /// <summary>The voxel box's first corner from the scene SDF's anchor and its voxel size, for rays traced in voxel units.</summary>
    public static readonly PropertyID VoxelOrigin = "Graphite_VoxelSdfOrigin";

    public static void Bind(PropertySet properties, in SceneSdfInputs inputs, Sampler linear, Sampler point)
    {
        properties.SetTexture(s_distance, inputs.Distance, linear);
        properties.SetTexture(s_ids, inputs.Ids, point);
        properties.SetBuffer(s_instances, inputs.Instances);
        properties.SetBuffer(s_materials, inputs.Materials);
        properties.SetBuffer(s_cascades, inputs.Cascades);
        properties.SetInt4(s_shape, new Int4(inputs.CascadeCount, inputs.Resolution, 0, 0));
    }
}
