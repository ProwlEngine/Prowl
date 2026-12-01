using System;
using System.Collections.Generic;
using System.IO;

using Prowl.Echo;
using Prowl.Graphite.Rendering;
using Prowl.Runtime.Audio;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// Loads and applies project settings from Echo YAML files in the built player.
/// Reads from Content/Settings/ folder and applies physics, audio, time, and tags/layers.
/// </summary>
public static class PlayerSettingsLoader
{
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
        Apply(settingsDir, PlayerSettingsFiles.Navigation, "navigation settings", ApplyNavigation);
        Apply(settingsDir, PlayerSettingsFiles.Audio, "audio", ApplyAudio);
        Apply(settingsDir, PlayerSettingsFiles.Time, "time", ApplyTime);
        Apply(settingsDir, PlayerSettingsFiles.TagsAndLayers, "tags/layers", ApplyTagsAndLayers);
        Apply(settingsDir, PlayerSettingsFiles.Quality, "quality", ApplyQuality);
        Apply(settingsDir, PlayerSettingsFiles.Graphics, "graphics", ApplyGraphics);
        Apply(settingsDir, PlayerSettingsFiles.UI, "UI settings", ApplyUI);

        Apply(settingsDir, PlayerSettingsFiles.Physics, "physics", ApplyPhysics);

