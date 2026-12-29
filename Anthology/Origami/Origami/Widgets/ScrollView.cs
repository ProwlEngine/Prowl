// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.PaperUI;
using Prowl.PaperUI.Events;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Vector;

using SDColor = System.Drawing.Color;

namespace Prowl.OrigamiUI;

/// <summary>
/// The scroll view's live viewport, handed to the <see cref="ScrollViewBuilder.Body(Action{ScrollViewport})"/>
/// callback. Content is offset by (<see cref="ScrollX"/>, <see cref="ScrollY"/>); <see cref="Width"/> /
/// <see cref="Height"/> are the visible inner area (padding and any scrollbar already subtracted).
/// Use these to virtualize long lists: render only the rows intersecting [ScrollY, ScrollY+Height].
/// </summary>
public readonly struct ScrollViewport
{
    public readonly float ScrollX;
    public readonly float ScrollY;
    public readonly float Width;
    public readonly float Height;

    public ScrollViewport(float scrollX, float scrollY, float width, float height)
    {
        ScrollX = scrollX; ScrollY = scrollY; Width = width; Height = height;
    }
}

/// <summary>
/// Fluent builder for an Origami scroll view. Construct via <see cref="Origami.ScrollView"/>;
/// chain modifiers; call <see cref="Body(System.Action)"/> to render.
/// </summary>
/// <remarks>
/// <para>Provides a clipped viewport that scrolls vertically (default) and/or horizontally.
/// Wheel scrolls the vertical axis; <c>Shift+wheel</c> scrolls horizontal when enabled.
/// Both scrollbar thumbs are draggable when their axis overflows, and pressing beside one scrolls a page.
/// Page Up, Page Down, Home and End scroll while the focus is inside.</para>
/// <para>Programmatic positioning: <see cref="Origami.ScrollTo"/> registers a target offset
/// keyed by ID; the next render of that scroll view applies it.</para>
/// </remarks>
public sealed class ScrollViewBuilder
{
    // ── Pending programmatic scroll requests ──────────────────────────────
    // Static so callers can request a scroll without holding a builder.
    // Cleared once consumed by the matching ScrollView render.
    internal static readonly Dictionary<string, Float2> s_pendingScrollTo = [];

    // Delta-based scroll nudges (added to current scroll, consumed each frame)
    internal static readonly Dictionary<string, Float2> s_pendingScrollBy = [];

    // Spans of content (top, bottom) to bring into view, keyed by scroll view id.
    internal static readonly Dictionary<string, Float2> s_pendingReveal = [];

    private readonly Paper _paper;
    private readonly string _id;
    private readonly float _width;
    private readonly float _height;
    private readonly OrigamiTheme _theme;

    private float _padLeft, _padRight, _padTop, _padBottom;
    private float _colSpacing;
    private bool _vertical = true;
    private bool _horizontal;
    private bool _forceScrollbar;
    private float _scrollbarSize;

    // Space around the thumb that still belongs to it, so it can be grabbed without hitting it exactly.
    private const float ThumbMargin = 2f;

    private float BarSize => _scrollbarSize + ThumbMargin * 2f;
    private float _wheelStep = 0;
    private bool _smoothScroll = true;
    private bool _overlayScrollbars = true;
    private bool _autoHideScrollbars = true;
    private int _keysFrom;

    internal ScrollViewBuilder(Paper paper, string id, float width, float height, OrigamiTheme theme)
    {
        _paper = paper ?? throw new ArgumentNullException(nameof(paper));
        _id = id ?? throw new ArgumentNullException(nameof(id));
        _width = width;
        _height = height;
        _theme = theme ?? throw new ArgumentNullException(nameof(theme));
        _scrollbarSize = theme.Metrics.ScrollbarSize;
        _autoHideScrollbars = theme.Metrics.AutoHideScrollbars;
    }

    // ── Padding ────────────────────────────────────────────────────────

    public ScrollViewBuilder Padding(float all)
    {
        _padLeft = _padRight = _padTop = _padBottom = all;
        return this;
    }
    public ScrollViewBuilder Padding(float horizontal, float vertical)
    {
        _padLeft = _padRight = horizontal;
        _padTop = _padBottom = vertical;
        return this;
    }
    public ScrollViewBuilder Padding(float left, float right, float top, float bottom)
    {
        _padLeft = left; _padRight = right;
        _padTop = top; _padBottom = bottom;
        return this;
    }

    // ── Behaviour ──────────────────────────────────────────────────────

    /// <summary>Spacing between stacked children. Forwarded to the content column's <c>Gap</c>.</summary>
    public ScrollViewBuilder ColSpacing(float spacing) { _colSpacing = spacing; return this; }

