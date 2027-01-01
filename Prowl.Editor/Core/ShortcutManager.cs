// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Prowl.Editor.Theming;
using Prowl.Runtime;

namespace Prowl.Editor.Core;

/// <summary>
/// A rebindable key combination: a primary key plus optional modifier flags.
/// Serialized to EditorSettings.json via System.Text.Json.
/// </summary>
public class ShortcutBinding
{
    public KeyCode Key { get; set; }
    public bool Ctrl { get; set; }
    public bool Shift { get; set; }
    public bool Alt { get; set; }

    public ShortcutBinding() { }

    public ShortcutBinding(KeyCode key, bool ctrl = false, bool shift = false, bool alt = false)
    {
        Key = key;
        Ctrl = ctrl;
        Shift = shift;
        Alt = alt;
    }

    public ShortcutBinding Clone() => new(Key, Ctrl, Shift, Alt);

    /// <summary>False for a shortcut with no key, which never fires.</summary>
    public bool IsBound => Key != KeyCode.Unknown;

    public bool Equals(ShortcutBinding other)
        => Key == other.Key && Ctrl == other.Ctrl && Shift == other.Shift && Alt == other.Alt;
}

/// <summary>
/// Describes a registered shortcut: its identity, display info, default binding, and optional user override.
/// </summary>
public class ShortcutDefinition
{
    public string Id { get; }
    public string DisplayName { get; }
    public string Category { get; }
    public ShortcutBinding Default { get; }
    public ShortcutBinding? Override { get; set; }

    /// <summary>The effective binding (override if set, else default).</summary>
    public ShortcutBinding Binding => Override ?? Default;

    /// <summary>Global shortcuts fire anywhere in the editor. Every other category only fires in its own panel.</summary>
    public bool IsGlobal => Category == ShortcutManager.GlobalCategory;

    /// <summary>True when both can fire on the same key press: one of them is global, or both belong to the same panel.</summary>
    public bool SharesScopeWith(ShortcutDefinition other) => IsGlobal || other.IsGlobal || Category == other.Category;

    private (KeyCode Key, bool Ctrl, bool Shift, bool Alt) _keysTextFor;
    private string? _keysText;

    /// <summary>
    /// The binding as a menu shows it beside an item, such as "Ctrl+D", or empty when the shortcut has no key. Kept
    /// between calls and only rebuilt when the binding changes, so menus can ask for it every frame.
    /// </summary>
    public string KeysText
    {
        get
        {
            ShortcutBinding binding = Binding;
            if (!binding.IsBound) return "";
            var keys = (binding.Key, binding.Ctrl, binding.Shift, binding.Alt);
            if (_keysText == null || keys != _keysTextFor)
            {
                _keysText = ShortcutManager.GetDisplayString(binding);
                _keysTextFor = keys;
            }
            return _keysText;
        }
    }

    /// <summary> Initializes a new shortcut definition. Category is derived from the id path (the part before the last '/'), or "General" if there is no slash. </summary>
    public ShortcutDefinition(string id, string displayName, ShortcutBinding defaultBinding)
    {
        Id = id;
        DisplayName = displayName;
        Default = defaultBinding;

        int lastSlash = id.LastIndexOf('/');
        Category = lastSlash > 0 ? id[..lastSlash] : "General";
    }
}

/// <summary>
/// One tab of the keyboard shortcuts window: the shortcuts whose id starts with its category, under a readable name,
/// and keys or gestures that are fixed rather than rebindable. A tool registering shortcuts under a new category gets
/// a group of its own, named from the category unless it registers a better name.
/// </summary>
public sealed class ShortcutGroup(string category)
{
    public string Category { get; } = category;
    public string DisplayName { get; internal set; } = Nicify(category);
    public int Order { get; internal set; } = 100;

    /// <summary>Fixed keys and mouse gestures the group lists beside its shortcuts, such as "Space drag" to pan.</summary>
    public List<(string Keys, string Action)> Gestures { get; } = [];

