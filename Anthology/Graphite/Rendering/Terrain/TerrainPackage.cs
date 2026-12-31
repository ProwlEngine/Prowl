using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Prowl.Graphite.Rendering;

/// <summary>What a terrain package says about its whole world.</summary>
public sealed record TerrainHeader
{
    /// <summary>Metres between finest level samples.</summary>
    public required double Spacing { get; init; }

    /// <summary>The height of a 0 sample and the metres from it to a 65535 sample.</summary>
    public required double Bottom { get; init; }
    public required double Range { get; init; }

    /// <summary>The world's quads along x and z at the finest level.</summary>
    public required int QuadsX { get; init; }
    public required int QuadsZ { get; init; }

    /// <summary>Levels from the finest up to the one a single page covers.</summary>
    public required int Levels { get; init; }

    /// <summary>The levels from the finest that keep splat weights and holes.</summary>
    public required int SplatLevels { get; init; }

    /// <summary>The splat maps a page keeps, four layers each, 0 for a world of one layer.</summary>
    public int SplatMaps { get; init; }

    /// <summary>The detail prototypes the finest pages keep a density for.</summary>
    public int Details { get; init; }

    /// <summary>The seed detail placement hashes with.</summary>
    public ulong Seed { get; init; }

    public int Layers => Math.Max(SplatMaps * 4, 1);

    public int PagesX(int level) => Math.Max(1, (QuadsX + (TerrainPage.Quads << level) - 1) / (TerrainPage.Quads << level));
    public int PagesZ(int level) => Math.Max(1, (QuadsZ + (TerrainPage.Quads << level) - 1) / (TerrainPage.Quads << level));

    /// <summary>The level count that ends at one page for a world of these quads.</summary>
    public static int LevelsFor(int quadsX, int quadsZ)
    {
        int levels = 1;
        while ((TerrainPage.Quads << (levels - 1)) < Math.Max(quadsX, quadsZ))
            levels++;
        return levels;
    }
}

/// <summary>A page's place in a package: its height bounds per quarter and where each of its layers is stored.</summary>
internal struct TerrainPageEntry
{
    public const int Layers = 5;

    /// <summary>Lowest and highest sample of each quarter, -x -z, +x -z, -x +z, +x +z, over the finest samples it covers.</summary>
    public ushort[] Bounds;
    public long[] Offsets;
    public int[] Lengths;
    public VirtualPageSlot? Virtual;

    public readonly void ReadQuarter(int quarter, out ushort min, out ushort max)
    {
        uint packed = Volatile.Read(ref Unsafe.As<ushort, uint>(ref Bounds[quarter * 2]));
        if (BitConverter.IsLittleEndian)
            (min, max) = ((ushort)packed, (ushort)(packed >> 16));
        else
            (min, max) = ((ushort)(packed >> 16), (ushort)packed);
    }

    public static void WriteQuarter(ushort[] bounds, int quarter, ushort min, ushort max)
    {
        ushort low = Math.Min(min, max), high = Math.Max(min, max);
        uint packed = BitConverter.IsLittleEndian ? low | ((uint)high << 16) : ((uint)low << 16) | high;
        Volatile.Write(ref Unsafe.As<ushort, uint>(ref bounds[quarter * 2]), packed);
    }

    public readonly (ushort Min, ushort Max) PageBounds()
    {
        ushort min = ushort.MaxValue, max = 0;
        for (int q = 0; q < 4; q++)
        {
            ReadQuarter(q, out ushort low, out ushort high);
            min = Math.Min(min, low);
            max = Math.Max(max, high);
        }
        return (min, max);
    }
}

/// <summary>
/// The terrain package file: a header, then every page's layers (heights, normals, splat weights, holes, detail
/// densities) compressed apart so a server can read heights and holes alone, then the trees, then the page directory,
/// see Graphite/Docs/TerrainResearch.md part 2.2.
/// </summary>
public static class TerrainPackage
{
    private const uint Magic = 0x4E525447; // GTRN
    private const int Version = 2;
    private const byte Deflate = 1;
    internal const int HeaderBytes = 128;
    internal const int TreeBytes = 44;

    /// <summary>Writes a package one page at a time: <see cref="Begin"/>, <see cref="Writer.Add"/> each page, then <see cref="Writer.Finish"/>.</summary>
    public static Writer Begin(Stream stream, TerrainHeader header) => new(stream, header);

    public sealed class Writer
    {
        private readonly Stream _stream;
        private readonly TerrainHeader _header;
        private readonly long _start;
        private readonly List<(TerrainPageKey Key, TerrainPageEntry Entry)> _pages = [];

        internal Writer(Stream stream, TerrainHeader header)
        {
            if (!stream.CanSeek || !stream.CanWrite)
                throw new ArgumentException("A terrain package needs a seekable, writable stream.", nameof(stream));
            _stream = stream;
            _header = header;
            _start = stream.Position;
            stream.Write(new byte[HeaderBytes]);
        }

