// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Echo;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime.Resources;

using Color = Prowl.Vector.Color;

namespace Prowl.Runtime.GUI.Designs;

/// <summary>The breakpoints every screen and component shares, from the project's UI settings.</summary>
public static class ScreenBreakpoints
{
    private static List<NamedBreakpoint> s_all = Defaults();

    public static List<NamedBreakpoint> All
    {
        get => s_all;
        set
        {
            s_all = value;
            Version++;
        }
    }

    /// <summary>Goes up whenever the breakpoints are replaced or edited, so documents built from them rebuild.</summary>
    public static int Version { get; private set; }

    public static void MarkChanged() => Version++;

    public static List<NamedBreakpoint> Defaults() =>
    [
        new() { Id = "Phone", Name = "Phone", Range = PaperUI.Breakpoint.Aspect(0, 0.95f), Tint = new Color(0.98f, 0.57f, 0.24f, 1f) },
        new() { Id = "Tablet", Name = "Tablet", Range = PaperUI.Breakpoint.Aspect(0.95f, 1.5f), Tint = new Color(0.2f, 0.83f, 0.6f, 1f) },
        new() { Id = "Ultrawide", Name = "Ultrawide", Range = PaperUI.Breakpoint.Aspect(2.2f), Tint = new Color(0.22f, 0.74f, 0.97f, 1f) },
    ];
}

/// <summary>
/// A designed tree of UI layers, with the fonts and images it names and the components its instances copy. A
/// <see cref="Screen"/> is what a <see cref="PaperSurface"/> plays, a <see cref="UIComponent"/> is a piece screens reuse.
/// </summary>
[MovedFrom("Prowl.Runtime")]
public abstract class UIAsset : Asset
{
    [Serializable]
    [MovedFrom("Prowl.Runtime")]
    public class NamedImage
    {
        public string Name = string.Empty;
        public Texture2D? Texture;
    }

    [Serializable]
    [MovedFrom("Prowl.Runtime")]
    public class NamedFont
    {
        public string Name = string.Empty;
        public FontAsset? Font;
        /// <summary>Draws characters the font a text layer uses lacks, such as another script or emoji.</summary>
        public bool Fallback;
    }

    public DesignNode Root = new(NodeKind.Frame, "Root");

    /// <summary>The variables this tree reads that the game feeds it. Screens share values by name.</summary>
    public List<Variable> Variables = [];

    public List<NamedImage> Images = [];
    public List<NamedFont> Fonts = [];

    /// <summary>The components instances in this tree copy, kept up to date by the designer.</summary>
    public List<UIComponent> Components = [];

    /// <summary>The screens Go to screen interactions in this tree open, kept up to date by the designer so they ship with it.</summary>
    public List<Screen> Links = [];

    [SerializeIgnore] private int _revision;
    [SerializeIgnore] private readonly string _memoryId = Guid.NewGuid().ToString();
    [SerializeIgnore] private readonly List<string> _linkTargets = [];

    [ThreadStatic] private static Stack<UIComponent>? s_pending;
    [ThreadStatic] private static HashSet<UIComponent>? s_seen;

    protected UIAsset(string name) : base(name) { }

    /// <summary>The id the document's screen has, and that Go to screen and a surface's history know it by: the asset's id, or one of its own when made in code.</summary>
    public string DesignId => IsFromDatabase ? AssetID.ToString() : _memoryId;

    /// <summary>Goes up whenever an editor changes the asset in place, so anything playing it outside play picks the change up.</summary>
    public int Revision => _revision;

    public void MarkChanged() => _revision++;

    /// <summary>
    /// Whether a referenced asset can be used, loading it first when it was read back as a reference not yet loaded.
    /// False for a missing asset.
    /// </summary>
    internal static bool Ready(Asset? asset)
    {
        if (asset.IsNotValid() || asset.IsMissing) return false;
        if (asset.IsFromDatabase && !asset.IsLoaded) asset.Load();
        return !asset.IsFromDatabase || asset.IsLoaded;
    }

    /// <summary>A number that changes whenever this asset, a component it uses or the project's breakpoints change.</summary>
    public int Fingerprint() => HashCode.Combine(_revision, ContentVersion, ScreenBreakpoints.Version, ComponentsFingerprint());

    /// <summary>A number that changes whenever a component this asset uses, directly or through others, changes.</summary>
    public int ComponentsFingerprint()
    {
        int hash = 0;
        s_pending ??= new Stack<UIComponent>();
        s_seen ??= [];
        s_pending.Clear();
        s_seen.Clear();
        foreach (UIComponent component in Components) s_pending.Push(component);
        while (s_pending.Count > 0)
        {
            UIComponent component = s_pending.Pop();
            if (ReferenceEquals(component, this) || !s_seen.Add(component) || !Ready(component)) continue;
            hash = HashCode.Combine(hash, component.Revision, component.ContentVersion);
            foreach (UIComponent inner in component.Components) s_pending.Push(inner);
        }
        return hash;
    }

