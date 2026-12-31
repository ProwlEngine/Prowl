// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;

using Prowl.Echo;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;

namespace Prowl.OrigamiUI;

// ════════════════════════════════════════════════════════════════
//  Field Drawer - renders a specific type in the property grid
// ════════════════════════════════════════════════════════════════

/// <summary>
/// Base class for type-specific field renderers. Register via
/// <see cref="FieldDrawerRegistry.Register{T}(FieldDrawer)"/>.
/// The PropertyGrid handles the label; the drawer renders the control.
/// </summary>
public abstract class FieldDrawer
{
    public abstract void Draw(Paper paper, string id, object? value, Type fieldType,
        Action<object?> onChange, int depth);
}

/// <summary>Registry mapping types to their FieldDrawer instances.</summary>
public sealed class FieldDrawerRegistry
{
    private readonly Dictionary<Type, FieldDrawer> _drawers = [];

    public void Register<T>(FieldDrawer drawer) => _drawers[typeof(T)] = drawer;
    public void Register(Type type, FieldDrawer drawer) => _drawers[type] = drawer;

    public FieldDrawer? GetDrawer(Type type)
    {
        if (_drawers.TryGetValue(type, out FieldDrawer? drawer)) return drawer;
        Type? current = type.BaseType;
        while (current != null && current != typeof(object))
        {
            if (_drawers.TryGetValue(current, out drawer)) return drawer;
            current = current.BaseType;
        }
        foreach (Type iface in type.GetInterfaces())
            if (_drawers.TryGetValue(iface, out drawer)) return drawer;
        return null;
    }

    public void Clear() => _drawers.Clear();
}

// ════════════════════════════════════════════════════════════════
//  Attribute Handler - modifies rendering based on field attributes
// ════════════════════════════════════════════════════════════════

/// <summary>
/// Base class for attribute-driven rendering modifications.
/// </summary>
public abstract class AttributeHandler
{
    /// <summary>Called before the field is drawn. Return false to skip the field entirely.</summary>
    public virtual bool OnBeforeDraw(Paper paper, string id, Attribute attr,
        FieldInfo field, object target, int depth) => true;

    /// <summary>Called instead of the default drawer. Return true if handled.</summary>
    public virtual bool OnDraw(Paper paper, string id, string label, Attribute attr,
        FieldInfo field, object target, Action<object?> onChange, int depth) => false;

    /// <summary>Called after the field is drawn. Pairs with every <see cref="OnBeforeDraw"/> that returned
    /// true, even when a later handler skips the field, so a scope opened there can always be closed.</summary>
    public virtual void OnAfterDraw(Paper paper, string id, Attribute attr,
        FieldInfo field, object target, int depth)
    { }
}

/// <summary>Registry mapping attribute types to their handlers.</summary>
public sealed class AttributeHandlerRegistry
{
    private readonly Dictionary<Type, AttributeHandler> _handlers = [];

    public void Register<TAttr>(AttributeHandler handler) where TAttr : Attribute
        => _handlers[typeof(TAttr)] = handler;

    public AttributeHandler? GetHandler(Type attrType)
        => _handlers.GetValueOrDefault(attrType);

    public void Clear() => _handlers.Clear();
}

// ════════════════════════════════════════════════════════════════
//  Custom Object Editor - whole-object editor override
// ════════════════════════════════════════════════════════════════

/// <summary>
/// Base class for custom whole-object editors. When a nested object's type has
/// a registered CustomObjectEditor, it replaces the default field-by-field rendering.
/// </summary>
public abstract class CustomObjectEditor
{
    /// <summary>Draws the object. Call <paramref name="onChange"/> after changing it, so the change reaches the root target.</summary>
    public abstract void OnGUI(Paper paper, string id, object target, Action<object?> onChange);
}

/// <summary>Registry mapping types to their CustomObjectEditor.</summary>
public sealed class CustomObjectEditorRegistry
{
    private readonly Dictionary<Type, CustomObjectEditor> _editors = [];

    // Caches the resolved editor (or null) per queried type so the base-chain + interface walk
    // (which allocates via GetInterfaces) doesn't run every frame. Weakly keyed so hot-reloaded
    // script types evict with their AssemblyLoadContext; reset when registrations change.
    private sealed class Resolved { public CustomObjectEditor? Editor; }
    private System.Runtime.CompilerServices.ConditionalWeakTable<Type, Resolved> _resolveCache = [];

    public void Register<T>(CustomObjectEditor editor) { _editors[typeof(T)] = editor; _resolveCache = []; }
    public void Register(Type type, CustomObjectEditor editor) { _editors[type] = editor; _resolveCache = []; }

    public CustomObjectEditor? GetEditor(Type type)
    {
        // TryGetValue first so cache hits allocate nothing (a factory lambda would capture `this`).
        if (_resolveCache.TryGetValue(type, out Resolved? cached)) return cached.Editor;
        var resolved = new Resolved { Editor = ResolveEditor(type) };
        _resolveCache.Add(type, resolved);
        return resolved.Editor;
    }

    private CustomObjectEditor? ResolveEditor(Type type)
    {
        if (_editors.TryGetValue(type, out CustomObjectEditor? editor)) return editor;
        Type? current = type.BaseType;
        while (current != null && current != typeof(object))
        {
            if (_editors.TryGetValue(current, out editor)) return editor;
            current = current.BaseType;
        }
        foreach (Type iface in type.GetInterfaces())
            if (_editors.TryGetValue(iface, out editor)) return editor;
        return null;
    }

    public void Clear() { _editors.Clear(); _resolveCache = []; }
}

// ════════════════════════════════════════════════════════════════
//  PropertyGrid Config - holds all registries and callbacks
// ════════════════════════════════════════════════════════════════

/// <summary>
/// Configuration for a PropertyGrid instance. Create one per context (e.g., one for
/// the editor, one for game UI) and pass it to the builder. Each config has its own
/// registries, callbacks, and settings so they don't interfere.
/// </summary>
public sealed class PropertyGridConfig
{
    /// <summary>Type-specific field drawers (bool, float, Color, etc.).</summary>
    public FieldDrawerRegistry Drawers { get; } = new();

    /// <summary>Attribute-driven rendering modifiers ([Range], [Header], etc.).</summary>
    public AttributeHandlerRegistry Handlers { get; } = new();

    /// <summary>Custom whole-object editors.</summary>
    public CustomObjectEditorRegistry CustomEditors { get; } = new();

    /// <summary>Max recursion depth. Default 10.</summary>
    public int MaxDepth = 10;

    /// <summary>When true, nested objects, lists and their entries start expanded. Default false
    /// (everything collapsed until the user opens it).</summary>
    public bool ExpandByDefault = false;

    /// <summary>Called at depth 0 before any field is drawn (e.g., for undo snapshots).</summary>
    public Action<object>? OnBeginRoot;

    /// <summary>Called after any field value changes (e.g., for OnValidate).</summary>
    public Action<object>? OnFieldChanged;

    /// <summary>
    /// Called before drawing each field. Hosts can set up state needed by custom drawers
    /// (e.g., passing the declared field type for EngineObject drawers).
    /// </summary>
    public Action<Type, object?>? OnBeforeDrawField;

    /// <summary>
    /// Draws a type picker for polymorphic fields (abstract/interface).
    /// Parameters: (paper, id, baseType, currentValue, onChange).
    /// </summary>
    public Action<Paper, string, Type, object?, Action<object?>>? DrawTypePicker;

