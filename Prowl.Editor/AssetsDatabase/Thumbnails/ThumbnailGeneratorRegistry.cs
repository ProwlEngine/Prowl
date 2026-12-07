using System;
using System.Threading.Tasks;

using Prowl.Aperture;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.Thumbnails;

/// <summary> Specifies the type of asset for which the decorated class generates thumbnails. </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public class CustomThumbnailGeneratorAttribute : Attribute
{
    /// <summary> Gets the type of asset this thumbnail generator handles. </summary>
    public Type TargetType { get; }
    /// <summary> Initializes a new instance of CustomThumbnailGeneratorAttribute for the specified target type. </summary>
    public CustomThumbnailGeneratorAttribute(Type targetType) => TargetType = targetType;
}

/// <summary> Defines a method for generating thumbnail images for engine assets. </summary>
public interface IThumbnailGenerator
{
    /// <summary>
    /// Generates a thumbnail for the specified asset.
    /// </summary>
    /// <param name="asset">The asset to generate a thumbnail for.</param>
    /// <param name="sourceFilePath">The absolute path of the asset's source file, or <c>null</c> if it has none (a sub-asset, for example).</param>
    /// <returns>
    /// A task that yields a <see cref="ThumbnailGenerator.ThumbnailSize"/>-square RGBA8 image with premultiplied alpha, top row first.
    /// The caller owns the image and disposes it.
    /// </returns>
    /// <exception cref="Exception">The thumbnail could not be generated. The exception may be thrown directly or carried by a faulted task.</exception>
    Task<Image> Generate(EngineObject asset, string? sourceFilePath);
}

// ================================================================
//  Built-in thumbnail generators
// ================================================================

[CustomThumbnailGenerator(typeof(Texture2D))]
internal class Texture2DThumbnailGenerator : IThumbnailGenerator
{
    public Task<Image> Generate(EngineObject asset, string? sourceFilePath)
        => Task.FromResult(sourceFilePath != null
            ? ThumbnailGenerator.GenerateForTextureFile(sourceFilePath)
            : ThumbnailGenerator.GenerateForTexture((Texture2D)asset));
}

[CustomThumbnailGenerator(typeof(Sprite))]
internal class SpriteThumbnailGenerator : IThumbnailGenerator
{
    public Task<Image> Generate(EngineObject asset, string? sourceFilePath)
        => Task.FromResult(ThumbnailGenerator.GenerateForSprite((Sprite)asset));
}

[CustomThumbnailGenerator(typeof(Material))]
internal class MaterialThumbnailGenerator : IThumbnailGenerator
{
    public Task<Image> Generate(EngineObject asset, string? sourceFilePath)
        => ThumbnailGenerator.GenerateFor3D(p => p.SetupForMaterial((Material)asset));
}

[CustomThumbnailGenerator(typeof(Mesh))]
internal class MeshThumbnailGenerator : IThumbnailGenerator
{
    public Task<Image> Generate(EngineObject asset, string? sourceFilePath)
        => ThumbnailGenerator.GenerateFor3D(p => p.SetupForMesh((Mesh)asset));
}

[CustomThumbnailGenerator(typeof(PrefabAsset))]
internal class PrefabAssetThumbnailGenerator : IThumbnailGenerator
{
    public Task<Image> Generate(EngineObject asset, string? sourceFilePath)
        => ThumbnailGenerator.GenerateFor3D(p => p.SetupForPrefab((PrefabAsset)asset));
}
