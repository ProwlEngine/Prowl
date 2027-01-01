// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Buffers.Binary;
using System.Text;

using Prowl.Editor.GUI;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// The encoding name the audio inspector shows, worked out by <see cref="AudioEncoding"/> from the header of a clip's data.
/// </summary>
public class AudioEncodingTests
{
    private static readonly float[] s_samples = [0.0f, 0.5f, -0.5f, 0.25f];

    /// <summary>A 16-bit integer WAVE reads as 16-bit PCM.</summary>
    [Fact]
    public void SixteenBitWave_IsPcm()
        => Assert.Equal("16-bit PCM", AudioEncoding.DescribeEncoding(AudioClip.WriteWave(s_samples, 2, 44100, sixteenBit: true)));

    /// <summary>A 32-bit float WAVE reads as 32-bit float.</summary>
    [Fact]
    public void FloatWave_IsFloat()
        => Assert.Equal("32-bit Float", AudioEncoding.DescribeEncoding(AudioClip.WriteWave(s_samples, 2, 44100)));

    /// <summary>
    /// The format chunk is found past other chunks: recorders and DAWs often put metadata chunks such
    /// as LIST or bext ahead of it.
    /// </summary>
    [Fact]
    public void Wave_FindsTheFormatChunkPastOthers()
    {
        byte[] wave = AudioClip.WriteWave(s_samples, 2, 44100, sixteenBit: true);
        byte[] list = [.. "LIST"u8, 5, 0, 0, 0, .. "INFOx"u8, 0];

        byte[] withList = [.. wave[..12], .. list, .. wave[12..]];

        Assert.Equal("16-bit PCM", AudioEncoding.DescribeEncoding(withList));
    }

    /// <summary>
    /// A chunk ahead of the format chunk whose size runs past the end of an int does not throw: the
    /// walk stops and the file is named only as a WAVE.
    /// </summary>
    [Fact]
    public void Wave_ChunkSizeNearIntMax_DoesNotThrow()
    {
        byte[] wave = AudioClip.WriteWave(s_samples, 2, 44100, sixteenBit: true);
        byte[] junk = [.. "junk"u8, 0xFF, 0xFF, 0xFF, 0x7F];

        byte[] withJunk = [.. wave[..12], .. junk, .. wave[12..]];

        Assert.Equal("WAV", AudioEncoding.DescribeEncoding(withJunk));
    }

    /// <summary>A WAVE_FORMAT_EXTENSIBLE file is named by the format in its sub-format GUID.</summary>
    [Fact]
    public void ExtensibleWave_ReadsItsSubFormat()
    {
        byte[] wave = Wave(tag: 0xFFFE, bits: 24, fmtSize: 40);

        // The sub-format GUID starts 24 bytes into the format chunk's body; PCM is tag 1.
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(20 + 24), 1);

        Assert.Equal("24-bit PCM", AudioEncoding.DescribeEncoding(wave));
    }

    /// <summary>A compressed WAVE codec such as IMA ADPCM is named rather than given a bit depth.</summary>
    [Fact]
    public void AdpcmWave_IsNamed()
        => Assert.Equal("IMA ADPCM", AudioEncoding.DescribeEncoding(Wave(tag: 0x11, bits: 4, fmtSize: 20)));

    /// <summary>An Ogg stream is named by the codec its first packet identifies.</summary>
    /// <param name="packet">The start of the first packet, as Latin-1 text.</param>
    /// <param name="expected">The name the encoding should be given.</param>
    [Theory]
    [InlineData("\u0001vorbis", "Ogg Vorbis")]
    [InlineData("OpusHead", "Ogg Opus")]
    [InlineData("\u007fFLAC", "Ogg FLAC")]
    [InlineData("Speex   ", "Ogg")]
    public void Ogg_NamesItsCodec(string packet, string expected)
    {
        byte[] payload = Encoding.Latin1.GetBytes(packet);

        // A page header of 27 bytes with one segment, then the first packet.
        byte[] page = new byte[27 + 1 + payload.Length];
        "OggS"u8.CopyTo(page);
        page[26] = 1;
        page[27] = (byte)payload.Length;
        payload.CopyTo(page, 28);

        Assert.Equal(expected, AudioEncoding.DescribeEncoding(page));
    }

    /// <summary>A FLAC file is named with the bit depth from its STREAMINFO block.</summary>
    [Fact]
    public void Flac_ReadsItsBitDepth()
    {
        byte[] flac = new byte[8 + 34];
        "fLaC"u8.CopyTo(flac);
        flac[7] = 34; // STREAMINFO, 34 bytes long

        // 44100 Hz, 2 channels, 24 bits: rate in the first 20 bits, channels less one in 3, bits less one in 5.
        ulong packed = (44100ul << 12) | (1ul << 9) | (23ul << 4);
        flac[8 + 10] = (byte)(packed >> 24);
        flac[8 + 11] = (byte)(packed >> 16);
        flac[8 + 12] = (byte)(packed >> 8);
        flac[8 + 13] = (byte)packed;

        Assert.Equal("FLAC 24-bit", AudioEncoding.DescribeEncoding(flac));
    }

    /// <summary>An MP3 is recognised by its ID3 tag, or by the frame sync when there is no tag.</summary>
    [Fact]
    public void Mp3_IsRecognisedWithOrWithoutATag()
    {
        Assert.Equal("MP3", AudioEncoding.DescribeEncoding([.. "ID3"u8, 4, 0, 0]));
        Assert.Equal("MP3", AudioEncoding.DescribeEncoding([0xFF, 0xFB, 0x90, 0x00]));
    }

    /// <summary>Data in no recognised format, and no data at all, are both unknown.</summary>
    [Fact]
    public void AnythingElse_IsUnknown()
    {
        Assert.Equal("Unknown", AudioEncoding.DescribeEncoding("not audio at all"u8));
        Assert.Equal("Unknown", AudioEncoding.DescribeEncoding([]));
    }

    /// <summary>A WAVE header with a format chunk of the given tag and size, and an empty data chunk.</summary>
    private static byte[] Wave(int tag, int bits, int fmtSize)
    {
        byte[] wave = new byte[12 + 8 + fmtSize + 8];
        "RIFF"u8.CopyTo(wave);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(4), wave.Length - 8);
        "WAVE"u8.CopyTo(wave.AsSpan(8));
        "fmt "u8.CopyTo(wave.AsSpan(12));
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(16), fmtSize);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(20), (ushort)tag);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(22), 2);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(24), 44100);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(34), (ushort)bits);
        "data"u8.CopyTo(wave.AsSpan(20 + fmtSize));
        return wave;
    }
}
