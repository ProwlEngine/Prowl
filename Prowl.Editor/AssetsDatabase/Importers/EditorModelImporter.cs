using System;
using System.Collections.Generic;
using System.IO;

using Prowl.Echo;
using Prowl.Editor.Projects;
using Prowl.Runtime;
using Prowl.Runtime.AssetImporting;
using Prowl.Runtime.Resources;

using ClayFileResolver = Prowl.Clay.Importer.FileResolver;

namespace Prowl.Editor.Importers;

/// <summary> Imports .gltf, .glb, .obj, .fbx and .bvh model files into the editor asset database. Produces a PrefabAsset with meshes, materials, animations, textures and mesh features as sub-assets. </summary>
[ImporterFor(".gltf", ".glb", ".obj", ".fbx", ".bvh")]
public class EditorModelImporter : AssetImporter
{
    // 7: Model became a PrefabAsset, which serializes its tree through a backing field.
    // 8: normals now come from Clay, which splits vertices on hard edges.
    // 12: Clay negates X instead of Z, so models face +Z as authored, and cameras and lights sit on a child.
    // 13: only cameras and spot lights sit on a turned child, directional and point lights stay on the node.
    // 20: compressed animation clips are written in Motion format 3, with variable bit rates per segment.
    // 21: texture transforms are flipped along with the UVs and keep their rotation, and glTF files can use meshopt compression.
    // 22: materials take their index of refraction and specular reflectance from the file.
    // 23: lines and points keep their topology, every part of a mesh that mixes them with triangles is kept, and LODs past the limit are left out.
    private const int BaseVersion = 23;

    /// <summary>The settings the model importer stored at the top level before they moved under "animation".</summary>
    private static readonly string[] s_legacyAnimationKeys =
        ["importAnimations", "loopAnimations", "rigType", "animationSampleRate", "compressAnimations", "clips", "humanoidMap"];
    private const string AnimationKey = "animation";
    /// <summary> The importer's own base version plus the SDF settings' version, so changing those reimports every model. </summary>
    public override int Version => BaseVersion + MeshSDFImport.Version;