    // "MeshEdit" reads as "Mesh Edit"
    private static string Nicify(string category)
    {
        var sb = new StringBuilder(category.Length + 4);
        for (int i = 0; i < category.Length; i++)
        {
            char c = category[i];
            if (i > 0 && char.IsUpper(c) && char.IsLower(category[i - 1])) sb.Append(' ');
            sb.Append(c == '/' ? ' ' : c);
        }
        return sb.ToString();
    }
}

/// <summary>
/// Central registry for named, rebindable keyboard shortcuts.
/// Shortcuts are registered at startup and checked each frame via <see cref="IsPressed"/>.
/// User overrides are persisted in <see cref="EditorSettings.ShortcutOverrides"/>.
/// </summary>
public static class ShortcutManager
{
    /// <summary>The category of shortcuts that fire anywhere in the editor.</summary>
    public const string GlobalCategory = "Global";

    private static readonly Dictionary<string, ShortcutDefinition> s_shortcuts = [];
    private static readonly Dictionary<string, ShortcutGroup> s_groups = [];

    /// <summary>Goes up whenever a binding changes, so anything built from the bindings knows to rebuild.</summary>
    public static int Version { get; private set; }
    private static bool s_overridesLoaded;

    /// <summary>
    /// When true, all <see cref="IsPressed"/> calls return false.
    /// Set during shortcut rebinding in the Preferences panel.
    /// </summary>
    public static bool IsRebinding { get; set; }

    // Keys something has acted on this frame, so that shortcuts checked later in the frame can stand down.
    private static readonly HashSet<KeyCode> s_claimedKeys = [];

    // ================================================================
    //  Registration
    // ================================================================

    /// <summary>Drops every shortcut and group. [InitializeOnLoad] methods register them again.</summary>
    internal static void ClearRegistrations()
    {
        s_shortcuts.Clear();
        s_groups.Clear();
        Version++;
    }

    /// <summary>Register a shortcut with a default binding. Call from [InitializeOnLoad].</summary>
    public static void Register(string id, string displayName, KeyCode key,
        bool ctrl = false, bool shift = false, bool alt = false)
    {
        // Most Mac keyboards (laptops especially) have no dedicated forward-delete
        // key; the key labeled "delete" reports as Backspace. Default Delete-bound
        // shortcuts to Backspace on macOS so they work out of the box.
        if (key == KeyCode.Delete && OperatingSystem.IsMacOS())
            key = KeyCode.Backspace;

        var def = new ShortcutDefinition(id, displayName, new ShortcutBinding(key, ctrl, shift, alt));

        // If overrides have been loaded and one exists for this id, apply it
        if (s_overridesLoaded)
        {
            Dictionary<string, ShortcutBinding> overrides = EditorSettings.Instance.ShortcutOverrides;
            if (overrides.TryGetValue(id, out ShortcutBinding? ov))
                def.Override = ov;
        }

        s_shortcuts[id] = def;
        Version++;
    }

    // ================================================================
    //  Querying
    // ================================================================

    /// <summary>
    /// Returns true if the shortcut was triggered this frame, and claims its key for the rest of the frame (see
    /// <see cref="IsClaimed"/>). Checks <see cref="Input.GetKeyDown"/> for the primary key and enforces
    /// exact modifier state. On macOS the "Ctrl" modifier is interpreted as Cmd
    /// (Super) so platform-native shortcuts like Cmd+S work without rebinding.
    /// </summary>
    /// <param name="id">The shortcut's id, such as "Edit/Copy".</param>
    /// <returns><c>true</c> if the shortcut's keys were pressed this frame; otherwise <c>false</c>.</returns>
    public static bool IsPressed(string id)
    {
        if (!IsTriggered(id, out KeyCode key)) return false;
        s_claimedKeys.Add(key);
        return true;
    }

