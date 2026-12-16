using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Prowl.Editor.Core;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;

namespace Prowl.Editor;

/// <summary> Provides a pinned GameObject context for menu operations, either set explicitly or following the active selection. </summary>
public static class MenuContext
{
    private static GameObject? s_pinned;
    private static bool s_isPinned;
    private static IReadOnlyList<GameObject> s_targets = [];

    /// <summary> Every GameObject a row menu was opened over, when more than one is selected; empty otherwise. </summary>
    public static IReadOnlyList<GameObject> Targets => s_targets;

    /// <summary> Returns the explicitly pinned GameObject for context menus, or the first selected GameObject when no pin is active. </summary>
    public static GameObject? ActiveGameObject => s_isPinned
        ? (s_pinned.IsValid() ? s_pinned : null)
        : Selection.GetSelected<GameObject>().FirstOrDefault();

    /// <summary> Pins the context to the specified GameObject. When go is null, the pin is set to null and ActiveGameObject will return null. </summary>
    public static void Set(GameObject? go)
    {
        s_pinned = go;
        s_isPinned = true;
        s_targets = [];
    }

    /// <summary> Pins the context to the first of several GameObjects, remembering all of them for per-target items. </summary>
    public static void SetMany(IReadOnlyList<GameObject> gos)
    {
        Set(gos.Count > 0 ? gos[0] : null);
        if (gos.Count > 1) s_targets = gos;
    }

    /// <summary> Drops the pin so the context follows the active selection again. </summary>
    public static void Clear()
    {
        s_pinned = null;
        s_isPinned = false;
        s_targets = [];
        Section = null;
    }

    /// <summary>The section a menu opened on a scene header creates into, or null to follow the selection.</summary>
    public static Runtime.Resources.SceneSection? Section { get; private set; }

    /// <summary>Pins the context to no object and to <paramref name="section"/>, for a scene header's create menu.</summary>
    public static void SetSection(Runtime.Resources.SceneSection? section)
    {
        Set(null);
        Section = section;
    }

    /// <summary>Drops a pinned section, leaving any pinned object.</summary>
    public static void ClearSection() => Section = null;
}

