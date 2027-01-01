// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.PaperUI.Events;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Vector;

namespace Prowl.PaperUI;

/// <summary> A direction keyboard or gamepad navigation can move focus in. </summary>
public enum NavigationDirection
{
    Up,
    Down,
    Left,
    Right,
    /// <summary> The next element in tab order, what Tab does. </summary>
    Next,
    /// <summary> The previous element in tab order, what Shift+Tab does. </summary>
    Previous,
}

/// <summary> What moved focus to the element that holds it. </summary>
public enum FocusOrigin
{
    Code,
    Pointer,
    Navigation,
}

public partial class Paper
{
    private enum NavRequestKind { Move, Submit, Cancel, FocusDefault, Reveal }

    private readonly record struct NavRequest(NavRequestKind Kind, NavigationDirection Direction, int ElementId);

    private readonly record struct NavCandidate(ElementHandle Handle, int Layer, Rect Rect);

    private readonly List<NavRequest> _navRequests = [];
    private readonly List<NavCandidate> _navCandidates = [];
    private readonly List<NavCandidate> _navOrder = [];
    private readonly bool[] _navConsumedKeys = new bool[s_keyCount];
    private bool _tabConsumedFrame;
    private bool _navigationActive;
    private int _navAnchorId;
    private FocusOrigin _focusOrigin = FocusOrigin.Code;

    /// <summary>
    /// When true, Paper reads the arrow keys, Enter, Space and Escape from its own key state and turns
    /// them into <see cref="Navigate"/>, <see cref="Submit"/> and <see cref="Cancel"/>. Tab and Shift+Tab
    /// always navigate. Keys are left to an element that captured the keyboard, a text field, except
    /// Escape, which releases it.
    /// </summary>
    public bool KeyboardNavigation { get; set; }

    /// <summary> When true, an element marked <see cref="ElementData.DefaultFocus"/> takes focus whenever nothing valid holds it, and focus moves into a raised layer that opens with navigable elements. </summary>
    public bool AutoFocus { get; set; }

    /// <summary> True after navigation input and false after a pointer press, so focus rings can show only for keyboard and gamepad users. </summary>
    public bool IsNavigationActive => _navigationActive;

    /// <summary> What moved focus to the element that holds it now. </summary>
    public FocusOrigin FocusOrigin => _focusOrigin;

    /// <summary> The navigable element navigation continues from, kept when a click focuses something navigation cannot reach. 0 when there is none. </summary>
    public int NavigationAnchorId => _navAnchorId;

    /// <summary> Raised by <see cref="Cancel"/> when no element handled it, the hook for going back. </summary>
    public event Action? OnCancel;

    /// <summary> Whether the element is focused while navigation is active, the state a focus ring should show in. </summary>
    public bool IsElementFocusVisible(int id) => _navigationActive && IsElementFocused(id);

    /// <summary> Moves focus to the best navigable element in <paramref name="direction"/>. Applied after this frame's layout, so it can be called from any input at any time. </summary>
    public void Navigate(NavigationDirection direction) => _navRequests.Add(new NavRequest(NavRequestKind.Move, direction, 0));

    /// <summary> Activates the focused element the way a click would, so its OnClick handlers run. </summary>
    public void Submit() => _navRequests.Add(new NavRequest(NavRequestKind.Submit, default, 0));

    /// <summary> Releases a text field holding the keyboard, otherwise raises OnCancel from the focused element up to the root and then <see cref="OnCancel"/>. </summary>
    public void Cancel() => _navRequests.Add(new NavRequest(NavRequestKind.Cancel, default, 0));

    /// <summary> Focuses the default element inside <paramref name="scope"/>, or on screen when no scope is given: the first marked DefaultFocus, else the first navigable one. </summary>
    public void FocusDefault(ElementHandle? scope = null) =>
        _navRequests.Add(new NavRequest(NavRequestKind.FocusDefault, default, scope is { IsValid: true } s ? s.Data.ID : 0));

    /// <summary> Raises OnScrollIntoView on every ancestor of <paramref name="element"/> after layout, so scroll containers bring it into view. </summary>
    public void ScrollIntoView(ElementHandle element)
    {
        if (element.IsValid)
            _navRequests.Add(new NavRequest(NavRequestKind.Reveal, default, element.Data.ID));
    }

