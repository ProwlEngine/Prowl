// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;
using Prowl.Editor.GUI;
using Prowl.Editor.Importers;
using Prowl.Runtime;
using Prowl.Runtime.Audio;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// Audio that has to go through the asset database: importing clips with their settings, and mixers
/// whose groups are referenced individually by the sources that feed them.
/// </summary>
/// <remarks>
/// The importer decodes for real through the native decoder here, which needs no output device, so
/// these assert what a clip actually came out as rather than what the settings asked for. The runtime
/// side of audio lives in Prowl.Runtime.Test's AudioTests; this file is only what needs an editor.
/// </remarks>
public class AudioAssetTests : EditorTestHarness
{
    private const int SourceRate = 44100;

    #region Helpers

    private const float Left = 0.5f;
    private const float Right = 0.25f;

    /// <summary>
    /// A real stereo WAV so the importer has something it can decode. The two channels hold different
    /// constants, which is what lets a conversion be checked for having kept the audio and kept it the
    /// right way round rather than only for having the expected shape.
    /// </summary>
    private static byte[] StereoWav(int frames = 512, int sampleRate = SourceRate)
    {
        float[] samples = new float[frames * 2];

        for (int i = 0; i < frames; i++)
        {
            samples[i * 2] = Left;
            samples[i * 2 + 1] = Right;
        }

        using var source = AudioClip.Create("Source", samples, 2, sampleRate);
        return source.GetEncodedData();
    }

    private Guid ImportBytes(string relativePath, byte[] data)
    {
        string abs = AssetAbsolutePath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        File.WriteAllBytes(abs, data);
        return Assets.ImportFile(relativePath);
    }

    /// <summary>Edits an asset's import settings on disk and reimports it.</summary>
    private AudioClip Reimport(Guid guid, string relativePath, Action<EchoObject> configure)
    {
        string metaPath = MetaFile.GetMetaPath(AssetAbsolutePath(relativePath));
        MetaFileData meta = MetaFile.Read(metaPath);

        meta.Settings ??= EchoObject.NewCompound();
        configure(meta.Settings);

        MetaFile.Write(metaPath, meta);
        Assets.Reimport(guid);

        return (AudioClip)AssetDatabase.Load<Asset>(guid)!;
    }

    private Guid CreateMixer(AudioMixer mixer, string relativePath = "Game.audiomixer")
    {
        string abs = AssetAbsolutePath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        File.WriteAllText(abs, SerializeAsset(mixer));
        return Assets.ImportFile(relativePath);
    }

    /// <summary>Serializes an asset the way its file is written, as the root of the write.</summary>
    private static string SerializeAsset(Asset asset) => Serializer.Serialize(typeof(object), asset).WriteToString();

    #endregion

    #region Clip import

    // The importer used to hand the clip the absolute path it was imported from. That path is what
    // got cached and shipped, so a built game resolved a path from the developer's machine and played
    // nothing.
    [Fact]
    public void ImportedClip_CarriesItsData_AndNoSourcePath()
    {
        byte[] source = StereoWav();
        Guid guid = ImportBytes("Beep.wav", source);

        var clip = AssetDatabase.Load<Asset>(guid) as AudioClip;

        Assert.NotNull(clip);
        Assert.NotEqual(IntPtr.Zero, clip!.Handle);
        Assert.Equal((ulong)source.Length, clip.DataSize);
        Assert.Equal(string.Empty, clip.FilePath);
    }

    // The build ships the serialized asset, so the bytes have to be in the serialized form. If this
    // regresses to a file path, audio is silent in every build and only in builds.
    [Fact]
    public void ImportedClip_SerializesItsData_NotAPath()
    {
        byte[] source = StereoWav();
        Guid guid = ImportBytes("Music.wav", source);

        var clip = AssetDatabase.Load<Asset>(guid) as AudioClip;
        Assert.NotNull(clip);

        EchoObject echo = EchoObject.ReadFromString(SerializeAsset(clip!));

        Assert.False(echo.Get("IsFileBased")!.BoolValue);
        Assert.Equal(string.Empty, echo.Get("FilePath")!.StringValue);
        Assert.Equal(source, echo.Get("AudioData")!.ByteArrayValue);
    }

