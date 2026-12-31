// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;

using Prowl.Clay.Importer;
using Prowl.Runtime.Resources;

namespace Prowl.Runtime.AssetImporting;

public struct ModelImporterSettings
{
    /// <summary>Generate normals if the mesh doesn't have them.</summary>
    public bool GenerateNormals = true;

    /// <summary>Use smooth (angle-weighted vertex) normals instead of flat/faceted.</summary>
    public bool GenerateSmoothNormals = true;

    /// <summary>
    /// Edges sharper than this stay hard when generating smooth normals; the vertices along them
    /// are split so each side keeps its own normal. Only used when <see cref="GenerateSmoothNormals"/>
    /// is on.
    /// </summary>
    public float SmoothNormalsAngleDeg = 80f;

    /// <summary>Force recalculate normals even if the mesh already has them.</summary>
    public bool RecalculateNormals = false;

    /// <summary>Generate tangent vectors for normal mapping.</summary>
    public bool CalculateTangentSpace = true;

    /// <summary>Uniform scale applied to all vertex positions.</summary>
    public float UnitScale = 1.0f;

    /// <summary>
    /// Build the materials the file describes. Off makes every renderer fall back to the default
    /// </summary>
    public bool ImportMaterials = true;

    /// <summary>
    /// Keep morph targets. Off drops them, which is worth doing for a model whose shapes the game
    /// never drives: the deltas are a full extra copy of the vertex data per shape.
    /// </summary>
    public bool ImportBlendShapes = true;

    /// <summary>
    /// Merge sibling meshes that share a material into one. Reduces draw calls for models authored
    /// as many small parts, at the cost of the parts no longer being separately addressable.
    /// </summary>
    public bool OptimizeMeshes = false;

    /// <summary>
    /// Collapse pass-through nodes, folding their transforms into their children. Sockets, markers,
    /// bones, animated nodes and anything carrying metadata are kept regardless.
    /// </summary>
    public bool OptimizeHierarchy = false;

    /// <summary>Node names <see cref="OptimizeHierarchy"/> must never collapse.</summary>
    public string[] PreserveNodeNames = [];

    /// <summary>
    /// Fail the import when the file fails cross-reference validation, instead of warning and
    /// importing whatever survived.
    /// </summary>
    public bool StrictValidation = false;

    /// <summary>
    /// Which scene to import from a file defining several, or -1 for the one the file nominates.
    /// </summary>
    public int SceneIndex = -1;

    /// <summary>
    /// Create a <see cref="Camera"/> for every camera the file defines. Imported cameras are added
    /// disabled, since they describe viewpoints the author set up rather than the one the game
    /// renders from.
    /// </summary>
    public bool ImportCameras = true;

    /// <summary>Create a light component for every punctual light the file defines.</summary>
    public bool ImportLights = true;

    /// <summary>Generate a lightmap UV set (UV2) for every mesh via Prowl.Unwrapper. Off by default
    /// (it's slow and some models ship their own UV2); the built-in default models force it on.</summary>
    public bool GenerateLightmapUVs = false;

    /// <summary>
    /// Simplifies every static mesh into coarser levels drawn as it shrinks on screen. Meshes on nodes named
    /// like Name_LOD0, Name_LOD1 under one parent take those as their levels instead.
    /// </summary>
    public bool GenerateLods = true;

    /// <summary>
    /// How many pixels a generated level's simplification may shift the surface by on a 1080 pixel high view before
    /// a finer level takes over. Higher drops to coarser levels sooner.
    /// </summary>
    public float LodPixelError = 4f;

    /// <summary>
    /// Where a material comes from. Null builds every material the file describes; an implementation
    /// can point a slot at an asset that was extracted out of the model instead.
    /// </summary>
    public IModelMaterialResolver? MaterialResolver;

    /// <summary>Strategy for turning a model's texture references into textures. Null (the default)
    /// uses <see cref="DefaultModelTextureResolver"/>, which decodes/GPU-uploads immediately - correct
    /// for a direct runtime load with no separate asset-tracking step. The editor importer supplies
    /// its own resolver that only ever produces database textures, with no decode of its own.</summary>
    public IModelTextureResolver? TextureResolver;

    /// <summary>
    /// File resolver to be used for external file references or streams.
    /// </summary>
    public IFileResolver? FileResolver;

    /// <summary>
    /// Settings per <see cref="IModelImportExtension"/>, by its key. An extension with no entry takes its defaults.
    /// </summary>
    public Dictionary<string, object>? Extensions;

    public ModelImporterSettings() { }
}

/// <summary>
/// Decides where a material comes from. The editor points a slot at an asset the user extracted out of
/// the model, so edits to it survive a reimport; anything it does not claim is built and owned by the
/// import as before.
/// </summary>
public interface IModelMaterialResolver
{
    /// <summary>
    /// The asset standing in for a material the file defines, or null to have the
    /// import build it. Returning null for a reference that has gone missing is what lets a model
    /// heal itself on the next reimport.
    /// </summary>
    Material? Resolve(string materialName);
}

