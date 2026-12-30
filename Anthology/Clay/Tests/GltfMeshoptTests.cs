// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Text;

using Prowl.Clay.Formats.Gltf;
using Prowl.Clay.Importer;
using Prowl.Vector;

using Xunit;

namespace Prowl.Clay.Tests;

/// <summary>
/// Tests for KHR_meshopt_compression and EXT_meshopt_compression.
/// </summary>
public sealed class GltfMeshoptTests
{
    /// <summary>
    /// Mode, filter, stride, compressed data and decompressed data, from meshoptimizer's meshopt_decoder.test.js.
    /// </summary>
    public static TheoryData<string, string, int, string, string> Streams => new()
    {
        {
            "ATTRIBUTES", "NONE", 12,
            "a0013f0000005857580126000000010c00000058010800000000000000013f0000001718170126000000010c0000001701080000000000" +
            "000000000000000000000000000000000000000000000000000000000000",
            "0000000000000000000000002c01000000000000f401000000002c01000000000000f4012c012c0100000000f401f401"
        },
        {
            "ATTRIBUTES", "NONE", 4,
            "a000012aaaaaaa020444444444444444030010101010101010101010101010101000000000000000000000000000000000000000000000" +
            "00000000000000000000",
            "000000000001020800020410000306180004082000050a2800060c3000070e380008104000091248000a1450000b1658000c1860000d1a" +
            "68000e1c70000f1e78"
        },
        {
            "ATTRIBUTES", "NONE", 4,
            "a0020888888888888888020aaaaaaaaaaaaaaa020ccccccccccccccc020eeeeeeeeeeeeeee000000000000000000000000000000000000" +
            "0000000000000000000000000000",
            "0000000004050607080a0c0e0c0f12151014181c14191e23181e242a1c232a3120283038242d363f28323c462c37424d303c485434414e" +
            "5b384654623c4b5a69"
        },
        {
            "TRIANGLES", "NONE", 4,
            "e1f010fe1f3d000a007687566778a9866589689801690000",
            "00000000010000000200000002000000010000000300000000000000010000000200000002000000010000000500000002000000010000" +
            "0004000000"
        },
        {
            "TRIANGLES", "NONE", 4,
            "e1f010fefff00cff020202007687566778a9866589689801690000",
            "000000000100000002000000020000000100000003000000040000000600000005000000070000000800000009000000"
        },
        {
            "TRIANGLES", "NONE", 4,
            "e1f0203040007687566778a9866589689801690000",
            "000000000100000002000000010000000000000003000000020000000100000004000000000000000200000005000000"
        },
        {
            "INDICES", "NONE", 4,
            "d10004cd010407981f00000000",
            "0000000001000000330000000200000031000000e8030000"
        },
        {
            "ATTRIBUTES", "OCTAHEDRAL", 4,
            "a001070000001e013f0000008b8cfd0001260000000000000000000000000000000000000000000000000000000000000000017f00",
            "00017f00009f5201ff017f000182f101"
        },
        {
            "ATTRIBUTES", "OCTAHEDRAL", 8,
            "a0010f0000003d5a010f0000000e0d013f0000009a9926013f0000000e0d0a000001260000000000000000000000000000000000000000" +
            "000000000000000000000100ff070000",
            "00001000ff7f000000006d7f100c0100fc7f1000d701000033017d6fdd3e0100"
        },
        {
            "ATTRIBUTES", "QUATERNION", 8,
            "a0010f0000003d5a010f0000000e0d013f0000009a9926013f0000000e0d0a0000012a0000000000000000000000000000000000000000" +
            "0000000000000000000001000000fc07",
            "ff7f00000b0000000000b5610000ae520b000000d05b2e599e007b3900005d72"
        },
        {
            "ATTRIBUTES", "EXPONENTIAL", 16,
            "a0000000000000000000000000000000000000000000000000000000000000000000000000030000fff7ffff02ffff7ffe",
            "000000000000c03f000010c2feffff49"
        },
        {
            "ATTRIBUTES", "NONE", 12,
            "a1eeaaee004b4b4b00004b00007d7d7d00007d00000000000000000000000000000000000000000000620062",
            "0000000000000000000000002c01000000000000f401000000002c01000000000000f4012c012c0100000000f401f401"
        },
        {
            "ATTRIBUTES", "NONE", 12,
            "a1d494d4010e00585758020212000000000000030000580000000000000000000000000000000200000100000000020000000000000000" +
            "030000000000000000000e007d7d7d010000000000007d00000000000000000000000000000000000000000000000162",
            "0000000000000000000000002c01000000000000f401000000002c01000000000000f4012c012c0100000000f401f401"
        },
        {
            "ATTRIBUTES", "NONE", 8,
            "a19999012aaaaaaa0204444444433333330206666666666666660208888888877777770000000000000000000000000000f800f800f000" +
            "f0000101",
            "f800f800f000f000f900fa00f300f400fa00fc00f600f800fb00fe00f900fc00fc000001fc000001fd000201ff000401fe000401020108" +
            "01ff00060105010c010001080108011001010106010b010c01020104010e010801030102011101040104010001140100010501fe001701" +
            "fc000601fc001a01f8000701fa001d01f400"
        },
        {
            "ATTRIBUTES", "NONE", 16,
            "a1ababfaff0002020200a5c23a00abf9570095428500ddca6d00ac1a50005c99fe004d0c390000000000000000700000000080070c2226" +
            "3b8600001200",
            "00000000700000000080070c22263b86010000001d0000000000d246b37c695f020000007e0000000080ae6718891c65030000009b0000" +
            "0000000525e1b19b48"
        },
        {
            "ATTRIBUTES", "COLOR", 4,
            "a0013f0000007e7d4c013f000000fdfdfe013f000000838280013f0000007d3f7e00000000000000000000000000000000000000000000" +
            "000000000000407fc1ff",
            "fe0100ff00fe00800100ff40666666bf"
        },
        {
            "ATTRIBUTES", "COLOR", 8,
            "a0011b000000cc013f0000000605040129000000013f0000000d0f10013800000003013f0000001615080121000000013f000000050306" +
            "0000000000000000000000000000000000000000000000000004ff0701fcff0f",
            "efff10000000ffff0000efff0000088010000000ffff0440666666666666fbbf"
        },
    };