    /// <summary>Whether a shortcut's keys were pressed this frame, without claiming its key.</summary>
    private static bool IsTriggered(string id, out KeyCode key)
    {
        key = KeyCode.Unknown;
        if (IsRebinding || EditorApplication.IsOpeningProject) return false;

        // Don't fire shortcuts when Paper has keyboard focus (e.g. text field is active)
        if (EditorApplication.Instance?.PaperInstance?.WantsCaptureKeyboard == true) return false;

        if (!s_shortcuts.TryGetValue(id, out ShortcutDefinition? def)) return false;

        ShortcutBinding b = def.Binding;
        if (!b.IsBound || !Input.GetKeyDown(b.Key)) return false;
        if (b.Ctrl != IsPlatformCtrlPressed()) return false;
        if (b.Shift != Input.IsShiftPressed) return false;
        if (b.Alt != Input.IsAltPressed) return false;
        key = b.Key;
        return true;
    }

    /// <summary>
    /// Marks a key as acted on this frame, so code that checks <see cref="IsClaimed"/> later in the frame leaves it
    /// alone. <see cref="IsPressed"/> claims the keys of the shortcuts it reports, so a panel or scene tool that acts
    /// on its own shortcut keeps the Edit shortcut on the same key from also running. Call this for a raw key.
    /// </summary>
    /// <param name="key">The key that was acted on.</param>
    public static void ClaimKey(KeyCode key) => s_claimedKeys.Add(key);

    /// <summary>Whether the key of a shortcut was claimed this frame with <see cref="ClaimKey"/>.</summary>
    /// <param name="id">The shortcut's id.</param>
    /// <returns><c>true</c> if something already acted on the shortcut's key this frame; otherwise <c>false</c>.</returns>
    public static bool IsClaimed(string id) => s_shortcuts.TryGetValue(id, out ShortcutDefinition? def) && s_claimedKeys.Contains(def.Binding.Key);

    /// <summary>Forgets the keys claimed last frame. Called at the start of every editor frame.</summary>
    internal static void BeginFrame() => s_claimedKeys.Clear();

    /// <summary>Whether any shortcut other than the given ones was triggered this frame. Only asks, so claims no keys.</summary>
    /// <param name="excluded">The ids of the shortcuts to leave out.</param>
    /// <returns><c>true</c> if another shortcut's keys were pressed this frame; otherwise <c>false</c>.</returns>
    public static bool AnyPressedExcept(params string[] excluded)
    {
        foreach (string id in s_shortcuts.Keys)
            if (System.Array.IndexOf(excluded, id) < 0 && IsTriggered(id, out _)) return true;
        return false;
    }

    /// <summary>
    /// Like <see cref="IsPressed"/>, but also hides the key from gameplay until it's released. Shortcuts run
    /// in the GUI, after gameplay has updated, so without this the game reads the same press next frame.
    /// </summary>
    public static bool TryConsume(string id)
    {
        if (!IsPressed(id)) return false;
        GUI.GameViewInputHandler.SuppressKeyUntilRelease(s_shortcuts[id].Binding.Key);
        return true;
    }

    /// <summary>
    /// The platform's "command" modifier Cmd (Super) on macOS, Ctrl everywhere else.
    /// All shortcut bindings declared with <c>ctrl: true</c> are routed through this.
    /// </summary>
    private static bool IsPlatformCtrlPressed()
    {
        if (OperatingSystem.IsMacOS())
            return Input.GetKey(KeyCode.SuperLeft) || Input.GetKey(KeyCode.SuperRight);
        return Input.IsCtrlPressed;
    }

    /// <summary>The shortcut registered under an id, or null.</summary>
    public static ShortcutDefinition? Find(string id) => s_shortcuts.TryGetValue(id, out ShortcutDefinition? def) ? def : null;

    /// <summary>Get the effective binding for a shortcut.</summary>
    public static ShortcutBinding? GetBinding(string id)
        => s_shortcuts.TryGetValue(id, out ShortcutDefinition? def) ? def.Binding : null;

    /// <summary>The keys of a shortcut as a menu shows them beside an item. Cheap enough to call every frame.</summary>
    /// <param name="id">The shortcut's id, such as "Edit/Copy".</param>
    /// <returns>The keys, such as "Ctrl+C", or empty when there is no such shortcut or it has no key.</returns>
    public static string GetKeysText(string id) => s_shortcuts.TryGetValue(id, out ShortcutDefinition? def) ? def.KeysText : "";