        /// <summary>Adds a page with its quarter bounds, see <see cref="TerrainPageEntry.Bounds"/>.</summary>
        public void Add(TerrainPage page, ReadOnlySpan<ushort> quarterBounds)
        {
            if (page.Splat != null && page.SplatMaps != _header.SplatMaps || page.Details != null && page.DetailCount != _header.Details)
                throw new ArgumentException("A page's splat maps and details must match the header's.", nameof(page));
            TerrainPageEntry entry = new() { Bounds = quarterBounds.ToArray(), Offsets = new long[TerrainPageEntry.Layers], Lengths = new int[TerrainPageEntry.Layers] };
            WriteLayer(ref entry, 0, EncodeHeights(page.Heights));
            WriteLayer(ref entry, 1, Planar(page.NormalAo, 4));
            if (page.Splat != null)
                WriteLayer(ref entry, 2, Planar(page.Splat, 4));
            if (page.Holes != null && Array.Exists(page.Holes, h => h != 0))
                WriteLayer(ref entry, 3, page.Holes);
            if (page.Details != null && Array.Exists(page.Details, d => d != 0))
                WriteLayer(ref entry, 4, page.Details);
            _pages.Add((page.Key, entry));
        }

        private void WriteLayer(ref TerrainPageEntry entry, int layer, byte[] raw)
        {
            entry.Offsets[layer] = _stream.Position - _start;
            using (DeflateStream deflate = new(_stream, CompressionLevel.Optimal, leaveOpen: true))
                deflate.Write(raw);
            entry.Lengths[layer] = (int)(_stream.Position - _start - entry.Offsets[layer]);
        }

        /// <summary>Writes the trees and the page directory, then the header.</summary>
        public void Finish(IReadOnlyList<TerrainTree>? trees = null)
        {
            trees ??= [];
            using BinaryWriter writer = new(_stream, System.Text.Encoding.UTF8, leaveOpen: true);
            long treesAt = _stream.Position - _start;
            foreach (TerrainTree tree in trees)
                WriteTree(writer, tree);

            long directory = _stream.Position - _start;
            foreach ((TerrainPageKey key, TerrainPageEntry entry) in _pages)
            {
                writer.Write((byte)key.Level);
                writer.Write((ushort)key.X);
                writer.Write((ushort)key.Z);
                foreach (ushort bound in entry.Bounds)
                    writer.Write(bound);
                for (int layer = 0; layer < TerrainPageEntry.Layers; layer++)
                {
                    writer.Write(entry.Offsets[layer]);
                    writer.Write(entry.Lengths[layer]);
                }
            }
            long end = _stream.Position;
            _stream.Position = _start;
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(Deflate);
            writer.Write(new byte[3]);
            writer.Write(_header.Spacing);
            writer.Write(_header.Bottom);
            writer.Write(_header.Range);
            writer.Write(_header.QuadsX);
            writer.Write(_header.QuadsZ);
            writer.Write(_header.Levels);
            writer.Write(_header.SplatLevels);
            writer.Write(_header.SplatMaps);
            writer.Write(_header.Details);
            writer.Write(_header.Seed);
            writer.Write(_pages.Count);
            writer.Write(trees.Count);
            writer.Write(directory);
            writer.Write(treesAt);
            writer.Write(new byte[HeaderBytes - 92]);
            _stream.Position = end;
        }
    }