    [Fact]
    public void ByDefault_TheEncodedFileIsStoredAsItIs()
    {
        byte[] source = StereoWav();
        Guid guid = ImportBytes("AsIs.wav", source);

        var clip = AssetDatabase.Load<Asset>(guid) as AudioClip;

        Assert.NotNull(clip);
        Assert.Equal((ulong)source.Length, clip!.DataSize);
        Assert.Equal(2, clip.Channels);
        Assert.Equal(SourceRate, clip.SampleRate);
    }

    [Fact]
    public void ForceMono_CollapsesTheClipToOneChannel()
    {
        Guid guid = ImportBytes("Mono.wav", StereoWav());

        AudioClip clip = Reimport(guid, "Mono.wav", s => s[AudioImportKeys.ForceMono] = new EchoObject(true));

        Assert.Equal(1, clip.Channels);
        Assert.Equal(SourceRate, clip.SampleRate);

        // Same amount of time, half the samples.
        Assert.Equal(512ul, clip.SampleCount);

        // The channels are mixed together rather than one of them being thrown away. Only the audio
        // says which of those happened, and dropping a channel is silence for anything panned away
        // from the one that was kept.
        float[] samples = clip.GetSampleData();

        Assert.Equal(512, samples.Length);
        foreach (float sample in samples)
            Assert.Equal((Left + Right) / 2f, sample, 3);
    }

    /// <summary>
    /// The inspector keeps the clip object while its settings are applied, and caches what it worked
    /// out from it against the clip's content version. The reimport has to change that same object and
    /// move its version, or the inspector keeps showing the clip as it was.
    /// </summary>
    [Fact]
    public void ForceMono_RefillsAClipThatIsAlreadyLoaded()
    {
        Guid guid = ImportBytes("LoadedMono.wav", StereoWav());
        var loaded = (AudioClip)AssetDatabase.Load<Asset>(guid)!;
        Assert.Equal(2, loaded.Channels);
        int seen = loaded.ContentVersion;

        AudioClip clip = Reimport(guid, "LoadedMono.wav", s => s[AudioImportKeys.ForceMono] = new EchoObject(true));

        Assert.Same(loaded, clip);
        Assert.Equal(1, loaded.Channels);
        Assert.NotEqual(seen, loaded.ContentVersion);
    }

    /// <summary>
    /// Nothing holds a clip while the inspector shows it, so it can be unloaded to save memory first.
    /// The reimport then reaches it on its next load instead of at once.
    /// </summary>
    [Fact]
    public void ForceMono_ReachesAClipThatWasUnloaded()
    {
        Guid guid = ImportBytes("EvictedMono.wav", StereoWav());
        var loaded = (AudioClip)AssetDatabase.Load<Asset>(guid)!;
        Assert.Equal(2, loaded.Channels);
        int seen = loaded.ContentVersion;

        Assert.True(AssetDatabase.Unload(loaded));
        Reimport(guid, "EvictedMono.wav", s => s[AudioImportKeys.ForceMono] = new EchoObject(true));

        loaded.Load();
        Assert.Equal(1, loaded.Channels);
        Assert.NotEqual(seen, loaded.ContentVersion);
    }

    /// <summary>
    /// What the inspector shows as the clip's encoding: the source's own when it is stored as it is,
    /// and 16-bit PCM once the import decodes it.
    /// </summary>
    [Fact]
    public void Encoding_FollowsTheLoadType()
    {
        Guid guid = ImportBytes("Encoded.wav", StereoWav());
        var clip = (AudioClip)AssetDatabase.Load<Asset>(guid)!;
        Assert.Equal("32-bit Float", AudioEncoding.DescribeEncoding(clip));

        Reimport(guid, "Encoded.wav", s => s[AudioImportKeys.Encoding] = new EchoObject((int)AudioAssetEncoding.Pcm16));
        Assert.Equal("16-bit PCM", AudioEncoding.DescribeEncoding(clip));
    }

