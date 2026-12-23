using System;
using System.Collections.Generic;

using Prowl.PaperUI.Events;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Vector;

namespace Prowl.PaperUI;

public partial class Paper
{
    #region State Query Methods

    /// <summary>
    /// Checks if an element is currently hovered.
    /// </summary>
    public bool IsElementHovered(int id) => _elementsInBubblePath.Contains(id) || IsHookedToHoveredParent(id);

    /// <summary>
    /// Checks if an element is currently active (pressed).
    /// </summary>
    public bool IsElementActive(int id) => _activeElementId == id || IsHookedToActiveParent(id);

    /// <summary>
    /// Checks if an element has input focus.
    /// </summary>
    public bool IsElementFocused(int id) => _focusedElementId == id || IsHookedToFocusedParent(id);

    /// <summary>
    /// Checks if an element is currently being dragged.
    /// </summary>
    public bool IsElementDragging(int id) =>
        (_activeIsDragging && _activeElementId == id) || IsHookedToDraggingParent(id);

    /// <summary>
    /// Checks if the current parent element is hovered.
    /// </summary>
    public bool IsParentHovered => IsElementHovered(CurrentParent.Data.ID);

    /// <summary> Whether the current parent element is active. </summary>
    public bool IsParentActive => _activeElementId == CurrentParent.Data.ID;

    /// <summary>
    /// Checks if the current parent element has input focus.
    /// </summary>
    public bool IsParentFocused => _focusedElementId == CurrentParent.Data.ID;

    /// <summary>
    /// Checks if the current parent element or any of its descendants has focus.
    /// Equivalent to CSS :focus-within.
    /// </summary>
    public bool IsParentFocusWithin => IsElementFocusWithin(CurrentParent.Data.ID);

    /// <summary>
    /// Checks if an element or any of its descendants has focus.
    /// Walks up from the focused element to see if it's a descendant.
    /// </summary>
    /// <summary>
    /// Cached set of ancestor IDs of the focused element, computed at end of each frame.
    /// Used by IsElementFocusWithin to check if an element contains focus,
    /// even in immediate-mode where child elements may not exist yet during the draw phase.
    /// </summary>
    private HashSet<int> _focusWithinAncestors = [];

    /// <summary> Checks if the element with the specified id, or any of its descendants, currently has input focus. Equivalent to CSS :focus-within. </summary>
    public bool IsElementFocusWithin(int id)
    {
        // Check the cached ancestor set from the previous frame
        return _focusWithinAncestors.Contains(id);
    }

    /// <summary>
    /// Called at end of frame after HandleInteractions to cache the focus ancestor chain.
    /// </summary>
    private void UpdateFocusWithinCache()
    {
        _focusWithinAncestors.Clear();
        if (_focusedElementId == 0) return;

        ElementHandle current = FindElementByID(_focusedElementId);
        int depth = 0;
        while (current.IsValid && depth < 100)
        {
            _focusWithinAncestors.Add(current.Data.ID);
            current = current.GetParentHandle();
            depth++;
        }
    }

    /// <summary>
    /// Checks if the current parent element is being dragged.
    /// </summary>
    public bool IsParentDragging => IsElementDragging(CurrentParent.Data.ID);

    #endregion

    #region Interaction Hooking

    /// <summary>
    /// Checks if an element is hooked to its parent's hover state.
    /// Walks up the parent chain recursively through hooked elements.
    /// </summary>
    private bool IsHookedToHoveredParent(int childId)
    {
        ElementHandle current = FindElementByID(childId);
        while (current.IsValid)
        {
            ref ElementData data = ref current.Data;
            if (!data.IsHookedToParent) return false;

            ElementHandle parent = current.GetParentHandle();
            if (!parent.IsValid) return false;

            if (_elementsInBubblePath.Contains(parent.Data.ID))
                return true;

            // Continue walking up if parent is also hooked
            current = parent;
        }
        return false;
    }

    /// <summary>
    /// Checks if an element is hooked to its parent's active state.
    /// Walks up the parent chain recursively through hooked elements.
    /// </summary>
    private bool IsHookedToActiveParent(int childId)
    {
        ElementHandle current = FindElementByID(childId);
        while (current.IsValid)
        {
            ref ElementData data = ref current.Data;
            if (!data.IsHookedToParent) return false;

            ElementHandle parent = current.GetParentHandle();
            if (!parent.IsValid) return false;

            if (_activeElementId == parent.Data.ID)
                return true;

            current = parent;
        }
        return false;
    }

    /// <summary>
    /// Checks if an element is hooked to its parent's focus state.
    /// Walks up the parent chain recursively through hooked elements.
    /// </summary>
    private bool IsHookedToFocusedParent(int childId)
    {
        ElementHandle current = FindElementByID(childId);
        while (current.IsValid)
        {
            ref ElementData data = ref current.Data;
            if (!data.IsHookedToParent) return false;

            ElementHandle parent = current.GetParentHandle();
            if (!parent.IsValid) return false;

            if (_focusedElementId == parent.Data.ID)
                return true;

            current = parent;
        }
        return false;
    }