    /// <summary>
    /// Fallback for drawing a field when no FieldDrawer is registered.
    /// The host can route to its own editor registry (e.g., PropertyEditorRegistry).
    /// Parameters: (paper, id, label, fieldType, value, onChange, depth).
    /// Return true if handled.
    /// </summary>
    public Func<Paper, string, string, Type, object?, Action<object?>, int, bool>? FallbackFieldDrawer;

    /// <summary>
    /// True when the host has a single-control editor for this type (e.g. AssetRef, EngineObject,
    /// Color). Such types render as a simple one-line collection row instead of the nested (foldout
    /// per element) list, even though they have serializable fields.
    /// </summary>
    public Func<Type, bool>? IsSimpleFieldType;
}

// ════════════════════════════════════════════════════════════════
//  PropertyGrid Builder - fluent API following Origami conventions
// ════════════════════════════════════════════════════════════════

/// <summary>
/// Fluent builder for a property grid. Construct via
/// <see cref="Origami.PropertyGrid(Paper, string, object, PropertyGridConfig)"/>
/// and call <see cref="Show"/> to render.
/// </summary>
public sealed class PropertyGridBuilder
{
    private readonly Paper _paper;
    private readonly string _id;
    private readonly IReadOnlyList<object> _targets;
    private readonly PropertyGridConfig _config;

    private Action<object>? _onChange;
    private HashSet<string>? _overrides;
    private Action<string>? _onMarkerClicked;
    private string? _markerTooltip;
    private Func<FieldInfo, bool>? _filter;
    private int _depth;

    internal PropertyGridBuilder(Paper paper, string id, object target, PropertyGridConfig config)
    {
        _paper = paper;
        _id = id;
        _targets = new[] { target };
        _config = config;
    }

    internal PropertyGridBuilder(Paper paper, string id, IReadOnlyList<object> targets, PropertyGridConfig config)
    {
        _paper = paper;
        _id = id;
        _targets = targets;
        _config = config;
    }

    /// <summary>Callback when any field value changes.</summary>
    public PropertyGridBuilder OnChanged(Action<object> onChange) { _onChange = onChange; return this; }

    /// <summary>Set of field names to highlight as overridden (prefab system).</summary>
    public PropertyGridBuilder Overrides(HashSet<string>? overrides) { _overrides = overrides; return this; }

    /// <summary>Makes the override marker clickable, called with the field's name.</summary>
    public PropertyGridBuilder OnOverrideClicked(Action<string> onClicked, string? tooltip = null)
    {
        _onMarkerClicked = onClicked;
        _markerTooltip = tooltip;
        return this;
    }

    /// <summary>Draws only the top level fields this returns true for.</summary>
    public PropertyGridBuilder FieldFilter(Func<FieldInfo, bool>? filter) { _filter = filter; return this; }

    /// <summary>Starting nesting depth (default 0).</summary>
    public PropertyGridBuilder Depth(int depth) { _depth = depth; return this; }

    /// <summary>Start nested objects, lists and their entries expanded (default is collapsed).</summary>
    public PropertyGridBuilder ExpandByDefault(bool expand = true) { _config.ExpandByDefault = expand; return this; }

    /// <summary>Render the property grid.</summary>
    public void Show()
    {
        PropertyGridRenderer.DrawTargets(_paper, _id, _targets, _config, _onChange, _overrides, _depth,
            _filter, _onMarkerClicked, _markerTooltip);
    }
}

// ════════════════════════════════════════════════════════════════
//  PropertyGrid Renderer - internal drawing logic
// ════════════════════════════════════════════════════════════════

/// <summary>Rendering logic for the PropertyGrid builder.</summary>
public static class PropertyGridRenderer
{
    [ThreadStatic] private static object? s_rootTarget;
    [ThreadStatic] private static PropertyGridConfig? s_activeConfig;

    /// <summary>
    /// True while the field currently being drawn has differing values across a multi-object selection.
    /// FieldDrawers may read this to render a "mixed" placeholder; the grid also marks it visually.
    /// </summary>
    [ThreadStatic] internal static bool s_isMixedField;

    // The overridden field about to be drawn, consumed by DrawField so the marker also shows on fields an attribute handler draws.
    [ThreadStatic] private static string? s_pendingOverride;
    [ThreadStatic] private static Action<string>? s_onMarkerClicked;
    [ThreadStatic] private static string? s_markerTooltip;

    /// <summary>Single-target entry point.</summary>
    public static void Draw(Paper paper, string id, object target, PropertyGridConfig config,
        Action<object>? onChange, HashSet<string>? overrides, int depth)
    {
        if (target == null) return;
        DrawTargets(paper, id, new[] { target }, config, onChange, overrides, depth);
    }

    /// <summary>
    /// Multi-target entry point. Draws the fields common to every target; a field whose value differs
    /// across targets is flagged as mixed, and every edit is applied to all targets. Fields that don't
    /// exist (by name and type) on every target are omitted.
    /// </summary>
    public static void DrawTargets(Paper paper, string id, IReadOnlyList<object> targets, PropertyGridConfig config,
        Action<object>? onChange, HashSet<string>? overrides, int depth,
        Func<FieldInfo, bool>? filter = null, Action<string>? onMarkerClicked = null, string? markerTooltip = null)
    {
        if (targets == null || targets.Count == 0) return;
        if (depth > config.MaxDepth) return;

        object representative = targets[0];
        if (representative == null) return;

        OrigamiMetrics m = Origami.Current.Metrics;
        bool isRoot = depth == 0;
        bool multi = targets.Count > 1;

        Action<string>? outerMarkerClicked = s_onMarkerClicked;
        string? outerMarkerTooltip = s_markerTooltip;
        s_onMarkerClicked = onMarkerClicked;
        s_markerTooltip = markerTooltip;

        if (isRoot)
        {
            s_rootTarget = representative;
            s_activeConfig = config;
            for (int t = 0; t < targets.Count; t++)
                if (targets[t] != null) config.OnBeginRoot?.Invoke(targets[t]);
        }

        using (paper.Column($"{id}_root").Gap(m.SpacingLarge).Height(UnitValue.Auto).Enter())
        {
            Type type = representative.GetType();
            FieldInfo[] fields = multi ? CommonSerializableFields(targets) : GetSerializableFields(type);

            ButtonMethod[] buttonMethods = GetButtonMethods(type);

            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo field = fields[i];
                if (filter != null && !filter(field)) continue;
                string fieldId = $"{id}_{field.Name}";

                FieldMeta meta = GetFieldMeta(field);
                Attribute[] attrs = meta.Attributes;
                bool handled = false;

                // Pre-draw attribute handlers (operate on the representative)
                int begun = 0;
                for (; begun < attrs.Length; begun++)
                {
                    AttributeHandler? handler = config.Handlers.GetHandler(attrs[begun].GetType());
                    if (handler != null && !handler.OnBeforeDraw(paper, fieldId, attrs[begun], field, representative, depth))
                        break;
                }

                s_pendingOverride = overrides != null && overrides.Contains(field.Name) ? field.Name : null;
                if (begun == attrs.Length) // no handler hid the field
                {
                    bool isMixed = multi && IsFieldMixed(targets, field);
                    Action<object?> applyAll = v => SetFieldOnAllAndNotify(config, field, targets, v, onChange);

                    // Attribute-driven draw replacement
                    foreach (Attribute attr in attrs)
                    {
                        AttributeHandler? handler = config.Handlers.GetHandler(attr.GetType());
                        if (handler != null)
                        {
                            string label = meta.Label;
                            s_isMixedField = isMixed;
                            bool h = handler.OnDraw(paper, fieldId, label, attr, field, representative, applyAll, depth);
                            s_isMixedField = false;
                            if (h) { handled = true; break; }
                        }
                    }

                    if (!handled)
                    {
                        object? value = field.GetValue(representative);
                        Type fieldType = field.FieldType;
                        string label = meta.Label;
                        DrawField(paper, fieldId, label, fieldType, value, config, applyAll, depth, isMixed: isMixed);
                    }
                }
                s_pendingOverride = null;

                // Post-draw attribute handlers: exactly the ones that began, so a hidden field still closes their scopes
                for (int a = 0; a < begun; a++)
                    config.Handlers.GetHandler(attrs[a].GetType())?.OnAfterDraw(paper, fieldId, attrs[a], field, representative, depth);
            }

            // [Button] methods (invoked on every target)
            foreach (ButtonMethod button in buttonMethods)
            {
                MethodInfo method = button.Method;
                Origami.Button(paper, $"{id}_btn_{method.Name}", button.Label, () =>
                {
                    for (int t = 0; t < targets.Count; t++)
                    {
                        if (targets[t] == null) continue;
                        try { method.Invoke(targets[t], null); }
                        catch (Exception ex) { Console.Error.WriteLine($"Button error: {ex.Message}"); }
                        config.OnFieldChanged?.Invoke(targets[t]);
                        onChange?.Invoke(targets[t]);
                    }
                }).Show();
            }
        }

