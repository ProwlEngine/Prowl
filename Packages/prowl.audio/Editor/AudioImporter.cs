using Prowl.Echo;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.Importers;

/// <summary>How an imported clip's audio is stored.</summary>
public enum AudioAssetEncoding
{
    /// <summary>Store the file as it was originally encoded and decode it during playback. Smallest asset.</summary>
    KeepOriginal = 0,

    /// <summary>Store the audio as uncompressed 16-bit PCM. Prevents the need for decompression while playing.</summary>
    [InspectorName("16-bit PCM")]
    Pcm16 = 1,
}

/// <summary>Loudness normalization preset applied to an imported audio clip.</summary>
public enum AudioLoudnessNormalization
{
    /// <summary>Leave the clip at its authored level.</summary>
    Off = 0,

    /// <summary>Normalize sound effects to -20 LUFS so impacts and gameplay cues cut through.</summary>
    [InspectorName("SFX (-20 LUFS)")]
    Sfx = 1,

    /// <summary>Normalize dialogue to -23 LUFS (EBU R128 / ASWG anchor).</summary>
    [InspectorName("Dialogue (-23 LUFS)")]
    Dialogue = 2,

    /// <summary>Normalize music to -26 LUFS so it sits cleanly under dialogue and SFX.</summary>
    [InspectorName("Music (-26 LUFS)")]
    Music = 3,

    /// <summary>Normalize to a custom target LUFS value.</summary>
    Custom = 4,
}

/// <summary>
/// Imports audio files (.wav, .mp3, .ogg, .flac) into AudioClip assets.
/// </summary>
public static class AudioImportKeys
{
    /// <summary>
    /// Key for the <see cref="AudioAssetEncoding"/> import setting. Still stored as "loadType" so meta
    /// files written before the setting was renamed keep their value.
    /// </summary>
    public const string Encoding = "loadType";

    /// <summary> Key for the force-mono import setting. </summary>
    public const string ForceMono = "forceMono";

    /// <summary> Key for the sample-rate override import setting. </summary>
    public const string SampleRateOverride = "sampleRateOverride";

    /// <summary> Key for the <see cref="AudioLoudnessNormalization"/> import setting. </summary>
    public const string NormalizeLoudness = "normalizeLoudness";

    /// <summary> Key for the target integrated loudness in LUFS. </summary>
    public const string TargetLufs = "targetLufs";
}

/// <summary> Imports audio files (.wav, .mp3, .ogg, .flac) into AudioClip assets. </summary>
[ImporterFor(".wav", ".mp3", ".ogg", ".flac")]
public class AudioImporter : AssetImporter
{
    public override int Version => 4;

    /// <summary> Returns the default import settings for audio files. </summary>
    public override EchoObject? DefaultSettings()
    {
        var settings = EchoObject.NewCompound();
        settings[AudioImportKeys.Encoding] = new EchoObject((int)AudioAssetEncoding.KeepOriginal);
        settings[AudioImportKeys.ForceMono] = new EchoObject(false);
        settings[AudioImportKeys.SampleRateOverride] = new EchoObject(0);
        settings[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Off);
        settings[AudioImportKeys.TargetLufs] = new EchoObject(AudioLoudness.DefaultTargetLufs);
        return settings;
    }

