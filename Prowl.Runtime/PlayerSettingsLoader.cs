using System;
using System.Collections.Generic;
using System.IO;

using Prowl.Echo;
using Prowl.Graphite.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// Loads and applies project settings from Echo YAML files in the built player.
/// Reads from Content/Settings/ folder and applies them. Modules read their own with <see cref="Read(string)"/>.
/// </summary>
public static class PlayerSettingsLoader
{
    private static readonly string s_directory = Path.Combine(AppContext.BaseDirectory, "Content", "Settings");

    /// <summary>
    /// One of the project's settings files in a built player, by name without its extension, or null in the editor or
    /// when it is missing. Readable from <see cref="EngineModule.ConfigureGraphics"/> on.
    /// </summary>
    public static EchoObject? Read(string file) => Application.IsEditor ? null : Read(s_directory, file);

    /// <summary>
    /// Applies every project setting and starts XR if the project asks for it. Runs before the first scene loads, so the
    /// scene wakes up with them: assets resolved in OnEnable see the budget, navmesh worlds read their settings as their
    /// surfaces register, and components can see XR running. Physics settings become the defaults every new world copies.
    /// </summary>
    public static void Apply(string settingsDir)
    {
        if (!Directory.Exists(settingsDir))
        {
            Debug.LogWarning($"[PlayerSettings] Settings directory not found: {settingsDir}");
            return;
        }

        Apply(settingsDir, PlayerSettingsFiles.Assets, "asset config", ApplyAssetConfig);
        Apply(settingsDir, PlayerSettingsFiles.Time, "time", ApplyTime);
        Apply(settingsDir, PlayerSettingsFiles.TagsAndLayers, "tags/layers", ApplyTagsAndLayers);
        Apply(settingsDir, PlayerSettingsFiles.Quality, "quality", ApplyQuality);
        Apply(settingsDir, PlayerSettingsFiles.Graphics, "graphics", ApplyGraphics);

        Apply(settingsDir, PlayerSettingsFiles.XR, "XR", ApplyXR);
    }

    /// <summary>Makes the graphics device for the headset when the project starts XR in the player. Runs before the window opens.</summary>
    public static void ApplyBeforeWindow(string settingsDir)
    {
        if (Read(settingsDir, PlayerSettingsFiles.XR) is { } settings && settings.GetValue<bool>("StartInPlayer", false))
            XR.InitializeOnStartup = true;
    }

    private static void Apply(string dir, string name, string what, Action<EchoObject> apply)
    {
        if (Read(dir, name) is not { } settings) return;
        try { apply(settings); }
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply {what}: {ex.Message}"); }
    }

    /// <summary>How long unused assets stay loaded, and how much memory they may use.</summary>
    private static void ApplyAssetConfig(EchoObject settings)
    {
        if (settings.TryGet("GracePeriodSeconds", out EchoObject? grace))
            AssetDatabase.GracePeriod = TimeSpan.FromSeconds(grace.FloatValue);
        if (settings.TryGet("MemoryBudgetMB", out EchoObject? budget))
            AssetDatabase.MemoryBudget = (long)budget.IntValue * 1024 * 1024;
    }

    /// <summary>Sets the XR render scale and starts XR when the project asks a built player to, which needs the window up.</summary>
    private static void ApplyXR(EchoObject settings)
    {
        if (settings.TryGet("RenderScale", out EchoObject? scale)) XR.RenderScale = scale.FloatValue;
        bool start = settings.GetValue<bool>("StartInPlayer", false);
        XRTrackingOrigin origin = settings.TryGet("TrackingOrigin", out EchoObject? to) ? (XRTrackingOrigin)to.LongValue : XRTrackingOrigin.Floor;
        if (start) XR.Start(origin);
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
    /// Reads one settings file, or null when there is nothing usable to read. A file that exists but
    /// cannot be parsed is reported, since falling back to defaults silently is how a shipped game ends
    /// up running with physics nobody configured.
    /// </summary>
    private static EchoObject? Read(string dir, string name)
    {
        string path = Path.Combine(dir, $"{name}.yaml");
        if (!File.Exists(path)) return null;

        try
        {
            return EchoObject.ReadFromYaml(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[PlayerSettings] Could not read '{name}.yaml', using defaults: {ex.Message}");
            return null;
        }
    }
}