    /// <summary>Enable vertical scrolling (default <c>true</c>).</summary>
    public ScrollViewBuilder Vertical(bool enabled = true) { _vertical = enabled; return this; }

    /// <summary>
    /// Enable horizontal scrolling (default <c>false</c>). When on, content can extend beyond
    /// the viewport's width; the user scrolls via the bottom thumb or <c>Shift+wheel</c>.
    /// </summary>
    public ScrollViewBuilder Horizontal(bool enabled = true) { _horizontal = enabled; return this; }

    /// <summary>Always show scrollbar tracks, even when content fits or the bars would auto-hide.</summary>
    public ScrollViewBuilder ForceScrollbar(bool force = true) { _forceScrollbar = force; return this; }

    /// <summary>Scrollbar thumb thickness (not including the small margin around it). The default is set by the theme's metrics.</summary>
    public ScrollViewBuilder ScrollbarSize(float size) { _scrollbarSize = MathF.Max(2f, size); return this; }

    /// <summary>Scroll-wheel step in pixels per click. The default is set by the user's mouse settings.</summary>
    public ScrollViewBuilder WheelStep(float step) { _wheelStep = MathF.Max(1f, step); return this; }

    /// <summary>
    /// When true (default) the content eases to the scroll offset (0.33s). Virtualized content can ease too:
    /// the <see cref="ScrollViewport"/> holds the eased offset the content is drawn at, not the target.
    /// </summary>
    public ScrollViewBuilder SmoothScroll(bool smooth = true) { _smoothScroll = smooth; return this; }

    /// <summary>
    /// When true (default) the scrollbars float over the content and reserve no layout space, so the
    /// content keeps its full width/height whether or not it overflows. Turn OFF to carve an inline
    /// gutter that the bar sits in (content shrinks to make room).
    /// </summary>
    public ScrollViewBuilder OverlayScrollbars(bool overlay = true) { _overlayScrollbars = overlay; return this; }

    /// <summary>
    /// When true (default) the scrollbars are only shown while the pointer is over the scroll view (or a
    /// thumb is being dragged), easing in and out. Turn OFF to always show them.
    /// </summary>
    public ScrollViewBuilder AutoHideScrollbars(bool autoHide = true) { _autoHideScrollbars = autoHide; return this; }

    /// <summary>Scrolls on Page Up, Page Down, Home and End while this element holds the focus too, for a widget that takes the focus around its own scroll view.</summary>
    internal ScrollViewBuilder KeysFrom(ElementHandle owner) { _keysFrom = owner.Data.ID; return this; }

    // ── Terminator ─────────────────────────────────────────────────────

    /// <summary>Render the scroll view. <paramref name="drawContents"/> draws inside the (scrollable) content area.</summary>
    public void Body(Action drawContents)
    {
        ArgumentNullException.ThrowIfNull(drawContents);
        Body(_ => drawContents());
    }

