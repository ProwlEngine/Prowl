// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

#nullable disable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.GUI.Designs;
using Prowl.Vector;

using Color = Prowl.Vector.Color;

namespace Prowl.Editor.PaperDesigner;

internal sealed partial class Designer
{
    private static Color ComponentTint => Th(EditorTheme.Purple400);

    /// <summary>Every component asset in the project except the one open here.</summary>
    private List<UIComponent> ProjectComponents()
    {
        if (EditorAssetBackend.Instance is not { } backend)
        {
            _projectComponents.Clear();
            return _projectComponents;
        }
        if (backend.IndexVersion == _projectComponentsVersion && _projectComponents.TrueForAll(c => c.IsValid())) return _projectComponents;
        _projectComponentsVersion = backend.IndexVersion;
        _projectComponents.Clear();
        foreach (AssetEntry entry in backend.FindAssetsOfType<UIComponent>())
            if (AssetDatabase.Load<UIComponent>(entry.Guid) is { } component && component.IsValid() && !ReferenceEquals(component, _design))
                _projectComponents.Add(component);
        _projectComponents.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return _projectComponents;
    }

    private readonly List<UIComponent> _projectComponents = [];
    private int _projectComponentsVersion = -1;

    private int InstanceCount(UIComponent component) => Screen.Root.Walk().Count(n => n.SourceId == component.Root.Id);

    /// <summary>The document's copy of a component's root, with the components it uses, added on first use. Null when it would contain what is open here.</summary>
    private DesignNode ComponentRoot(UIComponent component)
    {
        if (_design is UIComponent open && (ReferenceEquals(component, open) || component.AllComponents().Contains(open))) return null;
        foreach (UIComponent needed in component.AllComponents().Prepend(component))
            if (!Doc.Components.Any(root => ReferenceEquals(Doc.OwnerOf(root.Id), needed)))
                Doc.AddComponent(needed, needed.Root.Clone(false));
        Doc.Reindex();
        return Doc.Components.FirstOrDefault(root => ReferenceEquals(Doc.OwnerOf(root.Id), component));
    }

    /// <summary>A new instance of a component asset, or null, with a status message, when it would contain itself.</summary>
    private DesignNode NewInstance(UIComponent component)
    {
        var root = ComponentRoot(component);
        if (root == null)
        {
            Status($"{component.Name} can't go here: a component can't contain an instance of itself");
            return null;
        }
        return ComponentSync.Instantiate(root);
    }

    /// <summary>Turns the selected layer into a new component asset beside the open one, and puts an instance in its place.</summary>
    private void CreateComponent()
    {
        var node = Primary;
        if (node == null || node.Parent == null) return;
        if (node.IsInstance) { Status("Detach the instance first to turn it into a component"); return; }
        if (EditorAssetBackend.Instance is not { } backend || Project.Current is not { } project) return;

        string folder = Path.GetDirectoryName(backend.GetEntry(_design.AssetID)?.Path ?? "") ?? "";
        string file = Utils.UniqueNames.ForFile(project.GetAbsolutePath(folder), string.IsNullOrWhiteSpace(node.Name) ? "Component" : node.Name, ".uicomponent");

        var component = new UIComponent { Name = Path.GetFileNameWithoutExtension(file) };
        component.Root = node.CloneFresh();
        component.Root.IsComponent = true;
        foreach (var p in component.Root.Base.Values.Keys.Where(ComponentSync.IsPlacement).ToList())
            component.Root.Base.Values.Remove(p);
        component.Images.AddRange(_design.Images.Select(i => new UIAsset.NamedImage { Name = i.Name, Texture = i.Texture }));
        component.Fonts.AddRange(_design.Fonts.Select(f => new UIAsset.NamedFont { Name = f.Name, Font = f.Font, Fallback = f.Fallback }));
        foreach (var n in component.Root.Walk())
            if (n.SourceId != null && Doc.OwnerOf(n.SourceId) is { } used && !component.Components.Contains(used))
                component.Components.Add(used);
        // Show, Hide and Toggle aimed outside the new component would point at this screen's layers
        var inside = component.Root.Walk().Select(n => n.Id).ToHashSet();
        int cleared = 0;
        foreach (var n in component.Root.Walk())
            foreach (var i in n.Interactions)
                if (i.Action is InteractionAction.Show or InteractionAction.Hide or InteractionAction.Toggle && !string.IsNullOrEmpty(i.Target) && !inside.Contains(i.Target))
                {
                    i.Target = "";
                    cleared++;
                }

        Record();
        backend.CreateAsset(component, Path.Combine(folder, file).Replace('\\', '/'));
        var instance = NewInstance(component);
        if (instance == null) return;
        foreach (var (p, v) in node.Base.Values.Where(kv => ComponentSync.IsPlacement(kv.Key)).ToList())
            instance.Base.Values[p] = v;
        // The instance mirrors the layer tree in order, so the rest of the screen's targets move onto its layers
        var moved = node.Walk().Zip(instance.Walk()).ToDictionary(pair => pair.First.Id, pair => pair.Second.Id);
        var parent = node.Parent;
        int index = parent.Children.IndexOf(node);
        parent.Children.RemoveAt(index);
        parent.Add(instance, index);
        foreach (var n in Screen.Root.Walk())
            foreach (var i in n.Interactions)
                if (i.Action is InteractionAction.Show or InteractionAction.Hide or InteractionAction.Toggle && i.Target != null && moved.TryGetValue(i.Target, out var target))
                    i.Target = target;
        Doc.Reindex();
        Select(instance);
        Status(cleared == 0
            ? $"Created the component {component.Name}. Double click it in the Project panel to edit it."
            : $"Created the component {component.Name}. {cleared} interaction(s) aimed at layers outside it lost their target.");
    }