    private static bool IsNavigationCandidate(in ElementData data) =>
        (data.Navigable || data.TabIndex >= 0) && data.IsFocusable && !data.IsNotInteractable && data.Visible;

    private void HandleNavigation()
    {
        Array.Clear(_navConsumedKeys, 0, _navConsumedKeys.Length);
        _tabConsumedFrame = false;

        ReadNavigationKeys();

        if (_navRequests.Count > 0 || AutoFocus)
            CollectNavCandidates();

        if (AutoFocus)
            ApplyAutoFocus();

        for (int i = 0; i < _navRequests.Count; i++)
        {
            NavRequest request = _navRequests[i];
            switch (request.Kind)
            {
                case NavRequestKind.Move: Move(request.Direction); break;
                case NavRequestKind.Submit: SubmitFocused(); break;
                case NavRequestKind.Cancel: CancelFocused(); break;
                case NavRequestKind.FocusDefault: FocusDefaultIn(request.ElementId); break;
                case NavRequestKind.Reveal: Reveal(ElementOrNone(request.ElementId)); break;
            }
        }
        _navRequests.Clear();
    }

    private void ReadNavigationKeys()
    {
        if (SkipKeyboardNavigation) return;

        if (IsKeyPressed(PaperKey.Tab))
        {
            Navigate(IsKeyDown(PaperKey.LeftShift) || IsKeyDown(PaperKey.RightShift) ? NavigationDirection.Previous : NavigationDirection.Next);
            _tabConsumedFrame = true;
            return;
        }

        if (!KeyboardNavigation) return;

        if (WantsCaptureKeyboard)
        {
            if (ConsumeKey(PaperKey.Escape)) Cancel();
            return;
        }

        if (ConsumeKey(PaperKey.Up, true)) Navigate(NavigationDirection.Up);
        if (ConsumeKey(PaperKey.Down, true)) Navigate(NavigationDirection.Down);
        if (ConsumeKey(PaperKey.Left, true)) Navigate(NavigationDirection.Left);
        if (ConsumeKey(PaperKey.Right, true)) Navigate(NavigationDirection.Right);
        if (ConsumeKey(PaperKey.Enter) | ConsumeKey(PaperKey.KeypadEnter) | ConsumeKey(PaperKey.Space)) Submit();
        if (ConsumeKey(PaperKey.Escape)) Cancel();
    }

    private bool ConsumeKey(PaperKey key, bool repeat = false)
    {
        if (!(repeat ? IsKeyPressedOrRepeating(key) : IsKeyPressed(key))) return false;
        _navConsumedKeys[(int)key] = true;
        return true;
    }

    // Candidates in tree order, limited to the highest layer that has any, so a raised popup keeps navigation inside it.
    private void CollectNavCandidates()
    {
        _navCandidates.Clear();
        CollectNavCandidates(_rootElementHandle, Layer.Base);

        int top = int.MinValue;
        foreach (NavCandidate c in _navCandidates)
            top = Math.Max(top, c.Layer);

        // Compact the list to remove candidates whose Layer != top.
        int kept = 0;
        for (int i = 0; i < _navCandidates.Count; i++)
            if (_navCandidates[i].Layer == top)
                _navCandidates[kept++] = _navCandidates[i];
        _navCandidates.RemoveRange(kept, _navCandidates.Count - kept);

        _navOrder.Clear();
        foreach (NavCandidate c in _navCandidates)
            if (c.Handle.Data.TabIndex > 0) _navOrder.Add(c);
        _navOrder.Sort((a, b) => a.Handle.Data.TabIndex.CompareTo(b.Handle.Data.TabIndex));
        foreach (NavCandidate c in _navCandidates)
            if (c.Handle.Data.TabIndex <= 0) _navOrder.Add(c);
    }

    private void CollectNavCandidates(ElementHandle handle, int layer)
    {
        ref ElementData data = ref handle.Data;
        if (!data.Visible) return;
        layer = Math.Max(layer, data.Layer);

        if (handle.Index != _rootElementHandle.Index && IsNavigationCandidate(data))
            _navCandidates.Add(new NavCandidate(handle, layer, ScreenRectOf(handle)));

        foreach (int child in data.ChildIndices)
            CollectNavCandidates(new ElementHandle(this, child), layer);
    }

    internal static Rect ScreenRectOf(ElementHandle handle)
    {
        ref ElementData data = ref handle.Data;
        return data._isIdentityWorldTransform ? data.LayoutRect : TransformBoundsAABB(data._worldTransform, data.LayoutRect);
    }