    /// <summary>
    /// Render the scroll view, handing the content callback the live <see cref="ScrollViewport"/>
    /// (scroll offset + visible size) so it can virtualize long content.
    /// </summary>
    public void Body(Action<ScrollViewport> drawContents)
    {
        ArgumentNullException.ThrowIfNull(drawContents);

        // Apply any pending programmatic scroll requests for this id (snap; smooth-scroll later).
        Float2? pending = null;
        if (s_pendingScrollTo.TryGetValue(_id, out Float2 target))
        {
            pending = target;
            s_pendingScrollTo.Remove(_id);
        }

        ElementHandle outerHandle = default;
        ElementBuilder outer = _paper.Box(_id)
            .Width(_width).Height(_height)
            .Clip()
            .OnScroll(e =>
            {
                if (!outerHandle.IsValid) return;
                bool shift = _paper.IsKeyDown(PaperKey.LeftShift) || _paper.IsKeyDown(PaperKey.RightShift);

                // A tilting wheel or trackpad scrolls sideways directly. Shift+wheel, or the wheel on a
                // horizontal only view, turns vertical scrolling sideways too.
                TouchOf(outerHandle).Fling = Float2.Zero;
                float dx = e.DeltaX * (_wheelStep != 0 ? _wheelStep : SystemInformation.WheelDeltaPixelMultiplier.X);
                float dy = e.Delta * (_wheelStep != 0 ? _wheelStep : SystemInformation.WheelDeltaPixelMultiplier.Y);
                if (shift || !_vertical) { dx += dy; dy = 0f; }

                // A view that has nothing left to scroll that way leaves the wheel to the one it sits in.
                if (ScrollContent(outerHandle, new Float2(dx, dy))) e.StopPropagation();
            })
            // A touch or ray pointer scrolls by dragging the content itself. Drags bubble up from whatever the press
            // landed on, and a press that became a drag no longer clicks, so a tap still presses a button inside.
            .OnPress(e =>
            {
                if (outerHandle.IsValid) TouchOf(outerHandle).Fling = Float2.Zero;
            })
            .OnDragStart(e =>
            {
                if (!outerHandle.IsValid || IsMouse()) return;
                ContentTouch touch = TouchOf(outerHandle);
                if (!touch.Dragging)
                {
                    // Of the views under the finger, the innermost that can scroll that way takes the drag. When
                    // none can, the innermost keeps it, so turning back in the same drag still scrolls.
                    if (!CanScrollBy(outerHandle, e.ScreenTotalDelta) && AncestorCanScrollBy(outerHandle, e.ScreenTotalDelta)) return;
                    touch.Dragging = true;
                    touch.Finger = _paper.CurrentTouchId;
                }
                e.StopPropagation();
            })
            .OnDragging(e =>
            {
                if (!outerHandle.IsValid) return;
                ContentTouch touch = TouchOf(outerHandle);
                if (!touch.Dragging) return;
                if (touch.Finger == _paper.CurrentTouchId) ScrollContent(outerHandle, e.ScreenDelta);
                e.StopPropagation();
            })
            .OnDragEnd(e =>
            {
                if (!outerHandle.IsValid) return;
                ContentTouch touch = TouchOf(outerHandle);
                if (!touch.Dragging) return;
                e.StopPropagation();
                if (touch.Finger != _paper.CurrentTouchId) return;
                touch.Dragging = false;
                touch.Fling = Float2.Length(e.ScreenVelocity) > MinFlingSpeed ? e.ScreenVelocity : Float2.Zero;
            });

        using (outer.Enter())
        {
            outerHandle = _paper.CurrentParent;
            ElementHandle capturedOuter = outerHandle;

            ScrollArea area = Measure(outerHandle);
            DropLostTouch(TouchOf(outerHandle));
            TouchOf(outerHandle).CanScrollBy = delta => CanScrollBy(capturedOuter, delta);

            // Content may have shrunk since last frame.
            float scrollX = Clamp(_paper.GetElementStorage(outerHandle, "scrollX", 0f), 0f, area.MaxX);
            float scrollY = Clamp(_paper.GetElementStorage(outerHandle, "scrollY", 0f), 0f, area.MaxY);

            // Apply pending programmatic scroll. The offsets asked for are stored without clamping them to the end of
            // the content, whose size is only known from last frame: content added along with the request, or
            // drawn for the first time, is measured by the next frame, which clamps them.
            if (pending.HasValue)
            {
                TouchOf(outerHandle).Fling = Float2.Zero;
                scrollX = (float)pending.Value.X;
                scrollY = (float)pending.Value.Y;
            }

            // Apply pending scroll-by (delta nudges).
            if (s_pendingScrollBy.Remove(_id, out Float2 nudge))
            {
                scrollX += (float)nudge.X;
                scrollY += (float)nudge.Y;
            }

            if (s_pendingReveal.Remove(_id, out Float2 span))
            {
                float viewH = area.ViewH - _padTop - _padBottom;
                if (span.X < scrollY) scrollY = (float)span.X;
                else if (span.Y > scrollY + viewH) scrollY = (float)span.Y - viewH;
            }

            _paper.SetElementStorage(outerHandle, "scrollX", MathF.Max(0f, scrollX));
            _paper.SetElementStorage(outerHandle, "scrollY", MathF.Max(0f, scrollY));

            StepFling(outerHandle);

            scrollX = Clamp(_paper.GetElementStorage(outerHandle, "scrollX", 0f), 0f, area.MaxX);
            scrollY = Clamp(_paper.GetElementStorage(outerHandle, "scrollY", 0f), 0f, area.MaxY);

            // Overlay bars float over the content and reserve no layout space; inline bars carve a gutter.
            float reserveV = _width - area.ViewW;
            float reserveH = _height - area.ViewH;

            bool heldX = IsBarHeld(outerHandle, "barHeldX", area.MaxX);
            bool heldY = IsBarHeld(outerHandle, "barHeldY", area.MaxY);

            float animScrollX = EaseScrollAxis(outerHandle, "easeX", scrollX, area.MaxX, heldX);
            float animScrollY = EaseScrollAxis(outerHandle, "easeY", scrollY, area.MaxY, heldY);

            // Content area: SelfDirected so we can offset it by (-animScrollX, -animScrollY).
            // Width is Auto when horizontal scroll is enabled (content can extend), otherwise
            // shrunk to viewport width minus the vertical scrollbar.
            float viewportW = _width - _padLeft - _padRight - reserveV;
            ElementBuilder content = _paper.Column("content")
                .PositionType(PositionType.SelfDirected)
                .Position(_padLeft - animScrollX, _padTop - animScrollY)
                .Height(UnitValue.Auto)
                .Gap(_colSpacing);

            if (_horizontal) content.Width(UnitValue.Auto);
            else content.Width(viewportW);

            content.OnPostLayout((handle, rect) =>
            {
                _paper.SetElementStorage(capturedOuter, "contentH", (float)rect.Size.Y + _padTop + _padBottom);
                _paper.SetElementStorage(capturedOuter, "contentW", (float)rect.Size.X + _padLeft + _padRight);
            });

            using (content.Enter())
            {
                float viewportH = _height - _padTop - _padBottom - reserveH;
                drawContents(new ScrollViewport(animScrollX, animScrollY, viewportW, viewportH));
            }

            HandleKeys(outerHandle, area);

            // ── Scrollbar thumbs ─────────────────────────────────────
            // Auto-hide: unless forced, bars are only visible while the pointer is over the scroll view (or a bar is
            // held), easing in/out through a stored visibility factor. The thumbs are placed at the eased scroll
            // offset, so they always match the content that is showing.
            bool trackHeld = IsBarHeld(outerHandle, "trackHeld", MathF.Max(area.MaxX, area.MaxY));
            bool wantBars = !_autoHideScrollbars || _forceScrollbar || heldX || heldY || trackHeld || _paper.IsElementHovered(outerHandle.Data.ID);
            float visTarget = wantBars ? 1f : 0f;
            float vis = _paper.GetElementStorage(outerHandle, "barVis", visTarget);
            vis += (visTarget - vis) * MathF.Min(1f, (float)_paper.DeltaTime * 14f);
            if (MathF.Abs(visTarget - vis) < 0.004f) vis = visTarget;
            _paper.SetElementStorage(outerHandle, "barVis", vis);

            if (area.NeedsV) DrawScrollbar(outerHandle, true, area, animScrollY, heldY, vis);
            if (area.NeedsH) DrawScrollbar(outerHandle, false, area, animScrollX, heldX, vis);

            // Corner spacer so inline (gutter) bars don't overlap where they meet. Overlay bars float and
            // need no spacer.
            if (area.NeedsV && area.NeedsH && !_overlayScrollbars)
            {
                _paper.Box("corner")
                    .PositionType(PositionType.SelfDirected)
                    .Position(_width - BarSize, _height - BarSize)
                    .Width(BarSize).Height(BarSize)
                    .BackgroundColor(ScrollTrackColor())
                    .IsNotInteractable();
            }

            // Auto-scroll when dragging near edges (DragDrop integration).
            // Runs inside OnPostLayout so it has the final screen rect and can
            // adjust scrollY directly - no cross-frame state needed.
            if (_vertical && DragDrop.IsDragging)
            {
                float capturedHeight = _height;
                outer.OnPostLayout((handle, rect) =>
                {
                    float top = (float)rect.Min.Y;
                    float bottom = top + capturedHeight;
                    Float2 pointer = _paper.PointerPosIn(handle);
                    float my = (float)pointer.Y;
                    if (pointer.X < rect.Min.X || pointer.X > rect.Min.X + _width) return;
                    float edgeZone = 40f;
                    float speed = 300f * _paper.DeltaTime;

                    float nudge = 0;
                    if (my > top && my < top + edgeZone)
                        nudge = -speed * (1f - (my - top) / edgeZone);
                    else if (my < bottom && my > bottom - edgeZone)
                        nudge = speed * (1f - (bottom - my) / edgeZone);

                    if (nudge != 0)
                    {
                        float cur = _paper.GetElementStorage(capturedOuter, "scrollY", 0f);
                        _paper.SetElementStorage(capturedOuter, "scrollY", Clamp(cur + nudge, 0f, Measure(capturedOuter).MaxY));
                    }
                });
            }
        }
    }