    /// <summary>Formats a tooltip using the shortcut's current binding.</summary>
    public static string GetTooltip(string label, string id)
        => GetBinding(id) is { } binding ? $"{label} ({GetDisplayString(binding)})" : label;

    /// <summary>Get the default binding for a shortcut.</summary>
    public static ShortcutBinding? GetDefault(string id)
        => s_shortcuts.TryGetValue(id, out ShortcutDefinition? def) ? def.Default : null;

    /// <summary>Get all registered shortcut definitions.</summary>
    public static IEnumerable<ShortcutDefinition> GetAllShortcuts()
        => s_shortcuts.Values.OrderBy(s => s.Category).ThenBy(s => s.DisplayName);

    // ================================================================
    //  Groups
    // ================================================================

    /// <summary>Names the group of shortcuts under a category and places it among the others, lower first.</summary>
    public static ShortcutGroup RegisterGroup(string category, string displayName, int order = 100)
    {
        ShortcutGroup group = GroupFor(category);
        group.DisplayName = displayName;
        group.Order = order;
        return group;
    }

    /// <summary>Lists a fixed key or mouse gesture in a group, for help only: it is not rebindable and never fires.</summary>
    public static void RegisterGesture(string category, string keys, string action)
    {
        ShortcutGroup group = GroupFor(category);
        if (!group.Gestures.Contains((keys, action))) group.Gestures.Add((keys, action));
    }

    private static ShortcutGroup GroupFor(string category)
    {
        if (!s_groups.TryGetValue(category, out ShortcutGroup? group))
            s_groups[category] = group = new ShortcutGroup(category);
        return group;
    }

    /// <summary>Every group that has shortcuts or gestures, Global first, then by order and name.</summary>
    public static List<ShortcutGroup> GetGroups()
    {
        foreach (ShortcutDefinition def in s_shortcuts.Values) GroupFor(def.Category);
        return s_groups.Values
            .Where(g => g.Gestures.Count > 0 || s_shortcuts.Values.Any(s => s.Category == g.Category))
            .OrderBy(g => g.Category == GlobalCategory ? 0 : 1).ThenBy(g => g.Order).ThenBy(g => g.DisplayName)
            .ToList();
    }

    /// <summary>The readable name of the group a category belongs to.</summary>
    public static string GroupName(string category) => GroupFor(category).DisplayName;

    /// <summary>The shortcuts of one group, by name.</summary>
    public static IEnumerable<ShortcutDefinition> ShortcutsIn(string category)
        => s_shortcuts.Values.Where(s => s.Category == category).OrderBy(s => s.DisplayName);

    // ================================================================
    //  Override Management
    // ================================================================

    /// <summary>Set a user override for a shortcut and persist to settings.</summary>
    public static void SetOverride(string id, ShortcutBinding binding)
    {
        if (!s_shortcuts.TryGetValue(id, out ShortcutDefinition? def)) return;
        def.Override = binding;
        SaveOverrides();
    }

    /// <summary>Clear the user override for a shortcut (reverts to default) and persist.</summary>
    public static void ClearOverride(string id)
    {
        if (!s_shortcuts.TryGetValue(id, out ShortcutDefinition? def)) return;
        def.Override = null;
        SaveOverrides();
    }

    /// <summary>Clear all user overrides and persist.</summary>
    public static void ClearAllOverrides()
    {
        foreach (ShortcutDefinition def in s_shortcuts.Values)
            def.Override = null;
        EditorSettings.Instance.ShortcutOverrides = [];
        SaveOverrides();
    }

    /// <summary>The shortcuts that would fire on the same key press as <paramref name="shortcut"/> bound to <paramref name="binding"/>.</summary>
    public static List<ShortcutDefinition> FindConflicts(ShortcutDefinition shortcut, ShortcutBinding binding)
    {
        var conflicts = new List<ShortcutDefinition>();
        foreach (ShortcutDefinition other in s_shortcuts.Values)
            if (binding.IsBound && other != shortcut && other.Binding.Equals(binding) && shortcut.SharesScopeWith(other))
                conflicts.Add(other);
        return conflicts;
    }