    [Fact]
    public void SampleRateOverride_ResamplesTheClip()
    {
        Guid guid = ImportBytes("Resampled.wav", StereoWav());

        AudioClip clip = Reimport(guid, "Resampled.wav", s => s[AudioImportKeys.SampleRateOverride] = new EchoObject(22050));

        Assert.Equal(22050, clip.SampleRate);
        Assert.Equal(2, clip.Channels);

        // Half the rate over the same duration, so about half the frames.
        Assert.InRange(clip.SampleCount, 250ul, 262ul);
    }

    // The stored bytes change shape when decompressing, but what comes back out has to be the same
    // audio at the same format.
    [Fact]
    public void DecompressOnLoad_KeepsTheFormat()
    {
        Guid guid = ImportBytes("Decompressed.wav", StereoWav());

        AudioClip clip = Reimport(guid, "Decompressed.wav",
            s => s[AudioImportKeys.Encoding] = new EchoObject((int)AudioAssetEncoding.Pcm16));

        Assert.Equal(2, clip.Channels);
        Assert.Equal(SourceRate, clip.SampleRate);
        Assert.Equal(512ul, clip.SampleCount);

        // Decode and re-encode is where a channel swap or a scaling mistake would land, and the format
        // alone cannot see either.
        float[] samples = clip.GetSampleData();

        for (int frame = 0; frame < 512; frame++)
        {
            Assert.Equal(Left, samples[frame * 2], 3);
            Assert.Equal(Right, samples[frame * 2 + 1], 3);
        }
    }

    // Decompressing stores 16 bit rather than the decoder's own float output, which would double the
    // size of every decompressed clip for a difference below anything a game source gets near.
    [Fact]
    public void DecompressOnLoad_StoresSixteenBit()
    {
        byte[] source = StereoWav();
        Guid guid = ImportBytes("Sized.wav", source);

        AudioClip clip = Reimport(guid, "Sized.wav",
            s => s[AudioImportKeys.Encoding] = new EchoObject((int)AudioAssetEncoding.Pcm16));

        // 512 stereo frames at two bytes a sample, plus a 44 byte header.
        Assert.Equal(512ul * 2 * 2 + 44, clip.DataSize);

        // And the source it came from was the float equivalent, so this really is smaller.
        Assert.True(clip.DataSize < (ulong)source.Length);
    }

    // A file the decoder cannot read must still import as a clip rather than failing the whole scan.
    [Fact]
    public void AnUndecodableFile_StillImports()
    {
        Guid guid = ImportBytes("Garbage.wav", [1, 2, 3, 4, 5, 6, 7, 8]);

        AudioClip clip = Reimport(guid, "Garbage.wav", s => s[AudioImportKeys.ForceMono] = new EchoObject(true));

        Assert.NotNull(clip);
        Assert.Equal(8ul, clip.DataSize);
        Assert.Equal(0, clip.Channels);
    }

    private static byte[] SineWav(float amplitude, int frames = SourceRate, int channels = 2, int sampleRate = SourceRate)
    {
        float[] samples = new float[frames * channels];
        float step = 2f * MathF.PI * 1000f / sampleRate;

        for (int i = 0; i < frames; i++)
        {
            float value = amplitude * MathF.Sin(step * i);
            for (int c = 0; c < channels; c++)
                samples[i * channels + c] = value;
        }

        using var source = AudioClip.Create("Sine", samples, channels, sampleRate);
        return source.GetEncodedData();
    }

    [Fact]
    public void NormalizeLoudness_DefaultOff_LeavesPlaybackGainAtOne()
    {
        byte[] source = SineWav(0.05f);
        Guid guid = ImportBytes("QuietDefault.wav", source);

        var clip = (AudioClip)AssetDatabase.Load<Asset>(guid)!;

        Assert.Equal(1.0f, clip.PlaybackGain);
        Assert.Equal((ulong)source.Length, clip.DataSize);
    }