    // What shows of the content and how far it scrolls, from the content size measured last frame.
    private readonly record struct ScrollArea(float ViewW, float ViewH, float ContentW, float ContentH, bool NeedsV, bool NeedsH)
    {
        public float MaxX => MathF.Max(0f, ContentW - ViewW);
        public float MaxY => MathF.Max(0f, ContentH - ViewH);
    }

    private ScrollArea Measure(ElementHandle outerHandle)
    {
        float contentW = _paper.GetElementStorage(outerHandle, "contentW", 0f);
        float contentH = _paper.GetElementStorage(outerHandle, "contentH", 0f);
        float gutter = _overlayScrollbars ? 0f : BarSize;

        // The gutter of one bar can take the room that made the other unnecessary.
        bool needsV = _vertical && (_forceScrollbar || contentH > _height);
        bool needsH = _horizontal && (_forceScrollbar || contentW > _width - (needsV ? gutter : 0f));
        needsV |= _vertical && needsH && contentH > _height - gutter;
        needsH |= _horizontal && needsV && contentW > _width - gutter;

        return new ScrollArea(_width - (needsV ? gutter : 0f), _height - (needsH ? gutter : 0f), contentW, contentH, needsV, needsH);
    }

    private void DrawScrollbar(ElementHandle outerHandle, bool vertical, ScrollArea area, float shown, bool held, float vis)
    {
        if (vis <= 0.001f) return;

        (string scrollKey, string heldKey, string startKey, string pageKey) = vertical
            ? ("scrollY", "barHeldY", "barStartY", "barPageY")
            : ("scrollX", "barHeldX", "barStartX", "barPageX");

        float maxScroll = vertical ? area.MaxY : area.MaxX;
        float view = vertical ? area.ViewH : area.ViewW;
        float trackLength = vertical
            ? _height - (area.NeedsH ? BarSize : 0f)
            : _width - (area.NeedsV ? BarSize : 0f);
        // Includes the margin at both ends, like everything below. Only the drawn pill leaves it out.
        float pillRoom = trackLength - ThumbMargin * 2f;
        float thumbLength = MathF.Min(trackLength, MathF.Max(20f, pillRoom * view / (view + maxScroll)) + ThumbMargin * 2f);
        float range = trackLength - thumbLength;
        float ThumbAt(float scroll) => maxScroll > 0f ? Clamp(scroll / maxScroll, 0f, 1f) * range : 0f;

        ElementBuilder Part(string name, float at, float length) => _paper.Box($"{_id}_{(vertical ? 'v' : 'h')}{name}")
            .PositionType(PositionType.SelfDirected)
            .Position(vertical ? _width - BarSize : at, vertical ? at : _height - BarSize)
            .Width(vertical ? BarSize : length).Height(vertical ? length : BarSize)
            // Scrolling leaves the focus where it is, such as on a table that handles the arrow keys.
            .IsNotFocusable()
            // Using the bar is not a click on whatever holds the scroll view.
            .OnClick(e => e.StopPropagation())
            .OnDoubleClick(e => e.StopPropagation())
            .OnRightClick(e => e.StopPropagation())
            // Without this, a finger held still would right click instead, which ends its press and so its drag.
            .OnLongPress(e => e.StopPropagation());

        // Nor is it a press on whatever holds it, which may clear a selection. This view does not get the press then either.
        void TakePress(ClickEvent e)
        {
            e.StopPropagation();
            TouchOf(outerHandle).Fling = Float2.Zero;
        }

        ElementBuilder track = Part("track", 0f, trackLength)
            .Rounded(BarSize * 0.5f)
            .BackgroundColor(_forceScrollbar ? WithScaledAlpha(ScrollThumbColor(), vis * 0.2f) : ScrollTrackColor());
        if (maxScroll <= 0f)
        {
            track.IsNotInteractable();
            return;
        }

        // Pressing the track scrolls a page toward the pointer, and keeps going while held until the thumb is under it.
        // A finger drags the content from here instead, like from anywhere else.
        void PageToward(ElementEvent e, int? onlyDirection)
        {
            float at = vertical ? (float)e.RelativePosition.Y : (float)e.RelativePosition.X;
            float thumbAt = ThumbAt(_paper.GetElementStorage(outerHandle, scrollKey, 0f));
            int direction = at < thumbAt ? -1 : at > thumbAt + thumbLength ? 1 : 0;
            _paper.SetElementStorage(outerHandle, pageKey, direction);
            if (direction == 0 || onlyDirection is { } only && only != direction) _paper.SetElementStorage(outerHandle, pageKey, 0);
            else ScrollPage(outerHandle, vertical, direction);
        }
        track.OnPress(e =>
        {
            TakePress(e);
            _paper.SetElementStorage(outerHandle, pageKey, 0);
            if (e.Button != PaperMouseBtn.Left || !IsMouse()) return;
            _paper.SetElementStorage(outerHandle, "trackHeld", e.Source.Data.ID);
            _paper.SetElementStorage(outerHandle, "barPageWait", PageRepeatDelay);
            PageToward(e, null);
        });
        // A mouse dragged off the track must not drag whatever holds the scroll view.
        void KeepMouseDrag(DragEvent e)
        {
            if (IsMouse()) e.StopPropagation();
        }
        track.OnDragStart(KeepMouseDrag);
        track.OnDragging(KeepMouseDrag);
        track.OnDragEnd(KeepMouseDrag);
        track.OnHeld(e =>
        {
            int direction = _paper.GetElementStorage(outerHandle, pageKey, 0);
            if (direction == 0) return;
            float wait = _paper.GetElementStorage(outerHandle, "barPageWait", 0f) - _paper.DeltaTime;
            if (wait <= 0f)
            {
                wait = PageRepeatInterval;
                PageToward(e, direction);
            }
            _paper.SetElementStorage(outerHandle, "barPageWait", wait);
        });

        ElementBuilder thumb = Part("thumb", ThumbAt(shown), thumbLength)
            .StopDragPropagation(); // A finger on the thumb must not drag the content of a view around this one
        using (thumb.Enter())
        {
            bool lit = held || _paper.IsElementHovered(_paper.CurrentParent.Data.ID);
            _paper.Box("pill")
                .PositionType(PositionType.SelfDirected)
                .Position(ThumbMargin, ThumbMargin)
                .Width((vertical ? BarSize : thumbLength) - ThumbMargin * 2f)
                .Height((vertical ? thumbLength : BarSize) - ThumbMargin * 2f)
                .Rounded(_scrollbarSize * 0.5f)
                .BackgroundColor(WithScaledAlpha(lit ? ScrollThumbHoverColor() : ScrollThumbColor(), vis))
                .IsNotInteractable();
        }

        // Drag the thumb to scroll. The scroll offset is snapshotted at the press, and recomputed during the
        // drag from the pointer's distance to where it was pressed, so the thumb stays under the pointer.
        // Pressing the thumb also stops any easing where it is, so it cannot slide out from under the pointer.
        thumb.OnPress(e =>
        {
            TakePress(e);
            // Another button pressed during a drag moves where the drag counts from, so it needs a new snapshot too.
            if (e.Button != PaperMouseBtn.Left && !held) return;
            _paper.SetElementStorage(outerHandle, scrollKey, shown);
            _paper.SetElementStorage(outerHandle, startKey, shown);
            _paper.SetElementStorage(outerHandle, heldKey, e.Source.Data.ID);
        });
        thumb.OnDragging(e =>
        {
            if (range <= 0.001f || _paper.GetElementStorage(outerHandle, heldKey, 0) == 0) return;
            float moved = vertical ? (float)e.TotalDelta.Y : (float)e.TotalDelta.X;
            float start = _paper.GetElementStorage(outerHandle, startKey, 0f);
            _paper.SetElementStorage(outerHandle, scrollKey, Clamp(start + moved * (maxScroll / range), 0f, maxScroll));
        });
    }