    internal static (TerrainHeader Header, Dictionary<TerrainPageKey, TerrainPageEntry> Pages, List<TerrainTree> Trees) ReadDirectory(Stream stream)
    {
        using BinaryReader reader = new(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        long start = stream.Position;
        if (reader.ReadUInt32() != Magic)
            throw new InvalidDataException("Not a terrain package.");
        int version = reader.ReadInt32();
        if (version != Version)
            throw new InvalidDataException($"Terrain package version {version} is not supported.");
        byte codec = reader.ReadByte();
        if (codec != Deflate)
            throw new InvalidDataException($"Terrain package codec {codec} is not supported.");
        reader.ReadBytes(3);
        TerrainHeader header = new()
        {
            Spacing = reader.ReadDouble(),
            Bottom = reader.ReadDouble(),
            Range = reader.ReadDouble(),
            QuadsX = reader.ReadInt32(),
            QuadsZ = reader.ReadInt32(),
            Levels = reader.ReadInt32(),
            SplatLevels = reader.ReadInt32(),
            SplatMaps = reader.ReadInt32(),
            Details = reader.ReadInt32(),
            Seed = reader.ReadUInt64(),
        };
        int count = reader.ReadInt32();
        int treeCount = reader.ReadInt32();
        long directory = reader.ReadInt64();
        long treesAt = reader.ReadInt64();

        stream.Position = start + treesAt;
        List<TerrainTree> trees = [with(treeCount)];
        for (int i = 0; i < treeCount; i++)
            trees.Add(ReadTree(reader));

        stream.Position = start + directory;
        Dictionary<TerrainPageKey, TerrainPageEntry> pages = [with(count)];
        for (int i = 0; i < count; i++)
        {
            TerrainPageKey key = new(reader.ReadByte(), reader.ReadUInt16(), reader.ReadUInt16());
            TerrainPageEntry entry = new() { Bounds = new ushort[8], Offsets = new long[TerrainPageEntry.Layers], Lengths = new int[TerrainPageEntry.Layers] };
            for (int b = 0; b < 8; b++)
                entry.Bounds[b] = reader.ReadUInt16();
            for (int layer = 0; layer < TerrainPageEntry.Layers; layer++)
            {
                entry.Offsets[layer] = start + reader.ReadInt64();
                entry.Lengths[layer] = reader.ReadInt32();
            }
            pages[key] = entry;
        }
        return (header, pages, trees);
    }

    internal static TerrainPage DecodePage(TerrainPageKey key, TerrainHeader header, Func<long, int, byte[]> read, in TerrainPageEntry entry)
    {
        ushort[] heights = DecodeHeights(Inflate(read(entry.Offsets[0], entry.Lengths[0]), TerrainPage.Samples * 2));
        byte[] normalAo = Interleave(Inflate(read(entry.Offsets[1], entry.Lengths[1]), TerrainPage.Samples * 4), 4);
        byte[]? splat = entry.Lengths[2] > 0 ? Interleave(Inflate(read(entry.Offsets[2], entry.Lengths[2]), TerrainPage.Samples * 4 * header.SplatMaps), 4) : null;
        byte[]? holes = entry.Lengths[3] > 0 ? Inflate(read(entry.Offsets[3], entry.Lengths[3]), TerrainPage.Samples) : null;
        byte[]? details = entry.Lengths[4] > 0 ? Inflate(read(entry.Offsets[4], entry.Lengths[4]), TerrainPage.Samples * header.Details) : null;
        return new TerrainPage(key, heights, normalAo, splat, holes, details);
    }

    // Position from the terrain's corner, yaw, width and height scale, colour
    private static void WriteTree(BinaryWriter writer, in TerrainTree tree)
    {
        writer.Write(tree.Prototype);
        writer.Write(tree.Position.X);
        writer.Write(tree.Position.Y);
        writer.Write(tree.Position.Z);
        writer.Write(tree.Yaw);
        writer.Write(tree.WidthScale);
        writer.Write(tree.HeightScale);
        writer.Write(tree.Color);
    }

    private static TerrainTree ReadTree(BinaryReader reader) => new(
        reader.ReadInt32(),
        new Prowl.Vector.Double3(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble()),
        reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadUInt32());

    private static byte[] Inflate(byte[] compressed, int length)
    {
        byte[] raw = new byte[length];
        using DeflateStream deflate = new(new MemoryStream(compressed), CompressionMode.Decompress);
        deflate.ReadExactly(raw);
        return raw;
    }

    // Each sample as its difference from the one before it in its row, the first of a row from the first of the row
    // before, then low bytes and high bytes as two planes
    private static byte[] EncodeHeights(ushort[] heights)
    {
        byte[] bytes = new byte[heights.Length * 2];
        for (int z = 0; z < TerrainPage.Size; z++)
            for (int x = 0; x < TerrainPage.Size; x++)
            {
                int i = z * TerrainPage.Size + x;
                int previous = x > 0 ? heights[i - 1] : z > 0 ? heights[i - TerrainPage.Size] : 0;
                ushort delta = (ushort)(heights[i] - previous);
                bytes[i] = (byte)delta;
                bytes[heights.Length + i] = (byte)(delta >> 8);
            }
        return bytes;
    }

    private static ushort[] DecodeHeights(byte[] bytes)
    {
        ushort[] heights = new ushort[TerrainPage.Samples];
        for (int z = 0; z < TerrainPage.Size; z++)
            for (int x = 0; x < TerrainPage.Size; x++)
            {
                int i = z * TerrainPage.Size + x;
                int previous = x > 0 ? heights[i - 1] : z > 0 ? heights[i - TerrainPage.Size] : 0;
                heights[i] = (ushort)(previous + (bytes[i] | bytes[TerrainPage.Samples + i] << 8));
            }
        return heights;
    }

    private static byte[] Planar(byte[] interleaved, int channels)
    {
        int count = interleaved.Length / channels;
        byte[] planar = new byte[interleaved.Length];
        for (int i = 0; i < count; i++)
            for (int c = 0; c < channels; c++)
                planar[c * count + i] = interleaved[i * channels + c];
        return planar;
    }

    private static byte[] Interleave(byte[] planar, int channels)
    {
        int count = planar.Length / channels;
        byte[] interleaved = new byte[planar.Length];
        for (int i = 0; i < count; i++)
            for (int c = 0; c < channels; c++)
                interleaved[i * channels + c] = planar[c * count + i];
        return interleaved;
    }
}