    private int IndexOfCandidate(List<NavCandidate> list, int id)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i].Handle.Data.ID == id) return i;
        return -1;
    }

    private void ApplyAutoFocus()
    {
        if (_navCandidates.Count == 0) return;
        ElementHandle focused = ElementOrNone(_focusedElementId);
        bool focusInTopLayer = focused.IsValid && IsInsideCandidateLayer(focused);
        if (focusInTopLayer) return;

        NavCandidate? pick = DefaultCandidate(0, defaultOnly: true);
        if (pick != null)
            FocusByNavigation(pick.Value.Handle, FocusOrigin.Code);
    }

    // Whether focus sits in the layer the candidates were taken from, which a modal popup moves away from.
    private bool IsInsideCandidateLayer(ElementHandle element)
    {
        int layer = Layer.Base;
        for (ElementHandle e = element; e.IsValid; e = e.GetParentHandle())
            layer = Math.Max(layer, e.Data.Layer);
        return layer == _navCandidates[0].Layer;
    }

    private NavCandidate? DefaultCandidate(int scopeId, bool defaultOnly = false)
    {
        NavCandidate? first = null;
        foreach (NavCandidate c in scopeId == 0 ? _navCandidates : CandidatesIn(scopeId))
        {
            if (c.Handle.Data.DefaultFocus) return c;
            first ??= c;
        }
        if (defaultOnly) return null;
        if (scopeId != 0) return first;
        return _navOrder.Count > 0 ? _navOrder[0] : first;
    }

    private IEnumerable<NavCandidate> CandidatesIn(int scopeId)
    {
        foreach (NavCandidate c in _navCandidates)
            for (ElementHandle e = c.Handle; e.IsValid; e = e.GetParentHandle())
                if (e.Data.ID == scopeId)
                {
                    yield return c;
                    break;
                }
    }

    private void FocusDefaultIn(int scopeId)
    {
        NavCandidate? pick = DefaultCandidate(scopeId);
        if (pick != null)
            FocusByNavigation(pick.Value.Handle, FocusOrigin.Navigation);
    }

    private void FocusByNavigation(ElementHandle target, FocusOrigin origin)
    {
        if (origin == FocusOrigin.Navigation)
            _navigationActive = true;
        ChangeFocus(target, origin);
        _focusOrigin = origin;
        _navAnchorId = target.Data.ID;
        Reveal(target);
    }

    // The element navigation moves from: the focused one when navigation can reach it, else the anchor.
    private int NavigationOriginId()
    {
        if (IndexOfCandidate(_navCandidates, _focusedElementId) >= 0) return _focusedElementId;
        if (IndexOfCandidate(_navCandidates, _navAnchorId) >= 0) return _navAnchorId;
        return 0;
    }

    private void Move(NavigationDirection direction)
    {
        _navigationActive = true;
        if (_navCandidates.Count == 0) return;

        int fromId = NavigationOriginId();
        if (fromId == 0)
        {
            FocusDefaultIn(0);
            return;
        }

        NavCandidate? next = direction switch
        {
            NavigationDirection.Next => Step(fromId, 1),
            NavigationDirection.Previous => Step(fromId, -1),
            _ => Nearest(_navCandidates[IndexOfCandidate(_navCandidates, fromId)], direction),
        };

        if (next != null)
            FocusByNavigation(next.Value.Handle, FocusOrigin.Navigation);
    }

    private NavCandidate? Step(int fromId, int step)
    {
        int index = IndexOfCandidate(_navOrder, fromId);
        if (index < 0) return _navOrder[0];
        return _navOrder[(index + step + _navOrder.Count) % _navOrder.Count];
    }

    /// <summary>
    /// The closest candidate that lies in <paramref name="direction"/> from <paramref name="from"/>. Candidates
    /// wholly past its leading edge are preferred, and among them those that overlap it across the axis.
    /// </summary>
    private NavCandidate? Nearest(NavCandidate from, NavigationDirection direction)
    {
        NavCandidate? best = null;
        float bestScore = float.MaxValue;
        bool bestBeyond = false;

        Float2 axis = direction switch
        {
            NavigationDirection.Up => new Float2(0, -1),
            NavigationDirection.Down => new Float2(0, 1),
            NavigationDirection.Left => new Float2(-1, 0),
            _ => new Float2(1, 0),
        };
        bool horizontal = axis.Y == 0;
        Rect a = from.Rect;
        Float2 aCenter = (a.Min + a.Max) * 0.5f;

        foreach (NavCandidate c in _navCandidates)
        {
            if (c.Handle.Index == from.Handle.Index) continue;
            Rect b = c.Rect;
            Float2 bCenter = (b.Min + b.Max) * 0.5f;

            float centerAlong = horizontal ? (bCenter.X - aCenter.X) * axis.X : (bCenter.Y - aCenter.Y) * axis.Y;
            if (centerAlong <= 0.5f) continue;

            // Gap from the leading edge of the origin to the near edge of the candidate.
            float edgeGap = direction switch
            {
                NavigationDirection.Up => a.Min.Y - b.Max.Y,
                NavigationDirection.Down => b.Min.Y - a.Max.Y,
                NavigationDirection.Left => a.Min.X - b.Max.X,
                _ => b.Min.X - a.Max.X,
            };
            bool beyond = edgeGap >= -0.5f;
            if (bestBeyond && !beyond) continue;

            float crossGap = horizontal
                ? Math.Max(0, Math.Max(b.Min.Y - a.Max.Y, a.Min.Y - b.Max.Y))
                : Math.Max(0, Math.Max(b.Min.X - a.Max.X, a.Min.X - b.Max.X));
            float crossCenter = horizontal ? Math.Abs(bCenter.Y - aCenter.Y) : Math.Abs(bCenter.X - aCenter.X);

            float along = beyond ? Math.Max(0, edgeGap) : centerAlong;
            float score = along + crossGap * 3f + crossCenter * 0.1f;

            if ((beyond && !bestBeyond) || score < bestScore)
            {
                best = c;
                bestScore = score;
                bestBeyond = beyond;
            }
        }
        return best;
    }

    private void SubmitFocused()
    {
        _navigationActive = true;
        int originId = NavigationOriginId();
        if (originId == 0)
        {
            if (_navCandidates.Count > 0) FocusDefaultIn(0);
            return;
        }
        if (originId != _focusedElementId)
        {
            FocusByNavigation(FindElementByID(originId), FocusOrigin.Navigation);
            return;
        }

        ElementHandle target = FindElementByID(originId);
        ref ElementData data = ref target.Data;
        Rect rect = ScreenRectOf(target);
        Float2 center = (rect.Min + rect.Max) * 0.5f;
        var click = new ClickEvent(target, data.LayoutRect, center, PaperMouseBtn.Left, ClickPhase.Click) { IsSubmit = true };
        data.OnClick?.Invoke(click);
        PropagateEventToHookedChildren(target, center, static (child, pos) =>
        {
            ref ElementData childData = ref child.Data;
            childData.OnClick?.Invoke(new ClickEvent(child, childData.LayoutRect, pos, PaperMouseBtn.Left, ClickPhase.Click) { IsSubmit = true });
        });
        BubbleEventToParents(target, click);
    }

    private void CancelFocused()
    {
        _navigationActive = true;
        ElementHandle focused = ElementOrNone(_focusedElementId);
        if (focused.IsValid && WantsCaptureKeyboard)
        {
            ClearFocus();
            return;
        }

        ElementHandle start = focused.IsValid ? focused : ElementOrNone(_navAnchorId);
        for (ElementHandle e = start; e.IsValid; e = e.GetParentHandle())
        {
            ref ElementData data = ref e.Data;
            if (data.OnCancel == null) continue;
            var evt = new ElementEvent(e, data.LayoutRect, PointerPos);
            data.OnCancel(evt);
            if (evt.IsPropagationStopped) return;
        }
        OnCancel?.Invoke();
    }

    private void Reveal(ElementHandle target)
    {
        if (!target.IsValid) return;
        Rect targetRect = target.Data.LayoutRect;
        for (ElementHandle e = target.GetParentHandle(); e.IsValid; e = e.GetParentHandle())
        {
            ref ElementData data = ref e.Data;
            if (data.OnScrollIntoView == null) continue;
            var evt = new ScrollIntoViewEvent(e, data.LayoutRect, target, targetRect, PointerPos);
            data.OnScrollIntoView(evt);
            if (evt.IsPropagationStopped) return;
        }
    }
}