    // ================================================================
    //  Persistence
    // ================================================================

    /// <summary>Load user overrides from EditorSettings. Called once during initialization.</summary>
    public static void LoadOverrides()
    {
        if (s_overridesLoaded) return;
        s_overridesLoaded = true;
        ReloadOverrides();
    }

    /// <summary>Replaces every override with the ones in EditorSettings, after the settings were swapped out.</summary>
    public static void ReloadOverrides()
    {
        Dictionary<string, ShortcutBinding> overrides = EditorSettings.Instance.ShortcutOverrides;
        foreach ((string id, ShortcutDefinition def) in s_shortcuts)
            def.Override = overrides.TryGetValue(id, out ShortcutBinding? binding) ? binding : null;
        Version++;
    }

    /// <summary>Save current overrides to EditorSettings, keeping those of shortcuts whose package is not loaded.</summary>
    public static void SaveOverrides()
    {
        var overrides = new Dictionary<string, ShortcutBinding>(EditorSettings.Instance.ShortcutOverrides);
        foreach ((string? id, ShortcutDefinition? def) in s_shortcuts)
        {
            if (def.Override != null)
                overrides[id] = def.Override;
            else
                overrides.Remove(id);
        }
        EditorSettings.Instance.ShortcutOverrides = overrides;
        EditorSettings.Instance.Save();
        Version++;
    }

    // ================================================================
    //  Display
    // ================================================================

    /// <summary>
    /// Returns a human-readable string for a binding, e.g. "Ctrl+Shift+S" or "Delete".
    /// </summary>
    public static string GetDisplayString(ShortcutBinding? binding)
    {
        if (binding == null || !binding.IsBound) return Rosetta.Loc.Get("pref.not_bound");

        bool isMac = OperatingSystem.IsMacOS();
        var sb = new StringBuilder();
        if (binding.Ctrl) sb.Append(isMac ? "Cmd+" : "Ctrl+");
        if (binding.Shift) sb.Append("Shift+");
        if (binding.Alt) sb.Append(isMac ? "Option+" : "Alt+");
        sb.Append(FormatKeyName(binding.Key));
        return sb.ToString();
    }

    private static string FormatKeyName(KeyCode key) => key switch
    {
        KeyCode.Space => "Space",
        KeyCode.Enter => "Enter",
        KeyCode.Escape => "Escape",
        KeyCode.Tab => "Tab",
        KeyCode.Backspace => "Backspace",
        KeyCode.Delete => "Delete",
        KeyCode.Insert => "Insert",
        KeyCode.Home => "Home",
        KeyCode.End => "End",
        KeyCode.PageUp => "PageUp",
        KeyCode.PageDown => "PageDown",
        KeyCode.Up => "Up",
        KeyCode.Down => "Down",
        KeyCode.Left => "Left",
        KeyCode.Right => "Right",
        KeyCode.F1 => "F1", KeyCode.F2 => "F2", KeyCode.F3 => "F3",
        KeyCode.F4 => "F4", KeyCode.F5 => "F5", KeyCode.F6 => "F6",
        KeyCode.F7 => "F7", KeyCode.F8 => "F8", KeyCode.F9 => "F9",
        KeyCode.F10 => "F10", KeyCode.F11 => "F11", KeyCode.F12 => "F12",
        _ => key.ToString()
    };
}

// ================================================================
//  Built-in shortcut registrations
// ================================================================