        Apply(settingsDir, PlayerSettingsFiles.XR, "XR", ApplyXR);
    }

    /// <summary>Makes the graphics device for the headset when the project starts XR in the player. Runs before the window opens.</summary>
    public static void ApplyBeforeWindow(string settingsDir)
    {
        if (Read(settingsDir, PlayerSettingsFiles.XR) is { } settings && settings.Bool("StartInPlayer", false))
            XR.InitializeOnStartup = true;
    }

    private static void Apply(string dir, string name, string what, Action<EchoObject> apply)
    {
        if (Read(dir, name) is not { } settings) return;
        try { apply(settings); }
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply {what}: {ex.Message}"); }
    }

    private static float Float(this EchoObject settings, string key, float fallback) => settings.TryGet(key, out EchoObject? value) ? value.FloatValue : fallback;
    private static int Int(this EchoObject settings, string key, int fallback) => settings.TryGet(key, out EchoObject? value) ? value.IntValue : fallback;
    private static bool Bool(this EchoObject settings, string key, bool fallback) => settings.TryGet(key, out EchoObject? value) ? value.BoolValue : fallback;

    /// <summary>How long unused assets stay loaded, and how much memory they may use.</summary>
    private static void ApplyAssetConfig(EchoObject settings)
    {
        if (settings.TryGet("GracePeriodSeconds", out EchoObject? grace))
            AssetDatabase.GracePeriod = TimeSpan.FromSeconds(grace.FloatValue);
        if (settings.TryGet("MemoryBudgetMB", out EchoObject? budget))
            AssetDatabase.MemoryBudget = (long)budget.IntValue * 1024 * 1024;
    }

    private static void ApplyPhysics(EchoObject settings)
    {
        PhysicsWorld.Defaults = new PhysicsWorldSettings
        {
            Gravity = new Vector.Float3(settings.Float("GravityX", 0), settings.Float("GravityY", -9.81f), settings.Float("GravityZ", 0)),
            SolverIterations = settings.Int("SolverIterations", 12),
            RelaxIterations = settings.Int("RelaxIterations", 4),
            Substep = settings.Int("SubSteps", 3),
            AllowSleep = settings.Bool("AllowSleep", true),
            UseMultithreading = settings.Bool("UseMultithreading", true),
            AutoSyncTransforms = settings.Bool("AutoSyncTransforms", true),
            EnhancedDeterminism = settings.Bool("EnhancedDeterminism", false),
            ThreadModel = settings.TryGet("ThreadModel", out EchoObject? model) && model.IntValue == (int)PhysicsThreadModel.Persistent
                ? PhysicsThreadModel.Persistent : PhysicsThreadModel.Regular,
            EnableAuxiliaryContactPoints = settings.Bool("EnableAuxiliaryContactPoints", true),
            PersistentContactManifold = settings.Bool("PersistentContactManifold", true),
            SpeculativeRelaxationFactor = settings.Float("SpeculativeRelaxationFactor", 0.9f),
        };

        // Settings load before the first scene, but worlds already made get them too.
        foreach (Scene world in Scene.All)
            world.Physics.ApplySettings(PhysicsWorld.Defaults);

        // Collision matrix (uint[] serializes as a compound holding an "array" list)
        if (settings.TryGet("CollisionMatrixRows", out EchoObject? cmProp) && cmProp.TryGet("array", out EchoObject? rows)
            && rows.TagType == EchoType.List)
        {
            uint[] packed = new uint[CollisionMatrix.LayerCount];
            int i = 0;
            foreach (EchoObject row in rows.List)
            {
                if (i >= packed.Length) break;
                packed[i++] = row.UIntValue;
            }

            CollisionMatrix.SetRows(packed);
        }
    }

    private static void ApplyAudio(EchoObject settings)
    {
        AudioContext.MasterVolume = settings.Float("GlobalVolume", 1f);

        // Reopens the device only if the project asked for a format other than the one the game
        // loop opened it with.
        int rate = settings.Int("SampleRate", AudioContext.SampleRate);
        int channels = settings.Int("Channels", AudioContext.Channels);
        int buffer = settings.Int("BufferSize", AudioContext.PeriodSizeInFrames);

        if (rate > 0 && channels > 0 && buffer > 0)
            AudioContext.Restart((uint)rate, (uint)channels, (uint)buffer);
    }

    /// <summary>Sets the XR render scale and starts XR when the project asks a built player to, which needs the window up.</summary>
    private static void ApplyXR(EchoObject settings)
    {
        if (settings.TryGet("RenderScale", out EchoObject? scale)) XR.RenderScale = scale.FloatValue;
        bool start = settings.Bool("StartInPlayer", false);
        XRTrackingOrigin origin = settings.TryGet("TrackingOrigin", out EchoObject? to) ? (XRTrackingOrigin)to.LongValue : XRTrackingOrigin.Floor;
        if (start) XR.Start(origin);
    }

    private static void ApplyTime(EchoObject settings)
    {
        float fixedDt = settings.Float("FixedTimestep", 1f / 60f);
        float timeScale = settings.Float("DefaultTimeScale", 1f);
        int maxIter = settings.Int("MaxFixedIterations", 3);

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
        QualitySettings.Set(levels, settings.Int("Active", 0));
    }

    private static void ApplyGraphics(EchoObject settings)
    {
        TransparencySortMode mode = settings.TryGet("TransparencySortMode", out EchoObject? modeProp) ? Serializer.Deserialize<TransparencySortMode>(modeProp) : TransparencySortMode.Default;
        Float3 axis = settings.TryGet("TransparencySortAxis", out EchoObject? axisProp) ? Serializer.Deserialize<Float3>(axisProp) : new Float3(0, 1, 0);
        Graphics.TransparencySort = new TransparencySort(mode, axis);
        Graphics.OcclusionCulling = settings.Bool("OcclusionCulling", true);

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

    /// <summary>The navigation tables and world settings, which a navmesh world reads as its surfaces and agents register.</summary>
    private static void ApplyNavigation(EchoObject settings)
    {
        List<string>? names = settings.TryGet("AreaNames", out EchoObject? namesProp) ? Serializer.Deserialize<List<string>>(namesProp) : null;
        List<float>? costs = settings.TryGet("AreaCosts", out EchoObject? costsProp) ? Serializer.Deserialize<List<float>>(costsProp) : null;
        if (names?.Count > 0 || costs?.Count > 0)
            NavMeshAreas.ApplyTable(names ?? [], costs ?? []);

        if (settings.TryGet("AgentTypes", out EchoObject? typesProp)
            && Serializer.Deserialize<List<NavMeshAgentType>>(typesProp) is { Count: > 0 } types)
            NavMeshAgentTypes.ApplyTable(types);

        if (settings.TryGet("World", out EchoObject? worldProp)
            && Serializer.Deserialize<NavMeshWorldSettings>(worldProp) is { } world)
            NavMeshWorld.ApplyProjectSettings(world);
    }

    /// <summary>The breakpoints designed screens style against.</summary>
    private static void ApplyUI(EchoObject settings)
    {
        if (settings.TryGet("Breakpoints", out EchoObject? breakpoints)
            && Serializer.Deserialize<List<GUI.Designs.NamedBreakpoint>>(breakpoints) is { } list)
            GUI.Designs.ScreenBreakpoints.All = list;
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
