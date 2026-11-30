// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Runtime.GUI.Designs;
using Prowl.Runtime.Resources;

namespace Prowl.Runtime.GUI;

/// <summary>
/// A layer of the screen a <see cref="PaperSurface"/> is playing, for changing what it shows from code: hide or show it,
/// set its text, image or any property, or copy it to fill a list, a hidden first child making a handy template. Changes
/// apply to what the surface plays, never to the Screen asset, and last until the screen changes or the asset is edited,
/// after which <see cref="IsValid"/> is false and the handle does nothing.
/// </summary>
public sealed class UILayer
{
    private readonly PaperSurface _surface;
    private readonly DesignNode _node;

    internal UILayer(PaperSurface surface, DesignNode node)
    {
        _surface = surface;
        _node = node;
    }

    /// <summary>The layer's data, for anything the handle does not cover. Changes to it show the next frame.</summary>
    public DesignNode Node => _node;

    public string Name => _node.Name;

    /// <summary>Whether the layer is still part of what the surface plays.</summary>
    public bool IsValid => _surface.TryPlaying(out DesignDocument? document, out _, out _) && ReferenceEquals(document.FindNode(_node.Id), _node);

    public UILayer? Parent => _node.Parent is { } parent && IsValid ? new UILayer(_surface, parent) : null;

    public IReadOnlyList<UILayer> Children
    {
        get
        {
            var children = new List<UILayer>(_node.Children.Count);
            if (IsValid)
                foreach (DesignNode child in _node.Children) children.Add(new UILayer(_surface, child));
            return children;
        }
    }

    /// <summary>
    /// A layer below this one by its path of names, such as "Panel/Title". Each name is looked for among the children
    /// first, then anywhere deeper. Null when there is none.
    /// </summary>
    public UILayer? Find(string path)
    {
        if (!IsValid) return null;
        DesignNode? node = _node;
        foreach (string name in path.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            node = Child(node, name);
            if (node == null) return null;
        }
        return new UILayer(_surface, node);
    }

    /// <summary>Every layer below this one with the given name, in tree order.</summary>
    public List<UILayer> FindAll(string name)
    {
        var found = new List<UILayer>();
        if (!IsValid) return found;
        foreach (DesignNode node in _node.Walk())
            if (node != _node && node.Name == name) found.Add(new UILayer(_surface, node));
        return found;
    }

    private static DesignNode? Child(DesignNode parent, string name)
    {
        foreach (DesignNode child in parent.Children)
            if (child.Name == name) return child;
        foreach (DesignNode node in parent.Walk())
            if (node != parent && node.Name == name) return node;
        return null;
    }

    /// <summary>Whether the layer shows, the same switch Show, Hide and Toggle interactions use, so showing it plays its appear animation.</summary>
    public bool Visible
    {
        get => IsValid && _surface.TryPlaying(out _, out UiRuntime? runtime, out _) && runtime.IsVisible(_node);
        set
        {
            if (!IsValid || !_surface.TryPlaying(out _, out UiRuntime? runtime, out _)) return;
            bool now = runtime.IsVisible(_node);
            runtime.Visibility[_node.Id] = value;
            if (value && !now) runtime.ShownAt[_node.Id] = float.NaN;
        }
    }

    /// <summary>The text a text layer shows, or what is typed in an input. Variable placeholders like {score} still fill in.</summary>
    public string Text
    {
        get
        {
            if (!IsValid) return string.Empty;
            if (_node.Kind == NodeKind.Input && _surface.TryPlaying(out _, out UiRuntime? runtime, out _) && runtime.Inputs.TryGetValue(_node.Id, out string? typed))
                return typed;
            return _node.Get<string>(P.Text);
        }
        set
        {
            if (!IsValid) return;
            if (_node.Kind == NodeKind.Input && _surface.TryPlaying(out _, out UiRuntime? runtime, out _)) runtime.Inputs[_node.Id] = value;
            else Set(P.Text, value);
        }
    }