/// <summary>
/// Result of a model import live objects ready for the asset database to process.
/// </summary>
public class ModelImportResult
{
    public GameObject? RootGO;
    public List<Mesh> Meshes = [];
    /// <summary>The materials this import built and owns. Extracted ones are referenced, not listed.</summary>
    public List<Material> Materials = [];

    /// <summary>What the <see cref="IModelImportExtension"/>s added, in order.</summary>
    public List<ModelSubAsset> SubAssets = [];
}

/// <summary>
/// Loads .gltf / .glb / .obj into a fully-baked <see cref="ModelImportResult"/>. Backed by the
/// Prowl.Clay library (the previous in-tree GltfImporter / ObjImporter were retired in favor of
/// this single unified path).
/// </summary>
public static class ModelImporter
{
    public static ModelImportResult Import(FileInfo assetPath, ModelImporterSettings? settings = null)
    {
        ModelImporterSettings s = settings ?? new ModelImporterSettings();
        return PostProcess(ClayBackedImporter.Import(assetPath, s), s);
    }

    public static ModelImportResult Import(Stream stream, string virtualPath, ModelImporterSettings? settings = null)
    {
        ModelImporterSettings s = settings ?? new ModelImporterSettings();
        return PostProcess(ClayBackedImporter.Import(stream, virtualPath, s), s);
    }

    private static ModelImportResult PostProcess(ModelImportResult result, ModelImporterSettings settings)
    {
        // Lightmap UV2 generation lives in the runtime import path so the built-in default models
        // (parsed via this importer at runtime) get it too, not just editor-imported models.
        if (settings.GenerateLightmapUVs)
            for (int i = 0; i < result.Meshes.Count; i++)
                LightmapUVGenerator.Generate(result.Meshes[i]);
        return result;
    }
}

/// <summary>
/// Strategy for turning a model's texture references into textures during import.
/// Invoked once per distinct texture the model references (the caller caches and reuses the result
/// across every material slot that references the same texture).
/// <para/>
/// The default (used when nothing else is supplied) decodes and GPU-uploads immediately - correct
/// for a direct runtime load with no separate asset-tracking step to hand off to. The editor supplies
/// its own implementation that never decodes another asset's pixel data itself: an externally
/// referenced texture is resolved purely by path, against the asset database's existing GUID for
/// that file, and an embedded texture is registered as a proper sub-asset for the asset database to
/// own and cache - so importing a model never grows or duplicates the pixel data of anything else.
/// </summary>
public interface IModelTextureResolver
{
    /// <summary>
    /// Resolve a texture referenced by a sibling file on disk. <paramref name="sourcePath"/> is
    /// always an already-resolved, existing, absolute path. <paramref name="srgb"/> says whether materials sample it as
    /// colour, so the GPU decodes it; normal, surface and occlusion maps are data.
    /// </summary>
    /// <returns>The texture, or null if it can't/shouldn't be resolved - the caller falls back to the
    /// material slot's built-in default texture (Grid/Normal/Surface/Emission).</returns>
    Texture2D? ResolveExternal(string sourcePath, bool srgb);

    /// <summary>
    /// Resolve a texture embedded directly in the model file (GLB bufferView, FBX Video::Clip
    /// content, data: URI - no file of its own).
    /// </summary>
    /// <returns>The texture, or null if it can't/shouldn't be resolved.</returns>
    Texture2D? ResolveEmbedded(string? name, byte[] encodedBytes, string? mimeType, bool srgb);
}

/// <summary>
/// The <see cref="IModelTextureResolver"/> used when a model import doesn't supply its own -
/// i.e. every genuine direct runtime load, with no separate asset-tracking system to hand
/// resolution off to. Decodes and GPU-uploads immediately, matching how model-referenced textures
/// were always loaded before this resolver existed.
/// </summary>
public sealed class DefaultModelTextureResolver : IModelTextureResolver
{
    public static readonly DefaultModelTextureResolver Instance = new();

    public Texture2D? ResolveExternal(string sourcePath, bool srgb)
    {
        try
        {
            var tex = Texture2D.FromFile(sourcePath, mipmaps: true, srgb: srgb);
            if (string.IsNullOrEmpty(tex.Name))
                tex.Name = Path.GetFileNameWithoutExtension(sourcePath);
            return tex;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[Clay] Failed to load external texture '{sourcePath}': {ex.Message}");
            return default;
        }
    }

    public Texture2D? ResolveEmbedded(string? name, byte[] encodedBytes, string? mimeType, bool srgb)
    {
        try
        {
            using var ms = new MemoryStream(encodedBytes);
            var tex = Texture2D.FromStream(ms, mipmaps: true, srgb: srgb);
            tex.Name = string.IsNullOrWhiteSpace(name) ? "EmbeddedTexture" : name;
            return tex;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[Clay] Failed to load embedded texture '{name ?? "(unnamed)"}': {ex.Message}");
            return default;
        }
    }
}