    /// <summary>
    /// Checks if an element is hooked to its parent's dragging state.
    /// </summary>
    private bool IsHookedToDraggingParent(int childId)
    {
        ElementHandle childElement = FindElementByID(childId);
        if (!childElement.IsValid) return false;

        ref ElementData childData = ref childElement.Data;
        if (!childData.IsHookedToParent) return false;

        ElementHandle parent = childElement.GetParentHandle();
        if (!parent.IsValid) return false;

        return _activeIsDragging && _activeElementId == parent.Data.ID;
    }

    #endregion

    #region Interaction State

    // Element interaction state tracking
    private int _theHoveredElementId = 0;  // The ID of the element directly hovered by the pointer
    private int _activeElementId = 0;      // Currently active (pressed) element
    private int _focusedElementId = 0;     // Element with input focus

    // Drag tracking for the active element; only meaningful while _activeElementId != 0.
    private Float2 _dragStartPos;          // Pointer position when the active element was pressed
    private bool _activeIsDragging;        // Whether the active element has moved past the drag threshold

    // Hover tracking
    private HashSet<int> _wasHovered = [];  // Elements that were in the bubble path last frame
    private HashSet<int> _elementsInBubblePath = [];
    // Reused each frame by HandleHoverEvents so it doesn't allocate a HashSet every frame.
    private readonly HashSet<int> _leftElementsScratch = [];

    // Layered elements collected after layout for independent hit testing.
    // Each entry stores the element handle and the accumulated parent transform
    // (including scroll offsets) so hit testing uses the correct coordinates.
    private readonly List<ElementHandle> _layeredElements = [];

    // Public access to interaction state
    /// <summary> Gets the ID of the element currently under the pointer, or 0 if no element is hovered. </summary>
    public int HoveredElementId => _theHoveredElementId;
    /// <summary> Gets the ID of the currently active (pressed) element, or 0 if no element is active. </summary>
    public int ActiveElementId => _activeElementId;
    /// <summary> Gets the ID of the element that currently has input focus, or 0 if no element is focused. </summary>
    public int FocusedElementId => _focusedElementId;

    private PaperCursor _currentCursor = PaperCursor.Default;

    /// <summary>
    /// The mouse cursor shape requested by the element currently under the pointer (or the element
    /// being dragged), resolved by walking up the hierarchy for the nearest set cursor. Defaults to
    /// <see cref="PaperCursor.Default"/> when nothing requests one. Read this each frame - or hook
    /// <see cref="OnCursorChange"/> - and apply it to the OS window from your host application.
    /// </summary>
    public PaperCursor CurrentCursor => _currentCursor;

    /// <summary>Fires when <see cref="CurrentCursor"/> changes, so a host can set the OS cursor
    /// only on change rather than every frame.</summary>
    public event Action<PaperCursor>? OnCursorChange;

    /// <summary>
    /// Programmatically set focus to an element.
    /// If no element is specified, focuses the current parent.
    /// </summary>
    public void SetFocus(ElementHandle? element = null)
    {
        ElementHandle target = element ?? CurrentParent;
        if (!target.IsValid) return;
        ChangeFocus(target, FocusOrigin.Code);
    }

    /// <summary>
    /// Clear focus from any currently focused element, firing <c>OnFocusChange(false)</c> on it
    /// (and its hooked children) so it can react to losing focus.
    /// </summary>
    public void ClearFocus() => ChangeFocus(default, FocusOrigin.Code);

    /// <summary> Moves focus to <paramref name="target"/>, or clears it for an invalid handle, notifying the old element first. </summary>
    private void ChangeFocus(ElementHandle target, FocusOrigin origin)
    {
        int targetId = target.IsValid ? target.Data.ID : 0;
        if (_focusedElementId == targetId) return;

        // Switched before notifying so a handler that re-enters sees the new focus and stops.
        ElementHandle old = ElementOrNone(_focusedElementId);
        _focusedElementId = targetId;
        _focusOrigin = origin;
        if (target.IsValid && IsNavigationCandidate(target.Data))
            _navAnchorId = targetId;

        if (old.IsValid)
            NotifyFocus(old, false, origin);
        if (target.IsValid)
            NotifyFocus(target, true, origin);
    }

    // Id 0 is the root, so a cleared id must not resolve to it.
    private ElementHandle ElementOrNone(int id) => id == 0 ? default : FindElementByID(id);

    private static void NotifyFocus(ElementHandle element, bool focused, FocusOrigin origin)
    {
        element.Data.OnFocusChange?.Invoke(new FocusEvent(element, focused, origin));
        PropagateEventToHookedChildren(element, (focused, origin),
            static (child, s) => child.Data.OnFocusChange?.Invoke(new FocusEvent(child, s.focused, s.origin)));
    }

    /// <summary> Indicates whether the UI currently has a hovered or active (pressed) element, and therefore wants to capture the pointer. The host can check this to decide whether to forward pointer events to the UI or handle them elsewhere. </summary>
    public bool WantsCapturePointer => _theHoveredElementId != 0 || _activeElementId != 0;