    /// <summary>Every component this tree pulls in, directly or through other components, each once and loaded.</summary>
    public List<UIComponent> AllComponents() => AllComponents(out _);

    /// <summary>As <see cref="AllComponents()"/>, also saying whether any referenced component is missing.</summary>
    public List<UIComponent> AllComponents(out bool missing)
    {
        missing = false;
        var found = new List<UIComponent>();
        var pending = new Stack<UIComponent>();
        foreach (UIComponent component in Components) pending.Push(component);
        while (pending.Count > 0)
        {
            UIComponent component = pending.Pop();
            if (ReferenceEquals(component, this) || found.Contains(component)) continue;
            if (!Ready(component))
            {
                missing = true;
                continue;
            }
            found.Add(component);
            foreach (UIComponent inner in component.Components) pending.Push(inner);
        }
        return found;
    }

    /// <summary>
    /// The working document for this asset: its tree as the one screen, every component it uses, the project's
    /// breakpoints, its variables and those its components declare. A live document shares the asset's tree and
    /// variables, so editing one edits the other.
    /// </summary>
    public DesignDocument BuildDocument(bool live)
    {
        var doc = new DesignDocument();
        DesignNode root = live ? Root : Root.Clone(false);
        doc.Screens.Add(MakeScreen(root));
        if (live) doc.Variables = Variables;
        else foreach (Variable variable in Variables) doc.Variables.Add(variable.Clone());
        foreach (NamedBreakpoint breakpoint in ScreenBreakpoints.All) doc.Breakpoints.Add(breakpoint.Clone());
        List<UIComponent> components = AllComponents(out bool missing);
        foreach (UIComponent component in components)
        {
            doc.AddComponent(component, component.Root.Clone(false));
            foreach (Variable variable in component.Variables) doc.ComponentVariables.Add(variable.Clone());
        }
        doc.HasMissingComponents = missing;
        doc.Reindex();
        return doc;
    }

    /// <summary>Reads back what a live document changed outside the shared tree: the components its instances use and the screens it opens.</summary>
    public virtual void WriteBack(DesignDocument doc)
    {
        Root = doc.Screens[0].Root;
        Variables = doc.Variables;
        var used = new List<UIComponent>();
        foreach (DesignNode node in Root.Walk())
            if (node.SourceId != null && doc.OwnerOf(node.SourceId) is { } owner && !used.Contains(owner))
                used.Add(owner);
        // A component that failed to load still has instances here, so it stays referenced
        foreach (UIComponent component in Components)
            if (!used.Contains(component) && (component.IsNotValid() || component.IsMissing))
                used.Add(component);
        Components = used;
        UpdateLinks();
    }

    // Resolves Go to screen targets when the set of them changed, or one did not resolve last time
    private void UpdateLinks()
    {
        int count = 0;
        bool same = true;
        foreach (DesignNode node in Root.Walk())
            foreach (Interaction interaction in node.Interactions)
            {
                if (interaction.Action != InteractionAction.NavigateTo || string.IsNullOrEmpty(interaction.Target)) continue;
                same &= count < _linkTargets.Count && _linkTargets[count] == interaction.Target;
                count++;
            }
        if (same && count == _linkTargets.Count && !_linksMissing && Links.TrueForAll(l => l.IsValid())) return;

        _linkTargets.Clear();
        _linksMissing = false;
        var links = new List<Screen>();
        foreach (DesignNode node in Root.Walk())
            foreach (Interaction interaction in node.Interactions)
            {
                if (interaction.Action != InteractionAction.NavigateTo || string.IsNullOrEmpty(interaction.Target)) continue;
                _linkTargets.Add(interaction.Target);
                if (!Guid.TryParse(interaction.Target, out Guid id) || id == AssetID) continue;
                if (AssetDatabase.Get<Screen>(id) is { } target && target.IsValid())
                {
                    if (!links.Contains(target)) links.Add(target);
                }
                else _linksMissing = true;
            }
        Links = links;
    }

    [SerializeIgnore] private bool _linksMissing;

    protected abstract DesignScreen MakeScreen(DesignNode root);

