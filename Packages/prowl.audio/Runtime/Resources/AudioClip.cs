// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

using Prowl.Echo;
using Prowl.Runtime.Audio;
using Prowl.Runtime.Audio.Native;

namespace Prowl.Runtime.Resources;

/// <summary>
/// Represents audio data that can be played back or streamed by an AudioSource. Supported file types are WAV/MP3/FlAC/OGG.
/// </summary>
[MovedFrom("Prowl.Runtime")]
public sealed class AudioClip : Asset, ISerializable
{
    private string _filePath;
    private string _clipName;
    private IntPtr _handle;
    private ulong _dataSize;
    private ulong _hashCode;
    private bool _streamFromDisk;
    private bool _unique;

    // Format described by the encoded data, worked out by decoding it once on first ask. There is no
    // cheaper way to ask the decoder, so the PCM is thrown away again and only the shape is kept.
    private bool _infoLoaded;
    private int _channels;
    private int _sampleRate;
    private ulong _frameCount;
    private float _playbackGain = 1.0f;

    /// <summary>
    /// Linear playback gain applied when this clip plays. 1 plays the clip as authored, below 1
    /// attenuates, and above 1 amplifies. Set by the importer when loudness normalization is enabled.
    /// </summary>
    public float PlaybackGain
    {
        get { EnsureLoaded(); return _playbackGain; }
        set
        {
            EnsureLoaded();
            _playbackGain = SanitizePlaybackGain(value);
        }
    }

    private static float SanitizePlaybackGain(float value)
        => float.IsFinite(value) && value >= 0.0f ? value : 1.0f;

    private static float ReadPlaybackGain(EchoObject? value)
    {
        if (value == null)
        {
            return 1.0f;
        }

        return value.TagType is EchoType.Float or EchoType.Double or EchoType.Byte or EchoType.SByte
            or EchoType.Short or EchoType.UShort or EchoType.Int or EchoType.UInt
            or EchoType.Long or EchoType.ULong or EchoType.Decimal
            ? SanitizePlaybackGain(value.FloatValue)
            : 1.0f;
    }

    /// <summary>
    /// If the constructor with 'string filePath' overloaded is used this will contain the file path, or string.Empty otherwise.
    /// </summary>
    /// <value></value>
    public string FilePath
    {
        get { EnsureLoaded(); return _filePath; }
    }

    /// <summary>
    /// The name of this AudioClip. If the filepath constructor is used it will contain the filepath, otherwise the string is empty.
    /// </summary>
    /// <value></value>
    public string ClipName
    {
        get { EnsureLoaded(); return _clipName; }
        set { EnsureLoaded(); _clipName = value; }
    }

    /// <summary>
    /// If true, data will be streamed from disk. This is useful when a sound is longer than just a couple of seconds. If data is loaded from memory, this property has no effect.
    /// </summary>
    /// <value></value>
    public bool StreamFromDisk
    {
        get { EnsureLoaded(); return _streamFromDisk; }
    }

    /// <summary>
    /// If the constructor with 'byte[] data' overload is used this will contain a pointer to the allocated memory of the data. Do not manually free!
    /// </summary>
    /// <value></value>
    public IntPtr Handle
    {
        get { EnsureLoaded(); return _handle; }
    }

    /// <summary>
    /// Gets the hash code used to identify the data of this AudioClip. Only applicable if the 'byte[] data' overload is used.
    /// </summary>
    /// <value></value>
    public ulong Hash
    {
        get { EnsureLoaded(); return _hashCode; }
    }

    /// <summary>
    /// If the constructor with 'byte[] data' overload is used this will contain the size of the data in number of bytes.
    /// </summary>
    /// <value></value>
    public ulong DataSize
    {
        get
        {
            EnsureLoaded();
            if(_handle != IntPtr.Zero)
            {
                return _dataSize;
            }
            return 0;
        }
    }

    /// <summary>
    /// For the serializer, which constructs the instance before filling it in from Deserialize.
    /// Without it every attempt to load a clip from the asset cache fails to construct and resolves
    /// to null, which is silence with no failure at the point of playback.
    /// </summary>
    private AudioClip()
    {
        _filePath = string.Empty;
        _clipName = string.Empty;
    }