    /// <summary> When set to true, suppresses keyboard navigation (Tab/Shift+Tab) for the current frame. Automatically reset to false at the end of each frame. </summary>
    public bool SkipKeyboardNavigation = false;

    #endregion

    #region Interaction Processing

    /// <summary>
    /// Main interaction handling method called each frame.
    /// </summary>
    private void HandleInteractions()
    {
        // Reset hover state
        _elementsInBubblePath.Clear();
        int previousHoveredElementId = _theHoveredElementId;
        _theHoveredElementId = 0;

        // Find the topmost element under the pointer
        ElementHandle topmostInteractable = _pointerPresent ? FindTopmostInteractableElement(ref _rootElementHandle, PointerPos) : default;

        if (topmostInteractable.IsValid)
        {
            _theHoveredElementId = topmostInteractable.Data.ID;
            BuildBubblePath(topmostInteractable);
        }

        // Process hover events
        HandleHoverEvents(previousHoveredElementId);

        // Resolve the desired mouse cursor. While an element is pressed/dragged its cursor wins
        // (so a resize/grab cursor sticks even if the pointer slips off the handle); otherwise the
        // hovered element decides.
        UpdateCursor();

        // Process scroll events
        if (_theHoveredElementId != 0 && (PointerWheel != 0 || PointerWheelX != 0))
        {
            ElementHandle hoveredElement = FindElementByID(_theHoveredElementId);
            if (hoveredElement.IsValid)
            {
                ref ElementData data = ref hoveredElement.Data;
                var scrollEvt = new ScrollEvent(hoveredElement, data.LayoutRect, PointerPos, PointerWheel, PointerWheelX);
                data.OnScroll?.Invoke(scrollEvt);
                BubbleEventToParents(hoveredElement, scrollEvt);
            }
        }

        // Process mouse button events
        HandleMouseEvents();

        // Navigation requests and built-in navigation keys, then key events for the focused element
        HandleNavigation();
        HandleKeyboardEvents();

        // Cache the focus ancestor chain for next frame's IsElementFocusWithin checks
        UpdateFocusWithinCache();

        SkipKeyboardNavigation = false; // Reset keyboard navigation skip flag at end of frame
    }

    #endregion

    #region Element Hit Testing

    /// <summary>
    /// Collects elements with non-Base layers. Called after layout, before interaction.
    /// Any element with <see cref="ElementData.Layer"/> &gt; <see cref="Layer.Base"/> is
    /// stored separately for layer-aware hit-testing.
    /// </summary>
    private void CollectLayeredElements(ElementHandle handle)
    {
        if (!handle.IsValid) return;
        ref ElementData data = ref handle.Data;

        // Skip hidden subtrees rather than walk them looking for raised layers. The hit-test
        // walks refuse hidden elements anyway, so this is about not gathering and then
        // repeatedly rescanning candidates that can never answer.
        if (!data.Visible) return;

        if (data.Layer > Layer.Base)
        {
            _layeredElements.Add(handle);
        }

        // Raised layers inside an isolating element are resolved inside it, not globally.
        if (data._isolateLayers) return;

        foreach (int childIndex in data.ChildIndices)
            CollectLayeredElements(new ElementHandle(this, childIndex));
    }

    /// <summary>
    /// Finds the topmost interactable element under the pointer. Walks layered elements
    /// from highest layer to lowest (last-added wins ties so DFS-front of the same layer
    /// hits first), then falls back to the Base tree.
    /// </summary>
    private ElementHandle FindTopmostInteractableElement(ref ElementHandle handle, Float2 point)
    {
        // Find the highest layer present, hit-test that tier, then step down. O(N*L)
        // in the worst case where N = layered count and L = distinct layers, but both
        // are tiny in practice (a handful of popovers / modals / tooltips).
        int currentLayer = int.MinValue;
        bool any = false;
        foreach (ElementHandle le in _layeredElements)
        {
            if (le.Data.Layer > currentLayer) { currentLayer = le.Data.Layer; any = true; }
        }

        while (any)
        {
            // Last-added of this layer = front (DFS order), so iterate in reverse.
            for (int i = _layeredElements.Count - 1; i >= 0; i--)
            {
                ElementHandle layered = _layeredElements[i];
                if (layered.Data.Layer != currentLayer) continue;

                ElementHandle found = HitTestElementTree(ref layered, point);
                if (found.IsValid) return found;
            }

            // Step to the next-highest layer below the one we just tested.
            int next = int.MinValue;
            any = false;
            foreach (ElementHandle le in _layeredElements)
            {
                int l = le.Data.Layer;
                if (l < currentLayer && l > next) { next = l; any = true; }
            }
            currentLayer = next;
        }

        // Finally, Base layer tree walk (skipping anything that landed in _layeredElements).
        return HitTestBaseLayer(ref handle, point);
    }