    /// <summary>Every mode and filter gives the same bytes as meshoptimizer.</summary>
    [Theory]
    [MemberData(nameof(Streams))]
    public void Decode_MatchesMeshoptimizer(string mode, string filter, int stride, string source, string expected)
    {
        byte[] decoded = MeshoptDecoder.Decode(Convert.FromHexString(source), expected.Length / 2 / stride, stride, mode, filter);
        Assert.Equal(expected, Convert.ToHexString(decoded), ignoreCase: true);
    }

    /// <summary>Data that is cut short or has extra bytes is an import error, not a crash.</summary>
    [Theory]
    [MemberData(nameof(Streams))]
    public void Decode_RejectsDataOfTheWrongLength(string mode, string filter, int stride, string source, string expected)
    {
        byte[] data = Convert.FromHexString(source);
        int count = expected.Length / 2 / stride;

        for (int length = 0; length < data.Length; length++)
            Assert.Throws<ImportException>(() => MeshoptDecoder.Decode(data.AsSpan(0, length), count, stride, mode, filter));
        Assert.Throws<ImportException>(() => MeshoptDecoder.Decode([.. data, .. new byte[64]], count, stride, mode, filter));
    }

    /// <summary>Combinations of mode, filter and stride that the extensions forbid are rejected.</summary>
    [Theory]
    [InlineData("ATTRIBUTES", "NONE", 6, "byteStride")]
    [InlineData("ATTRIBUTES", "NONE", 260, "byteStride")]
    [InlineData("ATTRIBUTES", "OCTAHEDRAL", 12, "byteStride")]
    [InlineData("ATTRIBUTES", "QUATERNION", 4, "byteStride")]
    [InlineData("ATTRIBUTES", "COLOR", 12, "byteStride")]
    [InlineData("ATTRIBUTES", "GAMMA", 4, "filter")]
    [InlineData("TRIANGLES", "NONE", 1, "byteStride")]
    [InlineData("INDICES", "OCTAHEDRAL", 4, "filter")]
    [InlineData("POINTS", "NONE", 4, "mode")]
    public void Decode_RejectsInvalidParameters(string mode, string filter, int stride, string problem)
    {
        var ex = Assert.Throws<ImportException>(() => MeshoptDecoder.Decode(new byte[512], 3, stride, mode, filter));
        Assert.Contains(problem, ex.Message, StringComparison.Ordinal); // Rather than the data, which is also invalid
    }