    // Seconds before holding the track starts to repeat, and between repeats.
    private const float PageRepeatDelay = 0.4f, PageRepeatInterval = 0.1f;

    // How much of the view a page scrolls by, leaving some of the old content in sight.
    private const float PageFraction = 0.9f;

    private bool ScrollPage(ElementHandle outerHandle, bool vertical, int direction)
    {
        ScrollArea area = Measure(outerHandle);
        TouchOf(outerHandle).Fling = Float2.Zero;
        return vertical
            ? ScrollAxis(outerHandle, "scrollY", area.MaxY, -direction * area.ViewH * PageFraction)
            : ScrollAxis(outerHandle, "scrollX", area.MaxX, -direction * area.ViewW * PageFraction);
    }

    // Page Up, Page Down, Home and End scroll the innermost view around the focus that can still move that way. Runs after
    // the content is built, so widgets and views inside get the keys first.
    private void HandleKeys(ElementHandle outerHandle, ScrollArea area)
    {
        if (!HasFocus(outerHandle) || KeyNav.KeysTaken(_paper)) return;
        if (!_vertical && !_horizontal) return;

        // With one of these held it is a shortcut for something else.
        if (_paper.IsCommandDown() || _paper.IsKeyDown(PaperKey.LeftControl) || _paper.IsKeyDown(PaperKey.RightControl)
            || _paper.IsKeyDown(PaperKey.LeftAlt) || _paper.IsKeyDown(PaperKey.RightAlt)) return;

        // Sideways only when there is nothing to scroll vertically, so Page Down at the bottom does not turn sideways.
        bool vertical = _vertical && (area.MaxY > 0f || !_horizontal);
        float max = vertical ? area.MaxY : area.MaxX;
        string scrollKey = vertical ? "scrollY" : "scrollX";
        bool moved = false;
        if (_paper.IsKeyPressedOrRepeating(PaperKey.PageUp)) moved = ScrollPage(outerHandle, vertical, -1);
        else if (_paper.IsKeyPressedOrRepeating(PaperKey.PageDown)) moved = ScrollPage(outerHandle, vertical, 1);
        else if (_paper.IsKeyPressed(PaperKey.Home)) moved = ScrollAxis(outerHandle, scrollKey, max, max);
        else if (_paper.IsKeyPressed(PaperKey.End)) moved = ScrollAxis(outerHandle, scrollKey, max, -max);
        if (!moved) return;

        TouchOf(outerHandle).Fling = Float2.Zero;
        KeyNav.TakeKeys(_paper);
    }

