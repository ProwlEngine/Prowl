// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Editor.GUI.SceneView;

/// <summary>Registration record for one discovered <see cref="SceneTool"/>.</summary>
public sealed class SceneToolEntry
{
    /// <summary> The registered tool instance. </summary>
    public required SceneTool Tool { get; init; }

    /// <summary>Component the tool is scoped to, or null for a tool that is always available.</summary>
    public Type? ComponentType { get; init; }

    /// <summary> Optional group label for organizing this tool in the tool strip. </summary>
    public string? Group { get; init; }

    /// <summary> True if the tool is always available (no component scope). </summary>
    public bool IsGlobal => ComponentType == null;
}

/// <summary>
/// Tracks which <see cref="SceneTool"/>s are live. There is no exclusive "active tool": every
/// available tool ticks every frame and they coexist, because <see cref="HandleContext"/> already
/// decides which handle owns the cursor. A tool that wants to be modal owns that decision itself -
/// it draws a toggle in the tool strip and returns early while switched off, which is both simpler
/// than an activation state machine and more flexible than one.
///
/// <para>Availability is the only gating: a global tool is always available, a component-scoped tool
/// is available while a matching component is selected. <see cref="SceneTool.OnActivated"/> and
/// <see cref="SceneTool.OnDeactivated"/> fire on those transitions.</para>
/// </summary>
public static class SceneToolManager
{
    private static readonly List<SceneToolEntry> s_entries = [];
    private static readonly List<SceneTool> s_live = [];
    private static readonly List<SceneTool> s_scratch = [];

    /// <summary>Every registered tool, in strip order.</summary>
    public static IReadOnlyList<SceneToolEntry> All => s_entries;

    /// <summary>Tools ticking this frame.</summary>
    public static IReadOnlyList<SceneTool> Live => s_live;

    /// <summary>Fires when a tool becomes available or stops being available.</summary>
    public static event Action<SceneTool, bool>? AvailabilityChanged;

    internal static void Clear()
    {
        s_live.Clear();
        s_entries.Clear();
    }

    internal static void Register(SceneToolEntry entry)
    {
        s_entries.Add(entry);
        s_entries.Sort((a, b) => a.Tool.Order.CompareTo(b.Tool.Order));
    }

    /// <summary> Returns the entry for the given tool, or null if the tool is not registered. </summary>
    public static SceneToolEntry? EntryFor(SceneTool tool) => s_entries.FirstOrDefault(e => e.Tool == tool);

    /// <summary>Look up a registered tool instance, for a tool that wants to talk to another.</summary>
    public static T? Get<T>() where T : SceneTool => s_entries.Select(e => e.Tool).OfType<T>().FirstOrDefault();

    /// <summary> Returns true if the tool is currently live (ticking this frame). </summary>
    public static bool IsLive(SceneTool tool) => s_live.Contains(tool);

    /// <summary>
    /// Recompute which tools are available and fire the lifecycle callbacks for anything that
    /// changed. Called once per viewport per frame before the tools tick.
    /// </summary>
    internal static void SyncAvailability(SceneToolContext ctx)
    {
        s_scratch.Clear();
        foreach (SceneToolEntry entry in s_entries)
        {
            if (entry.ComponentType != null && !SelectionHasComponent(entry.ComponentType)) continue;

            ctx.CurrentTool = entry.Tool;
            if (!entry.Tool.IsAvailable(ctx)) continue;

            s_scratch.Add(entry.Tool);
        }

        // Gone: tear down and forget any per-viewport state it accumulated.
        for (int i = s_live.Count - 1; i >= 0; i--)
        {
            SceneTool tool = s_live[i];
            if (s_scratch.Contains(tool)) continue;

            s_live.RemoveAt(i);
            try { tool.OnDeactivated(); }
            catch (Exception ex) { LogToolError(tool, nameof(SceneTool.OnDeactivated), ex); }
            ctx.ClearState(tool);
            AvailabilityChanged?.Invoke(tool, false);
        }

        // New: set up.
        foreach (SceneTool tool in s_scratch)
        {
            if (s_live.Contains(tool)) continue;

            s_live.Add(tool);
            ctx.CurrentTool = tool;
            try { tool.OnActivated(ctx); }
            catch (Exception ex) { LogToolError(tool, nameof(SceneTool.OnActivated), ex); }
            AvailabilityChanged?.Invoke(tool, true);
        }
    }