    /// <summary>
    /// Whether a canvas point lands on something drawn or interactive in the last laid out frame. A bare
    /// layout container over nothing does not count, so a host can let a ray pass through the empty parts
    /// of a canvas placed in a 3D scene. Valid between <see cref="EndFrame"/> and the next <see cref="BeginFrame"/>.
    /// Does not touch the pointer or hover.
    /// </summary>
    public bool HitsElement(Float2 point)
    {
        ElementHandle current = FindTopmostInteractableElement(ref _rootElementHandle, point);
        while (current.IsValid && current.Index != _rootElementHandle.Index)
        {
            ref ElementData data = ref current.Data;
            Float2 local = data._isIdentityWorldTransform ? point : data._worldInverse.TransformPoint(point);
            if (IsSolid(data) && IsPointOverElementData(data, local.X, local.Y))
                return true;
            current = current.GetParentHandle();
        }
        return false;
    }

    // Draws something of its own or reacts to the pointer
    private static bool IsSolid(in ElementData data)
    {
        if (data.OnClick != null || data.OnPress != null || data.OnRelease != null || data.OnDoubleClick != null ||
            data.OnRightClick != null || data.OnHeld != null || data.OnDragStart != null || data.OnDragging != null ||
            data.OnDragEnd != null || data.OnScroll != null || data.OnHover != null || data.OnEnter != null ||
            data.OnLeave != null)
            return true;

        if (!string.IsNullOrEmpty(data.Paragraph) || data._renderCommands is { Count: > 0 } || data._foregroundRenderCommands is { Count: > 0 })
            return true;

        ElementStyle style = data._elementStyle;
        return style.GetBackgroundColor().A > 0
            || style.GetBackgroundGradient().Type != GradientType.None
            || style.GetBackdropBlur() > 0f
            || (style.GetBorderWidth() > 0f && style.GetBorderColor().A > 0);
    }

    /// <summary>
    /// Hit tests an element and its children as an independent tree (no parent clipping).
    /// Used for Topmost/Overlay elements.
    /// </summary>
    private ElementHandle HitTestElementTree(ref ElementHandle handle, Float2 point, bool isRoot = true)
    {
        if (!handle.IsValid) return default;
        ref ElementData data = ref handle.Data;

        // Layout skips a hidden element, so the rectangle it still carries is an empty one at
        // its parent's corner. The bounds test below is inclusive, so without this it would
        // still answer for that one point and take the pointer from whatever is drawn there.
        if (!data.Visible) return default;

        // Resolved once for the frame. Where nothing in the ancestry transforms anything, which
        // is the usual case, the pointer is already in the element's own space.
        Float2 local = data._isIdentityWorldTransform
            ? point
            : data._worldInverse.TransformPoint(point);
        bool isPointerOver = IsPointOverElementData(data, local.X, local.Y);

        // The layered root itself is not clipped by its original parent,
        // but children within the layered tree respect their own scissor.
        bool shouldCheckChildren = isRoot || data._scissorEnabled == false || isPointerOver;

        if (shouldCheckChildren)
        {
            if (data._isolateLayers)
            {
                ElementHandle found = HitTestIsolatedChildren(handle, point);
                if (found.IsValid) return found;
            }
            else
            {
                List<int> childIndices = data.ChildIndices;
                for (int i = childIndices.Count - 1; i >= 0; i--)
                {
                    var childHandle = new ElementHandle(handle.Owner, childIndices[i]);
                    ElementHandle found = HitTestElementTree(ref childHandle, point, false);
                    if (found.IsValid) return found;
                }
            }
        }

        if (!isPointerOver || data.IsNotInteractable)
            return default;

        return handle;
    }

    private readonly Stack<List<ElementHandle>> _isolatedLayerPool = new();

    /// <summary>
    /// Hit tests the children of an element that isolates its layers: its own raised layers first,
    /// highest down, then its base tree. The same rules as the whole screen, scoped to one element.
    /// </summary>
    private ElementHandle HitTestIsolatedChildren(ElementHandle isolating, Float2 point)
    {
        List<ElementHandle> layered = _isolatedLayerPool.Count > 0 ? _isolatedLayerPool.Pop() : [];
        layered.Clear();
        foreach (int childIndex in isolating.Data.ChildIndices)
            CollectIsolatedLayers(new ElementHandle(this, childIndex), layered);

        ElementHandle result = default;
        int currentLayer = int.MaxValue;
        while (!result.IsValid)
        {
            int next = int.MinValue;
            foreach (ElementHandle le in layered)
                if (le.Data.Layer < currentLayer && le.Data.Layer > next) next = le.Data.Layer;
            if (next == int.MinValue) break;
            currentLayer = next;
            for (int i = layered.Count - 1; i >= 0 && !result.IsValid; i--)
            {
                ElementHandle candidate = layered[i];
                if (candidate.Data.Layer == currentLayer)
                    result = HitTestElementTree(ref candidate, point);
            }
        }

        if (!result.IsValid)
        {
            List<int> childIndices = isolating.Data.ChildIndices;
            for (int i = childIndices.Count - 1; i >= 0 && !result.IsValid; i--)
            {
                var childHandle = new ElementHandle(this, childIndices[i]);
                result = HitTestBaseLayer(ref childHandle, point);
            }
        }

        _isolatedLayerPool.Push(layered);
        return result;
    }