    /// <summary>Layers inside an instance mirror their component, so adding, removing or reordering them would just be undone by the next sync.</summary>
    private static bool IsInstanceChild(DesignNode node, DesignDocument doc) => node.IsInstance && !ComponentSync.IsInstanceRoot(node, doc);

    /// <summary>True, with a status message, when any of <paramref name="nodes"/> sits inside an instance and can't be restructured.</summary>
    private bool BlockedByInstance(IEnumerable<DesignNode> nodes, string action)
    {
        if (!nodes.Any(n => IsInstanceChild(n, Doc))) return false;
        Status($"Can't {action} layers inside an instance. Edit the component, or detach the instance.");
        return true;
    }

    /// <summary>Refuses a move or insert that would put a component inside itself, and says why.</summary>
    private bool RejectCycle(DesignNode parent, DesignNode node)
    {
        if (!ComponentSync.WouldCycle(parent, node, Doc)) return false;
        Status($"{node.Name} can't go inside {parent.Name}: a component can't contain an instance of itself");
        return true;
    }

    /// <summary>A copy for duplicate, paste or Alt drag.</summary>
    private static DesignNode CopyOf(DesignNode node) => node.CloneFresh();

    private void DetachSelection()
    {
        var roots = Selected.Select(n => ComponentSync.InstanceRootOf(n, Doc)).Where(n => n != null).Distinct().ToList();
        if (roots.Count == 0) return;
        Record();
        foreach (var r in roots) ComponentSync.DetachInstance(r, Doc);
        Status("Detached");
    }

    /// <summary>Marks a value changed on an instance node so syncing stops replacing it.</summary>
    private void MarkOverride(DesignNode node, P p)
    {
        if (node.IsInstance) node.Overridden.Add(new OverrideKey(_editBreakpoint, _editState, p));
    }

    private bool IsComponentOverride(DesignNode node, P p) =>
        node.IsInstance && node.Overridden.Contains(new OverrideKey(_editBreakpoint, _editState, p))
        && !(ComponentSync.IsPlacement(p) && ComponentSync.IsInstanceRoot(node, Doc));

    private void ResetComponentOverride(DesignNode node, P p) => ResetComponentOverrides(node, new[] { p });

    /// <summary>Takes values from the component again as one undo step, only when one was overridden.</summary>
    private void ResetComponentOverrides(DesignNode node, IEnumerable<P> props)
    {
        var keys = props.Select(p => new OverrideKey(_editBreakpoint, _editState, p)).Where(node.Overridden.Contains).ToList();
        if (keys.Count == 0) return;
        Record();
        foreach (var key in keys) node.Overridden.Remove(key);
    }