    /// <summary>Tick every live tool. One misbehaving tool must not take the viewport down.</summary>
    internal static void TickInput(SceneToolContext ctx)
    {
        foreach (SceneTool tool in s_live)
        {
            ctx.CurrentTool = tool;
            try { tool.OnSceneInput(ctx); }
            catch (Exception ex) { LogToolError(tool, nameof(SceneTool.OnSceneInput), ex); }
        }
    }

    /// <summary>What a live tool chooses to select in place of what the scene view clicked, or that object itself.</summary>
    internal static GameObject? PickObject(SceneToolContext ctx, GameObject? picked)
    {
        foreach (SceneTool tool in s_live)
        {
            ctx.CurrentTool = tool;
            try
            {
                if (tool.PickObject(ctx, picked) is { } chosen && chosen.IsValid())
                    return chosen;
            }
            catch (Exception ex) { LogToolError(tool, nameof(SceneTool.PickObject), ex); }
        }
        return picked;
    }

    /// <summary>The first live tool's points for a snapped move of these objects, or null to snap their pivot.</summary>
    internal static IReadOnlyList<Float3>? SnapPoints(IReadOnlyList<GameObject> objects)
    {
        foreach (SceneTool tool in s_live)
            if (tool.SnapPoints(objects) is { } points) return points;
        return null;
    }

    /// <summary>The box around what every tool for an object takes it to fill, or null where none does.</summary>
    internal static AABB? BoundsOf(GameObject go)
    {
        AABB? bounds = null;
        foreach (SceneToolEntry entry in s_entries)
            if ((entry.ComponentType == null || go.GetComponent(entry.ComponentType).IsValid()) && entry.Tool.BoundsOf(go) is { } own)
                bounds = bounds is { } held ? held.Encapsulating(own) : own;
        return bounds;
    }

    /// <summary>True when any live tool wants the object transform gizmo hidden.</summary>
    internal static bool AnySuppressesTransformGizmo()
    {
        foreach (SceneTool tool in s_live)
            if (tool.SuppressTransformGizmo) return true;
        return false;
    }

    internal static bool AnyOverridesToolStrip()
    {
        foreach (SceneTool tool in s_live)
            if (tool.OverridesToolStrip) return true;
        return false;
    }

    private static void LogToolError(SceneTool tool, string stage, Exception ex)
        => Debug.LogException($"[SceneTool] {tool.GetType().Name}.{stage} threw", ex);

    private static bool SelectionHasComponent(Type componentType)
    {
        GameObject? go = Selection.GetSelected<GameObject>().FirstOrDefault();
        return go.IsValid() && go.GetComponent(componentType).IsValid();
    }

    // ================================================================
    //  Per-tool settings
    // ================================================================

    private static readonly Dictionary<string, object> s_settings = [];

    /// <summary>
    /// Persistent per-tool settings, one shared instance per type. Stored in <see cref="EditorSettings"/> rather than project
    /// settings because a tool's brush size or grid step is a per-user preference that should follow
    /// the user across projects, not something committed alongside the scene.
    /// </summary>
    public static T Settings<T>() where T : class, new()
    {
        string key = typeof(T).FullName ?? typeof(T).Name;
        if (s_settings.TryGetValue(key, out object? cached))
        {
            if (cached is T live) return live;
            // A hot reload replaced the type, so carry the old values over by name.
            Store(key, cached);
        }

        T settings = Load<T>(key);
        s_settings[key] = settings;
        return settings;
    }

    /// <summary>Drops the settings objects handed out so far, so the next <see cref="Settings{T}"/> reads them again from <see cref="EditorSettings"/>.</summary>
    public static void ForgetSettings() => s_settings.Clear();

    /// <summary>Writes every settings object handed out by <see cref="Settings{T}"/> into <see cref="EditorSettings"/>, ready for its next save.</summary>
    public static void StoreSettings()
    {
        foreach ((string key, object settings) in s_settings)
            Store(key, settings);
    }

    private static T Load<T>(string key) where T : class, new()
    {
        if (EditorSettings.Instance.SceneToolSettings.TryGetValue(key, out string? json) && !string.IsNullOrEmpty(json))
        {
            try
            {
                T? loaded = System.Text.Json.JsonSerializer.Deserialize<T>(json);
                if (loaded != null) return loaded;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[SceneTool] Failed to read settings for {key}: {ex.Message}");
            }
        }
        return new T();
    }

    private static void Store(string key, object settings)
    {
        try
        {
            EditorSettings.Instance.SceneToolSettings[key] = System.Text.Json.JsonSerializer.Serialize(settings, settings.GetType());
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[SceneTool] Failed to save settings for {key}: {ex.Message}");
        }
    }
}
