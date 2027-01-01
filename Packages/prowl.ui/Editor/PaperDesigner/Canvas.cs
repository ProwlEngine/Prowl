// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Runtime;
using Prowl.Runtime.GUI.Designs;
using Prowl.Vector;

using Color = Prowl.Vector.Color;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.PaperDesigner;

internal enum DragMode { None, Pending, Move, Resize, Marquee, Draw, Pan }

internal sealed partial class Designer
{
    private sealed class DeviceView
    {
        public Device Device;
        public readonly RenderPass Pass = new();
        public float WorldX, WorldY;
        /// <summary>Top left of the device on screen, which is also where its root sits in layout space.</summary>
        public Float2 Origin;
        public float Zoom;
        public float Scale => Pass.UiScale * Zoom;

        public Float2 ToScreen(Float2 p) => Origin + (p - Origin) * Scale;
        public Float2 ToLayout(Float2 s) => Origin + (s - Origin) / Scale;
        public Rect ToScreen(Rect r) => new(ToScreen(r.Min), ToScreen(r.Max));
        public Rect ScreenRect => new(Origin.X, Origin.Y, Origin.X + Device.Width * Zoom, Origin.Y + Device.Height * Zoom);
    }

    private readonly List<DeviceView> _views = new();
    private readonly DeviceView _previewView = new();
    private float _zoom = 0.3f;
    private Float2 _pan = new(60, 60);
    private bool _needsFit = true;
    private Rect _viewport;
    private int _viewportId;
    private bool _showPadding = true;
    private bool _snapping = true;
    private bool _animateInEditor = true;
    private bool _scrollPans;
    private bool _showSafeArea = true;
    private float _appearStart = float.NaN;
    private Device _activeDevice;

    private DragMode _drag;
    private PaperMouseBtn _dragButton;
    private Float2 _dragStart;
    private DeviceView _dragView;
    private readonly Dictionary<string, Rect> _dragRects = new();
    private DesignNode _dragNode;
    private int _handle = -1;
    private Float2 _panStart;
    private DesignNode _dropParent;
    private int _dropIndex = -1;
    private Rect _dropLine;
    private DesignNode _hover;
    private DeviceView _hoverView;
    private readonly List<(Float2 a, Float2 b)> _guides = new();
    private const float LabelGap = 28;
    private string _textEditId;
    private int _textEditFocus;
    private Rect _textEditRect;

    /// <summary>The device edits are measured in: the last one interacted with, unless it does not match the breakpoint being edited.</summary>
    private DeviceView ActiveView
    {
        get
        {
            if (_views.Count == 0) return null;
            var view = _views.FirstOrDefault(v => v.Device == _activeDevice) ?? _views[0];
            if (_editBreakpoint == null || view.Pass.MatchedBreakpoints.Contains(_editBreakpoint)) return view;
            return _views.FirstOrDefault(v => v.Pass.MatchedBreakpoints.Contains(_editBreakpoint)) ?? view;
        }
    }

    private DesignNode Find(string id)
    {
        return Doc.FindNode(id);
    }

    private bool Ctrl => _ui.IsKeyDown(PaperKey.LeftControl) || _ui.IsKeyDown(PaperKey.RightControl);
    private bool Shift => _ui.IsKeyDown(PaperKey.LeftShift) || _ui.IsKeyDown(PaperKey.RightShift);
    private bool Alt => _ui.IsKeyDown(PaperKey.LeftAlt) || _ui.IsKeyDown(PaperKey.RightAlt);

    #region Viewport

    private void CanvasArea()
    {
        var viewport = _ui.Box("viewport").Width(UnitValue.Stretch()).Height(UnitValue.Stretch()).Clip()
            .OnPostLayout((h, r) => _viewport = r);
        _viewportId = viewport.Handle.Data.ID;

        using (viewport.Enter())
        {
            if (_preview) PreviewCanvas();
            else DesignCanvas();
        }
    }

    private void LayoutViews()
    {
        int shown = 0;
        float x = 0;
        foreach (var device in CanvasDevices)
        {
            if (!device.Shown) continue;
            if (_views.Count <= shown) _views.Add(new DeviceView());
            var view = _views[shown++];
            view.Device = device;
            view.WorldX = x;
            view.WorldY = 0;
            view.Zoom = _zoom;
            view.Pass.UiScale = Screen.ScaleFor(device.Width, device.Height);
            view.Origin = _viewport.Min + _pan + new Float2(x, 0) * _zoom;
            x += device.Width + 160;
        }
        _views.RemoveRange(shown, _views.Count - shown);
    }

    private void DesignCanvas()
    {
        LayoutViews();
        if (_needsFit && _viewport.Size.X > 0)
        {
            ZoomToFit();
            _needsFit = false;
            LayoutViews();
        }

        UpdateHover();
        HandleCanvasInput();
        LayoutViews();

        var screen = Screen;
        var active = ActiveView;
        for (int i = 0; i < _views.Count; i++)
        {
            var view = _views[i];
            var pass = view.Pass;
            pass.Design = true;
            pass.Animate = _animateInEditor;
            pass.Screen = screen;
            pass.Runtime = null;
            pass.Variables = _designVariables;
            pass.DeviceWidth = view.Device.Width;
            pass.DeviceHeight = view.Device.Height;
            pass.Safe = SafeInsets(view.Device, pass.UiScale);
            pass.AppearStart = _appearStart;
            pass.ForcedNode = _editState != UiState.Normal ? Primary?.Id : null;
            pass.ForcedState = _editState;
            pass.EditingText = view == active ? _textEditId : null;
            pass.Selected.Clear();
            pass.Selected.UnionWith(_selection);
            pass.TrackTransforms.Clear();
            pass.TrackTransforms.UnionWith(_selection);
            if (_hover != null) pass.TrackTransforms.Add(_hover.Id);
            foreach (var id in pass.Transforms.Keys.Where(k => !pass.TrackTransforms.Contains(k)).ToList())
                pass.Transforms.Remove(id);

            var device = _ui.Box("device", i)
                .PositionType(PositionType.SelfDirected)
                .AnchorLeft(view.Origin.X - _viewport.Min.X).AnchorTop(view.Origin.Y - _viewport.Min.Y)
                .Width(view.Device.Width).Height(view.Device.Height)
                .Scale(_zoom).TransformOrigin(0, 0)
                .Clip().IsolateLayers()
                .IsNotInteractable();
            using (device.Enter())
                _renderer.RenderScreen(_ui, Doc, pass);
        }

        TextEditor();

        var overlay = _ui.Box("overlay").PositionType(PositionType.SelfDirected).AnchorLeft(0).AnchorTop(0)
            .Width(UnitValue.Percentage(100)).Height(UnitValue.Percentage(100))
            .IsNotInteractable();
        var oh = overlay.Handle;
        _ui.DrawForeground(ref oh, DrawOverlay);

        CanvasCursor();
    }

    private readonly Device _componentDevice = new() { Name = "Component" };
    private readonly List<Device> _componentDevices = new();
    private DesignDocument _previewDoc;
    private DesignRenderer _previewRenderer;
    private string _previewDocId;

    /// <summary>The devices the canvas shows: the designer's, or for a component one frame at the component's own size.</summary>
    private List<Device> CanvasDevices
    {
        get
        {
            if (!EditingComponent) return Doc.Devices;
            var root = Screen.Root;
            UnitValue w = root.Get<UnitValue>(P.Width), h = root.Get<UnitValue>(P.Height);
            _componentDevice.Width = w.IsPixels && w.Px > 0 ? w.Px : 240;
            _componentDevice.Height = h.IsPixels && h.Px > 0 ? h.Px : 64;
            _componentDevice.Shown = true;
            if (_componentDevices.Count == 0) _componentDevices.Add(_componentDevice);
            return _componentDevices;
        }
    }

    /// <summary>The document and renderer the preview shows: this one, or another Screen asset a Go to screen opened.</summary>
    private (DesignDocument Doc, DesignRenderer Renderer) PreviewTarget()
    {
        if (_runtime.ScreenId == Screen.Id) return (Doc, _renderer);
        if (_previewDocId != _runtime.ScreenId)
        {
            var screen = FindScreenAsset(_runtime.ScreenId);
            if (screen.IsNotValid())
            {
                _runtime.ScreenId = Screen.Id;
                return (Doc, _renderer);
            }
            _previewDocId = _runtime.ScreenId;
            _previewDoc = screen.BuildDocument(live: false);
            ComponentSync.Sync(_previewDoc);
            _previewDoc.Reindex();
            _previewRenderer = new DesignRenderer(screen.BuildAssets());
        }
        return (_previewDoc, _previewRenderer);
    }