        if (isRoot)
        {
            s_rootTarget = null;
            s_activeConfig = null;
        }
        s_onMarkerClicked = outerMarkerClicked;
        s_markerTooltip = outerMarkerTooltip;
    }

    // ── DrawField (public for external callers like MaterialPropertyDrawer) ──

    public static void DrawField(Paper paper, string id, string label, Type fieldType,
        object? value, PropertyGridConfig config, Action<object?> onChange, int depth, bool isOverridden = false, bool isMixed = false)
    {
        string? overriddenField = s_pendingOverride;
        s_pendingOverride = null;
        isOverridden |= overriddenField != null;

        // Notify host before drawing
        config.OnBeforeDrawField?.Invoke(fieldType, value);

        // Try fallback (host's PropertyEditorRegistry) before our own layout
        FieldDrawer? drawer = config.Drawers.GetDrawer(fieldType);
        if (drawer == null && config.FallbackFieldDrawer != null)
        {
            if (config.FallbackFieldDrawer(paper, id, label, fieldType, value, onChange, depth))
                return;
        }

        OrigamiTheme theme = Origami.Current;
        OrigamiMetrics m = theme.Metrics;
        Scribe.FontFile? font = theme.Font;
        OrigamiRamp ink = theme.Ink;
        bool isReadOnly = Origami.IsReadOnly;

        // Complex collections (element type has its own fields) span the full section width with a
        // self-labelled header. Simple collections (leaf element types like Material refs, colors,
        // primitives) keep the normal label gutter and draw their compact card in the control column -
        // matching Nebula's `.i2field > .i2label + .coll` vs full-width `.i2field.full > .nl`.
        bool isLeafCollection = false;
        if (drawer == null && fieldType != typeof(string))
        {
            if (typeof(IList).IsAssignableFrom(fieldType))
            {
                Type et = fieldType.IsArray ? fieldType.GetElementType()! : fieldType.GetGenericArguments()[0];
                if (IsLeafElementType(et, config))
                    isLeafCollection = true;
                else
                {
                    // Full-width card, but keep the standard field gutter so it doesn't touch the edges.
                    using (paper.Row($"{id}_fw").Width(UnitValue.Stretch()).Height(UnitValue.Auto).Padding(m.PaddingLarge, 0).Enter())
                        DrawCollection(paper, id, fieldType, value as IList, config, onChange, depth, label);
                    return;
                }
            }
        }

        using (paper.Row(id).Height(UnitValue.Auto).MinHeight(m.RowHeight)
            .Padding(m.PaddingLarge, 0).Gap(m.Padding).Enter())
        {
            // Override (prefab) / mixed (multi-select) marker: a small accent / amber dot before the label.
            if (isOverridden || isMixed)
            {
                Color dot = isOverridden ? theme.Primary.C500 : theme.Amber.C400;
                Action<string>? onMarkerClicked = isOverridden && overriddenField != null ? s_onMarkerClicked : null;
                ElementBuilder marker = paper.Box("ov").Width(8).Height(m.RowHeight);
                if (onMarkerClicked != null)
                {
                    marker.Cursor(PaperCursor.Pointer).OnClick(overriddenField!, (name, _) => onMarkerClicked(name));
                    if (s_markerTooltip != null) marker.Tooltip(s_markerTooltip);
                }
                else marker.IsNotInteractable();
                using (marker.Enter())
                    paper.Box("ovd").Width(5).Height(5).Rounded(3)
                        .Margin(1, UnitValue.Stretch(), UnitValue.Stretch(), UnitValue.Stretch())
                        .BackgroundColor(dot).IsNotInteractable();
            }

            if (font != null && !string.IsNullOrEmpty(label))
            {
                bool isNumeric = IsNumericType(fieldType);
                // A tall card (simple collection) top-aligns its label; scalar fields centre it.
                ElementBuilder lbl = paper.Box("lbl")
                    .Width(m.LabelColumnWidth).Height(m.RowHeight)
                    .Margin(0, 0, isLeafCollection ? UnitValue.Pixels(4) : UnitValue.Stretch(), UnitValue.Stretch())
                    .Text(label, font)
                    .TextColor(isMixed ? theme.Amber.C400 : isOverridden ? theme.Primary.C700 : ink.C300)
                    .FontSize(m.FontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate()
                    .TooltipIfTruncated(label);

                if (isNumeric && !isReadOnly)
                {
                    // Draggable label for numeric fields: horizontal drag adjusts the value from where the drag began.
                    // Shift moves ten times faster, Ctrl ten times finer
                    lbl.OnDragStart(e => paper.SetElementStorage(e.Source, DragStartKey, value))
                        .OnDragging(e =>
                        {
                            float multiplier = 1f;
                            if (paper.IsKeyDown(PaperUI.PaperKey.LeftShift) || paper.IsKeyDown(PaperUI.PaperKey.RightShift)) multiplier = 10f;
                            else if (paper.IsKeyDown(PaperUI.PaperKey.LeftControl) || paper.IsKeyDown(PaperUI.PaperKey.RightControl)) multiplier = 0.1f;

                            object? start = paper.GetElementStorage<object?>(e.Source, DragStartKey, value);
                            object? converted = DragValue(start, e.ScreenTotalDelta.X, multiplier, fieldType);
                            if (converted != null) onChange(converted);
                        })
                        .Cursor(PaperCursor.ResizeHorizontal);
                }
            }

            // The label (above) and control split the row by the theme's LabelWidthPercent.
            using (paper.Box("ctl").Width(m.ControlColumnWidth).Height(UnitValue.Auto).MinHeight(m.RowHeight).Enter())
            {
                s_isMixedField = isMixed;
                DrawFieldControl(paper, $"{id}_v", fieldType, value, config, onChange, depth);
                s_isMixedField = false;
            }
        }
    }

    // ── DrawFieldControl ─────────────────────────────────────

    public static void DrawFieldControl(Paper paper, string id, Type fieldType,
        object? value, PropertyGridConfig config, Action<object?> onChange, int depth)
    {
        // 1. Registered FieldDrawer
        FieldDrawer? drawer = config.Drawers.GetDrawer(fieldType);
        if (drawer != null)
        {
            drawer.Draw(paper, id, value, fieldType, onChange, depth);
            return;
        }

        // 1b. Host fallback (e.g. the editor's AssetRef / EngineObject editors). DrawField does this
        // for top-level fields; element controls must too, or list/array/dictionary entries of those
        // types render as a dead read-only label. The label is empty because the caller (collection /
        // dictionary row) already draws the index/key label.
        if (config.FallbackFieldDrawer != null &&
            config.FallbackFieldDrawer(paper, id, "", fieldType, value, onChange, depth))
            return;

        // 2. Enums
        if (fieldType.IsEnum)
        {
            DrawEnum(paper, id, fieldType, value, onChange);
            return;
        }

        // 3. Collections (IList: List<T>, T[])
        if (typeof(IList).IsAssignableFrom(fieldType) && fieldType != typeof(string))
        {
            DrawCollection(paper, id, fieldType, value as IList, config, onChange, depth);
            return;
        }

        // Dictionaries and other unsupported types (Nullable&lt;T&gt;, Guid/DateTime, non-IList collections,
        // ...) are intentionally not editable in the property grid - they fall through to the read-only
        // "unsupported" note below.

        // 4. Nested object
        if (value != null)
        {
            CustomObjectEditor? customEditor = config.CustomEditors.GetEditor(value.GetType());
            if (customEditor != null)
            {
                DrawNestedObjectWithCustomEditor(paper, id, fieldType, value, config, onChange, depth, customEditor);
                return;
            }

            FieldInfo[] nestedFields = GetSerializableFields(value.GetType());
            if (nestedFields.Length > 0)
            {
                DrawNestedObject(paper, id, fieldType, value, config, onChange, depth);
                return;
            }
        }

        // 5. Null reference-type with "Create" button
        if (value == null && !fieldType.IsValueType)
        {
            DrawNullObject(paper, id, fieldType, config, onChange);
            return;
        }

        // 6. Fallback: read-only "unsupported type" note.
        {
            Scribe.FontFile? font = Origami.Current.Font;
            OrigamiMetrics met = Origami.Current.Metrics;
            if (font != null)
            {
                string typeName = fieldType.Name.Split('`')[0]; // strip generic arity (Dictionary`2 -> Dictionary)
                paper.Box($"{id}_fb").Height(met.RowHeight).IsNotInteractable()
                    .Text($"({typeName} - unsupported)", font).TextColor(Origami.Current.Ink.C300)
                    .FontSize(met.FontSize)
                    .Alignment(TextAlignment.MiddleLeft);
            }
        }
    }

    // ── Enum ─────────────────────────────────────────────────

    private static void DrawEnum(Paper paper, string id, Type enumType, object? value, Action<object?> onChange)
    {
        // [Flags] enums hold a combination of bits, so a single-select dropdown can neither show nor set
        // combinations - use a multi-select of the individual flags instead.
        if (enumType.IsDefined(typeof(FlagsAttribute), false))
        {
            DrawFlagsEnum(paper, id, enumType, value, onChange);
            return;
        }

        // Members are shown with the same formatting as field labels, e.g. "HotReload" as "Hot Reload".
        string[] names = Array.ConvertAll(Enum.GetNames(enumType), FormatFieldName);
        Array values = Enum.GetValues(enumType);
        int currentIdx = value != null ? Array.IndexOf(values, value) : 0;
        if (currentIdx < 0) currentIdx = 0;

        Origami.Dropdown(paper, id, currentIdx, idx => onChange(values.GetValue(idx)), names).Show();
    }

    private static void DrawFlagsEnum(Paper paper, string id, Type enumType, object? value, Action<object?> onChange)
    {
        ulong valueU = value != null ? Convert.ToUInt64(value, CultureInfo.InvariantCulture) : 0;

        var nonZero = new List<object>();
        var current = new List<object>();
        foreach (object? v in Enum.GetValues(enumType))
        {
            ulong u = Convert.ToUInt64(v, CultureInfo.InvariantCulture);
            if (u == 0) continue;              // skip the None/0 entry - clearing all boxes = no bits
            nonZero.Add(v!);
            if ((valueU & u) == u) current.Add(v!);
        }

        var before = new HashSet<ulong>();
        foreach (object c in current) before.Add(Convert.ToUInt64(c, CultureInfo.InvariantCulture));

        Origami.MultiDropdown<object>(paper, id, current,
            selected =>
            {
                var after = new HashSet<ulong>();
                foreach (object f in selected) after.Add(Convert.ToUInt64(f, CultureInfo.InvariantCulture));

                ulong bits = valueU;
                foreach (ulong u in before) if (!after.Contains(u)) bits &= ~u;
                foreach (ulong u in after) if (!before.Contains(u)) bits |= u;
                onChange(Enum.ToObject(enumType, bits));
            }, nonZero)
            .Display(o => FormatFieldName(Enum.GetName(enumType, o) ?? o.ToString() ?? ""))
            .Show();
    }

    // ── Collection ───────────────────────────────────────────

    // Leaf element = drawn by a single control (primitive/enum/string, a registered drawer, or a host
    // single-control editor like AssetRef/Color) -> simple one-line list. Otherwise a nested type with
    // its own fields -> the per-element foldout list.
    private static bool IsLeafElementType(Type t, PropertyGridConfig config)
    {
        if (t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal)) return true;
        if (config.Drawers.GetDrawer(t) != null) return true;
        if (config.IsSimpleFieldType?.Invoke(t) == true) return true;
        return GetSerializableFields(t).Length == 0;
    }

    private static void DrawCollection(Paper paper, string id, Type collectionType,
        IList? list, PropertyGridConfig config, Action<object?> onChange, int depth, string label = "")
    {
        Type elementType = collectionType.IsArray
            ? collectionType.GetElementType()!
            : collectionType.GetGenericArguments()[0];

        OrigamiTheme theme = Origami.Current;
        OrigamiMetrics m = theme.Metrics;
        Scribe.FontFile? font = theme.Font;
        if (font == null) return;
        Scribe.FontFile semi = theme.SemiBold ?? font;
        Scribe.FontFile mono = theme.Mono ?? font;

        UnitValue st = UnitValue.Stretch();
        Color bd = theme.BorderSoft;
        Color glass = theme.Glass;
        Color tHi = theme.Ink.C500; Color tMid = theme.Ink.C300; Color tLo = theme.Ink.C200; Color tDim = theme.Ink.C100;
        Color acc = theme.Primary.C700;
        var redBg = System.Drawing.Color.FromArgb(40, theme.Red.C500);

        // Null collection: a full-width Create button.
        if (list == null)
        {
            using (paper.Row($"{id}_null").Width(st).Height(UnitValue.Auto).Padding(m.PaddingLarge, 0).Enter())
                Origami.Button(paper, $"{id}_create", "Create", () =>
                    onChange(collectionType.IsArray ? Array.CreateInstance(elementType, 0) : Activator.CreateInstance(collectionType))).Show();
            return;
        }

        // Stable ids keep Paper element identity across reorders/removals.
        ElementHandle colEl = paper.CurrentParent;
        List<string> stableIds = paper.GetElementStorage<List<string>>(colEl, "stableIds", null!) ?? [];
        while (stableIds.Count < list.Count) stableIds.Add(Guid.NewGuid().ToString("N")[..8]);
        while (stableIds.Count > list.Count) stableIds.RemoveAt(stableIds.Count - 1);
        paper.SetElementStorage(colEl, "stableIds", stableIds);

        void Commit() => paper.SetElementStorage(colEl, "stableIds", stableIds);

        void RemoveAt(int i)
        {
            if (i < 0 || i >= list.Count) return;
            stableIds.RemoveAt(i); Commit();
            if (collectionType.IsArray)
            {
                var a = Array.CreateInstance(elementType, list.Count - 1);
                for (int j = 0, k = 0; j < list.Count; j++) if (j != i) a.SetValue(list[j], k++);
                onChange(a);
            }
            else
            {
                var l = (IList)Activator.CreateInstance(list.GetType())!;
                for (int j = 0; j < list.Count; j++) if (j != i) l.Add(list[j]);
                onChange(l);
            }
        }

        void AddNew()
        {
            // Concrete reference types with a default ctor are instantiated; abstract/interface (or
            // ctor-less) element types are added as null and get a type picker to assign an instance.
            object? ne;
            if (elementType.IsValueType) ne = Activator.CreateInstance(elementType);
            else if (elementType == typeof(string)) ne = "";
            else if (!elementType.IsAbstract && !elementType.IsInterface && elementType.GetConstructor(Type.EmptyTypes) != null)
                ne = Activator.CreateInstance(elementType);
            else ne = null;
            stableIds.Add(Guid.NewGuid().ToString("N")[..8]); Commit();
            if (collectionType.IsArray)
            {
                var a = Array.CreateInstance(elementType, list.Count + 1);
                for (int j = 0; j < list.Count; j++) a.SetValue(list[j], j);
                a.SetValue(ne, list.Count); onChange(a);
            }
            else
            {
                var l = (IList)Activator.CreateInstance(list.GetType())!;
                for (int j = 0; j < list.Count; j++) l.Add(list[j]);
                l.Add(ne); onChange(l);
            }
        }

        void MoveTo(int from, int to)
        {
            if (from == to || from < 0 || from >= list.Count || to < 0 || to >= list.Count) return;
            object? v = list[from]; string s = stableIds[from];
            if (from < to) for (int j = from; j < to; j++) { list[j] = list[j + 1]; stableIds[j] = stableIds[j + 1]; }
            else for (int j = from; j > to; j--) { list[j] = list[j - 1]; stableIds[j] = stableIds[j - 1]; }
            list[to] = v; stableIds[to] = s; Commit(); onChange(list);
        }

        // Drag reorder from the grip. Each visible row records its centre-Y via OnPostLayout; while
        // dragging, the row whose centre is nearest the pointer becomes the drop target. This is
        // accurate regardless of individual row heights (nested cards expand to different sizes).
        void CaptureRow(int i, ElementBuilder el) => el.OnPostLayout((h, r) =>
        {
            List<float> cys = paper.GetElementStorage<List<float>>(colEl, "rowCys", null!);
            if (cys == null) { cys = []; paper.SetElementStorage(colEl, "rowCys", cys); }
            while (cys.Count <= i) cys.Add(0f);
            cys[i] = (float)(r.Min.Y + r.Size.Y * 0.5f);
        });
        bool BeingDragged(string sk) => paper.GetElementStorage<string>(colEl, "dragSk", null!) == sk;
        void GripDrag(string sk, ElementBuilder grip)
        {
            if(Origami.IsReadOnly)
                return;

            grip.OnDragStart(sk, (k, _) => paper.SetElementStorage(colEl, "dragSk", k))
                .OnDragging(sk, (k, _) =>
                {
                    int cur = stableIds.IndexOf(k);
                    List<float> cys = paper.GetElementStorage<List<float>>(colEl, "rowCys", null!);
                    if (cur < 0 || cys == null) return;
                    float py = (float)paper.PointerPosIn(colEl).Y;
                    int target = cur; float best = float.MaxValue;
                    for (int t = 0; t < cys.Count && t < list.Count; t++)
                    {
                        float d = MathF.Abs(cys[t] - py);
                        if (d < best) { best = d; target = t; }
                    }
                    MoveTo(cur, target);
                })
                .OnDragEnd(_ => paper.SetElementStorage(colEl, "dragSk", (string?)null))
                .Cursor(PaperCursor.Grab).CursorDragging(PaperCursor.Grabbing);
        }

        System.Drawing.Color DepthColor(int d) => d switch
        {
            0 => System.Drawing.Color.FromArgb(128, theme.Primary.C500),
            1 => System.Drawing.Color.FromArgb(128, theme.Blue.C500),
            _ => System.Drawing.Color.FromArgb(128, 217, 107, 216),
        };

        // ── Simple (leaf element) list ─────────────────────────
        void DrawSimple()
        {
            float rowH = m.RowHeight + 6f;
            float headH = m.RowHeight + 2f;
            float cr = m.ContainerRounding;
            var isReadOnly = Origami.IsReadOnly;

            using (paper.Column($"{id}_coll").Width(st).Height(UnitValue.Auto)
                .Rounded(cr).BorderColor(bd).BorderWidth(1).Clip().Enter())
            {
                ElementHandle listEl = paper.CurrentParent;
                bool expanded = paper.GetElementStorage<bool>(listEl, "exp", config.ExpandByDefault);
                float anim = paper.AnimateBool(expanded, 0.18f);
                float headBottom = expanded || anim > 0.001f ? 0f : cr;

                using (paper.Row("ch").Width(st).Height(headH).Rounded(cr, cr, headBottom, headBottom).Padding(m.SpacingLarge, 0).Gap(m.SpacingMedium).BackgroundColor(glass)
                    .Hovered.BackgroundColor(theme.Hover).End()
                    .OnClick(0, (_, _) => paper.SetElementStorage(listEl, "exp", !paper.GetElementStorage<bool>(listEl, "exp", config.ExpandByDefault)))
                    .Cursor(PaperCursor.Pointer)
                    .Enter())
                {
                    paper.Box("ci").Width(14).Height(headH).Margin(0, st).IsNotInteractable().Icon(paper, OrigamiGlyphs.LayerGroup_I, acc, size: 12f);
                    paper.Box("cc").Width(st).Height(headH).IsNotInteractable()
                        .Text(string.IsNullOrEmpty(label) ? $"{list.Count} elements" : $"{label}  ({list.Count})", font)
                        .TextColor(tMid).FontSize(m.FontSize).Alignment(TextAlignment.MiddleLeft);
                    paper.Box("cv").Width(12).Height(headH).Margin(0, st).IsNotInteractable()
                        .Icon(paper, expanded ? Origami.Current.Icons.ChevronDown : Origami.Current.Icons.ChevronRight, tLo, size: 11f);
                }

                if (!expanded && anim <= 0.001f) return;
                
                using (paper.Column("body").Width(st).Height(UnitValue.Lerp(0, UnitValue.Auto, anim)).Clip().Enter())
                {
                    paper.Box("chd").Width(st).Height(1).BackgroundColor(bd).IsNotInteractable();

                    if (list.Count == 0)
                        paper.Box("nle").Width(st).Height(m.RowHeight).IsNotInteractable()
                            .Text("Empty list", font).TextColor(tDim).FontSize(m.FontSize).Alignment(TextAlignment.MiddleCenter);

                    for (int i = 0; i < list.Count; i++)
                    {
                        int idx = i; string sk = stableIds[i];
                        ElementBuilder rowB = paper.Row($"{id}_r_{sk}").Width(st).Height(UnitValue.Auto).MinHeight(rowH).Padding(m.PaddingSmall, m.Padding, m.PaddingSmall, m.PaddingSmall).Gap(m.SpacingLarge);
                        if (BeingDragged(sk)) rowB.BackgroundColor(theme.Selected);
                        CaptureRow(idx, rowB);
                        using (rowB.Enter())
                        {
                            if (!isReadOnly)
                            {
                                ElementBuilder grip = paper.Box($"{id}_g_{sk}").Width(12).Height(rowH).Icon(paper, Origami.Current.Icons.GripVertical, tDim, size: 13f);
                                GripDrag(sk, grip);
                            }

                            paper.Box($"{id}_i_{sk}").Width(14).Height(rowH).IsNotInteractable()
                                .Text(idx.ToString(CultureInfo.CurrentCulture), mono).TextColor(tDim).FontSize(m.FontSize).Alignment(TextAlignment.MiddleCenter);

                            using (paper.Box($"{id}_v_{sk}").Width(st).Height(UnitValue.Auto).MinHeight(m.RowHeight).Enter())
                                DrawFieldControl(paper, $"{id}_el_{sk}", elementType, list[idx], config, v => { list[idx] = v; onChange(list); }, depth + 1);

                            if (!isReadOnly)
                            {
                                paper.Box($"{id}_x_{sk}").Width(18).Height(18).Rounded(m.SmallRounding).Margin(0, st)
                                    .Hovered.BackgroundColor(redBg).End()
                                    .Icon(paper, Origami.Current.Icons.Close, tLo, size: 11f)
                                    .OnClick(idx, (j, _) => RemoveAt(j)).Cursor(PaperCursor.Pointer);
                            }
                        }
                        if (i < list.Count - 1)
                            paper.Box($"{id}_d_{sk}").Width(st).Height(1).BackgroundColor(bd).IsNotInteractable();
                    }

                    if (!isReadOnly)
                    {
                        paper.Box("add").Width(st).Height(headH).RoundedBottom(cr)
                            .Hovered.BackgroundColor(theme.Hover).End()
                            .Text("+ Add Element", font).TextColor(acc).FontSize(m.FontSize).Alignment(TextAlignment.MiddleCenter)
                            .OnClick(0, (_, _) => AddNew()).Cursor(PaperCursor.Pointer);
                    }
                }
            }
        }

        // ── One nested element card (foldout with its own property fields) ──
        void DrawElement(int i, string sk)
        {
            float rowH = m.RowHeight + 4f;
            float cr = m.ContainerRounding;
            ElementBuilder cardB = paper.Column($"{id}_nel_{sk}").Width(st).Height(UnitValue.Auto)
                .Rounded(cr).BorderColor(bd).BorderWidth(1)
                .BackgroundColor(BeingDragged(sk) ? theme.Selected : System.Drawing.Color.FromArgb(6, 255, 255, 255)).Clip();
            CaptureRow(i, cardB);
            using (cardB.Enter())
            {
                ElementHandle nelEl = paper.CurrentParent;
                bool exp = paper.GetElementStorage<bool>(nelEl, "exp", config.ExpandByDefault);
                bool isReadOnly = Origami.IsReadOnly;

                ElementBuilder nh = paper.Row($"{id}_nh_{sk}").Width(st).Height(UnitValue.Auto).MinHeight(rowH).Padding(m.SpacingLarge, 0).Gap(m.SpacingMedium)
                    .Hovered.BackgroundColor(theme.Hover).End()
                    .OnClick(sk, (k, _) => paper.SetElementStorage(nelEl, "exp", !paper.GetElementStorage<bool>(nelEl, "exp", config.ExpandByDefault)))
                    .Cursor(PaperCursor.Pointer);
                if (exp) nh.RoundedTop(cr); else nh.Rounded(cr);   // hover fill follows the card corners
                using (nh.Enter())
                {
                    if (!isReadOnly)
                    {
                        // Absorb the click (so the grip doesn't toggle the card header's expand) per-event
                        // rather than blanket .StopEventPropagation(), so the wheel still bubbles to a
                        // parent ScrollView. The reorder drag (GripDrag) bubbles harmlessly - the header
                        // has no drag handler.
                        ElementBuilder grip = paper.Box($"{id}_ng_{sk}").Width(12).Height(rowH).OnClick(e => e.StopPropagation()).Icon(paper, Origami.Current.Icons.GripVertical, tDim, size: 12f);
                        GripDrag(sk, grip);
                    }

                    paper.Box($"{id}_nc_{sk}").Width(11).Height(rowH).IsNotInteractable()
                        .Icon(paper, exp ? Origami.Current.Icons.ChevronDown : Origami.Current.Icons.ChevronRight, tLo, size: 11f);

                    paper.Box($"{id}_ni_{sk}").Width(UnitValue.Auto).Height(rowH).IsNotInteractable()
                        .Text(i.ToString(CultureInfo.CurrentCulture), mono).TextColor(tDim).FontSize(m.FontSize).Alignment(TextAlignment.MiddleCenter);

                    // Show the element's actual concrete type, not the list's (base) element type.
                    paper.Box($"{id}_nt_{sk}").Width(st).Height(rowH).IsNotInteractable()
                        .Text(list[i]?.GetType().Name ?? elementType.Name, semi).TextColor(tHi).FontSize(m.FontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate();

                    if (!isReadOnly)
                    {
                        paper.Box($"{id}_nx_{sk}").Width(18).Height(18).Rounded(m.SmallRounding).Margin(0, st)
                            .Hovered.BackgroundColor(redBg).End()
                            .Icon(paper, Origami.Current.Icons.Close, tLo, size: 11f)
                            .OnClick(i, (j, e) => { e.StopPropagation(); RemoveAt(j); }).Cursor(PaperCursor.Pointer);
                    }
                }

                if (exp)
                {
                    paper.Box($"{id}_nd_{sk}").Width(st).Height(1).BackgroundColor(bd).IsNotInteractable();
                    using (paper.Column($"{id}_nbody_{sk}").Width(st).Height(UnitValue.Auto).Padding(0, 0, m.SpacingSmall, m.PaddingSmall).Enter())
                    {
                        object? elem = list[i];
                        int capIdx = i;
                        CustomObjectEditor? customEd = elem != null ? config.CustomEditors.GetEditor(elem.GetType()) : null;
                        if (customEd != null)
                            customEd.OnGUI(paper, $"{id}_nce_{sk}", elem!, changed => { list[capIdx] = changed; onChange(list); });
                        else if (elem != null)
                            Draw(paper, $"{id}_nbf_{sk}", elem, config, changed => { list[capIdx] = changed; onChange(list); }, null, depth + 1);
                        else
                            // Null element: a type picker to assign / instantiate a value.
                            using (paper.Row($"{id}_npw_{sk}").Width(st).Height(UnitValue.Auto).Padding(m.SpacingLarge, m.PaddingSmall).Enter())
                                config.DrawTypePicker?.Invoke(paper, $"{id}_np_{sk}", elementType, null, v => { list[capIdx] = v; onChange(list); });
                    }
                }
            }
        }

        // ── Nested (complex element) list ──────────────────────
        void DrawNested()
        {
            Color color = DepthColor(depth);
            float headH = m.RowHeight + 6f;
            float cr = m.ContainerRounding;
            using (paper.Column($"{id}_nl").Width(st).Height(UnitValue.Auto)
                .Rounded(cr).BorderColor(bd).BorderWidth(1).BackgroundColor(System.Drawing.Color.FromArgb(36, 0, 0, 0)).Clip().Enter())
            {
                ElementHandle listEl = paper.CurrentParent;
                bool expanded = paper.GetElementStorage<bool>(listEl, "exp", config.ExpandByDefault);
                float anim = paper.AnimateBool(expanded, 0.18f);
                float headBottom = expanded || anim > 0.001f ? 0f : cr;

                using (paper.Row("nlh").Width(st).Height(headH).Rounded(cr, cr, headBottom, headBottom).Padding(m.SpacingLarge, 0).Gap(m.SpacingLarge).BackgroundColor(glass)
                    .Hovered.BackgroundColor(theme.Hover).End()
                    .OnClick(0, (_, _) => paper.SetElementStorage(listEl, "exp", !paper.GetElementStorage<bool>(listEl, "exp", config.ExpandByDefault)))
                    .Cursor(PaperCursor.Pointer)
                    .Enter())
                {
                    paper.Box("nli").Width(14).Height(headH).Margin(0, st).IsNotInteractable().Icon(paper, OrigamiGlyphs.LayerGroup_I, color, size: 13f);
                    paper.Box("nlt").Width(UnitValue.Auto).Height(headH).IsNotInteractable()
                        .Text(string.IsNullOrEmpty(label) ? elementType.Name : label, semi).TextColor(tHi).FontSize(m.FontSize).Alignment(TextAlignment.MiddleLeft);
                    paper.Box("nlc").Width(st).Height(headH).MarginLeft(4).IsNotInteractable()
                        .Text($"[{list.Count}]", mono).TextColor(tLo).FontSize(m.FontSize).Alignment(TextAlignment.MiddleLeft);
                    paper.Box("nlv").Width(12).Height(headH).Margin(0, st).IsNotInteractable()
                        .Icon(paper, expanded ? Origami.Current.Icons.ChevronDown : Origami.Current.Icons.ChevronRight, tLo, size: 11f);
                }

                if (!expanded && anim <= 0.001f) return;

                using (paper.Column("nlwrap").Width(st).Height(UnitValue.Lerp(0, UnitValue.Auto, anim)).Clip().Enter())
                {
                    paper.Box("nlhd").Width(st).Height(1).BackgroundColor(bd).IsNotInteractable();

                    using (paper.Column("nlb").Width(st).Height(UnitValue.Auto).Padding(m.Padding).Gap(m.SpacingMedium).Enter())
                    {
                        bool isReadOnly = Origami.IsReadOnly;

                        if (list.Count == 0)
                            paper.Box("nle").Width(st).Height(m.RowHeight).IsNotInteractable()
                                .Text("Empty list", font).TextColor(tDim).FontSize(m.FontSize).Alignment(TextAlignment.MiddleCenter);
                        for (int i = 0; i < list.Count; i++)
                            DrawElement(i, stableIds[i]);

                        if (!isReadOnly)
                        {
                            paper.Box("nladd").Width(st).Height(m.RowHeight + 2f).Rounded(m.Rounding)
                                .Hovered.BackgroundColor(theme.Hover).End()
                                .Text($"+ Add {elementType.Name}", font).TextColor(acc).FontSize(m.FontSize).Alignment(TextAlignment.MiddleCenter)
                                .OnClick(0, (_, _) => { if (!isReadOnly) AddNew(); }).Cursor(PaperCursor.Pointer);
                        }
                    }
                }
            }
        }

        if (IsLeafElementType(elementType, config))
            DrawSimple();
        else
            DrawNested();
    }

    // ── Nested Object ────────────────────────────────────────

    private static void DrawNestedObject(Paper paper, string id, Type declaredType,
        object value, PropertyGridConfig config, Action<object?> onChange, int depth)
    {
        if (depth + 1 > config.MaxDepth) return;
        Type actualType = value.GetType();

        Origami.Foldout(paper, $"{id}_fold", actualType.Name).DefaultExpanded(config.ExpandByDefault).Body(() =>
        {
            if (declaredType.IsAbstract || declaredType.IsInterface)
                config.DrawTypePicker?.Invoke(paper, $"{id}_pick", declaredType, value, onChange);

            Draw(paper, $"{id}_inner", value, config, changed =>
            {
                if (actualType.IsValueType) onChange(changed); else onChange(value);
            }, null, depth + 1);
        });
    }

    private static void DrawNestedObjectWithCustomEditor(Paper paper, string id, Type declaredType,
        object value, PropertyGridConfig config, Action<object?> onChange, int depth, CustomObjectEditor editor)
    {
        if (depth + 1 > config.MaxDepth) return;

        Origami.Foldout(paper, $"{id}_fold", value.GetType().Name).DefaultExpanded(config.ExpandByDefault).Body(() =>
        {
            if (declaredType.IsAbstract || declaredType.IsInterface)
                config.DrawTypePicker?.Invoke(paper, $"{id}_pick", declaredType, value, onChange);

            editor.OnGUI(paper, $"{id}_custom", value, changed =>
            {
                if (value.GetType().IsValueType) onChange(changed); else onChange(value);
            });
        });
    }

    // ── Null Object ──────────────────────────────────────────

    private static void DrawNullObject(Paper paper, string id, Type fieldType, PropertyGridConfig config, Action<object?> onChange)
    {
        OrigamiTheme theme = Origami.Current;
        OrigamiMetrics m = theme.Metrics;
        Scribe.FontFile? font = theme.Font;

        using (paper.Row($"{id}_null").Height(m.RowHeight).Gap(m.SpacingMedium).Enter())
        {
            if (font != null)
                paper.Box("null_lbl").Width(UnitValue.Stretch()).Height(m.RowHeight)
                    .Text("(null)", font).TextColor(theme.Ink.C300)
                    .FontSize(m.FontSize).Alignment(TextAlignment.MiddleLeft)
                    .IsNotInteractable();

            if (!fieldType.IsAbstract && !fieldType.IsInterface)
            {
                Origami.Button(paper, $"{id}_create", "Create", () =>
                {
                    try { onChange(Activator.CreateInstance(fieldType)); }
                    catch { }
                }).Show();
            }
            else
            {
                config.DrawTypePicker?.Invoke(paper, $"{id}_pick", fieldType, null, onChange);
            }
        }
    }

    // ── Helpers ───────────────────────────────────────────────

    // Apply an edited field value to every target (resolving the field per target type so it works even
    // when the selection is a mix of types that share the field), then notify each.
    private static void SetFieldOnAllAndNotify(PropertyGridConfig config, FieldInfo field,
        IReadOnlyList<object> targets, object? value, Action<object>? rootOnChange)
    {
        // A nested object edited in place belongs to the first target only, so the others keep their own instance.
        bool inPlace = value != null && !value.GetType().IsValueType && value is not string && targets.Count > 1 && targets[0] != null
            && ReferenceEquals(ResolveFieldOn(targets[0], field)?.GetValue(targets[0]), value);

        for (int i = 0; i < targets.Count; i++)
        {
            object t = targets[i];
            if (t == null) continue;
            FieldInfo? f = ResolveFieldOn(t, field);
            if (f == null) continue;
            if (!(inPlace && i > 0))
                try { f.SetValue(t, value); } catch { continue; }
            config.OnFieldChanged?.Invoke(t);
        }
        rootOnChange?.Invoke(targets[0]);
    }

    private static FieldInfo? ResolveFieldOn(object target, FieldInfo field)
        => target.GetType() == field.DeclaringType ? field : ResolveField(target.GetType(), field.Name);

    /// <summary>The serializable fields shared (by name and type) across every target.</summary>
    public static FieldInfo[] CommonSerializableFields(IReadOnlyList<object> targets)
    {
        FieldInfo[] rep = GetSerializableFields(targets[0].GetType());
        if (targets.Count == 1) return rep;

        var result = new List<FieldInfo>(rep.Length);
        foreach (FieldInfo f in rep)
        {
            bool inAll = true;
            for (int i = 1; i < targets.Count; i++)
            {
                if (targets[i] == null) { inAll = false; break; }
                FieldInfo? tf = ResolveField(targets[i].GetType(), f.Name);
                if (tf == null || tf.FieldType != f.FieldType) { inAll = false; break; }
            }
            if (inAll) result.Add(f);
        }
        return result.ToArray();
    }

    private static FieldInfo? ResolveField(Type type, string name)
    {
        foreach (FieldInfo f in GetSerializableFields(type))
            if (f.Name == name) return f;
        return null;
    }

    private static bool IsFieldMixed(IReadOnlyList<object> targets, FieldInfo repField)
    {
        object? first = null;
        bool got = false;
        for (int i = 0; i < targets.Count; i++)
        {
            object t = targets[i];
            if (t == null) continue;
            FieldInfo? f = ResolveField(t.GetType(), repField.Name);
            if (f == null) continue;
            object? v = f.GetValue(t);
            if (!got) { first = v; got = true; }
            else if (!ValuesEqual(first, v)) return true;
        }
        return false;
    }

    private static bool ValuesEqual(object? a, object? b)
    {
        if (a == null && b == null) return true;
        if (a == null || b == null) return false;
        return a.Equals(b);
    }

    /// <summary>Convert "myFieldName" to "My Field Name".</summary>
    public static string FormatFieldName(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;

        // The field name might be a property backing field e.g. [field: SerializeField] int Prop { get; set; }
        // Backing fields for properties have the form: "<PropertyName>k__BackingField"
        // This format is undocumented, but is still likely to be stable across versions.
        if (name.StartsWith('<') && name.EndsWith(">k__BackingField", StringComparison.Ordinal)) name = name[1..^16];

        if (name.StartsWith("m_", StringComparison.Ordinal) && name.Length > 2) name = name[2..];
        else if (name.StartsWith('_') && name.Length > 1) name = name[1..];

        var sb = new System.Text.StringBuilder(name.Length + 4);
        sb.Append(char.ToUpperInvariant(name[0]));
        for (int i = 1; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0 && !char.IsUpper(name[i - 1]))
                sb.Append(' ');
            sb.Append(name[i]);
        }
        return sb.ToString();
    }

    // ── Numeric drag helpers ────────────────────────────────

    private static readonly HashSet<Type> s_numericTypes =
    [
        typeof(float), typeof(double), typeof(decimal),
        typeof(int), typeof(uint), typeof(long), typeof(ulong),
        typeof(short), typeof(ushort), typeof(byte), typeof(sbyte),
    ];

    private static bool IsNumericType(Type type) => s_numericTypes.Contains(type);

    private const string DragStartKey = "DragStartValue";

    /// <summary>
    /// The value a numeric field takes after its label is dragged <paramref name="pixels"/> from where the drag began.
    /// A pixel moves it a thousandth of its starting size, and never less than 0.01, so large values move as readily
    /// as small ones. Whole number fields move at least one step every five pixels.
    /// </summary>
    internal static object? DragValue(object? start, float pixels, float multiplier, Type fieldType)
    {
        double from = ConvertToDouble(start);
        double step = Math.Max(0.01, Math.Abs(from) * 0.001) * multiplier;
        if (fieldType != typeof(float) && fieldType != typeof(double) && fieldType != typeof(decimal))
            step = Math.Max(step, 0.2 * multiplier);

        // Rounded to the step's own resolution, so a drag lands on tidy values
        double resolution = Math.Pow(10, Math.Floor(Math.Log10(step)));
        double value = Math.Round((from + pixels * step) / resolution) * resolution;
        return ConvertFromDouble(value, fieldType);
    }

    private static double ConvertToDouble(object? value)
    {
        if (value == null) return 0;
        try { return Convert.ToDouble(value, CultureInfo.InvariantCulture); }
        catch { return 0; }
    }

    private static object? ConvertFromDouble(double value, Type targetType)
    {
        try
        {
            if (targetType == typeof(float)) return (float)value;
            if (targetType == typeof(double)) return value;
            if (targetType == typeof(int)) return (int)Math.Round(value);
            if (targetType == typeof(uint)) return (uint)Math.Max(0, Math.Round(value));
            if (targetType == typeof(long)) return (long)Math.Round(value);
            if (targetType == typeof(ulong)) return (ulong)Math.Max(0, Math.Round(value));
            if (targetType == typeof(short)) return (short)Math.Round(value);
            if (targetType == typeof(ushort)) return (ushort)Math.Max(0, Math.Round(value));
            if (targetType == typeof(byte)) return (byte)Math.Clamp(Math.Round(value), 0, 255);
            if (targetType == typeof(sbyte)) return (sbyte)Math.Clamp(Math.Round(value), -128, 127);
            if (targetType == typeof(decimal)) return (decimal)value;
            return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);
        }
        catch { return null; }
    }

    // Reflection results are invariant per type/field, but the inspector rebuilds every frame
    // (immediate mode), so cache them. Keyed weakly so hot-reloaded script types don't pin their
    // (collectible) AssemblyLoadContext - entries evict when the type is unloaded.
    private sealed class FieldMeta
    {
        public Attribute[] Attributes = Array.Empty<Attribute>();
        public string Label = "";
    }
    private sealed class ButtonMethod
    {
        public MethodInfo Method = null!;
        public string Label = "";
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, FieldInfo[]> s_fieldCache = [];
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FieldInfo, FieldMeta> s_fieldMeta = [];
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, ButtonMethod[]> s_buttonCache = [];

    /// <summary>Cached attributes + display label for a field.</summary>
    private static FieldMeta GetFieldMeta(FieldInfo field)
        => s_fieldMeta.GetValue(field, static f => new FieldMeta
        {
            Attributes = f.GetCustomAttributes(true).OfType<Attribute>().ToArray(),
            Label = FormatFieldName(f.Name),
        });

    /// <summary>Cached parameterless [Button] methods (with resolved labels) for a type.</summary>
    private static ButtonMethod[] GetButtonMethods(Type type)
        => s_buttonCache.GetValue(type, static t =>
            t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
             .Where(m2 => m2.GetParameters().Length == 0
                       && m2.GetCustomAttributes().Any(a => a.GetType().Name == "ButtonAttribute"))
             .Select(m2 =>
             {
                 Attribute btnAttr = m2.GetCustomAttributes().First(a => a.GetType().Name == "ButtonAttribute");
                 PropertyInfo? labelProp = btnAttr.GetType().GetProperty("Label");
                 return new ButtonMethod
                 {
                     Method = m2,
                     Label = (labelProp?.GetValue(btnAttr) as string) ?? FormatFieldName(m2.Name),
                 };
             })
             .ToArray());

    /// <summary>Get serializable fields for a type (matches Echo's logic). Cached per type.</summary>
    public static FieldInfo[] GetSerializableFields(Type type)
        => s_fieldCache.GetValue(type, static t => ComputeSerializableFields(t));

    private static FieldInfo[] ComputeSerializableFields(Type type)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        var fields = new List<FieldInfo>();
        Type? current = type;

        while (current != null && current != typeof(object))
        {
            foreach (FieldInfo field in current.GetFields(Flags))
            {
                if (field.IsStatic) continue;
                bool shouldSerialize = field.IsPublic || field.GetCustomAttribute<SerializeFieldAttribute>() != null;
                if (!shouldSerialize) continue;
                bool shouldIgnore = field.GetCustomAttribute<SerializeIgnoreAttribute>() != null
                    || field.GetCustomAttribute<NonSerializedAttribute>() != null;
                if (shouldIgnore) continue;
                if (field.GetCustomAttributes().Any(a => a.GetType().Name == "HideInInspectorAttribute"))
                    continue;
                fields.Add(field);
            }
            current = current.BaseType;
        }
        return fields.ToArray();
    }
}
