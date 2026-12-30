// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Concurrent;

using Prowl.Clay.Importer;
using Prowl.Clay.Internal.IO;

namespace Prowl.Clay.Formats.Gltf;

/// <summary>
/// Resolves and caches the raw bytes for every <see cref="GltfBuffer"/> declared in a glTF document.
/// </summary>
/// <remarks>
/// Buffer URIs come in three flavors:
/// <list type="bullet">
/// <item>Missing (only legal for the implicit GLB buffer): bytes are the BIN chunk.</item>
/// <item><c>data:</c> URI: bytes are inline base64.</item>
/// <item>Relative or absolute path: bytes are read via <see cref="IFileResolver"/>.</item>
/// </list>
/// Buffers that only hold the uncompressed fallback of compressed buffer views are never read, so they aren't resolved.
/// </remarks>
internal sealed class GltfBufferStore
{
    private readonly byte[]?[] _bytes;
    private readonly GltfDom _dom;
    private readonly ConcurrentDictionary<GltfBufferView, Lazy<byte[]>> _decompressed = [];

    public GltfBufferStore(GltfDom dom, byte[]? glbBin, ImportContext ctx)
    {
        _dom = dom;
        int n = dom.Buffers?.Length ?? 0;
        _bytes = new byte[n][];
        bool[] fallbacks = FindFallbackBuffers(dom, n);

        for (int i = 0; i < n; i++)
        {
            if (fallbacks[i]) continue;

            GltfBuffer buf = dom.Buffers![i];
            if (buf.Uri is null)
            {
                if (i != 0)
                    throw new ImportException(
                        $"Buffer {i} has no URI; only buffer 0 may be the implicit GLB BIN chunk.",
                        ctx.SourcePath, ctx.Format);
                if (glbBin is null)
                    throw new ImportException(
                        "Buffer 0 has no URI but the GLB has no BIN chunk.",
                        ctx.SourcePath, ctx.Format);
                _bytes[i] = SizedSlice(glbBin, buf.ByteLength, $"GLB BIN chunk", ctx);
                continue;
            }

            if (DataUri.TryDecode(buf.Uri, out _, out byte[] data))
            {
                _bytes[i] = SizedSlice(data, buf.ByteLength, $"data: URI for buffer {i}", ctx);
                continue;
            }

            if (ctx.SourcePath is null)
                throw new ImportException(
                    $"Buffer {i} references external file '{buf.Uri}' but no source path is set.",
                    ctx.SourcePath, ctx.Format);

            string? resolved = ctx.Resolver.Resolve(ctx.SourcePath, Uri.UnescapeDataString(buf.Uri)) ?? throw new ImportException(
                    $"Could not resolve external buffer file '{buf.Uri}' referenced by buffer {i}.",
                    ctx.SourcePath, ctx.Format);
            byte[] read = ctx.Resolver.ReadAllBytes(resolved);
            _bytes[i] = SizedSlice(read, buf.ByteLength, $"external buffer '{buf.Uri}'", ctx);
        }
    }

    /// <summary>
    /// Returns a span over the bytes of a <see cref="GltfBufferView"/>, decompressed if needed. Can be called from several
    /// threads at once.
    /// </summary>
    public ReadOnlySpan<byte> GetBufferView(GltfBufferView view)
    {
        if (view.Extensions?.Meshopt is not { } meshopt)
            return Slice(view.Buffer, view.ByteOffset, view.ByteLength);

        // Lazy, so that threads that need the same view at once don't each decompress it
        return _decompressed.GetOrAdd(view, v => new Lazy<byte[]>(() => Decompress(v, meshopt))).Value;
    }

    /// <summary>Decompresses a buffer view, checking that the result fits its layout.</summary>
    private byte[] Decompress(GltfBufferView view, GltfMeshoptCompression meshopt)
    {
        if ((long)meshopt.Count * meshopt.ByteStride != view.ByteLength)
            throw new ImportException(
                $"Compressed bufferView holds {meshopt.Count} elements of {meshopt.ByteStride} bytes, which does not match its byteLength of {view.ByteLength}.");
        if (view.ByteStride is { } stride && stride != meshopt.ByteStride)
            throw new ImportException(
                $"Compressed bufferView has a byteStride of {stride}, but its compressed data has {meshopt.ByteStride}.");

        ReadOnlySpan<byte> source = Slice(meshopt.Buffer, meshopt.ByteOffset, meshopt.ByteLength);
        return MeshoptDecoder.Decode(source, meshopt.Count, meshopt.ByteStride, meshopt.Mode, meshopt.Filter);
    }

    /// <summary>Returns part of a buffer, throwing if it is out of range.</summary>
    private ReadOnlySpan<byte> Slice(int buffer, int offset, int length)
    {
        byte[] buf = GetBuffer(buffer);
        if (offset < 0 || length < 0 || (long)offset + length > buf.Length)
            throw new ImportException(
                $"BufferView out of range: offset {offset} length {length} buffer length {buf.Length}.");
        return new ReadOnlySpan<byte>(buf, offset, length);
    }

    /// <summary>
    /// Finds the buffers that are marked or used only as the uncompressed version of compressed views. They often have no
    /// data at all.
    /// </summary>
    private static bool[] FindFallbackBuffers(GltfDom dom, int count)
    {
        bool[] fallback = new bool[count], read = new bool[count];
        foreach (GltfBufferView view in dom.BufferViews ?? [])
        {
            Mark(view.Extensions?.Meshopt is null ? read : fallback, view.Buffer);
            if (view.Extensions?.Meshopt is { } meshopt) Mark(read, meshopt.Buffer);
        }
        for (int i = 0; i < count; i++)
            fallback[i] = !read[i] && (fallback[i] || dom.Buffers![i].Extensions?.Meshopt?.Fallback == true);
        return fallback;

        // An index out of range is reported if the view is read.
        static void Mark(bool[] flags, int buffer)
        {
            if ((uint)buffer < (uint)flags.Length) flags[buffer] = true;
        }
    }

    public byte[] GetBuffer(int index) =>
        (uint)index < (uint)_bytes.Length && _bytes[index] is { } b
            ? b
            : throw new ImportException($"Missing buffer index {index}.");

    public GltfBufferView GetBufferView(int index)
    {
        GltfBufferView[]? views = _dom.BufferViews;
        if (views is null || (uint)index >= (uint)views.Length)
            throw new ImportException($"Missing bufferView index {index}.");
        return views[index];
    }

    private static byte[] SizedSlice(byte[] source, int expectedLength, string label, ImportContext ctx)
    {
        // The spec allows the actual bytes to be longer than declared (extra padding); shorter is an error.
        if (source.Length < expectedLength)
            throw new ImportException(
                $"{label}: declared byteLength {expectedLength} but only {source.Length} bytes available.",
                ctx.SourcePath, ctx.Format);
        if (source.Length == expectedLength)
            return source;
        byte[] trimmed = new byte[expectedLength];
        Buffer.BlockCopy(source, 0, trimmed, 0, expectedLength);
        return trimmed;
    }
}
