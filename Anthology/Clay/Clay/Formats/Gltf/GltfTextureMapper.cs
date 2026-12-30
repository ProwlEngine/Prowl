// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Clay.Importer;
using Prowl.Clay.Intermediate;
using Prowl.Clay.Internal.IO;

namespace Prowl.Clay.Formats.Gltf;

/// <summary>
/// Maps glTF <c>textures</c>/<c>images</c>/<c>samplers</c> into <see cref="IntermediateTexture"/> entries.
/// External image files are referenced by resolved path; data-URI and bufferView-backed images
/// are inlined as encoded bytes.
/// </summary>
internal static class GltfTextureMapper
{
    public static void MapAll(GltfDom dom, GltfBufferStore buffers, IntermediateScene scene, ImportContext ctx)
    {
        if (dom.Textures is null)
            return;

        // Two textures may reference one image with different samplers, and decoding or copying the
        // encoded bytes per texture doubles peak memory on a GLB with large embedded images for
        // nothing. The bytes are immutable from here on, so the copies can be shared.
        var imageCache = new Dictionary<int, ResolvedImage>();

        for (int t = 0; t < dom.Textures.Length; t++)
        {
            GltfTexture tex = dom.Textures[t];
            var inter = new IntermediateTexture
            {
                Name = tex.Name,
                Sampler = MapSampler(dom, tex.Sampler),
            };

            // The core source, when there is one, is the same image in a format every client can read
            if ((tex.Source ?? tex.Extensions?.Webp?.Source ?? tex.Extensions?.Dds?.Source) is { } sourceIndex && dom.Images is { } images && (uint)sourceIndex < (uint)images.Length)
            {
                GltfImage image = images[sourceIndex];
                inter.Name ??= image.Name;

                if (!imageCache.TryGetValue(sourceIndex, out ResolvedImage resolved))
                {
                    resolved = ResolveImage(image, buffers, ctx);
                    imageCache[sourceIndex] = resolved;
                }
                inter.EncodedBytes = resolved.EncodedBytes;
                inter.SourcePath = resolved.SourcePath;
                inter.MimeType = resolved.MimeType;
            }
            else
            {
                ctx.Log.Warning($"Texture {t} has no resolvable image source.", "GltfTextureMapper");
            }

            scene.Textures.Add(inter);
        }
    }

    /// <summary>Where one glTF image's pixels came from, shared by every texture referencing it.</summary>
    private readonly record struct ResolvedImage(byte[]? EncodedBytes, string? SourcePath, string? MimeType);

    private static ResolvedImage ResolveImage(GltfImage image, GltfBufferStore buffers, ImportContext ctx)
    {
        if (image.Uri is string uri)
        {
            if (DataUri.TryDecode(uri, out string mime, out byte[] data))
                return new ResolvedImage(data, null, !string.IsNullOrEmpty(image.MimeType) ? image.MimeType : mime);

            if (ctx.SourcePath is null)
            {
                ctx.Log.Warning($"Texture image '{uri}' is external but no source path is set; image bytes unavailable.",
                    "GltfTextureMapper");
                return default;
            }

            string? resolved = ctx.Resolver.Resolve(ctx.SourcePath, Uri.UnescapeDataString(uri));
            if (resolved is null)
            {
                ctx.Log.Warning($"Could not resolve image '{uri}'.", "GltfTextureMapper");
                return default;
            }

            return new ResolvedImage(null, resolved, image.MimeType ?? GuessMime(resolved));
        }

        if (image.BufferView is { } viewIndex)
        {
            GltfBufferView view = buffers.GetBufferView(viewIndex);
            return new ResolvedImage(buffers.GetBufferView(view).ToArray(), null, image.MimeType);
        }

        ctx.Log.Warning("Image has neither URI nor bufferView.", "GltfTextureMapper");
        return default;
    }

    private static IntermediateTextureSampler MapSampler(GltfDom dom, int? samplerIndex)
    {
        var s = new IntermediateTextureSampler();
        if (samplerIndex is not { } idx || dom.Samplers is not { } samplers || (uint)idx >= (uint)samplers.Length)
            return s;

        GltfSampler gs = samplers[idx];

        s.WrapU = MapWrap(gs.WrapS);
        s.WrapV = MapWrap(gs.WrapT);

        s.MagFilter = gs.MagFilter switch
        {
            GltfSamplerFilter.Nearest => TextureFilterMode.Point,
            _ => TextureFilterMode.Bilinear,
        };

        (s.MinFilter, s.GenerateMipmaps) = gs.MinFilter switch
        {
            GltfSamplerFilter.Nearest => (TextureFilterMode.Point, false),
            GltfSamplerFilter.Linear => (TextureFilterMode.Bilinear, false),
            GltfSamplerFilter.NearestMipmapNearest => (TextureFilterMode.Point, true),
            GltfSamplerFilter.LinearMipmapNearest => (TextureFilterMode.Bilinear, true),
            GltfSamplerFilter.NearestMipmapLinear => (TextureFilterMode.Point, true),
            GltfSamplerFilter.LinearMipmapLinear => (TextureFilterMode.Trilinear, true),
            _ => (TextureFilterMode.Trilinear, true),
        };

        return s;
    }

    private static TextureWrapMode MapWrap(int? wrap) => wrap switch
    {
        GltfSamplerWrap.ClampToEdge => TextureWrapMode.Clamp,
        GltfSamplerWrap.MirroredRepeat => TextureWrapMode.Mirror,
        _ => TextureWrapMode.Repeat,
    };

    private static string? GuessMime(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".ktx2" => "image/ktx2",
            ".webp" => "image/webp",
            ".dds" => "image/vnd-ms.dds",
            _ => null,
        };
}
