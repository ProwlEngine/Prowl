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

        ApplyAssetConfig(settingsDir);
        ApplyNavigation(settingsDir);
        ApplyAudio(settingsDir);
        ApplyTime(settingsDir);
        ApplyTagsAndLayers(settingsDir);
        ApplyQuality(settingsDir);
        ApplyGraphics(settingsDir);
        ApplyUI(settingsDir);

        ApplyPhysics(settingsDir);

        ApplyXR(settingsDir);
    }

    /// <summary>How long unused assets stay loaded, and how much memory they may use.</summary>
    private static void ApplyAssetConfig(string dir)
    {
        EchoObject? settings = Read(dir, PlayerSettingsFiles.Assets);
        if (settings == null) return;

        try
        {
            if (settings.TryGet("GracePeriodSeconds", out EchoObject? grace))
                AssetDatabase.GracePeriod = TimeSpan.FromSeconds(grace!.FloatValue);
            if (settings.TryGet("MemoryBudgetMB", out EchoObject? budget))
                AssetDatabase.MemoryBudget = (long)budget!.IntValue * 1024 * 1024;
        }
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply asset config: {ex.Message}"); }
    }

    private static void ApplyPhysics(string dir)
    {
        EchoObject? settings = Read(dir, PlayerSettingsFiles.Physics);
        if (settings == null) return;

        try
        {
            float gx = settings.TryGet("GravityX", out EchoObject? gxp) ? gxp!.FloatValue : 0;
            float gy = settings.TryGet("GravityY", out EchoObject? gyp) ? gyp!.FloatValue : -9.81f;
            float gz = settings.TryGet("GravityZ", out EchoObject? gzp) ? gzp!.FloatValue : 0;
            int solverIter = settings.TryGet("SolverIterations", out EchoObject? si) ? si!.IntValue : 12;
            int relaxIter = settings.TryGet("RelaxIterations", out EchoObject? ri) ? ri!.IntValue : 4;
            int subSteps = settings.TryGet("SubSteps", out EchoObject? ss) ? ss!.IntValue : 3;
            bool sleep = !settings.TryGet("AllowSleep", out EchoObject? sl) || sl!.BoolValue;
            bool mt = !settings.TryGet("UseMultithreading", out EchoObject? mtp) || mtp!.BoolValue;
            bool sync = !settings.TryGet("AutoSyncTransforms", out EchoObject? st) || st!.BoolValue;

            // Advanced settings
            bool determ = settings.TryGet("EnhancedDeterminism", out EchoObject? dt) && dt!.BoolValue;
            bool persistThreads = settings.TryGet("ThreadModel", out EchoObject? tmp)
                && tmp!.IntValue == (int)PhysicsThreadModel.Persistent;
            bool auxcp = !settings.TryGet("EnableAuxiliaryContactPoints", out EchoObject? ax) || ax!.BoolValue;
            bool persistManifold = !settings.TryGet("PersistentContactManifold", out EchoObject? pm) || pm!.BoolValue;
            float specRelax = settings.TryGet("SpeculativeRelaxationFactor", out EchoObject? sr) ? sr!.FloatValue : 0.9f;

            PhysicsWorld.Defaults = new PhysicsWorldSettings
            {
                Gravity = new Vector.Float3(gx, gy, gz),
                SolverIterations = solverIter,
                RelaxIterations = relaxIter,
                Substep = subSteps,
                AllowSleep = sleep,
                UseMultithreading = mt,
                AutoSyncTransforms = sync,
                EnhancedDeterminism = determ,
                ThreadModel = persistThreads ? PhysicsThreadModel.Persistent : PhysicsThreadModel.Regular,
                EnableAuxiliaryContactPoints = auxcp,
                PersistentContactManifold = persistManifold,
                SpeculativeRelaxationFactor = specRelax,
            };

            // Settings load before the first scene, but worlds already made get them too.
            foreach (Scene world in Scene.All)
                world.Physics.ApplySettings(PhysicsWorld.Defaults);

            // Collision matrix (uint[] serializes as a compound holding an "array" list)
            if (settings.TryGet("CollisionMatrixRows", out EchoObject? cmProp) && cmProp!.TryGet("array", out EchoObject? rows)
                && rows!.TagType == EchoType.List)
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
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply physics: {ex.Message}"); }
    }

    private static void ApplyAudio(string dir)
    {
        EchoObject? settings = Read(dir, PlayerSettingsFiles.Audio);
        if (settings == null) return;

        try
        {
            float vol = settings.TryGet("GlobalVolume", out EchoObject? v) ? v!.FloatValue : 1f;
            AudioContext.MasterVolume = vol;

            // Reopens the device only if the project asked for a format other than the one the game
            // loop opened it with.
            int rate = settings.TryGet("SampleRate", out EchoObject? r) ? r!.IntValue : AudioContext.SampleRate;
            int channels = settings.TryGet("Channels", out EchoObject? c) ? c!.IntValue : AudioContext.Channels;
            int buffer = settings.TryGet("BufferSize", out EchoObject? b) ? b!.IntValue : AudioContext.PeriodSizeInFrames;

            if (rate > 0 && channels > 0 && buffer > 0)
                AudioContext.Restart((uint)rate, (uint)channels, (uint)buffer);
        }
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply audio: {ex.Message}"); }
    }

    /// <summary>Makes the graphics device for the headset when the project starts XR in the player. Runs before the window opens.</summary>
    public static void ApplyBeforeWindow(string settingsDir)
    {
        EchoObject? settings = Read(settingsDir, PlayerSettingsFiles.XR);
        if (settings != null && settings.TryGet("StartInPlayer", out EchoObject? start) && start!.BoolValue)
            XR.InitializeOnStartup = true;
    }

    /// <summary>Sets the XR render scale and starts XR when the project asks a built player to, which needs the window up.</summary>
    private static void ApplyXR(string dir)
    {
        EchoObject? settings = Read(dir, PlayerSettingsFiles.XR);
        if (settings == null) return;

        try
        {
            if (settings.TryGet("RenderScale", out EchoObject? scale)) XR.RenderScale = scale!.FloatValue;
            bool start = settings.TryGet("StartInPlayer", out EchoObject? sp) && sp!.BoolValue;
            XRTrackingOrigin origin = settings.TryGet("TrackingOrigin", out EchoObject? to) ? (XRTrackingOrigin)to!.LongValue : XRTrackingOrigin.Floor;
            if (start) XR.Start(origin);
        }
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply XR: {ex.Message}"); }
    }

    private static void ApplyTime(string dir)
    {
        EchoObject? settings = Read(dir, PlayerSettingsFiles.Time);
        if (settings == null) return;

        try
        {
            float fixedDt = settings.TryGet("FixedTimestep", out EchoObject? ft) ? ft!.FloatValue : 1f / 60f;
            float timeScale = settings.TryGet("DefaultTimeScale", out EchoObject? ts) ? ts!.FloatValue : 1f;
            int maxIter = settings.TryGet("MaxFixedIterations", out EchoObject? mi) ? mi!.IntValue : 3;

            Time.FixedDeltaTime = fixedDt;
            Time.MaxFixedIterations = maxIter;
            SceneClock.Defaults = new SceneClockSettings { TimeScale = timeScale };
            foreach (Scene world in Scene.All)
                world.Clock.TimeScale = timeScale;
        }
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply time: {ex.Message}"); }
    }

    /// <summary>The quality levels and the one the player starts at.</summary>
    private static void ApplyQuality(string dir)
    {
        EchoObject? settings = Read(dir, PlayerSettingsFiles.Quality);
        if (settings == null) return;

        try
        {
            List<QualityLevel> levels = settings.TryGet("Levels", out EchoObject? levelsProp) ? Serializer.Deserialize<List<QualityLevel>>(levelsProp) ?? [] : [];
            int active = settings.TryGet("Active", out EchoObject? activeProp) ? activeProp!.IntValue : 0;
            QualitySettings.Set(levels, active);
        }
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply quality: {ex.Message}"); }
    }

    private static void ApplyGraphics(string dir)
    {
        EchoObject? settings = Read(dir, PlayerSettingsFiles.Graphics);
        if (settings == null) return;

        try
        {
            TransparencySortMode mode = settings.TryGet("TransparencySortMode", out EchoObject? modeProp) ? Serializer.Deserialize<TransparencySortMode>(modeProp) : TransparencySortMode.Default;
            Float3 axis = settings.TryGet("TransparencySortAxis", out EchoObject? axisProp) ? Serializer.Deserialize<Float3>(axisProp) : new Float3(0, 1, 0);
            Graphics.TransparencySort = new TransparencySort(mode, axis);
            Graphics.OcclusionCulling = !settings.TryGet("OcclusionCulling", out EchoObject? occlusionProp) || occlusionProp!.BoolValue;

            if (settings.TryGet("RenderingPath", out EchoObject? path)) Graphics.RenderingPath = Serializer.Deserialize<RenderPath>(path);
            if (settings.TryGet("EarlyDepth", out EchoObject? early)) Graphics.EarlyDepth = Serializer.Deserialize<EarlyDepth>(early);
            if (settings.TryGet("HDR", out EchoObject? hdr)) Graphics.HDR = hdr!.BoolValue;
            if (settings.TryGet("LightCutoff", out EchoObject? cutoff)) Graphics.LightCutoff = cutoff!.FloatValue;

            if (settings.TryGet("VSync", out EchoObject? vsync)) Application.GameVSync = Serializer.Deserialize<VSyncMode>(vsync);
            if (settings.TryGet("TargetFrameRate", out EchoObject? rate)) Application.GameTargetFrameRate = rate!.IntValue;
            Application.VSync = Application.GameVSync;
            Application.TargetFrameRate = Application.GameTargetFrameRate;

            if (settings.TryGet("ColorPrecision", out EchoObject? color)) Graphics.ColorPrecision = Serializer.Deserialize<ColorPrecision>(color);
            if (settings.TryGet("ShadowPrecision", out EchoObject? shadowDepth)) Graphics.ShadowPrecision = Serializer.Deserialize<DepthPrecision>(shadowDepth);
            if (settings.TryGet("ReflectionPrecision", out EchoObject? reflection)) Graphics.ReflectionPrecision = Serializer.Deserialize<ColorPrecision>(reflection);

            if (settings.TryGet("Shadows", out EchoObject? shadows)) Graphics.Shadows = Serializer.Deserialize<ShadowSettings>(shadows) ?? new();
            if (settings.TryGet("Lod", out EchoObject? lod)) Graphics.Lod = Serializer.Deserialize<LodSettings>(lod) ?? new();
        }
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply graphics: {ex.Message}"); }
    }

    private static void ApplyTagsAndLayers(string dir)
    {
        EchoObject? settings = Read(dir, PlayerSettingsFiles.TagsAndLayers);
        if (settings == null) return;

        try
        {
            if (settings.TryGet("Tags", out EchoObject? tagsProp) && Serializer.Deserialize<List<string>>(tagsProp) is { Count: > 0 } tags)
                TagLayerManager.Tags = tags;

            if (settings.TryGet("Layers", out EchoObject? layersProp) && Serializer.Deserialize<string[]>(layersProp) is { } layers)
                Array.Copy(layers, TagLayerManager.Layers, Math.Min(layers.Length, TagLayerManager.Layers.Length));

            if (settings.TryGet("SortingLayers", out EchoObject? sortingProp) && Serializer.Deserialize<List<SortingLayerInfo>>(sortingProp) is { } sorting)
                TagLayerManager.SetSortingLayers(sorting);
        }
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply tags/layers: {ex.Message}"); }
    }

    /// <summary>The navigation tables and world settings, which a navmesh world reads as its surfaces and agents register.</summary>
    private static void ApplyNavigation(string dir)
    {
        EchoObject? settings = Read(dir, PlayerSettingsFiles.Navigation);
        if (settings == null) return;

        try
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
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply navigation settings: {ex.Message}"); }
    }

    /// <summary>The breakpoints designed screens style against.</summary>
    private static void ApplyUI(string dir)
    {
        EchoObject? settings = Read(dir, PlayerSettingsFiles.UI);
        if (settings == null) return;

        try
        {
            if (settings.TryGet("Breakpoints", out EchoObject? breakpoints)
                && Serializer.Deserialize<List<GUI.Designs.NamedBreakpoint>>(breakpoints) is { } list)
                GUI.Designs.ScreenBreakpoints.All = list;
        }
        catch (Exception ex) { Debug.LogWarning($"[PlayerSettings] Failed to apply UI settings: {ex.Message}"); }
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