internal static class BuiltInShortcuts
{
    [InitializeOnLoad]
    public static void Register()
    {
        // Load persisted overrides first (idempotent)
        ShortcutManager.LoadOverrides();

        // Global
        ShortcutManager.Register("Global/Save", "Save All", KeyCode.S, ctrl: true);
        ShortcutManager.Register("Global/SaveAs", "Save Scene As", KeyCode.S, ctrl: true, shift: true);
        ShortcutManager.Register("Global/NewScene", "New Scene", KeyCode.N, ctrl: true);
        ShortcutManager.Register("Global/Undo", "Undo", KeyCode.Z, ctrl: true);
        ShortcutManager.Register("Global/Redo", "Redo", KeyCode.Y, ctrl: true);
        ShortcutManager.Register("Global/TogglePlay", "Play / Stop", KeyCode.F5);
        ShortcutManager.Register("Global/TogglePause", "Pause / Resume", KeyCode.F7);
        ShortcutManager.Register("Global/ToggleMaximize", "Maximize / Restore Panel", KeyCode.F3);

        ShortcutManager.RegisterGroup(ShortcutManager.GlobalCategory, "Global", 0);

        // Edit: sent to the focused panel, like the Edit menu's commands
        ShortcutManager.RegisterGroup("Edit", "Edit", 1);
        ShortcutManager.Register("Edit/Cut", "Cut", KeyCode.X, ctrl: true);
        ShortcutManager.Register("Edit/Copy", "Copy", KeyCode.C, ctrl: true);
        ShortcutManager.Register("Edit/Paste", "Paste", KeyCode.V, ctrl: true);
        ShortcutManager.Register("Edit/Duplicate", "Duplicate", KeyCode.D, ctrl: true);
        ShortcutManager.Register("Edit/Rename", "Rename", KeyCode.F2);
        ShortcutManager.Register("Edit/Delete", "Delete", KeyCode.Delete);
        ShortcutManager.Register("Edit/FrameSelected", "Frame Selected", KeyCode.F);
        ShortcutManager.Register("Edit/SelectAll", "Select All", KeyCode.A, ctrl: true);
        ShortcutManager.RegisterGroup("Scene", "Scene View", 10);
        ShortcutManager.RegisterGroup("Hierarchy", "Hierarchy", 12);
        ShortcutManager.RegisterGroup("Project", "Project", 13);

        // Scene View
        ShortcutManager.Register("Scene/ToolTranslate", "Translate Tool", KeyCode.W);
        ShortcutManager.Register("Scene/ToolRotate", "Rotate Tool", KeyCode.E);
        ShortcutManager.Register("Scene/ToolScale", "Scale Tool", KeyCode.R);
        ShortcutManager.Register("Scene/ToolUniversal", "Universal Tool", KeyCode.Y);
        ShortcutManager.Register("Scene/ToolRect", "Rect Tool", KeyCode.T);
        ShortcutManager.Register("Scene/FrameSelected", "Frame Selected", KeyCode.KeypadDecimal);
        ShortcutManager.Register("Scene/ViewFront", "Front View", KeyCode.Keypad1);
        ShortcutManager.Register("Scene/ViewBack", "Back View", KeyCode.Keypad1, ctrl: true);
        ShortcutManager.Register("Scene/ViewRight", "Right View", KeyCode.Keypad3);
        ShortcutManager.Register("Scene/ViewLeft", "Left View", KeyCode.Keypad3, ctrl: true);
        ShortcutManager.Register("Scene/ViewTop", "Top View", KeyCode.Keypad7);
        ShortcutManager.Register("Scene/ViewBottom", "Bottom View", KeyCode.Keypad7, ctrl: true);
        ShortcutManager.Register("Scene/TogglePerspective", "Toggle Perspective", KeyCode.Keypad5);

        // Hierarchy
        ShortcutManager.Register("Hierarchy/CreateEmptyChild", "Create Empty Child", KeyCode.N, shift: true, alt: true);
        ShortcutManager.Register("Hierarchy/CreateEmptyParent", "Create Empty Parent", KeyCode.G, ctrl: true, shift: true);

        // Project
        ShortcutManager.Register("Project/CancelCut", "Cancel Cut", KeyCode.Escape);

        // Package Manager
        ShortcutManager.Register("PackageManager/Find", "Find Package", KeyCode.F, ctrl: true);
        ShortcutManager.Register("PackageManager/Remove", "Remove Package", KeyCode.Delete);
        ShortcutManager.Register("PackageManager/CheckForUpdates", "Check for Updates", KeyCode.R, ctrl: true);
    }
}