    [Fact]
    public void NormalizeLoudness_ComputesPlaybackGainWithoutReencoding()
    {
        byte[] source = SineWav(0.05f);
        Guid guid = ImportBytes("QuietNorm.wav", source);

        AudioClip clip = Reimport(guid, "QuietNorm.wav", s => s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Dialogue));

        Assert.True(clip.PlaybackGain > 1.0f);
        Assert.Equal((ulong)source.Length, clip.DataSize);
        Assert.Equal(source, clip.GetEncodedData());
        Assert.Equal("32-bit Float", AudioEncoding.DescribeEncoding(clip));

        float rawLufs = AudioLoudness.MeasureIntegratedLufs(clip.GetSampleData(), clip.Channels, clip.SampleRate);
        float effectiveLufs = rawLufs + 20f * MathF.Log10(clip.PlaybackGain);
        Assert.InRange(effectiveLufs, -23.1f, -22.9f);
    }

    [Fact]
    public void NormalizeLoudness_TargetChangeUpdatesLoadedAndUnloadedClip()
    {
        byte[] source = SineWav(0.05f);
        Guid guid = ImportBytes("TargetChange.wav", source);
        var loaded = (AudioClip)AssetDatabase.Load<Asset>(guid)!;
        int initialVersion = loaded.ContentVersion;

        AudioClip first = Reimport(guid, "TargetChange.wav", s =>
        {
            s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Custom);
            s[AudioImportKeys.TargetLufs] = new EchoObject(-23.0f);
        });

        Assert.Same(loaded, first);
        Assert.NotEqual(initialVersion, loaded.ContentVersion);
        float gainAt23 = loaded.PlaybackGain;

        Assert.True(AssetDatabase.Unload(loaded));
        Reimport(guid, "TargetChange.wav", s => s[AudioImportKeys.TargetLufs] = new EchoObject(-18.0f));

        loaded.Load();
        Assert.True(loaded.PlaybackGain > gainAt23);

        // -18 LUFS is 5 dB louder than -23 LUFS.
        float diffDb = 20f * MathF.Log10(loaded.PlaybackGain / gainAt23);
        Assert.InRange(diffDb, 4.9f, 5.1f);
    }

    [Fact]
    public void NormalizeLoudness_DisableResetsPlaybackGainToOne()
    {
        byte[] source = SineWav(0.05f);
        Guid guid = ImportBytes("ToggleOff.wav", source);

        AudioClip clip = Reimport(guid, "ToggleOff.wav", s => s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Dialogue));
        Assert.True(clip.PlaybackGain > 1.0f);

        clip = Reimport(guid, "ToggleOff.wav", s => s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Off));
        Assert.Equal(1.0f, clip.PlaybackGain);
    }

    [Fact]
    public void NormalizeLoudness_WithForceMono_NormalizesMonoMix()
    {
        byte[] source = SineWav(0.05f, channels: 2);
        Guid guid = ImportBytes("MonoNorm.wav", source);

        AudioClip clip = Reimport(guid, "MonoNorm.wav", s =>
        {
            s[AudioImportKeys.ForceMono] = new EchoObject(true);
            s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Custom);
            s[AudioImportKeys.TargetLufs] = new EchoObject(-23.0f);
        });

        Assert.Equal(1, clip.Channels);
        float rawLufs = AudioLoudness.MeasureIntegratedLufs(clip.GetSampleData(), clip.Channels, clip.SampleRate);
        float effectiveLufs = rawLufs + 20f * MathF.Log10(clip.PlaybackGain);
        Assert.InRange(effectiveLufs, -23.1f, -22.9f);

        // With dual-mono weighting, normalizing the stereo original yields the same effective gain.
        Guid stereoGuid = ImportBytes("StereoNormMatch.wav", source);
        AudioClip stereo = Reimport(stereoGuid, "StereoNormMatch.wav", s =>
        {
            s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Custom);
            s[AudioImportKeys.TargetLufs] = new EchoObject(-23.0f);
        });
        Assert.InRange(clip.PlaybackGain - stereo.PlaybackGain, -0.02f, 0.02f);
    }

    [Fact]
    public void NormalizeLoudness_SilentAndUndecodableFiles_ImportWithGainOne()
    {
        using var silentSource = AudioClip.Create("Silent", new float[SourceRate], 1, SourceRate);
        Guid silentGuid = ImportBytes("Silent.wav", silentSource.GetEncodedData());
        AudioClip silent = Reimport(silentGuid, "Silent.wav", s => s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Dialogue));
        Assert.Equal(1.0f, silent.PlaybackGain);

        Guid badGuid = ImportBytes("BadNorm.wav", [1, 2, 3, 4, 5, 6, 7, 8]);
        AudioClip bad = Reimport(badGuid, "BadNorm.wav", s => s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Dialogue));
        Assert.Equal(1.0f, bad.PlaybackGain);
        Assert.Equal(8ul, bad.DataSize);
    }

    [Fact]
    public void NormalizeLoudness_InvalidOrOutOfRangeTargetLufs_SanitizesCleanly()
    {
        byte[] source = SineWav(0.05f);
        Guid guid = ImportBytes("ClampNorm.wav", source);

        AudioClip stringTag = Reimport(guid, "ClampNorm.wav", s =>
        {
            s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Custom);
            s[AudioImportKeys.TargetLufs] = new EchoObject("bad");
        });
        float rawLufs = AudioLoudness.MeasureIntegratedLufs(stringTag.GetSampleData(), stringTag.Channels, stringTag.SampleRate);
        Assert.InRange(rawLufs + 20f * MathF.Log10(stringTag.PlaybackGain), AudioLoudness.DefaultTargetLufs - 0.1f, AudioLoudness.DefaultTargetLufs + 0.1f);

        AudioClip tooLow = Reimport(guid, "ClampNorm.wav", s => s[AudioImportKeys.TargetLufs] = new EchoObject(-99.0f));
        Assert.InRange(rawLufs + 20f * MathF.Log10(tooLow.PlaybackGain), AudioLoudness.MinTargetLufs - 0.1f, AudioLoudness.MinTargetLufs + 0.1f);

        AudioClip intTag = Reimport(guid, "ClampNorm.wav", s => s[AudioImportKeys.TargetLufs] = new EchoObject(-18));
        Assert.InRange(rawLufs + 20f * MathF.Log10(intTag.PlaybackGain), -18.1f, -17.9f);
    }

    [Fact]
    public void NormalizeLoudness_PresetsTargetExpectedLufs_AndInvalidModeStaysOff()
    {
        byte[] source = SineWav(0.02f);
        Guid guid = ImportBytes("PresetNorm.wav", source);
        var loaded = (AudioClip)AssetDatabase.Load<Asset>(guid)!;
        float rawLufs = AudioLoudness.MeasureIntegratedLufs(loaded.GetSampleData(), loaded.Channels, loaded.SampleRate);

        AudioClip sfx = Reimport(guid, "PresetNorm.wav", s => s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Sfx));
        Assert.InRange(rawLufs + 20f * MathF.Log10(sfx.PlaybackGain), -20.1f, -19.9f);

        AudioClip dialogue = Reimport(guid, "PresetNorm.wav", s => s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Dialogue));
        Assert.InRange(rawLufs + 20f * MathF.Log10(dialogue.PlaybackGain), -23.1f, -22.9f);

        AudioClip music = Reimport(guid, "PresetNorm.wav", s => s[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)AudioLoudnessNormalization.Music));
        Assert.InRange(rawLufs + 20f * MathF.Log10(music.PlaybackGain), -26.1f, -25.9f);

        AudioClip outOfRange = Reimport(guid, "PresetNorm.wav", s => s[AudioImportKeys.NormalizeLoudness] = new EchoObject(99));
        Assert.Equal(1.0f, outOfRange.PlaybackGain);

        AudioClip badMode = Reimport(guid, "PresetNorm.wav", s => s[AudioImportKeys.NormalizeLoudness] = new EchoObject("bad"));
        Assert.Equal(1.0f, badMode.PlaybackGain);
    }

    #endregion

    #region Mixer assets

    // Assets are shared, so a script setting a mixer group's volume at run time writes to the project's
    // mixer. Reverting refills the same objects, so every source routed to the group keeps it.
    [Fact]
    public void Revert_ThrowsAwayRuntimeChangesToAMixer_InTheSameObjects()
    {
        var mixer = new AudioMixer();
        mixer.AddGroup("Music");

        Guid guid = CreateMixer(mixer);

        AudioMixer loaded = AssetDatabase.Load<AudioMixer>(guid)!;
        AudioMixerGroup music = loaded.FindGroup("Music")!;
        Assert.Equal(0f, music.VolumeDB);

        // What a gameplay script does to a mixer it was handed.
        music.VolumeDB = -24f;

        Assets.RevertToSaved(loaded);

        Assert.Same(loaded, AssetDatabase.Get(guid));
        Assert.Same(music, loaded.FindGroup("Music"));
        Assert.Equal(0f, music.VolumeDB);
    }

    // The mixer's list and a group loaded by GUID are the same object, so a volume set through one is heard through the other.
    [Fact]
    public void AGroupLoadedByGuid_IsTheOneInItsMixer()
    {
        var mixer = new AudioMixer();
        mixer.AddGroup("Music");
        Guid guid = CreateMixer(mixer);
        AssetDatabase.ClearForTests();

        Guid musicId = Assets.GetSubAssets(guid).First(s => s.Name == "Music").Guid;
        AudioMixerGroup group = AssetDatabase.Load<AudioMixerGroup>(musicId)!;
        AudioMixer loaded = AssetDatabase.Load<AudioMixer>(guid)!;

        Assert.Same(group, loaded.FindGroup("Music"));
        Assert.Same(loaded, group.Mixer);
    }

    [Fact]
    public void SavingAGroup_WritesItsMixer()
    {
        var mixer = new AudioMixer();
        mixer.AddGroup("Music");
        Guid guid = CreateMixer(mixer);
        Guid musicId = Assets.GetSubAssets(guid).First(s => s.Name == "Music").Guid;

        AudioMixerGroup group = AssetDatabase.Load<AudioMixerGroup>(musicId)!;
        group.VolumeDB = -6f;

        Assert.True(Assets.SaveAsset(group));

        AssetDatabase.ClearForTests();
        Assert.Equal(-6f, AssetDatabase.Load<AudioMixerGroup>(musicId)!.VolumeDB);
    }

    [Fact]
    public void ImportedMixer_RegistersEachGroupAsASubAsset()
    {
        var mixer = new AudioMixer();
        mixer.AddGroup("Music");
        mixer.AddGroup("SFX");

        Guid guid = CreateMixer(mixer);

        var imported = AssetDatabase.Load<Asset>(guid) as AudioMixer;

        Assert.NotNull(imported);
        Assert.Equal(3, imported!.Groups.Count);

        foreach (AudioMixerGroup group in imported.Groups)
            Assert.NotEqual(Guid.Empty, group.AssetID);
    }

    // Every saved OutputGroup is keyed on the sub-asset GUID, so inserting a bus above another one
    // must not hand its GUID to a different group. A positional identity would do exactly that.
    [Fact]
    public void GroupGuids_SurviveInsertingAnotherGroup()
    {
        var mixer = new AudioMixer();
        mixer.AddGroup("Music");

        Guid guid = CreateMixer(mixer);
        var imported = (AudioMixer)AssetDatabase.Load<Asset>(guid)!;
        Guid musicId = imported.FindGroup("Music").AssetID;

        imported.AddGroup("Ambience");
        File.WriteAllText(AssetAbsolutePath("Game.audiomixer"), SerializeAsset(imported));
        Assets.Reimport(guid);

        var reimported = (AudioMixer)AssetDatabase.Load<Asset>(guid)!;

        Assert.Equal(musicId, reimported.FindGroup("Music").AssetID);
    }

    // Renaming a bus is an everyday edit and must not repoint anything at it.
    [Fact]
    public void GroupGuids_SurviveARename()
    {
        var mixer = new AudioMixer();
        mixer.AddGroup("Music");

        Guid guid = CreateMixer(mixer);
        var imported = (AudioMixer)AssetDatabase.Load<Asset>(guid)!;
        Guid musicId = imported.FindGroup("Music").AssetID;

        imported.FindGroup("Music").GroupName = "Soundtrack";
        File.WriteAllText(AssetAbsolutePath("Game.audiomixer"), SerializeAsset(imported));
        Assets.Reimport(guid);

        var reimported = (AudioMixer)AssetDatabase.Load<Asset>(guid)!;

        Assert.Equal(musicId, reimported.FindGroup("Soundtrack").AssetID);
    }

    // A group referenced by a source ships as its own cache file, so it can be loaded with no mixer
    // around it. It still has to know what it feeds into, or bus nesting flattens in a build.
    [Fact]
    public void GroupLoadedOnItsOwn_StillResolvesItsParent()
    {
        var mixer = new AudioMixer();
        AudioMixerGroup music = mixer.AddGroup("Music");
        mixer.AddGroup("Stingers", music);

        Guid guid = CreateMixer(mixer);
        var imported = (AudioMixer)AssetDatabase.Load<Asset>(guid)!;
        Guid stingersId = imported.FindGroup("Stingers").AssetID;

        ReopenDatabase();

        // Resolved by GUID alone, the way an AudioSource's OutputGroup resolves it.
        var stingers = AssetDatabase.Load<Asset>(stingersId) as AudioMixerGroup;

        Assert.NotNull(stingers);
        Assert.NotNull(stingers!.Mixer);
        Assert.Equal("Music", stingers.Parent?.GroupName);
    }

    #endregion

    #region Scene dependencies

    // AudioSource used to serialize the resolved clip inline instead of its AssetRef field, so the
    // clip's GUID never reached the dependency set and a build shipped a scene with no audio.
    [Fact]
    public void Scene_TracksAudioSourceClipDependency()
    {
        var clip = new AudioClip([1, 2, 3, 4]);
        clip.SetIdentity(Guid.NewGuid(), "Clip.wav");

        var go = new GameObject("Holder");
        go.AddComponent<AudioSource>().Clip = clip;

        var scene = new Runtime.Resources.Scene();
        scene.Add(go);
        Guid sceneGuid = CreateSceneAsset(scene, "Clipped.scene");

        AssetEntry? entry = Assets.GetEntry(sceneGuid);
        Assert.NotNull(entry);
        Assert.Contains(clip.AssetID, entry!.Dependencies);
    }

    // Same for the bus a source feeds, or the mixer is not collected into a build and the reference
    // resolves to nothing on the player's machine.
    [Fact]
    public void Scene_TracksAudioSourceOutputGroupDependency()
    {
        var mixer = new AudioMixer();
        mixer.AddGroup("Music");

        Guid mixerGuid = CreateMixer(mixer);
        var imported = (AudioMixer)AssetDatabase.Load<Asset>(mixerGuid)!;
        AudioMixerGroup music = imported.FindGroup("Music");

        var scene = new Runtime.Resources.Scene();
        var go = new GameObject("Speaker");
        go.AddComponent<AudioSource>().OutputGroup = music;
        scene.Add(go);

        Guid sceneGuid = CreateSceneAsset(scene, "Mixed.scene");

        AssetEntry? entry = Assets.GetEntry(sceneGuid);
        Assert.NotNull(entry);
        Assert.Contains(music.AssetID, entry!.Dependencies);
    }

    #endregion
}