    private void CollectIsolatedLayers(ElementHandle handle, List<ElementHandle> into)
    {
        ref ElementData data = ref handle.Data;
        if (!data.Visible) return;
        if (data.Layer > Layer.Base)
        {
            into.Add(handle);
            return;
        }
        if (data._isolateLayers) return;
        foreach (int childIndex in data.ChildIndices)
            CollectIsolatedLayers(new ElementHandle(this, childIndex), into);
    }

    /// <summary>
    /// Hit tests the Base layer tree, skipping elements on other layers.
    /// </summary>
    private ElementHandle HitTestBaseLayer(ref ElementHandle handle, Float2 point)
    {
        if (!handle.IsValid) return default;
        ref ElementData data = ref handle.Data;

        // Skip non-Base elements (they're handled independently)
        if (data.Layer != Layer.Base) return default;

        // Hidden elements are not laid out, so their bounds mean nothing; see HitTestElementTree.
        if (!data.Visible) return default;

        // Resolved once for the frame. Where nothing in the ancestry transforms anything, which
        // is the usual case, the pointer is already in the element's own space.
        Float2 local = data._isIdentityWorldTransform
            ? point
            : data._worldInverse.TransformPoint(point);
        bool isPointerOver = IsPointOverElementData(data, local.X, local.Y);

        bool shouldCheckChildren = data._scissorEnabled == false || isPointerOver;

        List<int> childIndices = data.ChildIndices;
        if (shouldCheckChildren && data._isolateLayers)
        {
            ElementHandle found = HitTestIsolatedChildren(handle, point);
            if (found.IsValid) return found;
        }
        else if (shouldCheckChildren && childIndices.Count > 0)
        {
            for (int i = childIndices.Count - 1; i >= 0; i--)
            {
                var childHandle = new ElementHandle(handle.Owner, childIndices[i]);
                ElementHandle found = HitTestBaseLayer(ref childHandle, point);
                if (found.IsValid) return found;
            }
        }

        if (!isPointerOver || data.IsNotInteractable)
            return default;

        return handle;
    }

    /// <summary>
    /// Tests if a point in local coordinates is within an element.
    /// </summary>
    private static bool IsPointOverElementData(in ElementData data, float localX, float localY)
    {
        return localX >= data.X &&
                localX <= data.X + data.LayoutWidth &&
                localY >= data.Y &&
                localY <= data.Y + data.LayoutHeight;
    }

    #endregion

    #region Event Propagation

    /// <summary>
    /// Builds the hover path from an element all the way to the root.
    /// This always walks to root so that IsElementHovered works for all ancestors.
    /// StopPropagation only affects event dispatch (BubbleEventToParents), not hover state.
    /// </summary>
    private void BuildBubblePath(in ElementHandle handle)
    {
        ElementHandle current = handle;
        while (current.IsValid)
        {
            ref ElementData data = ref current.Data;
            _elementsInBubblePath.Add(data.ID);
            current = current.GetParentHandle();
        }
    }

    /// <summary>
    /// Resolves the desired mouse cursor and raises <see cref="OnCursorChange"/> if it changed.
    /// A pressed/dragged element wins over the hovered one; on each element up the chain a dragged
    /// element prefers <see cref="ElementData.CursorDragging"/> then <see cref="ElementData.Cursor"/>,
    /// and the nearest set cursor wins (CSS-like inheritance).
    /// </summary>
    private void UpdateCursor()
    {
        bool dragging = _activeElementId != 0;
        int fromId = dragging ? _activeElementId : _theHoveredElementId;

        PaperCursor resolved = PaperCursor.Default;
        ElementHandle current = fromId != 0 ? FindElementByID(fromId) : default;
        while (current.IsValid)
        {
            ref ElementData data = ref current.Data;
            if (dragging && data.CursorDragging != PaperCursor.Inherit)
            {
                resolved = data.CursorDragging;
                break;
            }
            if (data.Cursor != PaperCursor.Inherit)
            {
                resolved = data.Cursor;
                break;
            }
            current = current.GetParentHandle();
        }

        if (resolved != _currentCursor)
        {
            _currentCursor = resolved;
            OnCursorChange?.Invoke(resolved);
        }
    }

    /// <summary>
    /// Propagates an event up the element hierarchy.
    /// Stops if the source element has StopPropagation set, if the event's
    /// StopPropagation() was called, or if a parent element has StopPropagation set.
    /// </summary>
    private static void BubbleEventToParents(in ElementHandle element, ElementEvent evt)
    {
        ref ElementData data = ref element.Data;
        bool drag = evt is DragEvent;
        if (data.StopPropagation || (drag && data.StopDragPropagation) || evt.IsPropagationStopped)
            return;

        ElementHandle current = element.GetParentHandle();
        while (current.IsValid)
        {
            data = ref current.Data;

            // Retarget event to current parent and invoke its handler
            evt.Retarget(current, data.LayoutRect);
            InvokeHandler(data, evt);

            if (data.StopPropagation || (drag && data.StopDragPropagation) || evt.IsPropagationStopped)
                break;
            current = current.GetParentHandle();
        }
    }

