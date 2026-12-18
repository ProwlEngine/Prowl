using System;
using System.Collections.Generic;
using System.Linq;

namespace Prowl.Editor.Core;

/// <summary> Represents a single item in a hierarchical menu system, with support for labels, icons, click actions, dynamic state, and nested sub-items. </summary>
public sealed class AppMenuItem
{
    /// <summary> The display text of the menu item. </summary>
    public string Label;
    /// <summary> The icon identifier for the menu item. </summary>
    public string Icon = "";
    /// <summary> The action to invoke when the menu item is clicked. </summary>
    public Action? OnClick;
    /// <summary> Whether the menu item is enabled. Defaults to true. </summary>
    public bool IsEnabled = true;
    /// <summary> A function that returns whether the menu item should show a check mark. </summary>
    public Func<bool>? IsCheckedFunc;
    /// <summary> A function that dynamically determines whether the menu item is enabled. </summary>
    public Func<bool>? IsEnabledFunc;
    /// <summary> A function that dynamically provides the label text for the menu item. </summary>
    public Func<string>? DynamicLabelFunc;
    /// <summary> Whether this item is a visual separator rather than a clickable menu item. </summary>
    public bool IsSeparator;
    /// <summary> The child menu items nested under this item. </summary>
    public readonly List<AppMenuItem> SubItems = [];
    /// <summary> Where the item sorts among its siblings, lower first; <c>null</c> when it just follows the items before it. </summary>
    public int? Priority;
    /// <summary> The id of the shortcut that does the same thing, such as "Edit/Copy", whose keys the menu shows beside the item; empty for none. </summary>
    public string Shortcut = "";

    /// <summary> Initializes a new instance of AppMenuItem with the given label and click action. </summary>
    public AppMenuItem(string label = "", Action? onClick = null)
    {
        Label = label;
        OnClick = onClick;
    }

    /// <summary> Whether this menu item has any sub-items. </summary>
    public bool HasSubItems => SubItems.Count > 0;

    /// <summary> Creates a menu item that renders as a visual separator. </summary>
    public static AppMenuItem Separator() => new() { IsSeparator = true };
}

/// <summary> Provides methods to register, organize, and clear a hierarchical menu system built from AppMenuItem nodes. </summary>
public static class MenuRegistry
{
    private static readonly List<AppMenuItem> s_rootMenus = [];

    /// <summary> The top-level menu items registered in the system. </summary>
    public static IReadOnlyList<AppMenuItem> RootMenus => s_rootMenus;

    /// <summary>
    /// Registers a menu item at the specified slash-delimited path. Creates intermediate nodes as needed. If the path already exists, updates its properties with the provided values.
    /// </summary>
    /// <param name="path">The slash-delimited path of the item, starting with its top-level menu.</param>
    /// <param name="onClick">The action to run when the item is clicked.</param>
    /// <param name="enabled">Whether the item is enabled, when <paramref name="isEnabled"/> is not given.</param>
    /// <param name="isChecked">Returns whether the item shows a check mark.</param>
    /// <param name="isEnabled">Returns whether the item is enabled.</param>
    /// <param name="dynamicLabel">Returns the item's label, in place of the last segment of the path.</param>
    /// <param name="icon">The item's icon.</param>
    /// <param name="priority">
    /// Where a new item goes: before the first sibling with a higher priority, ignoring siblings that have none.
    /// <c>null</c> adds it at the end. New intermediate nodes go in the same place.
    /// </param>
    /// <param name="shortcut">The id of the shortcut that does the same thing, whose keys show beside the item.</param>
    public static void Register(string path, Action onClick, bool enabled = true, Func<bool>? isChecked = null,
        Func<bool>? isEnabled = null, Func<string>? dynamicLabel = null, string icon = "", int? priority = null,
        string shortcut = "")
    {
        string[] segments = path.Split('/');
        List<AppMenuItem> current = s_rootMenus;

        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            bool isLast = i == segments.Length - 1;

            AppMenuItem? existing = current.FirstOrDefault(m => m.Label == seg && !m.IsSeparator);

            if (isLast)
            {
                if (existing != null)
                {
                    existing.OnClick = onClick;
                    existing.IsEnabled = enabled;
                    existing.IsCheckedFunc = isChecked;
                    existing.IsEnabledFunc = isEnabled;
                    existing.DynamicLabelFunc = dynamicLabel;
                    existing.Icon = icon;
                    existing.Shortcut = shortcut;
                }
                else
                {
                    Insert(current, new AppMenuItem(seg, onClick)
                    {
                        IsEnabled = enabled,
                        IsCheckedFunc = isChecked,
                        IsEnabledFunc = isEnabled,
                        DynamicLabelFunc = dynamicLabel,
                        Icon = icon,
                        Priority = priority,
                        Shortcut = shortcut,
                    });
                }
            }
            else
            {
                if (existing == null)
                {
                    existing = new AppMenuItem(seg) { Priority = priority };
                    Insert(current, existing);
                }
                current = existing.SubItems;
            }
        }
    }

    /// <summary> Adds a visual separator to the sub-menu at the specified parent path. Does nothing if the parent path does not exist. </summary>
    /// <param name="parentPath">The slash-delimited path of the menu the separator goes in.</param>
    /// <param name="priority">Where the separator goes, as for <see cref="Register"/>.</param>
    public static void RegisterSeparator(string parentPath, int? priority = null)
    {
        string[] segments = parentPath.Split('/');
        List<AppMenuItem> current = s_rootMenus;

        foreach (string seg in segments)
        {
            AppMenuItem? existing = current.FirstOrDefault(m => m.Label == seg && !m.IsSeparator);
            if (existing == null) return;
            current = existing.SubItems;
        }

        AppMenuItem separator = AppMenuItem.Separator();
        separator.Priority = priority;
        Insert(current, separator);
    }

    /// <summary>Puts an item before the first sibling with a higher priority that has one, or at the end.</summary>
    private static void Insert(List<AppMenuItem> siblings, AppMenuItem item)
    {
        int index = item.Priority is not int priority ? -1 : siblings.FindIndex(m => m.Priority > priority);
        if (index < 0) siblings.Add(item);
        else siblings.Insert(index, item);
    }

    /// <summary> Sets the icon on the menu item at the specified path. Does nothing if the path does not exist or the icon is null or empty. </summary>
    public static void RegisterBranchIcon(string path, string icon)
    {
        if (string.IsNullOrEmpty(icon)) return;
        string[] segments = path.Split('/');
        List<AppMenuItem> current = s_rootMenus;

        for (int i = 0; i < segments.Length - 1; i++)
        {
            AppMenuItem? node = current.FirstOrDefault(m => m.Label == segments[i] && !m.IsSeparator);
            if (node == null) return;
            current = node.SubItems;
        }

        AppMenuItem? target = current.FirstOrDefault(m => m.Label == segments[segments.Length - 1] && !m.IsSeparator);
        if (target != null) target.Icon = icon;
    }

    /// <summary> Removes all registered menu items. </summary>
    public static void Clear() => s_rootMenus.Clear();
}