    // Whether the focus is inside the view. Virtualized content may stop building the focused element once it scrolls out
    // of sight, while Paper still counts it as focused, so the last one seen inside is remembered.
    private bool HasFocus(ElementHandle outerHandle)
    {
        int focused = _paper.FocusedElementId;
        if (focused == 0 || _paper.WantsCaptureKeyboard) return false;
        if (focused == _keysFrom || focused == _paper.GetElementStorage(outerHandle, "focusInside", 0)) return true;
        if (!_paper.IsElementFocusWithin(outerHandle.Data.ID)) return false;
        _paper.SetElementStorage(outerHandle, "focusInside", focused);
        return true;
    }

    private bool IsMouse() => _paper.PointerKind == PaperPointerKind.Mouse && _paper.CurrentTouchId == null;

    // Speeds in pixels per second, below which letting go does not throw the content and a throw has come to rest.
    private const float MinFlingSpeed = 80f, RestSpeed = 12f;
    // How quickly a throw slows down, per second.
    private const float FlingFriction = 3f;

    // The finger dragging the content, and the speed it was thrown at.
    private sealed class ContentTouch
    {
        public bool Dragging;
        public long? Finger; // Null for a pointer that is not a finger, such as a ray
        public Float2 Fling;
        public Func<Float2, bool>? CanScrollBy;