    /// <summary> Imports an audio file at the given path into an AudioClip asset. </summary>
    public override bool Import(ImportContext ctx)
    {
        try
        {
            // The encoded bytes are read into the clip rather than pointing it at the source file:
            // a path based clip serializes the path it was imported from, which is an absolute path
            // on this machine and resolves to nothing in a built game.
            byte[] data = System.IO.File.ReadAllBytes(ctx.AbsolutePath);

            if (data.Length == 0)
            {
                Debug.LogError($"Failed to import audio, the file is empty: {ctx.AbsolutePath}");
                return false;
            }

            var loadType = (AudioAssetEncoding)ReadInt(ctx, AudioImportKeys.Encoding, (int)AudioAssetEncoding.KeepOriginal);
            bool forceMono = ReadBool(ctx, AudioImportKeys.ForceMono, false);
            int sampleRateOverride = ReadInt(ctx, AudioImportKeys.SampleRateOverride, 0);
            AudioLoudnessNormalization loudnessMode = ReadLoudnessMode(ctx.Settings);

            var clip = new AudioClip(data);

            // Converting the channel count or the rate means decoding, and once decoded there is no
            // encoder to put it back into its original format, so any conversion stores WAVE.
            bool convert = forceMono || sampleRateOverride > 0;

            if (convert || loadType == AudioAssetEncoding.Pcm16)
            {
                byte[] decoded = clip.DecodeToWave(forceMono ? 1u : 0u, (uint)System.Math.Max(0, sampleRateOverride));

                if (decoded.Length > 0)
                {
                    clip.Dispose();
                    clip = new AudioClip(decoded);
                }
                else
                {
                    Debug.LogWarning($"Could not decode '{ctx.FileName}', importing it as it was encoded instead.");
                }
            }

            clip.ClipName = ctx.FileName;
            clip.Name = ctx.FileName;

            // Worked out here so it ships with the asset. Otherwise the first thing at runtime to ask
            // how long the clip is decodes the whole file to find out, on whatever thread asked.
            if (loudnessMode != AudioLoudnessNormalization.Off)
            {
                float targetLufs = PresetTargetLufs(loudnessMode)
                    ?? SanitizeTargetLufs(ReadFloat(ctx.Settings, AudioImportKeys.TargetLufs, AudioLoudness.DefaultTargetLufs));
                // GetSampleData records the format alongside decoding, avoiding a second decode.
                float[] samples = clip.GetSampleData();
                if (samples.Length > 0)
                {
                    clip.PlaybackGain = AudioLoudness.ComputeNormalizationGain(samples, clip.Channels, clip.SampleRate, targetLufs);
                }
            }
            else
            {
                clip.EnsureFormatLoaded();
            }

            ctx.SetMainAsset(clip);
        }
        catch (System.Exception ex)
        {
            Debug.LogError($"Failed to import audio: {ctx.AbsolutePath}\n{ex.Message}");
            return false;
        }
        return true;
    }

    private static int ReadInt(ImportContext ctx, string key, int fallback)
        => ctx.Settings != null && ctx.Settings.TryGet(key, out EchoObject? value) && value != null ? value.IntValue : fallback;

    private static bool ReadBool(ImportContext ctx, string key, bool fallback)
        => ctx.Settings != null && ctx.Settings.TryGet(key, out EchoObject? value) && value != null ? value.BoolValue : fallback;

    internal static float? PresetTargetLufs(AudioLoudnessNormalization mode) => mode switch
    {
        AudioLoudnessNormalization.Sfx => -20.0f,
        AudioLoudnessNormalization.Dialogue => -23.0f,
        AudioLoudnessNormalization.Music => -26.0f,
        _ => null,
    };

    internal static AudioLoudnessNormalization ReadLoudnessMode(EchoObject? settings)
    {
        if (settings == null || !settings.TryGet(AudioImportKeys.NormalizeLoudness, out EchoObject? value) || value == null)
        {
            return AudioLoudnessNormalization.Off;
        }

        if (value.TagType == EchoType.Bool)
        {
            return value.BoolValue ? AudioLoudnessNormalization.Custom : AudioLoudnessNormalization.Off;
        }

        if (value.TagType is EchoType.Byte or EchoType.SByte or EchoType.Short or EchoType.UShort
            or EchoType.Int or EchoType.UInt or EchoType.Long or EchoType.ULong)
        {
            var mode = (AudioLoudnessNormalization)value.IntValue;
            return System.Enum.IsDefined(mode) ? mode : AudioLoudnessNormalization.Off;
        }

        return AudioLoudnessNormalization.Off;
    }

    internal static float SanitizeTargetLufs(float value)
        => float.IsFinite(value)
            ? System.Math.Clamp(value, AudioLoudness.MinTargetLufs, AudioLoudness.MaxTargetLufs)
            : AudioLoudness.DefaultTargetLufs;

    internal static float ReadFloat(EchoObject? settings, string key, float fallback)
    {
        if (settings == null || !settings.TryGet(key, out EchoObject? value) || value == null)
        {
            return fallback;
        }

        return value.TagType is EchoType.Float or EchoType.Double or EchoType.Byte or EchoType.SByte
            or EchoType.Short or EchoType.UShort or EchoType.Int or EchoType.UInt
            or EchoType.Long or EchoType.ULong or EchoType.Decimal
            ? value.FloatValue
            : fallback;
    }
}