    /// <summary>
    /// Invokes the appropriate event handler on the element based on the event type.
    /// </summary>
    private static void InvokeHandler(in ElementData data, ElementEvent evt)
    {
        switch (evt)
        {
            case DragEvent drag:
                // Determine which drag handler to invoke based on context.
                // The caller tags the event so we know which phase we're in.
                if (drag.Phase == DragPhase.Start)
                    data.OnDragStart?.Invoke(drag);
                else if (drag.Phase == DragPhase.Dragging)
                    data.OnDragging?.Invoke(drag);
                else if (drag.Phase == DragPhase.End)
                    data.OnDragEnd?.Invoke(drag);
                break;
            case ScrollEvent scroll:
                data.OnScroll?.Invoke(scroll);
                break;
            case ClickEvent click:
                if (click.Phase == ClickPhase.Click)
                    data.OnClick?.Invoke(click);
                else if (click.Phase == ClickPhase.Press)
                    data.OnPress?.Invoke(click);
                else if (click.Phase == ClickPhase.Release)
                    data.OnRelease?.Invoke(click);
                else if (click.Phase == ClickPhase.DoubleClick)
                    data.OnDoubleClick?.Invoke(click);
                else if (click.Phase == ClickPhase.RightClick)
                    data.OnRightClick?.Invoke(click);
                else if (click.Phase == ClickPhase.Held)
                    data.OnHeld?.Invoke(click);
                break;
            default:
                // ElementEvent base (hover/enter/leave) - handled separately
                break;
        }
    }

    /// <summary>
    /// Propagates an event to immediate hooked children of an element. The handler receives
    /// <paramref name="state"/> rather than capturing it, so callers can pass a static lambda
    /// and avoid allocating a closure and delegate on every call.
    /// </summary>
    private static void PropagateEventToHookedChildren<TState>(in ElementHandle element, TState state, Action<ElementHandle, TState> eventHandler)
    {
        ref ElementData data = ref element.Data;

        // Early exit optimization - if this element has no hooked children, skip entirely
        if (!data.IsAHookedParent)
            return;

        List<int> childIndices = data.ChildIndices;
        foreach (int childIndex in childIndices)
        {
            ElementHandle childElement = new ElementHandle(element.Owner, childIndex);
            if (childElement.IsValid)
            {
                ref ElementData childData = ref childElement.Data;
                if (childData.IsHookedToParent)
                {
                    eventHandler(childElement, state);
                }
            }
        }
    }

    #endregion

    #region Event Handlers

    /// <summary>
    /// Handles hover, enter, and leave events.
    /// </summary>
    private void HandleHoverEvents(int previousHoveredElementId)
    {
        // Find elements that were previously hovered but are no longer in bubble path
        // Plain loops rather than UnionWith/ExceptWith, which enumerate the other set through
        // IEnumerable<int> and so box its enumerator.
        HashSet<int> leftElements = _leftElementsScratch;
        leftElements.Clear();
        foreach (int id in _wasHovered)
        {
            if (!_elementsInBubblePath.Contains(id))
                leftElements.Add(id);
        }

        // Trigger leave events
        foreach (int leftElementId in leftElements)
        {
            ElementHandle leftElement = FindElementByID(leftElementId);
            if (leftElement.IsValid)
            {
                ref ElementData data = ref leftElement.Data;
                if (data.OnLeave != null)
                {
                    data.OnLeave(new ElementEvent(leftElement, data.LayoutRect, PointerPos));

                    // Propagate leave event to hooked children
                    PropagateEventToHookedChildren(leftElement, PointerPos, static (child, pointerPos) =>
                    {
                        ref ElementData childData = ref child.Data;
                        childData.OnLeave?.Invoke(new ElementEvent(child, childData.LayoutRect, pointerPos));
                    });
                }
            }
            _wasHovered.Remove(leftElementId);
        }

        // Trigger enter and hover events
        foreach (int hoveredId in _elementsInBubblePath)
        {
            ElementHandle hoveredElement = FindElementByID(hoveredId);
            if (hoveredElement.IsValid)
            {
                ref ElementData data = ref hoveredElement.Data;
                // Only trigger enter event if element wasn't hovered before
                if (!_wasHovered.Contains(hoveredId) && data.OnEnter != null)
                {
                    data.OnEnter(new ElementEvent(hoveredElement, data.LayoutRect, PointerPos));

                    // Propagate enter event to hooked children
                    PropagateEventToHookedChildren(hoveredElement, PointerPos, static (child, pointerPos) =>
                    {
                        ref ElementData childData = ref child.Data;
                        childData.OnEnter?.Invoke(new ElementEvent(child, childData.LayoutRect, pointerPos));
                    });
                }

                // Always trigger hover event
                data.OnHover?.Invoke(new ElementEvent(hoveredElement, data.LayoutRect, PointerPos));

                // Propagate hover event to hooked children
                PropagateEventToHookedChildren(hoveredElement, PointerPos, static (child, pointerPos) =>
                {
                    ref ElementData childData = ref child.Data;
                    childData.OnHover?.Invoke(new ElementEvent(child, childData.LayoutRect, pointerPos));
                });

                _wasHovered.Add(hoveredId);
            }
        }
    }