    private bool InsideInstance(DesignNode node) => node != null && node.IsInstance;

    private void ComponentHeader(DesignNode node)
    {
        if (EditingComponent && node == Screen.Root)
        {
            using (_ui.Column("component").Height(UnitValue.Auto).Padding(10, 8).Gap(6).Rounded(8)
                .BackgroundColor(new Color(ComponentTint.R, ComponentTint.G, ComponentTint.B, 0.12f)).BorderColor(new Color(ComponentTint.R, ComponentTint.G, ComponentTint.B, 0.45f)).BorderWidth(1).Enter())
            {
                Label("t", "Component", 13, ComponentTint, UiSemi);
                Hint("h", "Instances in screens and other components follow every change made here. Its width and height are its size when placed.");
            }
            return;
        }

        var root = ComponentSync.InstanceRootOf(node, Doc);
        if (root == null) return;
        var owner = Doc.OwnerOf(root.SourceId);
        int overrides = root.Walk().Sum(n => n.Overridden.Count(k => n != root || !ComponentSync.IsPlacement(k.Prop)));
        using (_ui.Column("instance").Height(UnitValue.Auto).Padding(10, 8).Gap(6).Rounded(8)
            .BackgroundColor(new Color(ComponentTint.R, ComponentTint.G, ComponentTint.B, 0.08f)).BorderColor(new Color(ComponentTint.R, ComponentTint.G, ComponentTint.B, 0.3f)).BorderWidth(1).Enter())
        {
            Label("t", $"Instance of {(owner.IsValid() ? owner.Name : "a missing component")}", 13, ComponentTint, UiSemi);
            Hint("h", overrides == 0 ? "Matches its component exactly. Change anything here to override it for this instance only." : $"{overrides} override{(overrides == 1 ? "" : "s")}. Purple labels are overridden here, click one to take the component value again.");
            using (Row("btns"))
            {
                Origami.Button(_ui, "main", "Edit component", () => { if (owner.IsValid()) PaperDesignerWindow.OpenFor(owner.AssetID); }).Small().Disabled(owner.IsNotValid()).Show();
                Origami.Button(_ui, "reset", "Reset all", () => { Record(); ComponentSync.ResetOverrides(root); }).Small().Ghost().Disabled(overrides == 0).Show();
                Origami.Button(_ui, "detach", "Detach", DetachSelection).Small().Ghost().Show();
            }
        }
    }

    private void ComponentsAssets()
    {
        Label("compHeader", "COMPONENTS", 12, T.Ink.C300, UiSemi).Margin(2, 0, 8, 6);
        var components = ProjectComponents();
        if (components.Count == 0)
            Hint("compHint", "Select a frame and choose Create component to reuse it across screens.");
        int i = 0;
        foreach (var component in components)
        {
            var c = component;
            int count = InstanceCount(c);
            using (_ui.Row("comp", i++).Height(34).Padding(10, 0).Gap(8).Rounded(8).AlignItems(LayoutAlignment.Center)
                .BackgroundColor(Th(EditorTheme.Glass))
                .Hovered.BackgroundColor(Th(EditorTheme.Hover)).End()
                .Cursor(PaperCursor.Grab)
                .OnClick(_ => { if (NewInstance(c) is { } instance) InsertPreset(instance, null, null); })
                .OnDragStart(_ => DragDrop.StartDrag(new PresetPayload { Name = c.Name, Create = () => NewInstance(c) }))
                .OnDoubleClick(_ => PaperDesignerWindow.OpenFor(c.AssetID))
                .Tooltip(c.Name, $"{count} instance{(count == 1 ? "" : "s")} here. Click to place one in the selection, drag onto the canvas, double click to edit it.").Enter())
            {
                _ui.Box("icon").Size(16).Icon(_ui, Icons.Component, ComponentTint, 1.4f, 14).IsNotInteractable();
                Label("name", c.Name, 13.5f, T.Ink.C500).Width(UnitValue.Stretch());
                Label("count", count.ToString(CultureInfo.CurrentCulture), 12, T.Ink.C200);
            }
        }
        _ui.Box("compGap").Height(14).IsNotInteractable();
    }
}