    private void PreviewCanvas()
    {
        var (previewDoc, previewRenderer) = PreviewTarget();
        var devices = CanvasDevices;
        var device = devices[Math.Clamp(_previewDevice, 0, devices.Count - 1)];
        var view = _previewView;
        view.Device = device;
        float fit = MathF.Min((_viewport.Size.X - 80) / device.Width, (_viewport.Size.Y - 80) / device.Height);
        fit = MathF.Max(0.05f, MathF.Min(1f, fit));
        view.Zoom = fit;
        view.Origin = _viewport.Min + (_viewport.Size - new Float2(device.Width, device.Height) * fit) * 0.5f;

        var pass = view.Pass;
        pass.Design = false;
        pass.Animate = true;
        pass.Screen = previewDoc.Screens[0];
        pass.Runtime = _runtime;
        pass.Variables = _runtime.Variables;
        pass.DeviceWidth = device.Width;
        pass.DeviceHeight = device.Height;
        pass.Safe = SafeInsets(device, pass.Screen.ScaleFor(device.Width, device.Height));
        pass.ForcedNode = null;

        var box = _ui.Box("previewDevice")
            .PositionType(PositionType.SelfDirected)
            .AnchorLeft(view.Origin.X - _viewport.Min.X).AnchorTop(view.Origin.Y - _viewport.Min.Y)
            .Width(device.Width).Height(device.Height)
            .Scale(fit).TransformOrigin(0, 0)
            .Clip().IsolateLayers()
            .BoxShadow(0, 20, 60, 0, Color32.FromArgb(150, 0, 0, 0));
        using (box.Enter())
            previewRenderer.RenderScreen(_ui, previewDoc, pass);

        string title = $"{pass.Screen.Name}  |  {device.Name} {device.Width:0}x{device.Height:0}  |  UI scale {pass.UiScale:0.00}";
        _ui.Box("previewLabel").PositionType(PositionType.SelfDirected)
            .AnchorLeft(view.Origin.X - _viewport.Min.X).AnchorTop(MathF.Max(4, view.Origin.Y - _viewport.Min.Y - 26))
            .Width(UnitValue.Auto).Height(20)
            .Text(title, UiFont).FontSize(Fs(12)).TextColor(T.Ink.C300).IsNotInteractable();
    }

    #endregion

    private static Float4 SafeInsets(Device d, float uiScale) =>
        new Float4(d.SafeLeft, d.SafeTop, d.SafeRight, d.SafeBottom) / MathF.Max(0.01f, uiScale);

    #region Zoom

    private void SetZoom(float zoom, Float2? around = null)
    {
        zoom = Math.Clamp(zoom, 0.02f, 8f);
        var pivot = around ?? (_viewport.Min + _viewport.Size * 0.5f);
        var world = (pivot - _viewport.Min - _pan) / _zoom;
        _zoom = zoom;
        _pan = pivot - _viewport.Min - world * _zoom;
    }

    private void FitWorld(Rect world, float margin)
    {
        if (world.Size.X <= 0 || world.Size.Y <= 0 || _viewport.Size.X <= 0) return;
        float zoom = MathF.Min((_viewport.Size.X - margin * 2) / world.Size.X, (_viewport.Size.Y - margin * 2) / world.Size.Y);
        _zoom = Math.Clamp(zoom, 0.02f, 8f);
        var center = world.Min + world.Size * 0.5f;
        _pan = _viewport.Size * 0.5f - center * _zoom;
    }

    private void ZoomToFit()
    {
        if (_preview) return;
        float x = 0, maxH = 0;
        foreach (var d in CanvasDevices.Where(d => d.Shown))
        {
            x += d.Width + 160;
            maxH = MathF.Max(maxH, d.Height);
        }
        if (x <= 0) return;
        FitWorld(new Rect(0, -LabelGap / MathF.Max(_zoom, 0.05f), x - 160, maxH), 48);
    }

    private void ZoomToSelection()
    {
        var view = ActiveView;
        if (view == null || _selection.Count == 0) { ZoomToFit(); return; }
        Rect? bounds = null;
        foreach (var n in Selected)
            if (view.Pass.Layouts.TryGetValue(n.Id, out var l))
                bounds = bounds == null ? l.Rect : UnionRect(new[] { bounds.Value, l.Rect });
        if (bounds == null) return;
        var b = bounds.Value;
        Float2 ToWorld(Float2 p) => new Float2(view.WorldX, view.WorldY) + (p - view.Origin) * view.Pass.UiScale;
        FitWorld(new Rect(ToWorld(b.Min), ToWorld(b.Max)), 120);
    }