    /// <summary>Splits the comma-separated preserve list the inspector stores as one field.</summary>
    private static string[] SplitNodeNames(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary> Imports the model file at ctx.AbsolutePath, registers meshes, materials, animations and generated mesh features as sub-assets, and sets the main asset to a PrefabAsset containing the serialized GameObject hierarchy. </summary>
    public override bool Import(ImportContext ctx)
    {
        try
        {
            // The editor's resolver never decodes another asset's pixel data itself: external
            // textures resolve to the already-imported project asset by path/GUID, and embedded ones
            // are registered as sub-assets. Unconditional, not settings-gated: holds for every
            // editor import.
            var importSettings = new ModelImporterSettings { TextureResolver = new EditorModelTextureResolver(ctx) };
            if (ctx.Settings != null)
            {
                EchoObject s = ctx.Settings;
                UpgradeSettings(s);
                importSettings.GenerateNormals = !s.TryGet("generateNormals", out EchoObject? gn) || gn.BoolValue;
                importSettings.GenerateSmoothNormals = !s.TryGet("generateSmoothNormals", out EchoObject? gsn) || gsn.BoolValue;
                importSettings.SmoothNormalsAngleDeg = s.TryGet("smoothNormalsAngle", out EchoObject? sna) ? sna.FloatValue : 80f;
                importSettings.RecalculateNormals = s.TryGet("recalculateNormals", out EchoObject? rn) && rn.BoolValue;
                importSettings.CalculateTangentSpace = !s.TryGet("calculateTangents", out EchoObject? ct) || ct.BoolValue;
                importSettings.UnitScale = s.TryGet("unitScale", out EchoObject? us) ? us.FloatValue : 1.0f;
                importSettings.ImportMaterials = !s.TryGet("importMaterials", out EchoObject? im) || im.BoolValue;
                importSettings.ImportBlendShapes = !s.TryGet("importBlendShapes", out EchoObject? ibs) || ibs.BoolValue;
                importSettings.OptimizeMeshes = s.TryGet("optimizeMeshes", out EchoObject? om) && om.BoolValue;
                importSettings.OptimizeHierarchy = s.TryGet("optimizeHierarchy", out EchoObject? oh) && oh.BoolValue;
                importSettings.PreserveNodeNames = SplitNodeNames(s.TryGet("preserveNodeNames", out EchoObject? pnn) ? pnn.StringValue : null);
                importSettings.StrictValidation = s.TryGet("strictValidation", out EchoObject? sv) && sv.BoolValue;
                importSettings.SceneIndex = s.TryGet("sceneIndex", out EchoObject? si) ? si.IntValue : -1;
                importSettings.ImportCameras = !s.TryGet("importCameras", out EchoObject? ic) || ic.BoolValue;
                importSettings.ImportLights = !s.TryGet("importLights", out EchoObject? il) || il.BoolValue;
                importSettings.MaterialResolver = new ExtractedMaterialResolver(s);
                importSettings.Extensions = ReadExtensionSettings(s);
                // Off by default (slow; some models ship their own UV2). The importer runs the
                // unwrap in its post-process so the baked UV2 is captured before serialization.
                importSettings.GenerateLightmapUVs = s.TryGet("generateLightmapUVs", out EchoObject? glu) && glu.BoolValue;
                importSettings.GenerateLods = !s.TryGet("generateLods", out EchoObject? gl) || gl.BoolValue;
                importSettings.LodPixelError = s.TryGet("lodPixelError", out EchoObject? lpe) ? lpe.FloatValue : 4f;
                importSettings.FileResolver = new EditorModelFileResolver(ctx.AbsolutePath, Project.Current);
            }

            // 1. Import creates live meshes, materials, animations, GO hierarchy (+ UV2 if enabled).
            ModelImportResult data = ModelImporter.Import(new FileInfo(ctx.AbsolutePath), importSettings);

            // 2. Register sub-assets assigns deterministic GUIDs immediately
            // Order: the model file has no stable per-mesh key of its own, and it is read front to back.
            string[] meshIdentities = new string[data.Meshes.Count];
            for (int i = 0; i < data.Meshes.Count; i++)
                meshIdentities[i] = ctx.AddSubAsset(data.Meshes[i].Name ?? $"Mesh_{i}", data.Meshes[i], SubAssetIdentity.Order);

            for (int i = 0; i < data.Materials.Count; i++)
                ctx.AddSubAsset(data.Materials[i].Name ?? $"Material_{i}", data.Materials[i], SubAssetIdentity.Order);

            foreach (ModelSubAsset sub in data.SubAssets)
                ctx.AddSubAsset(string.IsNullOrWhiteSpace(sub.Asset.Name) ? sub.Name : sub.Asset.Name, sub.Asset,
                    sub.Key == null ? SubAssetIdentity.Order : SubAssetIdentity.Key(sub.Key));

            // Model-referenced textures are already resolved by this point: an external one is the database's
            // texture, and an embedded one is registered as a sub-asset, both by EditorModelTextureResolver
            // while ModelImporter.Import() ran above.

            // 2b. Generate mesh features (SDF, BVH, Prism, ...) per mesh, registered as sub-assets.
            MeshSDFImport.Generate(data.Meshes, ctx.Settings, data.RootGO);

            // 3. Serialize GO hierarchy. Sub-assets have their IDs, so they serialize as references.
            //    Tracked (matching SceneImporter/PrefabImporter) so the prefab's own dependency list
            //    reflects what its GameObject hierarchy actually references.
            //    A model is a prefab: dropping one into a scene produces an instance linked back here,
            //    so changing import settings and reimporting updates those instances in place.
            var prefab = new PrefabAsset { Name = ctx.FileName, InstanceType = PrefabInstanceType.Model };
            if (data.RootGO.IsValid())
            {
                // The tree is built fresh from the file on every import, so its identities would be new
                // every time and every instance in the project would lose its overrides on any reimport.
                StabilizeIdentities(data.RootGO);

                SerializationContext goSerCtx = ImportHelper.CreateTrackingContext(out HashSet<Guid>? goDependencies);
                prefab.GameObjectData = Serializer.Serialize(typeof(object), data.RootGO, goSerCtx);
                foreach (Guid dep in goDependencies)
                    ctx.AddDependency(dep);
            }

            ctx.SetMainAsset(prefab);
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogError($"Failed to import model: {ctx.AbsolutePath}\n{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Moves the animation settings older metas kept at the top level under "animation". Once that block exists it
    /// wins, and any top level copy left by an apply that merged over the old meta is dropped.
    /// </summary>
    public override void UpgradeSettings(EchoObject settings)
    {
        if (settings.TagType != EchoType.Compound) return;
        bool hasBlock = settings.TryGet(AnimationKey, out EchoObject? block);
        foreach (string key in s_legacyAnimationKeys)
        {
            if (!settings.TryGet(key, out EchoObject? value)) continue;
            settings.Remove(key);
            if (hasBlock) continue;
            if (block == null) settings[AnimationKey] = block = EchoObject.NewCompound();
            block[key] = value;
        }
    }

    /// <summary>The settings of each model import extension, read from the block under its key.</summary>
    private static Dictionary<string, object>? ReadExtensionSettings(EchoObject settings)
    {
        Dictionary<string, object>? result = null;
        foreach (IModelImportExtension extension in RuntimeImporters.ModelExtensions)
        {
            if (!settings.TryGet(extension.Key, out EchoObject? block) || block.TagType != EchoType.Compound) continue;
            object defaults = extension.CreateSettings();
            try
            {
                if (Serializer.Deserialize(block, defaults.GetType()) is { } read)
                    (result ??= [])[extension.Key] = read;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Model] The '{extension.Key}' import settings could not be read, so the defaults are used: {ex.Message}");
            }
        }
        return result;
    }

    /// <summary>
    /// Gives every object an identity derived from where it sits rather than from its constructor, so
    /// importing the same file twice produces the same ones and instances keep their overrides across a
    /// reimport. Renaming or moving a node therefore reads as a different object and orphans its
    /// overrides, which is unavoidable while the source file carries no identities of its own.
    /// </summary>
    internal static void StabilizeIdentities(GameObject go, string path = "$Root")
    {
        go.SetIdentifier(BuiltInAssets.DeterministicGuid($"$GeneratedPrefab/{path}"));

        var perType = new Dictionary<string, int>();
        foreach (Component component in go.GetComponents<Component>())
        {
            string type = component.GetType().FullName ?? component.GetType().Name;
            perType.TryGetValue(type, out int ordinal);
            perType[type] = ordinal + 1;

            component.Identifier = BuiltInAssets.DeterministicGuid($"$GeneratedPrefab/{path}#{type}#{ordinal}");
        }

        // Siblings can share a name, so the key says which one of those this is.
        var perName = new Dictionary<string, int>();
        foreach (GameObject child in go.Children)
        {
            perName.TryGetValue(child.Name, out int ordinal);
            perName[child.Name] = ordinal + 1;

            StabilizeIdentities(child, ordinal == 0 ? $"{path}/{child.Name}" : $"{path}/{child.Name}[{ordinal}]");
        }
    }

    /// <summary> Returns the default import settings as an EchoObject compound, including normals, tangents, UVs, animation wrap mode, camera/light import toggles and mesh feature defaults. </summary>
    public override EchoObject? DefaultSettings()
    {
        var s = EchoObject.NewCompound();
        s["generateNormals"] = new EchoObject(true);
        s["generateSmoothNormals"] = new EchoObject(true);
        s["smoothNormalsAngle"] = new EchoObject(80.0f);
        s["recalculateNormals"] = new EchoObject(false);
        s["calculateTangents"] = new EchoObject(true);
        s["flipUVs"] = new EchoObject(true);
        s["unitScale"] = new EchoObject(1.0f);
        s["importCameras"] = new EchoObject(true);
        s["importLights"] = new EchoObject(true);
        s[ModelImportKeys.MaterialRemap] = EchoObject.NewCompound();
        s["generateLightmapUVs"] = new EchoObject(false);
        s["generateLods"] = new EchoObject(true);
        s["lodPixelError"] = new EchoObject(4f);
        MeshSDFImport.PopulateDefaults(s);
        return s;
    }
}

/// <summary>
/// The editor's <see cref="IModelTextureResolver"/>: never decodes another asset's pixel data.
/// An externally referenced texture is resolved purely by path, against the asset database's
/// existing GUID for that file. An embedded texture is registered as a proper sub-asset of the
/// model for the asset database to own and cache (this is the one case that still has to decode -
/// there's no separate file for the asset database to already know about).
/// </summary>
internal sealed class EditorModelTextureResolver : IModelTextureResolver
{
    private readonly ImportContext _ctx;
    private readonly Project? _project;
    private readonly EditorAssetBackend? _db;

    public EditorModelTextureResolver(ImportContext ctx)
    {
        _ctx = ctx;
        _project = Project.Current;
        _db = EditorAssetBackend.Instance;
    }

    // A texture file keeps its own import settings, its sRGB setting included
    public Texture2D? ResolveExternal(string sourcePath, bool srgb)
    {
        if (_db == null || _project == null) return null;

        // sourcePath is always already a resolved, existing, absolute path (guaranteed by Clay's
        // Texture.SourcePath contract), so it maps straight to an asset path in either root.
        if (_project.GetAssetPath(sourcePath) is not { } relativePath)
        {
            Debug.LogWarning($"[Clay] External texture '{sourcePath}' is not under the project's " +
                "Assets or Packages folder - using the default fallback texture instead.");
            return null;
        }
        AssetEntry? entry = _db.GetEntry(relativePath);
        if (entry == null)
        {
            Debug.LogWarning($"[Clay] External texture '{sourcePath}' (resolved to '{relativePath}') has no " +
                "tracked asset entry - using the default fallback texture instead. Has it been imported yet?");
            return null;
        }

        _ctx.AddDependency(entry.Guid);
        return AssetDatabase.Get<Texture2D>(entry.Guid);
    }

    public Texture2D? ResolveEmbedded(string? name, byte[] encodedBytes, string? mimeType, bool srgb)
    {
        try
        {
            using var ms = new MemoryStream(encodedBytes);
            var tex = Texture2D.FromStream(ms, mipmaps: true, srgb: srgb);
            tex.Name = string.IsNullOrWhiteSpace(name) ? "EmbeddedTexture" : name;
            _ctx.AddSubAsset(tex.Name, tex, SubAssetIdentity.Order);
            return tex;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[Clay] Failed to load embedded texture '{name ?? "(unnamed)"}': {ex.Message}");
            return null;
        }
    }
}

/// <summary>
/// Resolves model-related file paths within the editor asset and package hierarchy.
/// </summary>
internal sealed class EditorModelFileResolver : ClayFileResolver
{
    private readonly string _modelDirectory;
    private readonly string _assetRoot;

    public EditorModelFileResolver(string modelPath, Project? project) : base()
    {
        string fullModelPath = Path.GetFullPath(modelPath);
        _modelDirectory = Path.GetDirectoryName(fullModelPath)!;
        _assetRoot = FindAssetRoot(fullModelPath, _modelDirectory, project);
    }

    public override string? Resolve(string modelPath, string relativePath)
    {
        string? resolved = base.Resolve(modelPath, relativePath);
        if (resolved != null) return resolved;

        string fileName = Path.GetFileName(relativePath);
        if (string.IsNullOrEmpty(fileName)) return null;

        string inModelDirectory = Path.Combine(_modelDirectory, fileName);
        if (File.Exists(inModelDirectory)) return Path.GetFullPath(inModelDirectory);

        string? directory = _modelDirectory;
        while (directory != null && IsWithinOrEqual(directory, _assetRoot))
        {
            string texturePath = Path.Combine(directory, "Textures", fileName);
            if (File.Exists(texturePath)) return Path.GetFullPath(texturePath);
            if (directory.Equals(_assetRoot, StringComparison.OrdinalIgnoreCase)) break;
            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    private static string FindAssetRoot(string modelPath, string modelDirectory, Project? project)
    {
        if (project == null || project.GetAssetPath(modelPath) is not { } assetPath)
            return modelDirectory;

        if (!Project.IsPackagePath(assetPath))
            return Path.GetFullPath(project.AssetsPath);

        string? packageName = Project.PackageNameOf(assetPath);
        if (packageName == null)
            return Path.GetFullPath(project.PackagesPath);

        string packageRoot = Path.Combine(project.PackagesPath, packageName);
        return Path.GetFullPath(Project.IsPackageFolder(packageRoot) ? packageRoot : project.PackagesPath);
    }

    private static bool IsWithinOrEqual(string path, string root)
        => path.Equals(root, StringComparison.OrdinalIgnoreCase) || Project.IsInside(path, root);
}