    /// <summary>The names of every event the tree's interactions send, in order.</summary>
    public List<string> EventNames()
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (DesignNode node in Root.Walk())
            foreach (Interaction interaction in node.Interactions)
                if (interaction.Action == InteractionAction.Event && !string.IsNullOrEmpty(interaction.Target))
                    names.Add(interaction.Target);
        foreach (UIComponent component in AllComponents())
            foreach (DesignNode node in component.Root.Walk())
                foreach (Interaction interaction in node.Interactions)
                    if (interaction.Action == InteractionAction.Event && !string.IsNullOrEmpty(interaction.Target))
                        names.Add(interaction.Target);
        return [.. names];
    }

    /// <summary>The fonts and images by name, this asset's over its components', the default font standing in for any missing.</summary>
    public DesignAssets BuildAssets()
    {
        var assets = new DesignAssets { DefaultFont = FontAsset.LoadDefault().FontFile };
        List<UIComponent> components = AllComponents();
        for (int i = components.Count - 1; i >= 0; i--) AddTables(components[i], assets);
        AddTables(this, assets);
        return assets;
    }

    private static void AddTables(UIAsset source, DesignAssets assets)
    {
        foreach (NamedFont font in source.Fonts)
            if (Ready(font.Font) && font.Font!.FontFile is { } file)
            {
                assets.Fonts[font.Name] = file;
                if (font.Fallback && !assets.Fallbacks.Contains(file)) assets.Fallbacks.Add(file);
            }
        foreach (NamedImage image in source.Images)
            if (Ready(image.Texture))
                assets.Images[image.Name] = new ImageAsset(image.Texture!, (int)image.Texture!.Width, (int)image.Texture.Height);
    }
}

/// <summary>One designed UI screen, the asset a <see cref="PaperSurface"/> plays. Go to screen interactions open other screens.</summary>
[CreateAssetMenu("Screen", Extension = ".screen", Order = 1250)]
[MovedFrom("Prowl.Runtime")]
public sealed class Screen : UIAsset
{
    public float ReferenceWidth = 1920;
    public float ReferenceHeight = 1080;
    public ScaleMode ScaleMode = ScaleMode.ScaleWithScreen;

    /// <summary>0 matches the reference width, 1 matches the reference height, values between blend.</summary>
    public float Match = 0.5f;

    public Screen() : base("Screen") { }

    /// <summary>The id interactions and the surface's history know this screen by.</summary>
    public string ScreenId => DesignId;

    protected override DesignScreen MakeScreen(DesignNode root) => new()
    {
        Id = ScreenId,
        Name = Name,
        Root = root,
        ReferenceWidth = ReferenceWidth,
        ReferenceHeight = ReferenceHeight,
        ScaleMode = ScaleMode,
        Match = Match,
    };

    public override void WriteBack(DesignDocument doc)
    {
        base.WriteBack(doc);
        DesignScreen screen = doc.Screens[0];
        ReferenceWidth = screen.ReferenceWidth;
        ReferenceHeight = screen.ReferenceHeight;
        ScaleMode = screen.ScaleMode;
        Match = screen.Match;
    }

    /// <summary>This screen and every screen reachable from it through Go to screen, in it or in its components, each once and loaded.</summary>
    public List<Screen> Reachable()
    {
        var found = new List<Screen>();
        var pending = new Stack<Screen>();
        pending.Push(this);
        while (pending.Count > 0)
        {
            Screen screen = pending.Pop();
            if (found.Contains(screen) || !Ready(screen)) continue;
            found.Add(screen);
            foreach (Screen link in screen.Links) pending.Push(link);
            foreach (UIComponent component in screen.AllComponents())
                foreach (Screen link in component.Links) pending.Push(link);
        }
        return found;
    }
}

/// <summary>A reusable piece of UI. Instances placed in screens and other components follow every change made to it.</summary>
[CreateAssetMenu("UI Component", Extension = ".uicomponent", Order = 1251)]
[MovedFrom("Prowl.Runtime")]
public sealed class UIComponent : UIAsset
{
    public UIComponent() : base("UI Component")
    {
        Root.IsComponent = true;
        Root.Set(P.Width, UnitValue.Pixels(240)).Set(P.Height, UnitValue.Pixels(64));
    }

    // The component's own size stands in for a screen's, at one canvas pixel per design pixel
    protected override DesignScreen MakeScreen(DesignNode root)
    {
        root.IsComponent = true;
        return new DesignScreen
        {
            Id = DesignId,
            Name = Name,
            Root = root,
            ReferenceWidth = Size(root.Get<UnitValue>(P.Width), 240),
            ReferenceHeight = Size(root.Get<UnitValue>(P.Height), 64),
            ScaleMode = ScaleMode.ConstantPixelSize,
        };
    }

    private static float Size(UnitValue value, float fallback) => value.IsPixels && value.Px > 0 && value.Px < 100000 ? value.Px : fallback;
}