        public bool Flinging => Fling.X != 0f || Fling.Y != 0f;
    }

    private ContentTouch TouchOf(ElementHandle outerHandle)
    {
        ContentTouch? touch = _paper.GetElementStorage<ContentTouch?>(outerHandle, "contentTouch", null);
        if (touch == null)
        {
            touch = new ContentTouch();
            _paper.SetElementStorage(outerHandle, "contentTouch", touch);
        }
        return touch;
    }

    // The drag end is never raised when the pressed element stops being built, so notice that the finger is gone. One that
    // lifts this frame is still there, and its drag end is still to come.
    private void DropLostTouch(ContentTouch touch)
    {
        if (!touch.Dragging) return;
        if (touch.Finger is not { } finger)
        {
            touch.Dragging = _paper.IsPointerDown(PaperMouseBtn.Left) || _paper.IsPointerReleased(PaperMouseBtn.Left);
            return;
        }

        for (int i = 0; i < _paper.TouchCount; i++)
            if (_paper.GetTouch(i).Id == finger) return;
        touch.Dragging = false;
    }

    private void StepFling(ElementHandle outerHandle)
    {
        ContentTouch touch = TouchOf(outerHandle);
        if (!touch.Flinging) return;

        float kept = MathF.Exp(-FlingFriction * _paper.DeltaTime);
        bool moved = ScrollContent(outerHandle, touch.Fling * ((1f - kept) / FlingFriction));
        touch.Fling *= kept;
        if (!moved || Float2.Length(touch.Fling) < RestSpeed) touch.Fling = Float2.Zero;
    }

    /// <summary>Moves the content by a screen distance, as far as it goes. Returns whether it moved.</summary>
    private bool ScrollContent(ElementHandle outerHandle, Float2 delta)
    {
        ScrollArea area = Measure(outerHandle);
        bool movedX = _horizontal && ScrollAxis(outerHandle, "scrollX", area.MaxX, delta.X);
        bool movedY = _vertical && ScrollAxis(outerHandle, "scrollY", area.MaxY, delta.Y);
        return movedX || movedY;
    }

    private bool ScrollAxis(ElementHandle outerHandle, string scrollKey, float max, float delta)
    {
        float previous = Clamp(_paper.GetElementStorage(outerHandle, scrollKey, 0f), 0f, max);
        float scroll = Clamp(previous - delta, 0f, max);
        _paper.SetElementStorage(outerHandle, scrollKey, scroll);
        return scroll != previous;
    }

