using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

using Prowl.Echo;
using Prowl.Graphite.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// Loads and applies project settings from the Zstandard-compressed Echo binary file (<c>Content/settings.bin</c>)
/// in the built player. Modules read their own entry with <see cref="Read(string)"/>.
/// </summary>
public static class PlayerSettingsLoader
{
    public const string FileName = "settings.bin";

    private static readonly string s_defaultPath = Path.Combine(AppContext.BaseDirectory, "Content", FileName);
    private static EchoObject? s_defaultBundle;
    private static bool s_defaultLoaded;

    /// <summary>Writes a settings compound to <paramref name="path"/> as a Zstandard-compressed Echo binary.</summary>
    public static void Write(EchoObject bundle, string path)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir)
            Directory.CreateDirectory(dir);

        using FileStream file = File.Create(path);
        using ZstandardStream compressed = new(file, CompressionLevel.Optimal);
        EchoBinaryFormat.WriteToFile(bundle, compressed);
    }

    /// <summary>Reads a Zstandard-compressed settings compound written by <see cref="Write"/>.</summary>
    public static EchoObject ReadBundle(string path)
    {
        using FileStream file = File.OpenRead(path);
        using ZstandardStream compressed = new(file, CompressionMode.Decompress);
        return EchoBinaryFormat.ReadFromFile(compressed);
    }

    /// <summary>
    /// One of the project's settings entries in a built player, by type name, or null in the editor or
    /// when it is missing. Readable from <see cref="EngineModule.ConfigureGraphics"/> on.
    /// </summary>
    public static EchoObject? Read(string name)
    {
        if (Application.IsEditor) return null;

        if (!s_defaultLoaded)
        {
            s_defaultLoaded = true;
            s_defaultBundle = LoadBundle(s_defaultPath, warnIfMissing: false);
        }

        return GetEntry(s_defaultBundle, name);
    }

    /// <summary>
    /// Applies every project setting from <paramref name="settingsPath"/>. Runs before the first scene loads, so the
    /// scene wakes up with them: assets resolved in OnEnable see the budget, navmesh worlds read their settings as their
    /// surfaces register. Physics settings become the defaults every new world copies.
    /// </summary>
    public static void Apply(string settingsPath)
    {
        EchoObject? bundle = s_defaultLoaded && s_defaultBundle != null && PathsEqual(settingsPath, s_defaultPath)
            ? s_defaultBundle
            : LoadBundle(settingsPath, warnIfMissing: true);

        if (bundle == null) return;
        Apply(bundle);
    }

    /// <summary>Applies every project setting from an already-loaded settings compound.</summary>
    public static void Apply(EchoObject bundle)
    {
        Apply(bundle, PlayerSettingsFiles.Assets, "asset config", ApplyAssetConfig);
        Apply(bundle, PlayerSettingsFiles.Time, "time", ApplyTime);
        Apply(bundle, PlayerSettingsFiles.TagsAndLayers, "tags/layers", ApplyTagsAndLayers);
        Apply(bundle, PlayerSettingsFiles.Quality, "quality", ApplyQuality);
        Apply(bundle, PlayerSettingsFiles.Graphics, "graphics", ApplyGraphics);
    }

    private static void Apply(EchoObject bundle, string name, string what, Action<EchoObject> apply)
    {
        if (GetEntry(bundle, name) is not { } settings) return;
        try { apply(settings); }
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply {what}: {ex.Message}"); }
    }

    private static EchoObject? GetEntry(EchoObject? bundle, string name)
        => bundle is { TagType: EchoType.Compound } && bundle.TryGet(name, out EchoObject? entry) && entry.TagType == EchoType.Compound
            ? entry
            : null;

    /// <summary>How long unused assets stay loaded, and how much memory they may use.</summary>
    private static void ApplyAssetConfig(EchoObject settings)
    {
        if (settings.TryGet("GracePeriodSeconds", out EchoObject? grace))
            AssetDatabase.GracePeriod = TimeSpan.FromSeconds(grace.FloatValue);
        if (settings.TryGet("MemoryBudgetMB", out EchoObject? budget))
            AssetDatabase.MemoryBudget = (long)budget.IntValue * 1024 * 1024;
    }

    private static void ApplyTime(EchoObject settings)
    {
        float fixedDt = settings.GetValue<float>("FixedTimestep", 1f / 60f);
        float timeScale = settings.GetValue<float>("DefaultTimeScale", 1f);
        int maxIter = settings.GetValue<int>("MaxFixedIterations", 3);

        Time.FixedDeltaTime = fixedDt;
        Time.MaxFixedIterations = maxIter;
        SceneClock.Defaults = new SceneClockSettings { TimeScale = timeScale };
        foreach (Scene world in Scene.All)
            world.Clock.TimeScale = timeScale;
    }

    /// <summary>The quality levels and the one the player starts at.</summary>
    private static void ApplyQuality(EchoObject settings)
    {
        List<QualityLevel> levels = settings.TryGet("Levels", out EchoObject? levelsProp) ? Serializer.Deserialize<List<QualityLevel>>(levelsProp) ?? [] : [];
        QualitySettings.Set(levels, settings.GetValue<int>("Active", 0));
    }

    private static void ApplyGraphics(EchoObject settings)
    {
        TransparencySortMode mode = settings.TryGet("TransparencySortMode", out EchoObject? modeProp) ? Serializer.Deserialize<TransparencySortMode>(modeProp) : TransparencySortMode.Default;
        Float3 axis = settings.TryGet("TransparencySortAxis", out EchoObject? axisProp) ? Serializer.Deserialize<Float3>(axisProp) : new Float3(0, 1, 0);
        Graphics.TransparencySort = new TransparencySort(mode, axis);
        Graphics.OcclusionCulling = settings.GetValue<bool>("OcclusionCulling", true);

        if (settings.TryGet("RenderingPath", out EchoObject? path)) Graphics.RenderingPath = Serializer.Deserialize<RenderPath>(path);
        if (settings.TryGet("EarlyDepth", out EchoObject? early)) Graphics.EarlyDepth = Serializer.Deserialize<EarlyDepth>(early);
        if (settings.TryGet("HDR", out EchoObject? hdr)) Graphics.HDR = hdr.BoolValue;
        if (settings.TryGet("LightCutoff", out EchoObject? cutoff)) Graphics.LightCutoff = cutoff.FloatValue;

        if (settings.TryGet("VSync", out EchoObject? vsync)) Application.GameVSync = Serializer.Deserialize<VSyncMode>(vsync);
        if (settings.TryGet("TargetFrameRate", out EchoObject? rate)) Application.GameTargetFrameRate = rate.IntValue;
        Application.VSync = Application.GameVSync;
        Application.TargetFrameRate = Application.GameTargetFrameRate;

        if (settings.TryGet("ColorPrecision", out EchoObject? color)) Graphics.ColorPrecision = Serializer.Deserialize<ColorPrecision>(color);
        if (settings.TryGet("ShadowPrecision", out EchoObject? shadowDepth)) Graphics.ShadowPrecision = Serializer.Deserialize<DepthPrecision>(shadowDepth);
        if (settings.TryGet("ReflectionPrecision", out EchoObject? reflection)) Graphics.ReflectionPrecision = Serializer.Deserialize<ColorPrecision>(reflection);

        if (settings.TryGet("Shadows", out EchoObject? shadows)) Graphics.Shadows = Serializer.Deserialize<ShadowSettings>(shadows) ?? new();
        if (settings.TryGet("Lod", out EchoObject? lod)) Graphics.Lod = Serializer.Deserialize<LodSettings>(lod) ?? new();
    }

    private static void ApplyTagsAndLayers(EchoObject settings)
    {
        if (settings.TryGet("Tags", out EchoObject? tagsProp) && Serializer.Deserialize<List<string>>(tagsProp) is { Count: > 0 } tags)
            TagLayerManager.Tags = tags;

        if (settings.TryGet("Layers", out EchoObject? layersProp) && Serializer.Deserialize<string[]>(layersProp) is { } layers)
            Array.Copy(layers, TagLayerManager.Layers, Math.Min(layers.Length, TagLayerManager.Layers.Length));

        if (settings.TryGet("SortingLayers", out EchoObject? sortingProp) && Serializer.Deserialize<List<SortingLayerInfo>>(sortingProp) is { } sorting)
            TagLayerManager.SetSortingLayers(sorting);
    }

    /// <summary>
    /// Reads the packed binary settings compound, or null when there is nothing usable to read. A file that
    /// exists but cannot be parsed is reported, since falling back to defaults silently is how a shipped game
    /// ends up running with physics nobody configured.
    /// </summary>
    private static EchoObject? LoadBundle(string path, bool warnIfMissing)
    {
        if (!File.Exists(path))
        {
            if (warnIfMissing)
                Debug.LogWarning($"[PlayerSettings] Settings file not found: {path}");
            return null;
        }

        try
        {
            EchoObject echo = ReadBundle(path);
            if (echo is { TagType: EchoType.Compound })
                return echo;

            Debug.LogWarning($"[PlayerSettings] Could not read '{Path.GetFileName(path)}', using defaults: root tag was {echo?.TagType}.");
            return null;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[PlayerSettings] Could not read '{Path.GetFileName(path)}', using defaults: {ex.Message}");
            return null;
        }
    }

    private static bool PathsEqual(string a, string b)
        => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}