    /// <summary>
    /// Handles mouse button events including clicks, drags, and releases.
    /// </summary>
    private void HandleMouseEvents()
    {
        bool leftMousePressed = IsPointerPressed(PaperMouseBtn.Left);
        bool rightMousePressed = IsPointerPressed(PaperMouseBtn.Right);
        bool leftMouseReleased = IsPointerReleased(PaperMouseBtn.Left);
        bool rightMouseReleased = IsPointerReleased(PaperMouseBtn.Right);

        // Handle press
        if (leftMousePressed || rightMousePressed)
        {
            _navigationActive = false;
            if (_theHoveredElementId != 0)
            {
                _activeElementId = _theHoveredElementId;
                _dragStartPos = PointerPos;
                _activeIsDragging = false;

                ElementHandle activeElement = FindElementByID(_activeElementId);
                if (activeElement.IsValid)
                {
                    ref ElementData data = ref activeElement.Data;

                    var pressEvt = new ClickEvent(activeElement, data.LayoutRect, PointerPos, leftMousePressed ? PaperMouseBtn.Left : PaperMouseBtn.Right, ClickPhase.Press);
                    data.OnPress?.Invoke(pressEvt);
                    PropagateClickToHookedChildren(activeElement, ClickPhase.Press, pressEvt.Button);
                    BubbleEventToParents(activeElement, pressEvt);

                    if (data.IsFocusable)
                        ChangeFocus(activeElement, FocusOrigin.Pointer);
                }
            }
        }
        // Handle release
        else if (leftMouseReleased || rightMouseReleased)
        {
            if (_activeElementId != 0)
            {
                ElementHandle activeElement = FindElementByID(_activeElementId);

                if (activeElement.IsValid)
                {
                    ref ElementData data = ref activeElement.Data;

                    // Handle drag end if element was being dragged
                    if (_activeIsDragging)
                    {
                        Float2 startPos = _dragStartPos;
                        Float2 endPos = PointerPos;
                        Float2 delta = endPos - startPos;

                        var dragEndEvt = new DragEvent(activeElement, data.LayoutRect, PointerPos, startPos, PointerDelta, delta, DragPhase.End);
                        data.OnDragEnd?.Invoke(dragEndEvt);
                        PropagateDragToHookedChildren(activeElement, startPos, PointerDelta, delta, DragPhase.End);
                        BubbleEventToParents(activeElement, dragEndEvt);
                    }

                    // If released over the same element that was pressed AND not dragging, it's a click
                    if (leftMouseReleased && _theHoveredElementId == _activeElementId && !_activeIsDragging)
                    {
                        var clickEvt = new ClickEvent(activeElement, data.LayoutRect, PointerPos, PaperMouseBtn.Left, ClickPhase.Click);
                        data.OnClick?.Invoke(clickEvt);
                        PropagateClickToHookedChildren(activeElement, ClickPhase.Click, PaperMouseBtn.Left);
                        BubbleEventToParents(activeElement, clickEvt);
                    }

                    // Release event
                    var releaseEvt = new ClickEvent(activeElement, data.LayoutRect, PointerPos, leftMouseReleased ? PaperMouseBtn.Left : PaperMouseBtn.Right, ClickPhase.Release);
                    data.OnRelease?.Invoke(releaseEvt);
                    PropagateClickToHookedChildren(activeElement, ClickPhase.Release, releaseEvt.Button);
                    BubbleEventToParents(activeElement, releaseEvt);

                    // If released over the same element that was pressed AND not dragging, it's a right click
                    if (rightMouseReleased && _theHoveredElementId == _activeElementId && !_activeIsDragging)
                    {
                        var rightClickEvt = new ClickEvent(activeElement, data.LayoutRect, PointerPos, PaperMouseBtn.Right, ClickPhase.RightClick);
                        data.OnRightClick?.Invoke(rightClickEvt);
                        PropagateClickToHookedChildren(activeElement, ClickPhase.RightClick, PaperMouseBtn.Right);
                        BubbleEventToParents(activeElement, rightClickEvt);
                    }
                }

                _activeElementId = 0;
                _activeIsDragging = false;
            }
        }

        // Handle double-click
        if (IsPointerDoubleClick(PaperMouseBtn.Left))
        {
            if (_theHoveredElementId != 0)
            {
                ElementHandle hoveredElement = FindElementByID(_theHoveredElementId);
                if (hoveredElement.IsValid)
                {
                    ref ElementData data = ref hoveredElement.Data;

                    var dblClickEvt = new ClickEvent(hoveredElement, data.LayoutRect, PointerPos, PaperMouseBtn.Left, ClickPhase.DoubleClick);
                    data.OnDoubleClick?.Invoke(dblClickEvt);
                    PropagateClickToHookedChildren(hoveredElement, ClickPhase.DoubleClick, PaperMouseBtn.Left);
                    BubbleEventToParents(hoveredElement, dblClickEvt);
                }
            }
        }

        // Handle held + dragging
        if (IsPointerDown(PaperMouseBtn.Left) && _activeElementId != 0)
        {
            ElementHandle activeElement = FindElementByID(_activeElementId);
            if (activeElement.IsValid)
            {
                ref ElementData data = ref activeElement.Data;

                var heldEvt = new ClickEvent(activeElement, data.LayoutRect, PointerPos, PaperMouseBtn.Left, ClickPhase.Held);
                data.OnHeld?.Invoke(heldEvt);
                PropagateClickToHookedChildren(activeElement, ClickPhase.Held, PaperMouseBtn.Left);
                BubbleEventToParents(activeElement, heldEvt);

                if (IsPointerMoving)
                {
                    bool wasDragging = _activeIsDragging;
                    Float2 startPos = _dragStartPos;
                    Float2 currentPos = PointerPos;

                    // Total movement since the initial click; TotalDelta always measures from there.
                    Float2 totalDelta = currentPos - startPos;
                    Float2 threshold = DragThreshold;
                    bool dragExceedsThreshold = Math.Abs(totalDelta.X) > threshold.X || Math.Abs(totalDelta.Y) > threshold.Y;

                    // Only start dragging if we've moved beyond the threshold
                    if (!wasDragging && dragExceedsThreshold)
                    {
                        // First drag frame: report the movement accumulated since the click
                        // (including the threshold pixels) rather than just this frame's delta, so
                        // the drag begins from the original press position with nothing lost.
                        var dragStartEvt = new DragEvent(activeElement, data.LayoutRect, PointerPos, startPos, totalDelta, totalDelta, DragPhase.Start);
                        data.OnDragStart?.Invoke(dragStartEvt);
                        PropagateDragToHookedChildren(activeElement, startPos, totalDelta, totalDelta, DragPhase.Start);
                        BubbleEventToParents(activeElement, dragStartEvt);

                        _activeIsDragging = true;
                    }

                    // Don't fire the Dragging event until after the DragStart event has been fired.
                    if (wasDragging || dragExceedsThreshold)
                    {
                        // Per-frame delta. On the frame the drag starts it spans the whole distance from
                        // the initial click; on later frames it is just the movement since last frame.
                        Float2 frameDelta = wasDragging ? PointerDelta : totalDelta;

                        var draggingEvt = new DragEvent(activeElement, data.LayoutRect, PointerPos, startPos, frameDelta, totalDelta, DragPhase.Dragging);
                        data.OnDragging?.Invoke(draggingEvt);
                        PropagateDragToHookedChildren(activeElement, startPos, frameDelta, totalDelta, DragPhase.Dragging);
                        BubbleEventToParents(activeElement, draggingEvt);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Propagates a click event to hooked children of an element.
    /// </summary>
    private void PropagateClickToHookedChildren(in ElementHandle element, ClickPhase phase, PaperMouseBtn button)
    {
        PropagateEventToHookedChildren(element, (PointerPos, button, phase), static (child, s) =>
        {
            ref ElementData childData = ref child.Data;
            var evt = new ClickEvent(child, childData.LayoutRect, s.PointerPos, s.button, s.phase);
            InvokeHandler(childData, evt);
        });
    }

    /// <summary>
    /// Propagates a drag event to hooked children of an element.
    /// </summary>
    private void PropagateDragToHookedChildren(in ElementHandle element, Float2 startPos, Float2 delta, Float2 totalDelta, DragPhase phase)
    {
        PropagateEventToHookedChildren(element, (PointerPos, startPos, delta, totalDelta, phase), static (child, s) =>
        {
            ref ElementData childData = ref child.Data;
            var evt = new DragEvent(child, childData.LayoutRect, s.PointerPos, s.startPos, s.delta, s.totalDelta, s.phase);
            InvokeHandler(childData, evt);
        });
    }

    /// <summary>
    /// Process keyboard events for the focused element
    /// </summary>
    private void HandleKeyboardEvents()
    {
        if (_tabConsumedFrame)
            return;

        // If no element has focus, there's nothing to do for other keys
        if (_focusedElementId == 0)
            return;

        ElementHandle focusedElement = FindElementByID(_focusedElementId);
        if (!focusedElement.IsValid)
            return;

        ref ElementData data = ref focusedElement.Data;

        // Process key presses
        foreach (PaperKey key in KeyValues)
        {
            if (IsKeyPressed(key) && !_navConsumedKeys[(int)key])
            {
                bool repeating = IsKeyRepeating(key);
                data.OnKeyPressed?.Invoke(new KeyEvent(focusedElement, key, repeating));

                // Propagate Key Pressed to hooked children
                PropagateEventToHookedChildren(focusedElement, (key, repeating), static (child, s) =>
                {
                    ref ElementData childData = ref child.Data;
                    childData.OnKeyPressed?.Invoke(new KeyEvent(child, s.key, s.repeating));
                });
            }
        }

        // Process text input
        while (InputString.Count > 0)
        {
            char c = InputString.Dequeue();
            data.OnTextInput?.Invoke(new TextInputEvent(focusedElement, c));

            // Propagate Text Input to hooked children
            PropagateEventToHookedChildren(focusedElement, c, static (child, ch) =>
            {
                ref ElementData childData = ref child.Data;
                childData.OnTextInput?.Invoke(new TextInputEvent(child, ch));
            });
        }
    }

    #endregion
}