    /// <summary>
    /// Creates a new AudioClip instance which gets its data from a file on disk. The file must be in an encoded format.
    /// </summary>
    /// <param name="filePath">The filepath of the encoded audio file (WAV/MP3/FLAC/OGG)</param>
    /// <param name="streamFromDisk">If true, streams data from disk rather than loading the entire file into memory for playback. Typically you'd stream from disk if a sound is more than just a couple of seconds long.</param>
    public AudioClip(string filePath, bool streamFromDisk = true)
    {
        if(!System.IO.File.Exists(filePath))
            throw new System.IO.FileNotFoundException("Can't create AudioClip because the file does not exist: " + filePath);

        this._filePath = filePath;
        this._clipName = filePath;
        this._streamFromDisk = streamFromDisk;
        this._handle = IntPtr.Zero;
        this._hashCode = 0;
    }

    /// <summary>
    /// Creates a new AudioClip instance which gets its data from memory. The data must be in an encoded format.
    /// </summary>
    /// <param name="data">Must be encoded audio data (either WAV/MP3/FLAC/OGG). It is copied, so the caller keeps ownership of it.</param>
    /// <param name="isUnique">
    /// Give this clip a buffer of its own instead of sharing one with every other clip holding the
    /// same bytes. Sharing is the default because it is what stops ten prefabs referencing one sound
    /// from holding ten copies of it, and nothing writes to the buffer once it is loaded.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="data"/> is empty.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough native memory to hold a copy of <paramref name="data"/>.</exception>
    public AudioClip(ReadOnlySpan<byte> data, bool isUnique = false)
    {
        // Refused here rather than made into a clip that reports nothing and plays nothing, which
        // is silence with no failure anywhere near what caused it.
        if (data.IsEmpty)
            throw new ArgumentException("An audio clip needs at least one byte of encoded audio data.", nameof(data));

        this._filePath = string.Empty;
        this._clipName = string.Empty;
        this._streamFromDisk = false;
        this._dataSize = (ulong)data.Length;

        AcquireHandle(data, isUnique);
    }

    /// <summary>
    /// Points this clip at a buffer holding <paramref name="data"/> and takes a reference on it,
    /// letting go of whatever it held before. The byte array is the authority on the size, so a stored
    /// length that disagrees with the stored bytes can't make playback read past the allocation.
    /// </summary>
    /// <param name="data">The audio data. Must not be empty.</param>
    /// <param name="isUnique">Whether or not the audio data can be shared with other assets.</param>
    /// <remarks>
    /// A shared buffer is keyed on a hash of the bytes, so two clips holding the same audio hold one
    /// allocation. A unique one is keyed on a counter from a space content hashes cannot reach, which
    /// is what makes it actually unique: keyed on the identity hash of the array, as it was, two
    /// clips could be handed the same key and share a buffer neither of them expected to share.
    /// </remarks>
    private void AcquireHandle(ReadOnlySpan<byte> data, bool isUnique)
    {
        ReleaseHandle();

        _unique = isUnique;

        if (isUnique)
            _handle = AudioContext.AcquireUniqueClipHandle(data, out _hashCode);
        else
            _handle = AudioContext.AcquireClipHandle(_hashCode = ContentHash(data), data);

        _dataSize = (ulong)data.Length;
    }

    private void ReleaseHandle()
    {
        if (_handle == IntPtr.Zero)
            return;

        AudioContext.ReleaseClipHandle(_hashCode);
        _handle = IntPtr.Zero;
        _hashCode = 0;
        _dataSize = 0;
        _unique = false;

        // The cached format described the data that just went away.
        _infoLoaded = false;
        _channels = 0;
        _sampleRate = 0;
        _frameCount = 0;
    }

    #region Format

    /// <summary>Channel count of the decoded audio, 0 if it cannot be decoded.</summary>
    public int Channels
    {
        get { EnsureLoaded(); EnsureInfo(); return _channels; }
    }

    /// <summary>Sample rate of the decoded audio in hertz, 0 if it cannot be decoded.</summary>
    public int SampleRate
    {
        get { EnsureLoaded(); EnsureInfo(); return _sampleRate; }
    }

    /// <summary>Length in sample frames. One frame holds one sample for each channel.</summary>
    public ulong SampleCount
    {
        get { EnsureLoaded(); EnsureInfo(); return _frameCount; }
    }

    /// <summary>Length in seconds, 0 if the clip cannot be decoded.</summary>
    public float LengthInSeconds
    {
        get
        {
            EnsureLoaded();
            EnsureInfo();
            return _sampleRate > 0 ? (float)(_frameCount / (double)_sampleRate) : 0.0f;
        }
    }