/// <summary> Attribute applied to methods to register them as menu items. Supports validation methods, priority ordering, icons, and separators. </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class MenuItemAttribute : Attribute
{
    /// <summary> The menu path for this item, e.g. "GameObject/Create Empty". </summary>
    public string Path { get; }
    /// <summary> When true, the attributed method is a validation function that returns whether the menu item should be enabled. </summary>
    public bool IsValidate { get; }
    /// <summary> Sort order for this menu item. Lower values appear first. Default is 1000. </summary>
    public int Priority { get; }
    /// <summary> Optional icon name to display alongside the menu item. </summary>
    public string Icon { get; init; } = "";
    /// <summary> When true, inserts a separator before this menu item. </summary>
    public bool Separator { get; init; } = false;
    /// <summary> When true, the item acts on the whole selection itself instead of being run once per multi-selected target. </summary>
    public bool SelectionWide { get; init; } = false;

    /// <summary> Initializes a new menu item attribute with the specified path, validation flag, and priority. </summary>
    public MenuItemAttribute(string path, bool isValidate = false, int priority = 1000)
    {
        Path = path;
        IsValidate = isValidate;
        Priority = priority;
    }

    private sealed record Entry(string Path, Action Action, int Priority, string Icon, Type DeclaringType, bool Separator = false, bool SelectionWide = false);

    private static readonly List<Entry> s_entries = [];
    private static readonly Dictionary<string, Func<bool>> s_validators = [with(StringComparer.Ordinal)];
    private static bool s_dirty;
    private static List<Entry>? s_sorted;

    internal static void Scan(MethodInfo method)
    {
        foreach (MenuItemAttribute attr in method.GetCustomAttributes<MenuItemAttribute>())
        {
            if (attr.IsValidate)
            {
                if (method.ReturnType != typeof(bool) || method.GetParameters().Length != 0) continue;
                try { s_validators[attr.Path] = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), method); }
                catch { }
            }
            else
            {
                if (method.ReturnType != typeof(void) || method.GetParameters().Length != 0) continue;
                try
                {
                    var del = (Action)Delegate.CreateDelegate(typeof(Action), method);
                    s_entries.Add(new Entry(attr.Path, del, attr.Priority, attr.Icon, method.DeclaringType!, attr.Separator, attr.SelectionWide));
                    s_dirty = true;
                }
                catch { }
            }
        }
    }

    /// <summary> Registers a menu entry at the given path with the specified action, priority, and icon. </summary>
    public static void Register(string path, Action action, int priority = 1000, string icon = "")
    {
        s_entries.Add(new Entry(path, action, priority, icon, typeof(MenuItemAttribute)));
        s_dirty = true;
    }

    /// <summary> Removes all registered menu entries whose path starts with the given prefix. </summary>
    public static void UnregisterByPrefix(string prefix)
    {
        if (s_entries.RemoveAll(e => e.Path.StartsWith(prefix, StringComparison.Ordinal)) > 0)
            s_dirty = true;
    }

    internal static void Clear()
    {
        s_entries.Clear();
        s_validators.Clear();
        s_sorted = null;
        s_dirty = false;
    }

    private static List<Entry> GetSorted()
    {
        if (s_dirty || s_sorted == null)
        {
            s_sorted = [.. s_entries.OrderBy(e => e.Priority)];
            s_dirty = false;
        }
        return s_sorted;
    }

    /// <summary> Populates the global MenuRegistry with all registered menu items, building the hierarchy from their paths. </summary>
    public static void PopulateMenuRegistry()
    {
        PopulateRegistryLevel(GetSorted(), "");
    }

    private static void PopulateRegistryLevel(List<Entry> all, string levelPath)
    {
        string prefix = levelPath.Length > 0 ? levelPath + "/" : "";

        var leaves = new List<Entry>();
        var branchOrder = new List<string>();
        var branches = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);

        foreach (Entry e in all)
        {
            if (!e.Path.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string rest = e.Path.Substring(prefix.Length);
            int slash = rest.IndexOf('/');
            if (slash < 0)
                leaves.Add(e);
            else
            {
                string key = rest.Substring(0, slash);
                if (!branches.TryGetValue(key, out List<Entry>? branch)) { branches[key] = branch = []; branchOrder.Add(key); }
                branch.Add(e);
            }
        }

        var items = new List<(int Priority, Entry? Leaf, string? Branch)>();
        foreach (Entry leaf in leaves) items.Add((leaf.Priority, leaf, null));
        foreach (string key in branchOrder) items.Add((branches[key].Min(e => e.Priority), null, key));
        items.Sort((a, b) => a.Priority.CompareTo(b.Priority));

        for (int i = 0; i < items.Count; i++)
        {
            (int _, Entry? leaf, string? branch) = items[i];

            bool wantsSep = leaf?.Separator ?? false;
            if (branch != null)
                wantsSep = branches[branch].OrderBy(e => e.Priority).First().Separator;

            if (i > 0 && wantsSep && levelPath.Length > 0)
                MenuRegistry.RegisterSeparator(levelPath, items[i].Priority);

            if (leaf != null)
            {
                Func<bool>? validator = s_validators.TryGetValue(leaf.Path, out Func<bool>? v) ? v : null;
                Func<bool>? isChecked = null;
                if (typeof(DockPanel).IsAssignableFrom(leaf.DeclaringType))
                {
                    Type t = leaf.DeclaringType;
                    isChecked = () => EditorApplication.Instance?.IsPanelOpen(t) ?? false;
                }
                MenuRegistry.Register(leaf.Path, leaf.Action, isChecked: isChecked, isEnabled: validator, icon: leaf.Icon, priority: leaf.Priority);
            }
            else if (branch != null)
            {
                string branchPath = levelPath.Length > 0 ? levelPath + "/" + branch : branch;
                PopulateRegistryLevel(all, branchPath);
                string? branchIcon = branches[branch].OrderBy(e => e.Priority)
                    .Select(e => e.Icon)
                    .FirstOrDefault(ic => !string.IsNullOrEmpty(ic));
                if (!string.IsNullOrEmpty(branchIcon))
                    MenuRegistry.RegisterBranchIcon(branchPath, branchIcon);
            }
        }
    }

    /// <summary> Builds a context menu by adding items under the specified root path to the given ContextBuilder. </summary>
    /// <param name="wrap">Wraps every item's action, to run code around whatever the item does.</param>
    public static void BuildContextMenu(ContextBuilder builder, string rootPath, Func<Action, Action>? wrap = null)
    {
        string prefix = rootPath.TrimEnd('/') + "/";
        var relevant = GetSorted().Where(e => e.Path.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        BuildLevel(builder, relevant, prefix, wrap);
    }

    private static Action PerTarget(Entry leaf)
    {
        IReadOnlyList<GameObject> targets = MenuContext.Targets;
        if (targets.Count < 2 || leaf.SelectionWide) return leaf.Action;
        return () =>
        {
            try
            {
                foreach (GameObject target in targets)
                {
                    if (target.IsNotValid()) continue;
                    MenuContext.Set(target);
                    leaf.Action();
                }
            }
            finally { MenuContext.SetMany(targets); }
        };
    }

    private static void BuildLevel(ContextBuilder builder, List<Entry> entries, string prefix, Func<Action, Action>? wrap)
    {
        var leaves = new List<Entry>();
        var branchOrder = new List<string>();
        var branches = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);

        foreach (Entry e in entries)
        {
            string rest = e.Path.Substring(prefix.Length);
            int slash = rest.IndexOf('/');
            if (slash < 0)
                leaves.Add(e);
            else
            {
                string key = rest.Substring(0, slash);
                if (!branches.TryGetValue(key, out List<Entry>? branch)) { branches[key] = branch = []; branchOrder.Add(key); }
                branch.Add(e);
            }
        }

        var items = new List<(int Priority, Entry? Leaf, string? Branch)>();
        foreach (Entry leaf in leaves) items.Add((leaf.Priority, leaf, null));
        foreach (string key in branchOrder) items.Add((branches[key].Min(e => e.Priority), null, key));
        items.Sort((a, b) => a.Priority.CompareTo(b.Priority));

        for (int i = 0; i < items.Count; i++)
        {
            (int _, Entry? leaf, string? branch) = items[i];

            bool wantsSep = leaf?.Separator ?? false;
            if (branch != null)
                wantsSep = branches[branch].OrderBy(e => e.Priority).First().Separator;

            if (i > 0 && wantsSep) builder.Separator();

            if (leaf != null)
            {
                Func<bool>? validator = s_validators.TryGetValue(leaf.Path, out Func<bool>? v) ? v : null;
                Action action = PerTarget(leaf);
                builder.Item(leaf.Path.Substring(prefix.Length), wrap != null ? wrap(action) : action, enabled: validator?.Invoke() ?? true, icon: leaf.Icon);
            }
            else if (branch != null)
            {
                List<Entry> list = branches[branch];
                string subPrefix = prefix + branch + "/";
                string icon = list.OrderBy(e => e.Priority).Select(e => e.Icon).FirstOrDefault(ic => !string.IsNullOrEmpty(ic)) ?? "";
                builder.Submenu(branch, sub => BuildLevel(sub, list, subPrefix, wrap), icon);
            }
        }
    }
}