    /// <summary>An index can take up to 5 bytes, and the format ignores the bits that don't fit in 32.</summary>
    [Fact]
    public void Decode_IgnoresIndexBitsAbove32()
    {
        byte[] extraBits = Convert.FromHexString("d18080808010040400000000"), tooLong = Convert.FromHexString("d1808080808000040400000000");

        Assert.Equal(new byte[] { 0, 0, 1, 0, 2, 0 }, MeshoptDecoder.Decode(extraBits, 3, 2, "INDICES", "NONE"));
        var ex = Assert.Throws<ImportException>(() => MeshoptDecoder.Decode(tooLong, 3, 2, "INDICES", "NONE"));
        Assert.Contains("too long", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Differences carry on from one block of elements to the next.</summary>
    [Fact]
    public void Decode_HandlesSeveralBlocks()
    {
        // 300 elements are a block of 256 and one of 44, whose first group each adds 1 to every element.
        const int Count = 300;
        List<byte> source = [0xa0];
        for (int block = 0; block < 2; block++)
        {
            int headerSize = block == 0 ? 4 : 1;
            for (int k = 0; k < 4; k++)
            {
                source.AddRange([1, .. new byte[headerSize - 1]]);
                source.AddRange([0xaa, 0xaa, 0xaa, 0xaa]);
            }
        }
        source.AddRange(new byte[28]);
        source.AddRange([0, 10, 20, 30]);

        byte[] decoded = MeshoptDecoder.Decode([.. source], Count, 4, "ATTRIBUTES", "NONE");

        Assert.Equal(new byte[] { 1, 11, 21, 31 }, decoded[..4]);
        Assert.Equal(new byte[] { 16, 26, 36, 46 }, decoded[(255 * 4)..(256 * 4)]);
        Assert.Equal(new byte[] { 17, 27, 37, 47 }, decoded[(256 * 4)..(257 * 4)]);
        Assert.Equal(new byte[] { 32, 42, 52, 62 }, decoded[^4..]);
    }

    /// <summary>Channel modes that the extension doesn't define, or that have bits they don't use, are rejected.</summary>
    [Theory]
    [InlineData(0x03)]
    [InlineData(0x10)]
    [InlineData(0x11)]
    public void Decode_RejectsInvalidChannelModes(byte mode)
    {
        // A version 1 stream with one element of zeros
        byte[] source = [0xa1, 0xaa, .. new byte[23], mode];

        Assert.Throws<ImportException>(() => MeshoptDecoder.Decode(source, 1, 4, "ATTRIBUTES", "NONE"));
        source[^1] = 0;
        Assert.Equal(new byte[4], MeshoptDecoder.Decode(source, 1, 4, "ATTRIBUTES", "NONE"));
    }

    /// <summary>Version 1 data also carries on from one block of elements to the next, in every channel mode.</summary>
    [Theory]
    [InlineData(0x00, 44u)]
    [InlineData(0x01, 44u)]
    [InlineData(0x12, 0u)]
    public void Decode_HandlesSeveralVersion1Blocks(byte mode, uint expectedLast)
    {
        // 299 elements are a block of 256 and one of 43. The lowest byte's deltas are stored in full, and the others are zeros.
        // In the first two modes, a delta of 2 adds 1. In the last, 2 rotated right by 1 flips the lowest bit.
        byte[] source = [0xa1, 0xab, .. new byte[256], 0xab, .. Enumerable.Repeat((byte)2, 43), .. new byte[19], 1, 0, 0, 0, mode];

        byte[] decoded = MeshoptDecoder.Decode(source, 299, 4, "ATTRIBUTES", "NONE");

        Assert.Equal(1u, BitConverter.ToUInt32(decoded, 255 * 4));
        Assert.Equal(expectedLast, BitConverter.ToUInt32(decoded, 298 * 4));
    }

    /// <summary>Loads a quad with interleaved positions and UVs from the first stream above, and a compressed triangle list.</summary>
    private static Model LoadQuad(string viewStride = "12", int count = 4, int meshes = 1, string extension = "EXT_meshopt_compression")
    {
        byte[] vertices = Convert.FromHexString(Streams.First().Data.Item4);
        byte[] indices = [0xe1, 0xf0, 0x10, 0x00, 0x76, 0x87, 0x56, 0x67, 0x78, 0xa9, 0x86, 0x65, 0x89, 0x68, 0x98, 0x01, 0x69, 0x00, 0x00];
        byte[] json = Encoding.UTF8.GetBytes($$"""
        {
          "asset": { "version": "2.0" },
          "extensionsUsed": [ "KHR_mesh_quantization", "{{extension}}" ],
          "extensionsRequired": [ "KHR_mesh_quantization", "{{extension}}" ],
          "buffers": [
            { "byteLength": {{vertices.Length + indices.Length}}, "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String([.. vertices, .. indices])}}" },
            { "byteLength": 60, "extensions": { "{{extension}}": { "fallback": true } } }
          ],
          "bufferViews": [
            { "buffer": 1, "byteLength": 48, "byteStride": {{viewStride}}, "extensions": { "{{extension}}":
              { "buffer": 0, "byteLength": {{vertices.Length}}, "byteStride": 12, "count": {{count}}, "mode": "ATTRIBUTES" } } },
            { "buffer": 1, "byteOffset": 48, "byteLength": 12, "extensions": { "{{extension}}":
              { "buffer": 0, "byteOffset": {{vertices.Length}}, "byteLength": {{indices.Length}}, "byteStride": 2, "count": 6, "mode": "TRIANGLES" } } }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5123, "count": 4, "type": "VEC3" },
            { "bufferView": 0, "byteOffset": 8, "componentType": 5123, "count": 4, "type": "VEC2" },
            { "bufferView": 1, "componentType": 5123, "count": 6, "type": "SCALAR" }
          ],
          "meshes": [ {{string.Join(", ", Enumerable.Repeat("""{ "primitives": [ { "attributes": { "POSITION": 0, "TEXCOORD_0": 1 }, "indices": 2 } ] }""", meshes))}} ],
          "nodes": [ { "mesh": 0 } ],
          "scenes": [ { "nodes": [ 0 ] } ],
          "scene": 0
        }
        """);
        return ModelImporter.Load(new MemoryStream(json), "gltf", ModelImporterSettings.Raw);
    }

    /// <summary>A file with only compressed data imports, although its fallback buffer has none.</summary>
    [Theory]
    [InlineData("KHR_meshopt_compression")]
    [InlineData("EXT_meshopt_compression")]
    public void CompressedMesh_IsImported(string extension)
    {
        Mesh mesh = Assert.Single(LoadQuad(extension: extension).Meshes);

        Assert.Equal(new[] { new Float3(0, 0, 0), new Float3(300, 0, 0), new Float3(0, 300, 0), new Float3(300, 300, 0) }, mesh.Vertices);
        Assert.Equal(new[] { new Float2(0, 0), new Float2(500, 0), new Float2(0, 500), new Float2(500, 500) }, mesh.UVs[0]);
        Assert.Equal(new uint[] { 0, 1, 2, 2, 1, 3 }, mesh.GetIndices32(0));
    }

    /// <summary>A buffer marked as a fallback needs no data, even if nothing uses it.</summary>
    [Fact]
    public void UnusedFallbackBuffer_IsIgnored()
    {
        byte[] json = Encoding.UTF8.GetBytes("""
        {
          "asset": { "version": "2.0" },
          "buffers": [
            { "byteLength": 1, "uri": "data:application/octet-stream;base64,AA==" },
            { "byteLength": 60, "extensions": { "EXT_meshopt_compression": { "fallback": true } } }
          ]
        }
        """);

        Assert.Empty(ModelImporter.Load(new MemoryStream(json), "gltf", ModelImporterSettings.Raw, cancellationToken: TestContext.Current.CancellationToken).Meshes);
    }

    /// <summary>Meshes are read in parallel, and can share compressed views.</summary>
    [Fact]
    public void MeshesSharingCompressedViews_AreImported()
    {
        for (int i = 0; i < 20; i++)
        {
            Model model = LoadQuad(meshes: 64);

            Assert.Equal(64, model.Meshes.Count);
            Assert.All(model.Meshes, mesh => Assert.Equal(new Float3(300, 300, 0), mesh.Vertices[3]));
        }
    }

    /// <summary>The compressed data has to fill the buffer view exactly, with the same stride.</summary>
    [Fact]
    public void CompressedViewThatDoesNotMatchItsLayout_IsRejected()
    {
        Assert.Throws<ImportException>(() => LoadQuad(viewStride: "16"));
        Assert.Throws<ImportException>(() => LoadQuad(count: 5));
    }
}