    /// <summary>Whether a drag in this direction would move the content. An axis the drag barely moves along does not count.</summary>
    private bool CanScrollBy(ElementHandle outerHandle, Float2 delta)
    {
        ScrollArea area = Measure(outerHandle);
        bool Can(bool enabled, string scrollKey, float max, float along, float across)
        {
            if (!enabled || MathF.Abs(along) * 2f < MathF.Abs(across)) return false;
            float scroll = _paper.GetElementStorage(outerHandle, scrollKey, 0f);
            return along < 0f && scroll < max || along > 0f && scroll > 0f;
        }
        return Can(_horizontal, "scrollX", area.MaxX, (float)delta.X, (float)delta.Y)
            || Can(_vertical, "scrollY", area.MaxY, (float)delta.Y, (float)delta.X);
    }

    // Whether a scroll view around this one, which its drags bubble up to, would take a new drag that way. One that
    // another finger drags takes no more, and lets none through to those around it.
    private bool AncestorCanScrollBy(ElementHandle outerHandle, Float2 delta)
    {
        for (ElementHandle h = outerHandle; h.IsValid && !h.Data.StopPropagation && !h.Data.StopDragPropagation;)
        {
            h = h.GetParentHandle();
            if (!h.IsValid || _paper.GetElementStorage<ContentTouch?>(h, "contentTouch", null) is not { } touch) continue;
            if (touch.Dragging) return false;
            if (touch.CanScrollBy?.Invoke(delta) == true) return true;
        }
        return false;
    }

    // Kept in element storage as one object per axis and updated in place, so easing a scroll view
    // neither builds keys nor boxes floats every frame.
    private sealed class ScrollEase
    {
        public float Target, Start, Time, Value;
    }

    private float EaseScrollAxis(ElementHandle outerHandle, string key, float target, float max, bool barHeld)
    {
        float duration = 0.33f * _paper.TransitionScale;
        if (!_smoothScroll || duration <= 0f) return target;

        ScrollEase? ease = _paper.GetElementStorage<ScrollEase?>(outerHandle, key, null);
        if (ease == null)
        {
            ease = new ScrollEase { Target = target, Start = target, Time = duration, Value = target };
            _paper.SetElementStorage(outerHandle, key, ease);
        }

        // Content held or thrown by a finger, or scrolled by its thumb, follows exactly
        ContentTouch touch = TouchOf(outerHandle);
        if (barHeld || touch.Dragging || touch.Flinging)
        {
            ease.Target = ease.Start = ease.Value = target;
            ease.Time = duration;
            return target;
        }

        // Content that shrank leaves nothing to show past its new end
        ease.Start = MathF.Min(ease.Start, max);
        ease.Value = MathF.Min(ease.Value, max);

        if (target != ease.Target)
        {
            ease.Start = ease.Value;
            ease.Time = 0f;
        }

        ease.Time += (float)_paper.DeltaTime;
        ease.Value = ease.Time >= duration ? target : ease.Start + (target - ease.Start) * Easing.EaseOut(ease.Time / duration);
        ease.Target = target;
        return ease.Value;
    }

    // The id of the thumb or track is stored when it is pressed. Whether it is still held is asked of Paper, because it gets no
    // release when it stops being drawn or another button presses something else.
    private bool IsBarHeld(ElementHandle outerHandle, string heldKey, float maxScroll)
    {
        int part = _paper.GetElementStorage(outerHandle, heldKey, 0);
        if (part == 0) return false;
        if (maxScroll > 0f && _paper.IsElementActive(part)) return true;
        _paper.SetElementStorage(outerHandle, heldKey, 0);
        return false;
    }

    private static float Clamp(float v, float lo, float hi) => MathF.Max(lo, MathF.Min(hi, v));

    // Scrollbar styling: pill-shaped thumbs in a translucent light ink, so they stay legible
    // floating over the dark panel surfaces, lifting brighter/more opaque on hover. The corner spacer's
    // track colour is fully transparent so overlay bars float over the content.
    private static SDColor ScrollTrackColor() => SDColor.FromArgb(0, 0, 0, 0);
    private SDColor ScrollThumbColor() => _theme.Scrollbar;
    private SDColor ScrollThumbHoverColor() => _theme.ScrollbarHover;

    private static SDColor WithScaledAlpha(SDColor c, float f) =>
        SDColor.FromArgb((int)Math.Clamp(c.A * f, 0f, 255f), c.R, c.G, c.B);
}