    /// <summary>The name of the image an image layer shows, from the screen's images or ones given through <see cref="SetImage"/>.</summary>
    public string Image
    {
        get => _node.Get<string>(_node.Kind == NodeKind.Image ? P.Image : P.BackgroundImage);
        set => Set(_node.Kind == NodeKind.Image ? P.Image : P.BackgroundImage, value);
    }

    /// <summary>Shows a texture loaded at runtime, on an image layer or as any other layer's fill image.</summary>
    public void SetImage(Texture2D texture)
    {
        if (texture.IsNotValid() || !IsValid || !_surface.TryPlaying(out _, out _, out DesignAssets? assets)) return;
        string name = "$code/" + texture.InstanceID;
        List<string>? dead = null;
        foreach ((string key, ImageAsset image) in assets.Images)
            if (key.StartsWith("$code/", StringComparison.Ordinal) && image.Texture is Texture2D old && old.IsNotValid()) (dead ??= []).Add(key);
        if (dead != null) foreach (string key in dead) assets.Images.Remove(key);
        assets.Images[name] = new ImageAsset(texture, (int)texture.Width, (int)texture.Height);
        Image = name;
    }

    /// <summary>A property's value as set on the layer, before state and breakpoint styles apply.</summary>
    public T Get<T>(P property) => _node.Get<T>(property);

    /// <summary>
    /// Sets a property on the layer, converting numbers and colours to the type it stores and throwing for a value it
    /// cannot take. Hover, press and breakpoint styles set in the designer still apply over it.
    /// </summary>
    public UILayer Set(P property, object value)
    {
        object coerced = Props.Coerce(property, value);
        if (IsValid) _node.Set(property, coerced);
        return this;
    }

    /// <summary>Sets a variable declared on this layer or one above it, so each copy of a template keeps its own values.</summary>
    public void SetVariable(string name, object value)
    {
        if (IsValid && _surface.TryPlaying(out DesignDocument? document, out UiRuntime? runtime, out _)) runtime.Variables.Set(document, _node, name, value);
    }

    public object? GetVariable(string name)
        => IsValid && _surface.TryPlaying(out DesignDocument? document, out UiRuntime? runtime, out _) ? runtime.Variables.Get(document, _node, name) : null;

    /// <summary>Where the layer sits among its siblings, 0 first.</summary>
    public int SiblingIndex
    {
        get => _node.Parent?.Children.IndexOf(_node) ?? 0;
        set
        {
            if (_node.Parent is not { } parent || !IsValid) return;
            parent.Children.Remove(_node);
            parent.Children.Insert(Math.Clamp(value, 0, parent.Children.Count), _node);
        }
    }

    /// <summary>
    /// A copy of the layer and everything in it, placed right after it, or at the end of <paramref name="parent"/> when
    /// given. The copy gets new ids, so its state and variables are its own. Null for the screen's top layer.
    /// </summary>
    public UILayer? Clone(UILayer? parent = null)
    {
        if (!_surface.TryPlaying(out DesignDocument? document, out _, out _) || !IsValid) return null;
        DesignNode? target = parent?._node ?? _node.Parent;
        if (target == null) return null;
        DesignNode copy = _node.CloneFresh();
        target.Add(copy, parent == null ? target.Children.IndexOf(_node) + 1 : -1);
        document.IndexSubtree(copy);
        return new UILayer(_surface, copy);
    }

    /// <summary>Takes the layer out of what the surface plays. The screen's top layer stays.</summary>
    public void Remove()
    {
        if (_node.Parent is not { } parent || !_surface.TryPlaying(out DesignDocument? document, out _, out _) || !IsValid) return;
        parent.Children.Remove(_node);
        _node.Parent = null;
        document.UnindexSubtree(_node);
        _surface.Forget(_node);
    }

    public override string ToString() => Name;
}