    /// <summary>
    /// Decodes the clip and returns its samples as interleaved 32 bit floats, one frame at a time
    /// across the channels. Returns an empty array if it cannot be decoded.
    /// </summary>
    /// <remarks>
    /// This decodes on every call and hands back a fresh array, so it is for tooling and analysis
    /// (waveforms, beat detection, custom streaming), not something to call per frame.
    /// </remarks>
    public float[] GetSampleData()
    {
        EnsureLoaded();

        IntPtr decoded = Decode(out ulong sampleCount, out uint decodedChannels, out uint decodedRate);

        if (decoded == IntPtr.Zero)
            return [];

        try
        {
            CaptureInfo(sampleCount, decodedChannels, decodedRate);

            if (sampleCount > int.MaxValue)
            {
                Debug.LogError($"AudioClip '{Name}' decodes to {sampleCount} samples, which is more than one array can hold.");
                return [];
            }

            // The count is total samples across every channel, not frames.
            float[] samples = new float[sampleCount];
            Marshal.Copy(decoded, samples, 0, samples.Length);
            return samples;
        }
        finally
        {
            MiniAudioExNative.ma_ex_free(decoded);
        }
    }

    /// <summary>
    /// Builds a playable clip from raw interleaved samples, for procedurally generated audio.
    /// </summary>
    /// <param name="name">Name for the clip.</param>
    /// <param name="samples">Interleaved 32 bit float samples, one frame at a time across the channels. They are copied into the clip.</param>
    /// <param name="channels">How many channels the samples are interleaved across.</param>
    /// <param name="sampleRate">Sample rate of the samples in hertz.</param>
    /// <returns>The new clip.</returns>
    /// <remarks>
    /// The samples are wrapped in a WAVE container, because playback decodes an encoded stream and
    /// bare PCM is not one. That keeps a procedural clip identical to an imported one everywhere else.
    /// </remarks>
    public static AudioClip Create(string name, ReadOnlySpan<float> samples, int channels, int sampleRate)
    {
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels), "A clip needs at least one channel.");
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate), "A clip needs a positive sample rate.");

        var clip = new AudioClip(WriteWave(samples, channels, sampleRate))
        {
            Name = name,
            ClipName = name,
        };

        return clip;
    }

    /// <summary>
    /// Wraps interleaved float samples in a minimal WAVE container.
    /// </summary>
    /// <param name="samples">Interleaved float samples.</param>
    /// <param name="channels">Number of interleaved channels.</param>
    /// <param name="sampleRate">Samples per second per channel.</param>
    /// <param name="sixteenBit">
    /// Store as 16 bit PCM rather than 32 bit float, halving the size for a noise floor no game source
    /// material gets near. Float keeps a procedurally built clip bit exact through a round trip, which
    /// is why it is the default.
    /// </param>
    /// <remarks>
    /// Written straight into the one array that is returned. A stream to build it in and a copy out
    /// of that stream meant three copies of a decoded clip alive at once during an import, which for
    /// a long track is hundreds of megabytes, most of it on the large object heap.
    /// </remarks>
    internal static byte[] WriteWave(ReadOnlySpan<float> samples, int channels, int sampleRate, bool sixteenBit = false)
    {
        const int HeaderBytes = 44;
        const short FormatPcm = 1;
        const short FormatIeeeFloat = 3;

        int bytesPerSample = sixteenBit ? 2 : 4;
        int blockAlign = channels * bytesPerSample;
        long dataBytes = (long)samples.Length * bytesPerSample;

        if (HeaderBytes + dataBytes > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(samples), "The audio is too large to hold in one WAVE container.");

        byte[] wave = new byte[HeaderBytes + (int)dataBytes];
        Span<byte> header = wave.AsSpan(0, HeaderBytes);

        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], (int)(36 + dataBytes));
        "WAVE"u8.CopyTo(header[8..]);

        "fmt "u8.CopyTo(header[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], sixteenBit ? FormatPcm : FormatIeeeFloat);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], sampleRate * blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], (short)blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], (short)(bytesPerSample * 8));

        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], (int)dataBytes);

        Span<byte> body = wave.AsSpan(HeaderBytes);

        if (sixteenBit)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                // Rounded rather than truncated, and clamped so a sample over full scale wraps to the
                // opposite polarity instead of the loudest possible click.
                float scaled = MathF.Round(Math.Clamp(samples[i], -1.0f, 1.0f) * short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(body[(i * 2)..], (short)scaled);
            }
        }
        else if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(samples).CopyTo(body);
        }
        else
        {
            for (int i = 0; i < samples.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(body[(i * 4)..], samples[i]);
        }

        return wave;
    }

    /// <summary>Decodes to interleaved floats. The caller frees the result with ma_ex_free.</summary>
    private IntPtr Decode(out ulong sampleCount, out uint decodedChannels, out uint decodedRate)
        => Decode(0, 0, out sampleCount, out decodedChannels, out decodedRate);

    private IntPtr Decode(uint desiredChannels, uint desiredRate, out ulong sampleCount, out uint decodedChannels, out uint decodedRate)
    {
        // 0 for either desired value means "whatever the source already is".
        if (_handle != IntPtr.Zero && _dataSize > 0)
            return MiniAudioExNative.ma_ex_decode_memory(_handle, _dataSize, out sampleCount, out decodedChannels, out decodedRate, desiredChannels, desiredRate);

        if (!string.IsNullOrEmpty(_filePath) && File.Exists(_filePath))
            return MiniAudioExNative.ma_ex_decode_file(_filePath, out sampleCount, out decodedChannels, out decodedRate, desiredChannels, desiredRate);

        sampleCount = 0;
        decodedChannels = 0;
        decodedRate = 0;
        return IntPtr.Zero;
    }

    /// <summary>The encoded bytes this clip plays from, as they are stored. Empty for a file backed clip.</summary>
    public byte[] GetEncodedData()
    {
        EnsureLoaded();

        if (_handle == IntPtr.Zero || _dataSize == 0)
            return [];

        byte[] data = new byte[_dataSize];
        Marshal.Copy(_handle, data, 0, data.Length);
        return data;
    }

    /// <summary>
    /// Decodes this clip, optionally converting the channel count and sample rate, and returns the
    /// result as a WAVE stream ready to be stored as an asset. Empty if it cannot be decoded.
    /// </summary>
    /// <param name="targetChannels">Channels to convert to, or 0 to keep the source's.</param>
    /// <param name="targetSampleRate">Sample rate to convert to, or 0 to keep the source's.</param>
    /// <remarks>
    /// Converted straight out of the decoder's own buffer. Copying it into a managed array first left
    /// the decoded audio alive twice over, and a ten minute track decodes to hundreds of megabytes.
    /// </remarks>
    public unsafe byte[] DecodeToWave(uint targetChannels, uint targetSampleRate)
    {
        EnsureLoaded();

        IntPtr decoded = Decode(targetChannels, targetSampleRate, out ulong sampleCount, out uint decodedChannels, out uint decodedRate);

        if (decoded == IntPtr.Zero || decodedChannels == 0 || sampleCount == 0)
            return [];

        try
        {
            if (sampleCount > int.MaxValue)
            {
                Debug.LogError($"AudioClip '{Name}' decodes to {sampleCount} samples, which is more than one asset can hold.");
                return [];
            }

            var samples = new ReadOnlySpan<float>((void*)decoded, (int)sampleCount);

            // 16 bit, because this is the asset that ships. Storing the decoder's own float output
            // would double the size of every decompressed clip for a difference nobody can hear.
            return WriteWave(samples, (int)decodedChannels, (int)decodedRate, sixteenBit: true);
        }
        finally
        {
            MiniAudioExNative.ma_ex_free(decoded);
        }
    }

    /// <summary>
    /// Works out this clip's format if it is not known yet, so an importer can put it in the asset
    /// and nothing has to decode audio at load time to answer how long a clip is.
    /// </summary>
    public void EnsureFormatLoaded()
    {
        EnsureLoaded();
        EnsureInfo();
    }

    private void EnsureInfo()
    {
        if (_infoLoaded) return;

        _infoLoaded = true;

        // A WAVE container says what it holds in its first few dozen bytes, and everything this
        // engine writes itself is one: a procedurally built clip, and any clip an import converted.
        // Decoding a whole file to read what is written at the front of it would be absurd.
        if (TryReadWaveFormat())
            return;

        // Nothing else describes itself without being decoded, so this is the fallback for a
        // compressed clip that arrived without its format recorded alongside it.
        IntPtr decoded = Decode(out ulong sampleCount, out uint decodedChannels, out uint decodedRate);

        if (decoded == IntPtr.Zero)
            return;

        CaptureInfo(sampleCount, decodedChannels, decodedRate);

        // Only the shape is wanted here. Holding the decoded audio would multiply a compressed clip's
        // footprint for the sake of a duration readout.
        MiniAudioExNative.ma_ex_free(decoded);
    }

    /// <summary>
    /// Reads the format out of a WAVE header, if that is what this clip holds. False for anything
    /// else, including a WAVE laid out in a way this does not recognise, which then decodes instead.
    /// </summary>
    private unsafe bool TryReadWaveFormat()
    {
        if (_handle == IntPtr.Zero || _dataSize < 44)
            return false;

        // Only the header is read. The cap keeps a hand written file with an enormous chunk in front
        // of the format from being walked forever.
        int available = (int)Math.Min(_dataSize, 4096);
        var data = new ReadOnlySpan<byte>((void*)_handle, available);

        if (!data[..4].SequenceEqual("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("WAVE"u8))
            return false;

        int waveChannels = 0;
        int waveRate = 0;
        int blockAlign = 0;
        int at = 12;

        while (at + 8 <= available)
        {
            ReadOnlySpan<byte> id = data.Slice(at, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(at + 4, 4));
            int body = at + 8;

            if (id.SequenceEqual("fmt "u8) && size >= 16 && body + 16 <= available)
            {
                waveChannels = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(body + 2, 2));
                waveRate = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(body + 4, 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(body + 12, 2));
                int bits = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(body + 14, 2));

                // A block that is not one frame is compressed, so its frames cannot be counted from its size.
                if (blockAlign * 8 != waveChannels * bits)
                    return false;
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (waveChannels <= 0 || waveRate <= 0 || blockAlign <= 0)
                    return false;

                // The declared size is not trusted over the bytes that are actually there, the same
                // way the stored length is not trusted when a clip is deserialized.
                ulong dataBytes = Math.Min(size, _dataSize - (ulong)body);

                _infoLoaded = true;
                _channels = waveChannels;
                _sampleRate = waveRate;
                _frameCount = dataBytes / (ulong)blockAlign;
                return true;
            }

            // Chunks are padded to an even length, and the padding is not counted in the size.
            long next = (long)body + size + (size & 1);

            if (next + 8 > available)
                break;

            at = (int)next;
        }

        return false;
    }

    private void CaptureInfo(ulong sampleCount, uint decodedChannels, uint decodedRate)
    {
        _infoLoaded = true;
        _channels = (int)decodedChannels;
        _sampleRate = (int)decodedRate;
        _frameCount = decodedChannels > 0 ? sampleCount / decodedChannels : 0;
    }

    #endregion

    /// <inheritdoc/>
    protected override void OnUnload()
    {
        ReleaseHandle();
    }

    /// <inheritdoc/>
    protected override long EstimateBytes() => (long)DataSize;

    /// <summary>Releases the clip's native buffer if it was not disposed.</summary>
    ~AudioClip()
    {
        if (!IsRegistered) Dispose();
    }

    /// <summary>
    /// The key a shared buffer holding <paramref name="data"/> is held under.
    /// </summary>
    /// <remarks>
    /// A digest rather than something rolled by hand, because of what a collision costs here: two
    /// clips landing on one key share a buffer, so one plays the other's audio, and the reference
    /// count frees it while the other is still reading. Neither symptom points anywhere near a hash
    /// function. This runs once per clip when it is loaded, and the hardware does it faster than a
    /// byte at a time loop could.
    ///
    /// The top bit is dropped because <see cref="AudioContext"/> keys clips that asked not to share
    /// above it. Zero is moved to one, because a key of zero is what a clip or a voice holds when it
    /// has no buffer, and retaining or releasing it does nothing. That costs one extra collision, as
    /// unlikely as any other.
    /// </remarks>
    private static ulong ContentHash(ReadOnlySpan<byte> data)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(data, digest);
        ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(digest) & AudioContext.ContentKeyMask;
        return hash == 0 ? 1 : hash;
    }

    /// <inheritdoc/>
    public void Serialize(ref EchoObject compound, SerializationContext ctx)
    {
        // Save the name
        compound.Add("Name", new EchoObject(_clipName ?? string.Empty));

        // Free for a WAVE, which everything built here is, and deliberately not decoded when it is
        // not one: working out a compressed clip's format is the importer's job, done once offline,
        // rather than something serializing a scene should discover it has to do.
        if (!_infoLoaded)
            TryReadWaveFormat();

        // Carried with the asset so nothing has to decode the audio to find out what shape it is.
        // Only written once it is actually known, since a zero here would be read back as a clip
        // that decodes to nothing rather than as a clip nobody has asked about yet.
        if (_infoLoaded && _sampleRate > 0)
        {
            compound.Add("Channels", new EchoObject(_channels));
            compound.Add("SampleRate", new EchoObject(_sampleRate));
            compound.Add("FrameCount", new EchoObject((long)_frameCount));
        }

        if (_playbackGain != 1.0f)
        {
            compound.Add("PlaybackGain", new EchoObject(_playbackGain));
        }

        // Check if this is a file-based clip
        bool isFileBased = !string.IsNullOrEmpty(_filePath);
        compound.Add("IsFileBased", new EchoObject(isFileBased));

        if (isFileBased)
        {
            // For file-based clips, just save the file path and streaming flag
            compound.Add("FilePath", new EchoObject(_filePath));
            compound.Add("StreamFromDisk", new EchoObject(_streamFromDisk));

            // Write empty data for consistency
            compound.Add("AudioData", new EchoObject(Array.Empty<byte>()));
            compound.Add("DataSize", new EchoObject(0L));
            compound.Add("HashCode", new EchoObject(0L));
        }
        else if (_handle != IntPtr.Zero && _dataSize > 0)
        {
            // For in-memory clips, serialize the actual data
            // Copy the audio data from unmanaged memory to a managed byte array
            byte[] audioData = new byte[_dataSize];
            Marshal.Copy(_handle, audioData, 0, (int)_dataSize);

            compound.Add("FilePath", new EchoObject(string.Empty));
            compound.Add("StreamFromDisk", new EchoObject(false));
            compound.Add("AudioData", new EchoObject(audioData));
            compound.Add("DataSize", new EchoObject((long)_dataSize));
            compound.Add("IsUnique", new EchoObject(_unique));

            // Written for anything reading the file by hand. The bytes are what the buffer is keyed
            // on when this is loaded back, not this.
            compound.Add("HashCode", new EchoObject((long)_hashCode));
        }
        else
        {
            // Invalid state - no file path and no data
            compound.Add("FilePath", new EchoObject(string.Empty));
            compound.Add("StreamFromDisk", new EchoObject(false));
            compound.Add("AudioData", new EchoObject(Array.Empty<byte>()));
            compound.Add("DataSize", new EchoObject(0L));
            compound.Add("HashCode", new EchoObject(0L));
        }
    }

    // Every read defaults instead of indexing. A missing key used to throw out of the middle of a
    // load, which takes the rest of the scene down with it rather than costing one clip.
    /// <inheritdoc/>
    public void Deserialize(EchoObject value, SerializationContext ctx)
    {
        // Restore the name
        _clipName = value.Get("Name")?.StringValue ?? string.Empty;
        if (!string.IsNullOrEmpty(_clipName))
            Name = _clipName;

        bool isFileBased = value.Get("IsFileBased")?.BoolValue ?? false;

        if (isFileBased)
        {
            // Reconstruct file-based clip
            ReleaseHandle();
            _filePath = value.Get("FilePath")?.StringValue ?? string.Empty;
            _streamFromDisk = value.Get("StreamFromDisk")?.BoolValue ?? false;

            // Verify the file still exists
            if (string.IsNullOrEmpty(_filePath) || !System.IO.File.Exists(_filePath))
            {
                Debug.LogError($"AudioClip '{Name}' points at a file that does not exist: '{_filePath}'");
            }
        }
        else
        {
            // Reconstruct in-memory clip
            _filePath = string.Empty;
            _streamFromDisk = false;

            byte[]? audioData = value.Get("AudioData")?.ByteArrayValue;

            if (audioData == null || audioData.Length == 0)
            {
                _playbackGain = 1.0f;
                ReleaseHandle();
                return;
            }

            // The bytes are the only authority on which buffer this is. The stored key is not read
            // back: a hash that disagrees with the bytes beside it, whether it was written by an
            // older build or edited by hand, would point this clip at somebody else's audio.
            AcquireHandle(audioData, value.Get("IsUnique")?.BoolValue ?? false);
        }

        // After the handle, which clears the format along with whatever buffer it replaced. Recorded
        // by whatever wrote the asset so a compressed clip is not decoded at load time just to answer
        // how long it is. A file written before this was carried falls back to decoding once.
        int storedChannels = value.Get("Channels")?.IntValue ?? 0;
        int storedRate = value.Get("SampleRate")?.IntValue ?? 0;

        if (storedChannels > 0 && storedRate > 0)
        {
            _channels = storedChannels;
            _sampleRate = storedRate;
            _frameCount = (ulong)(value.Get("FrameCount")?.LongValue ?? 0);
            _infoLoaded = true;
        }

        _playbackGain = ReadPlaybackGain(value.Get("PlaybackGain"));
    }
}
