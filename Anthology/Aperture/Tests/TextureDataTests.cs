// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Buffers.Binary;

namespace Prowl.Aperture.Tests;

/// <summary>Tests for the <see cref="TextureData"/> class.</summary>
public sealed class TextureDataTests
{
    private const uint CubeMapWithAllFaces = 0xFE00;
    private const uint ExtendedCubeMap = 0x4;

    [Theory]
    [InlineData(6, 0, 0, 6, false)]
    [InlineData(1, CubeMapWithAllFaces, 0, 6, true)]
    [InlineData(2, CubeMapWithAllFaces, 0, 12, true)]
    [InlineData(2, 0, ExtendedCubeMap, 12, true)]
    [InlineData(2, CubeMapWithAllFaces, ExtendedCubeMap, 12, true)]
    public void IsCubeMap_ComesFromTheHeaderRatherThanTheSliceCount(int arraySize, uint caps2, uint miscFlags, int slices, bool expected)
    {
        Assert.True(TextureData.TryLoad(MakeDds(arraySize, caps2, miscFlags, slices), out TextureData? texture, out _));

        Assert.Equal(slices, texture.SliceCount);
        Assert.Equal(expected, texture.IsCubeMap);
        Assert.Equal(slices, Image.Identify(MakeDds(arraySize, caps2, miscFlags, slices)).FrameCount);
    }

    [Theory]
    [InlineData(2)] // 1D
    [InlineData(4)] // volume
    public void IsCubeMap_IgnoresTheExtendedFlagUnlessTheTextureIs2D(uint dimension)
    {
        byte[] dds = MakeDds(1, 0, ExtendedCubeMap, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(132), dimension);

        Assert.True(TextureData.TryLoad(dds, out TextureData? texture, out _));

        Assert.Equal(1, texture.SliceCount);
        Assert.False(texture.IsCubeMap);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(0, 1)]
    [InlineData(1024, 12)]
    public void DecodeAllFrames_StopsAtMaxFrames(int maxFrames, int expected)
    {
        byte[] dds = MakeDds(2, 0, ExtendedCubeMap, 12);
        using Image image = Image.Load(dds, new DecodeOptions { DecodeAllFrames = true, MaxFrames = maxFrames });

        Assert.Equal(expected, image.Frames.Count);
    }

    /// <summary>A 4x4 RGBA8 texture with the extended header.</summary>
    private static byte[] MakeDds(int arraySize, uint caps2, uint miscFlags, int slices)
    {
        byte[] dds = new byte[148 + (slices * 4 * 4 * 4)];
        "DDS "u8.CopyTo(dds);
        Write(4, 124);              // header size
        Write(8, 0x1007);           // caps, height, width and pixel format are present
        Write(12, 4);               // height
        Write(16, 4);               // width
        Write(28, 1);               // mip levels
        Write(76, 32);              // pixel format size
        Write(80, 4);               // four character code
        "DX10"u8.CopyTo(dds.AsSpan(84));
        Write(108, 0x1000);         // texture
        Write(112, caps2);
        Write(128, (uint)TextureFormat.R8G8B8A8Unorm);
        Write(132, 3);              // 2D
        Write(136, miscFlags);
        Write(140, (uint)arraySize);
        return dds;

        void Write(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(offset), value);
    }
}