    private static Rect UnionRect(IEnumerable<Rect> rects)
    {
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var r in rects)
        {
            minX = MathF.Min(minX, r.Min.X);
            minY = MathF.Min(minY, r.Min.Y);
            maxX = MathF.Max(maxX, r.Max.X);
            maxY = MathF.Max(maxY, r.Max.Y);
        }
        return minX > maxX ? default : new Rect(minX, minY, maxX, maxY);
    }

    #endregion

    #region Picking

    private bool CanvasHovered => _ui.IsElementHovered(_viewportId) && _viewport.Contains(_ui.PointerPos);

    /// <summary>The deepest unlocked node under a screen point, and the device it was found in.</summary>
    private DesignNode HitDeepest(Float2 s, out DeviceView view)
    {
        for (int v = _views.Count - 1; v >= 0; v--)
        {
            view = _views[v];
            if (!view.ScreenRect.Contains(s)) continue;
            var p = view.ToLayout(s);
            var order = view.Pass.PaintOrder;
            for (int i = order.Count - 1; i >= 1; i--)
            {
                var node = Find(order[i]);
                if (node == null || IsLocked(node)) continue;
                if (view.Pass.Layouts.TryGetValue(node.Id, out var l) && l.Rect.Contains(p) && l.Rect.Size.X > 0 && !ClippedAway(node, p, view))
                    return node;
            }
            return Screen.Root;
        }
        view = null;
        return null;
    }

    /// <summary>True when a clipping ancestor hides the point, so the node isn't really there to click.</summary>
    private bool ClippedAway(DesignNode node, Float2 p, DeviceView view)
    {
        for (var a = node.Parent; a != null; a = a.Parent)
            if (InView<bool>(a, P.Clip, view) && view.Pass.Layouts.TryGetValue(a.Id, out var al) && !al.Rect.Contains(p))
                return true;
        return false;
    }

    private static bool IsLocked(DesignNode node)
    {
        for (var n = node; n != null; n = n.Parent)
            if (n.Locked) return true;
        return false;
    }

    /// <summary>
    /// Figma style scoping: a click picks the deepest layer whose parent is the screen root or an
    /// ancestor of something already selected, so clicks stay at the level being worked on.
    /// Deep picks the exact layer. Entering also accepts children of the selection, for double click.
    /// </summary>
    private DesignNode Pick(Float2 s, out DeviceView view, bool deep = false, bool entering = false)
    {
        var hit = HitDeepest(s, out view);
        if (hit == null || hit.Parent == null || deep) return hit;

        var contexts = new HashSet<DesignNode> { Screen.Root };
        foreach (var sel in Selected)
        {
            for (var n = sel.Parent; n != null; n = n.Parent) contexts.Add(n);
            if (entering) contexts.Add(sel);
        }

        for (var n = hit; n != null; n = n.Parent)
            if (n.Parent != null && contexts.Contains(n.Parent))
                return n;
        return hit;
    }

    private void UpdateHover()
    {
        _hover = null;
        _hoverView = null;
        if (!CanvasHovered || _drag is DragMode.Pan or DragMode.Resize) return;
        if (_drag == DragMode.Move)
        {
            _hover = DropContainerAt(_ui.PointerPos, out _hoverView);
            return;
        }
        var node = Pick(_ui.PointerPos, out _hoverView, Ctrl);
        _hover = node?.Parent == null ? null : node;
    }

    private DesignNode DropContainerAt(Float2 s, out DeviceView view)
    {
        view = null;
        for (int v = _views.Count - 1; v >= 0; v--)
        {
            var candidate = _views[v];
            if (!candidate.ScreenRect.Contains(s)) continue;
            view = candidate;
            var p = candidate.ToLayout(s);
            var order = candidate.Pass.PaintOrder;
            for (int i = order.Count - 1; i >= 0; i--)
            {
                var node = Find(order[i]);
                if (node == null || !node.IsContainer || node.IsInstance || IsLocked(node) && node.Parent != null) continue;
                if (_dragRects.ContainsKey(node.Id) || _dragRects.Keys.Any(id => Find(id)?.IsAncestorOf(node) == true)) continue;
                if (candidate.Pass.Layouts.TryGetValue(node.Id, out var l) && l.Rect.Contains(p))
                    return node;
            }
            return Screen.Root;
        }
        return null;
    }

    #endregion

    #region Input

    private void HandleCanvasInput()
    {
        var mouse = _ui.PointerPos;
        bool spaceHeld = _ui.IsKeyDown(PaperKey.Space) && !_ui.WantsCaptureKeyboard;

        if (CanvasHovered && _ui.PointerWheel != 0 && _drag == DragMode.None)
        {
            bool zoom = _scrollPans ? Ctrl : !(Shift || Ctrl);
            if (zoom) SetZoom(_zoom * MathF.Pow(1.15f, _ui.PointerWheel), mouse);
            else if (Shift) _pan.X += _ui.PointerWheel * 60;
            else _pan.Y += _ui.PointerWheel * 60;
        }

        var preset = DragDrop.AcceptDrop<PresetPayload>(CanvasHovered);
        if (preset != null)
        {
            var container = DropContainerAt(mouse, out var dropView);
            if (dropView != null)
            {
                _activeDevice = dropView?.Device;
                if (preset.Create() is { } made) InsertPreset(made, container, mouse);
            }
        }

        // UI Components dragged from the Project panel are placed where they are let go
        if (DragDrop.Payload is AssetDragPayload { AssetType: { } type } && typeof(UIComponent).IsAssignableFrom(type)
            && DragDrop.AcceptDrop<AssetDragPayload>(CanvasHovered) is { } assets)
        {
            var container = DropContainerAt(mouse, out var dropView);
            if (dropView != null)
            {
                _activeDevice = dropView.Device;
                foreach (Guid guid in assets.AssetGuids)
                    if (AssetDatabase.Load<UIComponent>(guid) is { } component && NewInstance(component) is { } instance)
                        InsertPreset(instance, container, mouse);
            }
        }

        if (_textEditId != null && (_ui.IsPointerPressed(PaperMouseBtn.Left) || _ui.IsPointerPressed(PaperMouseBtn.Right)))
        {
            if (_textEditRect.Contains(mouse)) return;
            EndTextEdit();
        }

        if (_drag == DragMode.None && CanvasHovered)
        {
            if (_ui.IsPointerPressed(PaperMouseBtn.Left) || _ui.IsPointerPressed(PaperMouseBtn.Right)) _ui.ClearFocus();
            if (_ui.IsPointerPressed(PaperMouseBtn.Middle) || (_ui.IsPointerPressed(PaperMouseBtn.Left) && (spaceHeld || _tool == Tool.Hand)))
                BeginDrag(DragMode.Pan, _ui.IsPointerPressed(PaperMouseBtn.Middle) ? PaperMouseBtn.Middle : PaperMouseBtn.Left);
            else if (_ui.IsPointerPressed(PaperMouseBtn.Right))
                OpenCanvasMenu(mouse);
            else if (_ui.IsPointerDoubleClick(PaperMouseBtn.Left) && _tool == Tool.Select)
                OnDoubleClick(mouse);
            else if (_ui.IsPointerPressed(PaperMouseBtn.Left))
                OnPress(mouse);
        }

        if (_drag == DragMode.None) return;

        if (!_ui.IsPointerDown(_dragButton))
        {
            EndDrag(mouse);
            return;
        }

        var total = mouse - _dragStart;
        switch (_drag)
        {
            case DragMode.Pan:
                _pan = _panStart + total;
                break;
            case DragMode.Pending:
                if (Float2.Length(total) > 4)
                {
                    if (_selection.Count > 0 && _dragNode != null) StartMove();
                    else _drag = DragMode.Marquee;
                }
                break;
            case DragMode.Move: UpdateMove(mouse); break;
            case DragMode.Resize: UpdateResize(mouse); break;
        }
    }

    private bool _dragRecorded;

    private void BeginDrag(DragMode mode, PaperMouseBtn button = PaperMouseBtn.Left)
    {
        _dragRecorded = false;
        _drag = mode;
        _dragButton = button;
        _dragStart = _ui.PointerPos;
        _panStart = _pan;
        _guides.Clear();
        _dropParent = null;
        _dropIndex = -1;
    }

    private void CancelDrag()
    {
        if (_dragRecorded && _edit != null) Undo.RevertAllInCurrentGroup();
        _dragRecorded = false;
        _drag = DragMode.None;
        _guides.Clear();
        _dropParent = null;
    }

    private void OnPress(Float2 mouse)
    {
        if (_tool is Tool.Frame or Tool.Rectangle or Tool.Text or Tool.Image or Tool.Input)
        {
            BeginDrag(DragMode.Draw);
            _dragView = ViewAt(mouse);
            if (_dragView != null) _activeDevice = _dragView.Device;
            return;
        }

        int handle = HandleAt(mouse, out var handleView);
        if (handle >= 0)
        {
            BeginDrag(DragMode.Resize);
            _dragView = handleView;
            _activeDevice = handleView?.Device;
            _handle = handle;
            _dragNode = Primary;
            CaptureDragRects(new[] { _dragNode });
            return;
        }

        var node = Pick(mouse, out var view, Ctrl);
        BeginDrag(DragMode.Pending);
        _dragView = view;
        if (view != null) _activeDevice = view?.Device;

        if (node == null || node.Parent == null)
        {
            if (!Shift) _selection.Clear();
            _dragNode = null;
            return;
        }

        if (Shift) Select(node, true);
        else if (!IsSelected(node)) Select(node);
        _dragNode = IsSelected(node) ? node : null;
    }

    private void OnDoubleClick(Float2 mouse)
    {
        var node = Pick(mouse, out var view, false, true);
        if (node == null || node.Parent == null) return;
        if (node.Kind == NodeKind.Text && view != null)
        {
            _activeDevice = view?.Device;
            StartTextEdit(node);
            return;
        }
        Select(node);
        if (node.Kind is NodeKind.Input) _focusText = true;
    }

    private void StartTextEdit(DesignNode node)
    {
        Select(node);
        _textEditId = node.Id;
        _textEditFocus = 2;
    }

    private void EndTextEdit()
    {
        _textEditId = null;
        _ui.ClearFocus();
    }

    /// <summary>Edits a text layer in place: a text area laid over the layer at its on screen size.</summary>
    private void TextEditor()
    {
        var node = Find(_textEditId);
        var view = ActiveView;
        if (node == null || view == null || !IsSelected(node))
        {
            _textEditId = null;
            return;
        }
        if (!view.Pass.Layouts.TryGetValue(node.Id, out var l)) return;

        var r = ScreenBounds(view, node.Id, l.Content);
        _textEditRect = r;
        float scale = view.Scale;
        var settings = ElementBuilder.TextInputSettings.Default;
        settings.Font = _assets.Font(Value<string>(node, P.Font));
        settings.TextColor = Value<Color>(node, P.TextColor);
        settings.DoWrap = Value<Prowl.Scribe.TextWrapMode>(node, P.TextWrap) != Prowl.Scribe.TextWrapMode.NoWrap;

        float fontSize = Value<float>(node, P.FontSize) * scale;
        var layout = Prowl.Scribe.TextLayoutSettings.Default;
        layout.Font = settings.Font;
        layout.PixelSize = fontSize;
        layout.LetterSpacing = Value<float>(node, P.LetterSpacing) * scale;
        layout.WordSpacing = Value<float>(node, P.WordSpacing) * scale;
        layout.LineHeight = Value<float>(node, P.LineHeight);
        layout.Quality = Value<Prowl.Scribe.FontQuality>(node, P.TextQuality);
        layout.WrapMode = settings.DoWrap ? Prowl.Scribe.TextWrapMode.Wrap : Prowl.Scribe.TextWrapMode.NoWrap;
        layout.MaxWidth = settings.DoWrap ? r.Size.X : float.MaxValue;
        string text = Value<string>(node, P.Text);
        var measured = _ui.MeasureText(string.IsNullOrEmpty(text) ? " " : text, layout);
        float line = _ui.MeasureText(" ", layout).Y;

        // While the text fits the layer the field covers it and aligns the same way. Once the text fills
        // it, the field grows past the text so it does not scroll before the layer catches up.
        float room = MathF.Max(fontSize * 2, 48);
        int align = (int)Value<TextAlignment>(node, P.TextAlign);
        bool fitsWidth = settings.DoWrap || measured.X < r.Size.X - 0.5f;
        bool fitsHeight = measured.Y + line <= r.Size.Y;
        float y = fitsHeight ? r.Min.Y : r.Min.Y + (r.Size.Y - measured.Y) * (align / 3) * 0.5f;

        var box = _ui.Box("textEdit").PositionType(PositionType.SelfDirected)
            .AnchorLeft(r.Min.X - _viewport.Min.X).AnchorTop(y - _viewport.Min.Y)
            .Width(fitsWidth ? r.Size.X : measured.X + room).Height(fitsHeight ? r.Size.Y : measured.Y + line + room)
            .FontSize(fontSize)
            .LetterSpacing(layout.LetterSpacing)
            .WordSpacing(layout.WordSpacing)
            .LineHeight(layout.LineHeight)
            .Layer(Layer.Overlay);
        box.TextArea(Value<string>(node, P.Text), settings, v =>
        {
            Record("text" + node.Id);
            SetProp(node, P.Text, v);
        }).Alignment((TextAlignment)((fitsHeight ? align / 3 : 0) * 3 + (fitsWidth ? align % 3 : 0)));
        if (_textEditFocus > 0 && --_textEditFocus == 0)
            _ui.SetFocus(box.Handle);
        if (_ui.IsKeyPressed(PaperKey.Escape)) EndTextEdit();
    }

    private DeviceView ViewAt(Float2 s)
    {
        foreach (var v in _views)
            if (v.ScreenRect.Contains(s)) return v;
        return null;
    }

    private void CaptureDragRects(IEnumerable<DesignNode> nodes)
    {
        _dragRects.Clear();
        foreach (var n in nodes)
            if (_dragView != null && _dragView.Pass.Layouts.TryGetValue(n.Id, out var l))
                _dragRects[n.Id] = l.Rect;
    }

    private void StartMove()
    {
        if (_dragView == null) { _drag = DragMode.None; return; }
        Record();
        _dragRecorded = true;
        var nodes = TopSelection().Where(n => !IsLocked(n)).ToList();
        if (Alt && !BlockedByInstance(nodes, "duplicate"))
        {
            var copies = new List<DesignNode>();
            foreach (var n in nodes)
            {
                var copy = CopyOf(n);
                n.Parent.Add(copy, n.Parent.Children.IndexOf(n) + 1);
                copies.Add(copy);
            }
            _selection.Clear();
            _selection.AddRange(copies.Select(c => c.Id));
            foreach (var (n, c) in nodes.Zip(copies))
                if (_dragView.Pass.Layouts.TryGetValue(n.Id, out var l))
                    _dragView.Pass.Layouts[c.Id] = l;
            nodes = copies;
            Status("Duplicating");
        }
        CaptureDragRects(nodes);
        _drag = DragMode.Move;
    }

    #endregion

    #region Move

    private void UpdateMove(Float2 mouse)
    {
        var view = _dragView;
        var delta = (mouse - _dragStart) / view.Scale;
        if (Shift)
        {
            if (MathF.Abs(delta.X) > MathF.Abs(delta.Y)) delta.Y = 0;
            else delta.X = 0;
        }
        _guides.Clear();
        _dropParent = null;
        _dropIndex = -1;

        var nodes = _dragRects.Keys.Select(Find).Where(n => n != null).ToList();
        if (nodes.Count == 0) return;
        var parent = nodes[0].Parent;

        DeviceView targetView = view;
        var target = Ctrl ? parent : DropContainerAt(mouse, out targetView);
        if (target == null || targetView != view) target = parent;

        if (nodes.Any(n => n.IsInstance && !ComponentSync.IsInstanceRoot(n, Doc))) target = parent;
        bool flowMove = ParentAutoLayout(nodes[0]) && !nodes.Any(IsAbsolute);
        if (flowMove && parent.IsInstance) return;
        if (InView<bool>(target, P.AutoLayout, view) && (target != parent || flowMove))
            ComputeFlowDrop(target, view, view.ToLayout(mouse), nodes);
        else if (target != parent)
            _dropParent = target;
        if (flowMove) return;

        var bounds = UnionRect(_dragRects.Values);
        var moved = new Rect(bounds.Min + delta, bounds.Max + delta);
        if (_snapping && !Alt && view.Pass.Layouts.TryGetValue(parent.Id, out var pl))
        {
            var siblings = parent.Children.Where(c => !_dragRects.ContainsKey(c.Id)).Select(c => view.Pass.Layouts.TryGetValue(c.Id, out var l) ? (Rect?)l.Rect : null).Where(r => r != null).Select(r => r.Value).ToList();
            var snap = Snap(moved, pl.Content, siblings, view, true, true, true, true);
            delta += snap;
        }

        foreach (var n in nodes)
        {
            if (!IsAbsolute(n) || !view.Pass.Layouts.TryGetValue(n.Parent.Id, out var parentLayout)) continue;
            var r = _dragRects[n.Id];
            var c = parentLayout.Content;
            WriteRect(n, new Rect(r.Min + delta - c.Min, r.Max + delta - c.Min), c.Size, false);
        }
    }

    private void ComputeFlowDrop(DesignNode target, DeviceView view, Float2 p, List<DesignNode> moving)
    {
        _dropParent = target;
        var dir = InView<LayoutType>(target, P.Direction, view);
        bool horizontal = dir == LayoutType.Row;
        var children = target.Children.Where(c => !moving.Contains(c) && !c.EditorHidden).ToList();
        int index = children.Count;
        for (int i = 0; i < children.Count; i++)
        {
            if (!view.Pass.Layouts.TryGetValue(children[i].Id, out var l)) continue;
            var center = l.Rect.Min + l.Rect.Size * 0.5f;
            if (dir == LayoutType.Grid ? (p.Y < l.Rect.Max.Y && p.X < center.X || p.Y < l.Rect.Min.Y) : horizontal ? p.X < center.X : p.Y < center.Y)
            {
                index = i;
                break;
            }
        }
        _dropIndex = index;

        if (!view.Pass.Layouts.TryGetValue(target.Id, out var tl)) return;
        var content = tl.Content;
        Rect line;
        if (children.Count == 0)
            line = horizontal ? new Rect(content.Min.X, content.Min.Y, content.Min.X, content.Max.Y) : new Rect(content.Min.X, content.Min.Y, content.Max.X, content.Min.Y);
        else
        {
            bool after = index >= children.Count;
            var refRect = view.Pass.Layouts.TryGetValue(children[after ? children.Count - 1 : index].Id, out var rl) ? rl.Rect : content;
            float gap = InView<float>(target, P.Gap, view) * 0.5f;
            if (horizontal || dir == LayoutType.Grid)
            {
                float x = after ? refRect.Max.X + gap : refRect.Min.X - gap;
                line = new Rect(x, refRect.Min.Y, x, refRect.Max.Y);
            }
            else
            {
                float y = after ? refRect.Max.Y + gap : refRect.Min.Y - gap;
                line = new Rect(refRect.Min.X, y, refRect.Max.X, y);
            }
        }
        _dropLine = view.ToScreen(line);
    }

    private void FinishMove(Float2 mouse)
    {
        if (_dropParent == null) return;
        var view = _dragView;
        var nodes = _dragRects.Keys.Select(Find).Where(n => n != null).ToList();
        if (nodes.Any(n => RejectCycle(_dropParent, n))) return;
        var delta = (mouse - _dragStart) / view.Scale;
        DesignNode anchor = null;
        if (InView<bool>(_dropParent, P.AutoLayout, view))
        {
            var siblings = _dropParent.Children.Where(c => !nodes.Contains(c) && !c.EditorHidden).ToList();
            anchor = _dropIndex >= 0 && _dropIndex < siblings.Count ? siblings[_dropIndex] : null;
        }
        MoveInto(nodes, _dropParent, anchor, view, n => _dragRects.TryGetValue(n.Id, out var r) ? new Rect(r.Min + delta, r.Max + delta) : null);
        Status($"Moved into {_dropParent.Name}");
    }

    /// <summary>Pulls a moving rect onto nearby edges and centres of its parent and siblings, and records guides to draw.</summary>
    private Float2 Snap(Rect r, Rect parent, List<Rect> siblings, DeviceView view, bool left, bool right, bool top, bool bottom)
    {
        float threshold = 6f / view.Scale;
        var xs = new List<float> { parent.Min.X, parent.Max.X, (parent.Min.X + parent.Max.X) * 0.5f };
        var ys = new List<float> { parent.Min.Y, parent.Max.Y, (parent.Min.Y + parent.Max.Y) * 0.5f };
        foreach (var s in siblings)
        {
            xs.Add(s.Min.X); xs.Add(s.Max.X); xs.Add((s.Min.X + s.Max.X) * 0.5f);
            ys.Add(s.Min.Y); ys.Add(s.Max.Y); ys.Add((s.Min.Y + s.Max.Y) * 0.5f);
        }

        var mine = new List<(float v, bool on)> { (r.Min.X, left), (r.Max.X, right), ((r.Min.X + r.Max.X) * 0.5f, left && right) };
        var mineY = new List<(float v, bool on)> { (r.Min.Y, top), (r.Max.Y, bottom), ((r.Min.Y + r.Max.Y) * 0.5f, top && bottom) };

        float bestX = threshold, dx = 0, snapX = float.NaN;
        foreach (var (v, on) in mine)
        {
            if (!on) continue;
            foreach (var x in xs)
                if (MathF.Abs(x - v) < bestX) { bestX = MathF.Abs(x - v); dx = x - v; snapX = x; }
        }
        float bestY = threshold, dy = 0, snapY = float.NaN;
        foreach (var (v, on) in mineY)
        {
            if (!on) continue;
            foreach (var y in ys)
                if (MathF.Abs(y - v) < bestY) { bestY = MathF.Abs(y - v); dy = y - v; snapY = y; }
        }

        var all = siblings.Append(parent).Append(new Rect(r.Min.X + dx, r.Min.Y + dy, r.Max.X + dx, r.Max.Y + dy)).ToList();
        if (!float.IsNaN(snapX))
        {
            float y0 = all.Where(a => MathF.Abs(a.Min.X - snapX) < 0.5f || MathF.Abs(a.Max.X - snapX) < 0.5f || MathF.Abs((a.Min.X + a.Max.X) * 0.5f - snapX) < 0.5f).Min(a => a.Min.Y);
            float y1 = all.Where(a => MathF.Abs(a.Min.X - snapX) < 0.5f || MathF.Abs(a.Max.X - snapX) < 0.5f || MathF.Abs((a.Min.X + a.Max.X) * 0.5f - snapX) < 0.5f).Max(a => a.Max.Y);
            _guides.Add((view.ToScreen(new Float2(snapX, y0)), view.ToScreen(new Float2(snapX, y1))));
        }
        if (!float.IsNaN(snapY))
        {
            float x0 = all.Where(a => MathF.Abs(a.Min.Y - snapY) < 0.5f || MathF.Abs(a.Max.Y - snapY) < 0.5f || MathF.Abs((a.Min.Y + a.Max.Y) * 0.5f - snapY) < 0.5f).Min(a => a.Min.X);
            float x1 = all.Where(a => MathF.Abs(a.Min.Y - snapY) < 0.5f || MathF.Abs(a.Max.Y - snapY) < 0.5f || MathF.Abs((a.Min.Y + a.Max.Y) * 0.5f - snapY) < 0.5f).Max(a => a.Max.X);
            _guides.Add((view.ToScreen(new Float2(x0, snapY)), view.ToScreen(new Float2(x1, snapY))));
        }
        return new Float2(dx, dy);
    }

    #endregion

    #region Resize

    private static readonly Float2[] s_handleAnchors =
    {
        new(0, 0), new(0.5f, 0), new(1, 0), new(1, 0.5f), new(1, 1), new(0.5f, 1), new(0, 1), new(0, 0.5f),
    };

    private int HandleAt(Float2 s, out DeviceView view)
    {
        view = null;
        var node = Primary;
        if (_selection.Count != 1 || node == null || node.Parent == null || IsLocked(node)) return -1;
        foreach (var v in _views)
        {
            if (!v.Pass.Layouts.TryGetValue(node.Id, out var l)) continue;
            if (v.Pass.Transforms.TryGetValue(node.Id, out var tf) && tf.IsInvertible)
            {
                int hit = HandleOnTransformed(s, l.Rect, tf);
                if (hit >= 0) { view = v; return hit; }
                continue;
            }
            var r = ScreenBounds(v, node.Id, l.Rect);
            for (int i = 0; i < 8; i++)
            {
                var hp = r.Min + r.Size * s_handleAnchors[i];
                if (MathF.Abs(s.X - hp.X) <= 6 && MathF.Abs(s.Y - hp.Y) <= 6) { view = v; return i; }
            }
            bool inX = s.X > r.Min.X && s.X < r.Max.X, inY = s.Y > r.Min.Y && s.Y < r.Max.Y;
            if (inX && MathF.Abs(s.Y - r.Min.Y) <= 3) { view = v; return 1; }
            if (inX && MathF.Abs(s.Y - r.Max.Y) <= 3) { view = v; return 5; }
            if (inY && MathF.Abs(s.X - r.Min.X) <= 3) { view = v; return 7; }
            if (inY && MathF.Abs(s.X - r.Max.X) <= 3) { view = v; return 3; }
        }
        return -1;
    }

    // A handle of a rotated or scaled layer, tested in its own layout space so each handle drags its own edge
    private static int HandleOnTransformed(Float2 s, Rect r, Prowl.Vector.Spatial.Transform2D tf)
    {
        for (int i = 0; i < 8; i++)
        {
            var hp = tf.TransformPoint(r.Min + r.Size * s_handleAnchors[i]);
            if (MathF.Abs(s.X - hp.X) <= 6 && MathF.Abs(s.Y - hp.Y) <= 6) return i;
        }
        var local = tf.InverseTransformPoint(s);
        float tolerance = 3f / MathF.Sqrt(MathF.Max(MathF.Abs(tf.A * tf.D - tf.B * tf.C), 1e-6f));
        bool inX = local.X > r.Min.X && local.X < r.Max.X, inY = local.Y > r.Min.Y && local.Y < r.Max.Y;
        if (inX && MathF.Abs(local.Y - r.Min.Y) <= tolerance) return 1;
        if (inX && MathF.Abs(local.Y - r.Max.Y) <= tolerance) return 5;
        if (inY && MathF.Abs(local.X - r.Min.X) <= tolerance) return 7;
        if (inY && MathF.Abs(local.X - r.Max.X) <= tolerance) return 3;
        return -1;
    }

    private void UpdateResize(Float2 mouse)
    {
        var node = _dragNode;
        var view = _dragView;
        if (node == null || !_dragRects.TryGetValue(node.Id, out var r0)) return;
        var d = view.Pass.Transforms.TryGetValue(node.Id, out var tf) && tf.IsInvertible
            ? tf.InverseTransformDirection(mouse - _dragStart)
            : (mouse - _dragStart) / view.Scale;
        if (!_dragRecorded)
        {
            if (Float2.Length(mouse - _dragStart) < 2) return;
            Record();
            _dragRecorded = true;
        }
        var a = s_handleAnchors[_handle];
        bool moveL = a.X == 0, moveR = a.X == 1, moveT = a.Y == 0, moveB = a.Y == 1;

        float l = r0.Min.X, t = r0.Min.Y, rr = r0.Max.X, b = r0.Max.Y;
        if (moveL) l += d.X;
        if (moveR) rr += d.X;
        if (moveT) t += d.Y;
        if (moveB) b += d.Y;
        if (Alt)
        {
            if (moveL) rr -= d.X;
            if (moveR) l -= d.X;
            if (moveT) b -= d.Y;
            if (moveB) t -= d.Y;
        }
        if (Shift && r0.Size.X > 0 && r0.Size.Y > 0)
        {
            float aspect = r0.Size.X / r0.Size.Y;
            float w = rr - l, h = b - t;
            if (a.X == 0.5f) w = h * aspect;
            else if (a.Y == 0.5f) h = w / aspect;
            else if (MathF.Abs(w / r0.Size.X) > MathF.Abs(h / r0.Size.Y)) h = w / aspect;
            else w = h * aspect;
            float cx = (r0.Min.X + r0.Max.X) * 0.5f, cy = (r0.Min.Y + r0.Max.Y) * 0.5f;
            if (Alt || a.X == 0.5f) { l = cx - w * 0.5f; rr = cx + w * 0.5f; }
            else if (moveL) l = rr - w;
            else rr = l + w;
            if (Alt || a.Y == 0.5f) { t = cy - h * 0.5f; b = cy + h * 0.5f; }
            else if (moveT) t = b - h;
            else b = t + h;
        }
        if (rr < l) (l, rr) = (rr, l);
        if (b < t) (t, b) = (b, t);
        rr = MathF.Max(rr, l + 1);
        b = MathF.Max(b, t + 1);

        _guides.Clear();
        var parent = node.Parent;
        bool absolute = IsAbsolute(node);
        if (!view.Pass.Layouts.TryGetValue(parent.Id, out var pl)) return;
        if (_snapping && absolute && !Shift && !Alt)
        {
            var siblings = parent.Children.Where(c => c != node).Select(c => view.Pass.Layouts.TryGetValue(c.Id, out var sl) ? (Rect?)sl.Rect : null).Where(x => x != null).Select(x => x.Value).ToList();
            var snap = Snap(new Rect(l, t, rr, b), pl.Content, siblings, view, moveL, moveR, moveT, moveB);
            if (moveL) l += snap.X; else if (moveR) rr += snap.X;
            if (moveT) t += snap.Y; else if (moveB) b += snap.Y;
        }

        var rect = new Rect(l, t, rr, b);
        bool horizontal = moveL || moveR || Shift, vertical = moveT || moveB || Shift;
        if (absolute)
        {
            var c = pl.Content;
            WriteRect(node, new Rect(rect.Min - c.Min, rect.Max - c.Min), c.Size, true, horizontal, vertical);
        }
        else
        {
            if (horizontal) SetProp(node, P.Width, UnitValue.Pixels(MathF.Round(rect.Size.X)));
            if (vertical) SetProp(node, P.Height, UnitValue.Pixels(MathF.Round(rect.Size.Y)));
        }
        if (node.Kind == NodeKind.Text && horizontal && Value<Prowl.Scribe.TextWrapMode>(node, P.TextWrap) == Prowl.Scribe.TextWrapMode.NoWrap && !vertical)
            SetProp(node, P.TextWrap, Prowl.Scribe.TextWrapMode.Wrap);
    }

    #endregion

    #region Writing positions

    /// <summary>A node's normal state value as a device resolves it, so editing logic matches what that device shows.</summary>
    private T InView<T>(DesignNode node, P p, DeviceView view = null)
    {
        view ??= ActiveView;
        return view == null ? node.Get<T>(p) : DesignRenderer.ResolveForBreakpoints<T>(node, p, view.Pass.MatchedBreakpoints);
    }

    private static readonly P[] s_placementProps = { P.Absolute, P.ConstraintH, P.ConstraintV, P.PosLeft, P.PosRight, P.PosTop, P.PosBottom, P.CenterX, P.CenterY, P.MarginLeft, P.MarginRight, P.MarginTop, P.MarginBottom, P.AlignSelf };

    /// <summary>
    /// Moves nodes, in tree order, to sit before <paramref name="anchor"/> in <paramref name="parent"/> (or at the end).
    /// Into a free layout frame they keep their pins and land where <paramref name="targetRect"/> says.
    /// Position values that only meant something in the old parent, including breakpoint ones, are dropped.
    /// </summary>
    private void MoveInto(List<DesignNode> nodes, DesignNode parent, DesignNode anchor, DeviceView view, Func<DesignNode, Rect?> targetRect)
    {
        _docDirty = true;
        var order = Screen.Root.Walk().Select((n, i) => (n, i)).ToDictionary(t => t.n, t => t.i);
        nodes = nodes.OrderBy(n => order.TryGetValue(n, out int i) ? i : 0).ToList();
        bool flow = InView<bool>(parent, P.AutoLayout, view);
        view.Pass.Layouts.TryGetValue(parent.Id, out var parentLayout);

        foreach (var n in nodes)
        {
            var oldParent = n.Parent;
            var rect = targetRect(n);
            oldParent?.Children.Remove(n);
            int at = anchor != null && anchor.Parent == parent ? parent.Children.IndexOf(anchor) : -1;
            parent.Add(n, at);
            if (oldParent == parent) continue;

            foreach (var layer in n.Overrides)
                foreach (var p in s_placementProps)
                    layer.Values.Remove(p);
            if (flow)
            {
                foreach (var p in s_placementProps) n.Base.Values.Remove(p);
            }
            else if (rect != null && parentLayout.Content.Size.X > 0)
            {
                n.Base.Values.Remove(P.Absolute);
                foreach (var p in new[] { P.MarginLeft, P.MarginRight, P.MarginTop, P.MarginBottom, P.AlignSelf }) n.Base.Values.Remove(p);
                var r = rect.Value;
                if (n.Kind != NodeKind.Text && !n.Get<UnitValue>(P.Width).IsPixels) SetBaseSize(n, P.Width, r.Size.X);
                if (n.Kind != NodeKind.Text && !n.Get<UnitValue>(P.Height).IsPixels) SetBaseSize(n, P.Height, r.Size.Y);
                WriteRectBase(n, new Rect(r.Min - parentLayout.Content.Min, r.Max - parentLayout.Content.Min), parentLayout.Content.Size);
            }
        }
    }

    // A size written straight into the base layer, kept on an instance through the next sync
    private static void SetBaseSize(DesignNode node, P p, float pixels)
    {
        node.Base.Values[p] = UnitValue.Pixels(MathF.Round(pixels));
        if (node.IsInstance) node.Overridden.Add(new OverrideKey(null, UiState.Normal, p));
    }

    /// <summary>
    /// Writes a rect (relative to the parent's content box) into a node's constraint values, so it
    /// lands there whichever edges it is pinned to.
    /// </summary>
    private void WriteRect(DesignNode node, Rect r, Float2 parentSize, bool writeSize, bool horizontal = true, bool vertical = true)
        => WriteRect(node, r, parentSize, writeSize, horizontal, vertical, (p, v) => SetProp(node, p, v), p => Value<object>(node, p));

    private static void WriteRectBase(DesignNode node, Rect r, Float2 parentSize)
        => WriteRect(node, r, parentSize, false, true, true, (p, v) => node.Base.Values[p] = v, p => node.Base.Values.TryGetValue(p, out var v) ? v : Props.Info(p).Default);

    private static void WriteRect(DesignNode node, Rect r, Float2 parentSize, bool writeSize, bool horizontal, bool vertical, Action<P, object> set, Func<P, object> get)
    {
        static float Round(float v) => MathF.Round(v * 10) / 10;
        if (horizontal)
        {
            var h = (HConstraint)get(P.ConstraintH);
            float x = r.Min.X, w = r.Size.X;
            switch (h)
            {
                case HConstraint.Left: set(P.PosLeft, Round(x)); break;
                case HConstraint.Right: set(P.PosRight, Round(parentSize.X - x - w)); break;
                case HConstraint.LeftRight: set(P.PosLeft, Round(x)); set(P.PosRight, Round(parentSize.X - x - w)); break;
                case HConstraint.Center: set(P.CenterX, Round(x + w * 0.5f - parentSize.X * 0.5f)); break;
            }
            if (writeSize && h != HConstraint.LeftRight) set(P.Width, UnitValue.Pixels(Round(w)));
        }
        if (vertical)
        {
            var v = (VConstraint)get(P.ConstraintV);
            float y = r.Min.Y, hgt = r.Size.Y;
            switch (v)
            {
                case VConstraint.Top: set(P.PosTop, Round(y)); break;
                case VConstraint.Bottom: set(P.PosBottom, Round(parentSize.Y - y - hgt)); break;
                case VConstraint.TopBottom: set(P.PosTop, Round(y)); set(P.PosBottom, Round(parentSize.Y - y - hgt)); break;
                case VConstraint.Center: set(P.CenterY, Round(y + hgt * 0.5f - parentSize.Y * 0.5f)); break;
            }
            if (writeSize && v != VConstraint.TopBottom) set(P.Height, UnitValue.Pixels(Round(hgt)));
        }
    }

    /// <summary>The node's rect relative to its parent's content box in the active device, if it has been laid out.</summary>
    private bool TryLocalRect(DesignNode node, out Rect local, out Float2 parentSize)
    {
        local = default;
        parentSize = default;
        var view = ActiveView;
        if (view == null || node.Parent == null) return false;
        if (!view.Pass.Layouts.TryGetValue(node.Id, out var l) || !view.Pass.Layouts.TryGetValue(node.Parent.Id, out var pl)) return false;
        local = new Rect(l.Rect.Min - pl.Content.Min, l.Rect.Max - pl.Content.Min);
        parentSize = pl.Content.Size;
        return true;
    }

    #endregion

    #region Drag end, drawing tools

    private void EndDrag(Float2 mouse)
    {
        var mode = _drag;
        _drag = DragMode.None;
        switch (mode)
        {
            case DragMode.Move: FinishMove(mouse); break;
            case DragMode.Marquee: FinishMarquee(mouse); break;
            case DragMode.Draw: FinishDraw(mouse); break;
        }
        _guides.Clear();
        _dropParent = null;
        _dropIndex = -1;
        _dragRects.Clear();
    }

    private Rect DragRectScreen(Float2 mouse) => new(
        MathF.Min(_dragStart.X, mouse.X), MathF.Min(_dragStart.Y, mouse.Y),
        MathF.Max(_dragStart.X, mouse.X), MathF.Max(_dragStart.Y, mouse.Y));

    private void FinishMarquee(Float2 mouse)
    {
        var area = DragRectScreen(mouse);
        var scope = Primary?.Parent ?? Screen.Root;
        if (!Shift) _selection.Clear();
        foreach (var view in _views)
        {
            foreach (var child in scope.Children)
            {
                if (IsLocked(child) || child.EditorHidden || !view.Pass.Layouts.TryGetValue(child.Id, out var l)) continue;
                var r = view.ToScreen(l.Rect);
                if (r.Max.X >= area.Min.X && r.Min.X <= area.Max.X && r.Max.Y >= area.Min.Y && r.Min.Y <= area.Max.Y && !_selection.Contains(child.Id))
                    _selection.Add(child.Id);
            }
            if (_selection.Count > 0) break;
        }
    }

    private void FinishDraw(Float2 mouse)
    {
        var view = _dragView ?? ViewAt(mouse);
        if (view == null) return;
        var start = view.ToLayout(_dragStart);
        var end = view.ToLayout(mouse);
        bool dragged = Float2.Length(mouse - _dragStart) > 4;

        _dragRects.Clear();
        var parent = DropContainerAt(_dragStart, out _) ?? Screen.Root;
        var node = CreateForTool(_tool, dragged);
        Record();

        float w = dragged ? MathF.Abs(end.X - start.X) : DefaultSize(node).X;
        float h = dragged ? MathF.Abs(end.Y - start.Y) : DefaultSize(node).Y;
        var min = dragged ? new Float2(MathF.Min(start.X, end.X), MathF.Min(start.Y, end.Y)) : start;

        if (dragged || node.Kind != NodeKind.Text)
        {
            node.Base.Values[P.Width] = UnitValue.Pixels(MathF.Round(w));
            if (node.Kind != NodeKind.Text) node.Base.Values[P.Height] = UnitValue.Pixels(MathF.Round(h));
            if (node.Kind == NodeKind.Text) node.Base.Values[P.TextWrap] = Prowl.Scribe.TextWrapMode.Wrap;
        }

        if (InView<bool>(parent, P.AutoLayout, view))
        {
            ComputeFlowDrop(parent, view, view.ToLayout(mouse), new List<DesignNode>());
            var siblings = parent.Children.Where(c => !c.EditorHidden).ToList();
            int at = _dropIndex >= siblings.Count ? parent.Children.Count : parent.Children.IndexOf(siblings[_dropIndex]);
            parent.Add(node, at);
        }
        else
        {
            parent.Add(node);
            if (view.Pass.Layouts.TryGetValue(parent.Id, out var pl))
            {
                var c = pl.Content;
                var mw = node.Kind == NodeKind.Text && !dragged ? 0 : w;
                WriteRectBase(node, new Rect(min - c.Min, min - c.Min + new Float2(mw, h)), c.Size);
            }
        }
        _tool = Tool.Select;
        if (node.Kind is NodeKind.Text) StartTextEdit(node);
        else Select(node);
    }

    private static Float2 DefaultSize(DesignNode node) => node.Kind switch
    {
        NodeKind.Text => new Float2(200, 30),
        NodeKind.Image => new Float2(240, 160),
        NodeKind.Input => new Float2(320, 48),
        _ => new Float2(240, 160),
    };

    private DesignNode CreateForTool(Tool tool, bool dragged)
    {
        switch (tool)
        {
            case Tool.Rectangle:
                return new DesignNode(NodeKind.Frame, "Rectangle")
                    .Set(P.BackgroundColor, (Color)Color32.FromArgb(255, 84, 106, 255));
            case Tool.Text:
                return new DesignNode(NodeKind.Text, "Text")
                    .Set(P.Text, "Text").Set(P.FontSize, 32f)
                    .Set(P.Width, UnitValue.Auto).Set(P.Height, UnitValue.Auto);
            case Tool.Image:
                return new DesignNode(NodeKind.Image, "Image").Set(P.Image, _assets.Images.Keys.FirstOrDefault() ?? "");
            case Tool.Input:
                return Presets.InputField("Text input", "Type here...");
            default:
                return new DesignNode(NodeKind.Frame, "Frame")
                    .Set(P.BackgroundColor, (Color)Color32.FromArgb(40, 255, 255, 255));
        }
    }

    private void OpenCanvasMenu(Float2 mouse)
    {
        var node = Pick(mouse, out var view, Ctrl);
        if (view != null) _activeDevice = view?.Device;
        if (node != null && node.Parent != null && !IsSelected(node)) Select(node);
        bool has = _selection.Count > 0;
        Origami.ContextMenu(mouse.X, mouse.Y, m =>
        {
            if (node != null && node.Parent != null) m.Title(node.Name);
            m.Item("Cut", Cut, enabled: has, shortcut: Keys("Cut", "Edit"))
             .Item("Copy", Copy, enabled: has, shortcut: Keys("Copy", "Edit"))
             .Item("Paste", Paste, enabled: s_clipboard != null, shortcut: Keys("Paste", "Edit"))
             .Item("Duplicate", Duplicate, enabled: has, shortcut: Keys("Duplicate", "Edit"))
             .Item("Delete", DeleteSelection, enabled: has, shortcut: Keys("Delete", "Edit"), danger: true)
             .Item("Select all", SelectAll, shortcut: Keys("SelectAll", "Edit"))
             .Separator()
             .Item("Group selection", GroupSelection, enabled: has, shortcut: Keys("Group"))
             .Item("Add auto layout", AddAutoLayout, enabled: has, shortcut: Keys("AutoLayout"))
             .Item("Ungroup", Ungroup, enabled: Primary?.Children.Count > 0, shortcut: Keys("Ungroup"))
             .Separator()
             .Item("Create component", CreateComponent, enabled: Primary?.Parent != null && Primary?.IsComponent == false, shortcut: Keys("CreateComponent"))
             .Item("Detach instance", DetachSelection, enabled: Primary?.IsInstance == true, shortcut: Keys("DetachInstance"))
             .Separator()
             .Item("Bring forward", () => Reorder(1), enabled: has, shortcut: Keys("BringForward"))
             .Item("Send backward", () => Reorder(-1), enabled: has, shortcut: Keys("SendBackward"))
             .Item("Bring to front", () => Reorder(int.MaxValue), enabled: has, shortcut: Keys("BringToFront"))
             .Item("Send to back", () => Reorder(int.MinValue), enabled: has, shortcut: Keys("SendToBack"))
             .Separator()
             .Item(Primary?.Locked == true ? "Unlock" : "Lock", ToggleLock, enabled: has, shortcut: Keys("Lock"))
             .Item("Hide in editor", ToggleHidden, enabled: has, shortcut: Keys("Hide"))
             .Item("Zoom to selection", ZoomToSelection, enabled: has, shortcut: Keys("ZoomToSelection"));
        });
    }

    private void CanvasCursor()
    {
        if (!CanvasHovered) return;
        PaperCursor cursor = _drag switch
        {
            DragMode.Pan => PaperCursor.Grabbing,
            DragMode.Move => PaperCursor.Default,
            DragMode.Draw => PaperCursor.Crosshair,
            _ => PaperCursor.Inherit,
        };
        if (cursor == PaperCursor.Inherit)
        {
            if (_tool == Tool.Hand || _ui.IsKeyDown(PaperKey.Space) && !_ui.WantsCaptureKeyboard) cursor = PaperCursor.Grab;
            else if (_tool != Tool.Select) cursor = PaperCursor.Crosshair;
            else
            {
                int handle = _drag == DragMode.Resize ? _handle : HandleAt(_ui.PointerPos, out _);
                cursor = handle switch
                {
                    0 or 4 => PaperCursor.ResizeNWSE,
                    2 or 6 => PaperCursor.ResizeNESW,
                    1 or 5 => PaperCursor.ResizeVertical,
                    3 or 7 => PaperCursor.ResizeHorizontal,
                    _ => PaperCursor.Default,
                };
            }
        }
        var viewport = _ui.FindElementByID(_viewportId);
        if (viewport.IsValid) viewport.Data.Cursor = cursor;
    }

    #endregion

    #region Overlay

    /// <summary>A node's corners on screen, through the transform it was drawn with when one was captured.</summary>
    private static Float2[] Quad(DeviceView view, string id, Rect r)
    {
        var corners = new[] { r.Min, new Float2(r.Max.X, r.Min.Y), r.Max, new Float2(r.Min.X, r.Max.Y) };
        if (view.Pass.Transforms.TryGetValue(id, out var t))
            for (int i = 0; i < 4; i++) corners[i] = t.TransformPoint(corners[i]);
        else
            for (int i = 0; i < 4; i++) corners[i] = view.ToScreen(corners[i]);
        return corners;
    }

    private static Rect Bounds(Float2[] q) => new(
        MathF.Min(MathF.Min(q[0].X, q[1].X), MathF.Min(q[2].X, q[3].X)), MathF.Min(MathF.Min(q[0].Y, q[1].Y), MathF.Min(q[2].Y, q[3].Y)),
        MathF.Max(MathF.Max(q[0].X, q[1].X), MathF.Max(q[2].X, q[3].X)), MathF.Max(MathF.Max(q[0].Y, q[1].Y), MathF.Max(q[2].Y, q[3].Y)));

    private static Rect ScreenBounds(DeviceView view, string id, Rect r) => Bounds(Quad(view, id, r));

    private static void Outline(Canvas canvas, Float2[] q, float width, Color32 color)
    {
        canvas.SetStrokeColor(color);
        canvas.SetStrokeWidth(width);
        canvas.BeginPath();
        canvas.MoveTo(q[0].X, q[0].Y);
        for (int i = 1; i < 4; i++) canvas.LineTo(q[i].X, q[i].Y);
        canvas.ClosePath();
        canvas.Stroke();
    }

    private void DrawOverlay(Canvas canvas, Rect area)
    {
        var accent = (Color32)Accent;
        var screen = Screen;

        foreach (var view in _views)
        {
            var sr = view.ScreenRect;
            canvas.RectBorder(sr.Min.X - 0.5f, sr.Min.Y - 0.5f, sr.Size.X + 1, sr.Size.Y + 1, 1, Color32.FromArgb(70, 255, 255, 255));

            string label = $"{view.Device.Name}   {view.Device.Width:0} x {view.Device.Height:0}";
            canvas.DrawText(label, sr.Min.X, sr.Min.Y - 18, Th(EditorTheme.Ink500), 12, UiMedium);
            float lw = canvas.MeasureText(label, 12, UiMedium).X + 12;
            string meta = $"UI {view.Pass.LogicalWidth:0}x{view.Pass.LogicalHeight:0} @ {view.Pass.UiScale:0.00}";
            canvas.DrawText(meta, sr.Min.X + lw, sr.Min.Y - 18, Th(EditorTheme.Ink300), 11, UiFont);
            float mx = sr.Min.X + lw + canvas.MeasureText(meta, 11, UiFont).X + 10;
            foreach (var bpId in view.Pass.MatchedBreakpoints)
            {
                var bp = Doc.FindBreakpoint(bpId);
                if (bp == null) continue;
                string bpName = string.IsNullOrWhiteSpace(bp.Name) ? "Unnamed" : bp.Name;
                float w = canvas.MeasureText(bpName, 10, UiSemi).X + 12;
                bool editing = _editBreakpoint == bpId;
                Color32 tint = bp.Tint;
                canvas.RoundedRectFilled(mx, sr.Min.Y - 21, w, 16, 8, editing ? tint : Color32.FromArgb(60, tint.R, tint.G, tint.B));
                canvas.DrawText(bpName, mx + 6, sr.Min.Y - 19, editing ? Color32.FromArgb(255, 20, 20, 24) : tint, 10, UiSemi);
                mx += w + 4;
            }

            if (_showSafeArea)
            {
                var d = view.Device;
                var band = Color32.FromArgb(46, 255, 99, 72);
                float z = view.Zoom;
                if (d.SafeTop > 0) canvas.RectFilled(sr.Min.X, sr.Min.Y, sr.Size.X, d.SafeTop * z, band);
                if (d.SafeBottom > 0) canvas.RectFilled(sr.Min.X, sr.Max.Y - d.SafeBottom * z, sr.Size.X, d.SafeBottom * z, band);
                if (d.SafeLeft > 0) canvas.RectFilled(sr.Min.X, sr.Min.Y, d.SafeLeft * z, sr.Size.Y, band);
                if (d.SafeRight > 0) canvas.RectFilled(sr.Max.X - d.SafeRight * z, sr.Min.Y, d.SafeRight * z, sr.Size.Y, band);
            }

            if (_editBreakpoint != null && !view.Pass.MatchedBreakpoints.Contains(_editBreakpoint))
                canvas.RectFilled(sr.Min.X, sr.Min.Y, sr.Size.X, sr.Size.Y, Color32.FromArgb(110, 18, 18, 22));

            canvas.SaveState();
            canvas.IntersectScissor(sr.Min.X, sr.Min.Y, sr.Size.X, sr.Size.Y);
            DrawViewOverlay(canvas, view, accent);
            canvas.RestoreState();
        }

        foreach (var (a, b) in _guides)
        {
            canvas.SetStrokeColor(Color32.FromArgb(255, 255, 72, 120));
            canvas.SetStrokeWidth(1f);
            canvas.BeginPath();
            canvas.MoveTo(a.X, a.Y);
            canvas.LineTo(b.X, b.Y);
            canvas.Stroke();
        }

        if (_drag == DragMode.Marquee || _drag == DragMode.Draw && _tool != Tool.Text)
        {
            var r = DragRectScreen(_ui.PointerPos);
            canvas.RectFilled(r.Min.X, r.Min.Y, r.Size.X, r.Size.Y, Color32.FromArgb(28, accent.R, accent.G, accent.B));
            canvas.RectBorder(r.Min.X, r.Min.Y, r.Size.X, r.Size.Y, 1, accent);
            if (_drag == DragMode.Draw && _dragView != null)
            {
                var size = r.Size / _dragView.Scale;
                SizeBadge(canvas, r, $"{size.X:0} x {size.Y:0}");
            }
        }

        if (_drag == DragMode.Move && _dropParent != null)
        {
            if (InView<bool>(_dropParent, P.AutoLayout, _dragView) && _dropIndex >= 0)
            {
                var l = _dropLine;
                canvas.RectFilled(l.Min.X - 1.5f, l.Min.Y - 1.5f, MathF.Max(3, l.Size.X + 3), MathF.Max(3, l.Size.Y + 3), accent);
            }
        }
    }

    private void DrawViewOverlay(Canvas canvas, DeviceView view, Color32 accent)
    {
        var layouts = view.Pass.Layouts;

        if (_drag == DragMode.Move && _dropParent != null && layouts.TryGetValue(_dropParent.Id, out var dl))
        {
            var r = view.ToScreen(dl.Rect);
            canvas.RectBorder(r.Min.X, r.Min.Y, r.Size.X, r.Size.Y, 2, accent);
        }

        if (_hover != null && _hoverView == view && !IsSelected(_hover) && _drag != DragMode.Move && layouts.TryGetValue(_hover.Id, out var hl))
        {
            Outline(canvas, Quad(view, _hover.Id, hl.Rect), 1.5f, accent);
        }

        var selected = Selected.ToList();
        foreach (var node in selected)
        {
            if (!layouts.TryGetValue(node.Id, out var l)) continue;
            var quad = Quad(view, node.Id, l.Rect);
            var r = Bounds(quad);

            if (_showPadding && selected.Count == 1 && node.IsContainer && _drag == DragMode.None)
                DrawSpacing(canvas, view, node, l);

            Outline(canvas, quad, 1.5f, node.Parent == null ? Color32.FromArgb(120, accent.R, accent.G, accent.B) : accent);

            if (selected.Count == 1 && node.Parent != null && !IsLocked(node))
            {
                bool tiny = r.Size.X < 18 || r.Size.Y < 18;
                float hs = tiny ? 5 : 8;
                for (int i = 0; i < 8; i++)
                {
                    if ((tiny || r.Size.X < 28) && (i == 1 || i == 5) || (tiny || r.Size.Y < 28) && (i == 3 || i == 7)) continue;
                    var hp = r.Min + r.Size * s_handleAnchors[i];
                    canvas.RectFilled(hp.X - hs / 2, hp.Y - hs / 2, hs, hs, Color32.FromArgb(255, 255, 255, 255));
                    canvas.RectBorder(hp.X - hs / 2, hp.Y - hs / 2, hs, hs, 1.2f, accent);
                }
                var size = l.Rect.Size;
                SizeBadge(canvas, r, $"{size.X:0.#} x {size.Y:0.#}");
            }
        }

        if (Alt && selected.Count == 1 && _drag == DragMode.None && _hoverView == view)
            DrawMeasurements(canvas, view, selected[0]);

        if (selected.Count > 1)
        {
            var rects = selected.Where(n => layouts.ContainsKey(n.Id)).Select(n => ScreenBounds(view, n.Id, layouts[n.Id].Rect)).ToList();
            if (rects.Count > 1)
            {
                var u = UnionRect(rects);
                canvas.RectBorder(u.Min.X - 2, u.Min.Y - 2, u.Size.X + 4, u.Size.Y + 4, 1, accent);
            }
        }
    }

    /// <summary>Holding Alt shows the gaps between the selection and the hovered layer, or the parent around it, in UI units.</summary>
    private void DrawMeasurements(Canvas canvas, DeviceView view, DesignNode node)
    {
        var target = _hover ?? Screen.Root;
        if (target == node || !view.Pass.Layouts.TryGetValue(node.Id, out var a) || !view.Pass.Layouts.TryGetValue(target.Id, out var b)) return;
        var s = view.ToScreen(a.Rect);
        var t = view.ToScreen(b.Rect);
        var red = Color32.FromArgb(255, 255, 72, 120);
        canvas.RectBorder(t.Min.X, t.Min.Y, t.Size.X, t.Size.Y, 1, red);

        void Line(Float2 p0, Float2 p1)
        {
            float length = Float2.Length(p1 - p0) / view.Scale;
            if (length < 0.5f) return;
            canvas.SetStrokeColor(red);
            canvas.SetStrokeWidth(1f);
            canvas.BeginPath();
            canvas.MoveTo(p0.X, p0.Y);
            canvas.LineTo(p1.X, p1.Y);
            canvas.Stroke();
            string text = $"{length:0.#}";
            float w = canvas.MeasureText(text, 11, UiSemi).X + 10;
            var mid = (p0 + p1) * 0.5f;
            canvas.RoundedRectFilled(mid.X - w / 2, mid.Y - 9, w, 18, 4, red);
            canvas.DrawText(text, mid.X - w / 2 + 5, mid.Y - 6, Color32.FromArgb(255, 255, 255, 255), 11, UiSemi);
        }

        float cx = (s.Min.X + s.Max.X) * 0.5f, cy = (s.Min.Y + s.Max.Y) * 0.5f;
        bool inside = t.Min.X <= s.Min.X && t.Min.Y <= s.Min.Y && t.Max.X >= s.Max.X && t.Max.Y >= s.Max.Y;
        if (inside)
        {
            Line(new Float2(t.Min.X, cy), new Float2(s.Min.X, cy));
            Line(new Float2(s.Max.X, cy), new Float2(t.Max.X, cy));
            Line(new Float2(cx, t.Min.Y), new Float2(cx, s.Min.Y));
            Line(new Float2(cx, s.Max.Y), new Float2(cx, t.Max.Y));
            return;
        }
        if (t.Min.X >= s.Max.X) Line(new Float2(s.Max.X, cy), new Float2(t.Min.X, cy));
        else if (t.Max.X <= s.Min.X) Line(new Float2(t.Max.X, cy), new Float2(s.Min.X, cy));
        if (t.Min.Y >= s.Max.Y) Line(new Float2(cx, s.Max.Y), new Float2(cx, t.Min.Y));
        else if (t.Max.Y <= s.Min.Y) Line(new Float2(cx, t.Max.Y), new Float2(cx, s.Min.Y));
    }

    private void SizeBadge(Canvas canvas, Rect r, string text)
    {
        float w = canvas.MeasureText(text, 11, UiSemi).X + 12;
        float x = r.Min.X + r.Size.X * 0.5f - w * 0.5f;
        float y = r.Max.Y + 6;
        canvas.RoundedRectFilled(x, y, w, 18, 4, (Color32)Accent);
        canvas.DrawText(text, x + 6, y + 3, Color32.FromArgb(255, 255, 255, 255), 11, UiSemi);
    }

    /// <summary>Shades padding and gaps of an auto layout frame, the way Figma does on hover of its spacing fields.</summary>
    private void DrawSpacing(Canvas canvas, DeviceView view, DesignNode node, NodeLayout l)
    {
        var pad = Color32.FromArgb(40, 255, 99, 160);
        var outer = view.ToScreen(l.Rect);
        var inner = view.ToScreen(l.Content);
        if (inner.Min.Y > outer.Min.Y) canvas.RectFilled(outer.Min.X, outer.Min.Y, outer.Size.X, inner.Min.Y - outer.Min.Y, pad);
        if (outer.Max.Y > inner.Max.Y) canvas.RectFilled(outer.Min.X, inner.Max.Y, outer.Size.X, outer.Max.Y - inner.Max.Y, pad);
        if (inner.Min.X > outer.Min.X) canvas.RectFilled(outer.Min.X, inner.Min.Y, inner.Min.X - outer.Min.X, inner.Size.Y, pad);
        if (outer.Max.X > inner.Max.X) canvas.RectFilled(inner.Max.X, inner.Min.Y, outer.Max.X - inner.Max.X, inner.Size.Y, pad);

        if (!InView<bool>(node, P.AutoLayout, view)) return;
        var dir = InView<LayoutType>(node, P.Direction, view);
        if (dir is not (LayoutType.Row or LayoutType.Column)) return;
        var kids = node.Children.Where(c => !c.EditorHidden && view.Pass.Layouts.ContainsKey(c.Id) && !IsAbsolute(c)).Select(c => view.ToScreen(view.Pass.Layouts[c.Id].Rect)).ToList();
        var gap = Color32.FromArgb(60, 255, 99, 160);
        for (int i = 0; i + 1 < kids.Count; i++)
        {
            if (dir == LayoutType.Row && kids[i + 1].Min.X > kids[i].Max.X)
                canvas.RectFilled(kids[i].Max.X, inner.Min.Y, kids[i + 1].Min.X - kids[i].Max.X, inner.Size.Y, gap);
            else if (dir == LayoutType.Column && kids[i + 1].Min.Y > kids[i].Max.Y)
                canvas.RectFilled(inner.Min.X, kids[i].Max.Y, inner.Size.X, kids[i + 1].Min.Y - kids[i].Max.Y, gap);
        }
    }

    #endregion
}
