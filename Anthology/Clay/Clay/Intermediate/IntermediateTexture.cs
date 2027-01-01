// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector;

namespace Prowl.Clay.Intermediate;

/// <summary>Mutable counterpart of <see cref="Texture"/>. The image itself is never decoded.</summary>
public sealed class IntermediateTexture
{
    /// <summary>Texture name, or <c>null</c> when the source did not name it.</summary>
    public string? Name { get; set; }

    /// <summary>
    /// Path to the image file when the texture references an external one, or <c>null</c> when it
    /// is only available as <see cref="EncodedBytes"/>.
    /// </summary>
    public string? SourcePath { get; set; }

    /// <summary>
    /// The encoded image file (PNG, JPG, KTX2, ...) when it is embedded in the source or has been
    /// embedded by a post-process step; otherwise <c>null</c>.
    /// </summary>
    public byte[]? EncodedBytes { get; set; }

    /// <summary>MIME type of the image data (e.g. <c>image/png</c>), when known.</summary>
    public string? MimeType { get; set; }

    /// <summary>Wrap modes, filter modes and mipmap generation hint.</summary>
    public IntermediateTextureSampler Sampler { get; set; } = new();
}

/// <summary>Mutable counterpart of <see cref="TextureSampler"/>.</summary>
public sealed class IntermediateTextureSampler
{
    /// <summary>How U coordinates outside 0..1 are handled.</summary>
    public TextureWrapMode WrapU { get; set; } = TextureWrapMode.Repeat;

    /// <summary>How V coordinates outside 0..1 are handled.</summary>
    public TextureWrapMode WrapV { get; set; } = TextureWrapMode.Repeat;

    /// <summary>Filter used when the texture is minified.</summary>
    public TextureFilterMode MinFilter { get; set; } = TextureFilterMode.Trilinear;

    /// <summary>Filter used when the texture is magnified.</summary>
    public TextureFilterMode MagFilter { get; set; } = TextureFilterMode.Bilinear;

    /// <summary>Whether mipmaps should be generated for the texture.</summary>
    public bool GenerateMipmaps { get; set; } = true;
}
