// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.PaperUI.LayoutEngine;

namespace Prowl.PaperUI;

/// <summary> Manages a tree of UI elements stored in a dense array, providing creation, destruction, lookup by ID, and integrity validation for debugging. </summary>
public partial class Paper
{
    private ElementData[] _elements = new ElementData[1024];
    private int _elementCount = 0;
    // Slots at or past this index hold nothing from an earlier frame.
    private int _usedSlotCount = 0;
    private Stack<int> _freeIndices = new Stack<int>();
    private int _rootElementIndex = -1;

    // O(1) id -> index lookup, kept in sync with CreateElement/DestroyElement/ClearElements.
    // Replaces the per-frame O(N) linear scan FindElementHandleByID used to do (it runs many
    // times per frame across the interaction/hover/focus/hit-test paths).
    private readonly Dictionary<int, int> _idToIndex = [];

    public int ElementCount => _elementCount;

    /// <summary> Returns a writable reference to the ElementData at the given index. The index must be between 0 (inclusive) and ElementCount (exclusive); otherwise throws IndexOutOfRangeException. </summary>
    public ref ElementData GetElementData(int index)
    {
        if (index < 0 || index >= _elementCount)
            throw new IndexOutOfRangeException($"Element index {index} is out of range");
        return ref _elements[index];
    }

    /// <summary> Creates a new element with the specified id and returns a handle to it. If the id already exists, the element is still created but the existing style mapping is preserved. </summary>
    public ElementHandle CreateElement(int id)
    {
        int index;
        // Share the one persistent per-id style and reset it for this frame: current values revert
        // to defaults, and the builder's declarations below define the element (anything omitted
        // reverts). Persistent animation state survives the reset (it lives out-of-line).
        ElementStyle style = GetOrCreateStyle(id);
        style.BeginFrame();

        if (_freeIndices.Count > 0)
        {
            index = _freeIndices.Pop();
        }
        else
        {
            if (_elementCount >= _elements.Length)
            {
                // Resize array if needed
                var newElements = new ElementData[_elements.Length * 2];
                Array.Copy(_elements, newElements, _elementCount);
                _elements = newElements;
            }
            index = _elementCount;
            _elementCount++;
        }

        // The tree is rebuilt from scratch every frame, so the child list already in this slot is
        // last frame's for this same element: emptying it costs nothing and saves one allocation
        // per element per frame, which is the largest single cost of building a frame.
        ref ElementData elementData = ref _elements[index];
        List<int> childIndices = RecycleLists(ref elementData) ?? [];

        ElementData.Init(ref elementData, id);
        elementData._elementStyle = style;
        elementData.ChildIndices = childIndices;

        // First writer wins, matching the old linear scan's "return first match" for duplicate ids.
        _idToIndex.TryAdd(id, index);
        return new ElementHandle(this, index);
    }

    /// <summary> Destroys the element identified by the handle, recursively destroys all its children, and reclaims its storage for reuse. If the handle is not valid the call is silently ignored. </summary>
    public void DestroyElement(ElementHandle handle)
    {
        if (!handle.IsValid)
            return;

        ref ElementData elementData = ref handle.Data;

        // Without its root the tree has no layout left to read.
        if (handle.Index == _rootElementIndex) _layoutValid = false;

        // Drop a destroyed element from _layeredElements so reusing its slot cannot inherit a stale layer.
        for (int i = _layeredElements.Count - 1; i >= 0; i--)
        {
            if (_layeredElements[i].Index == handle.Index)
                _layeredElements.RemoveAt(i);
        }

        // Remove from parent's children list
        if (elementData.ParentIndex != -1)
        {
            ref ElementData parentData = ref GetElementData(elementData.ParentIndex);
            parentData.ChildIndices.Remove(handle.Index);
        }

        // Recursively destroy all children
        var childIndices = new List<int>(elementData.ChildIndices);
        foreach (int childIndex in childIndices)
        {
            var childHandle = new ElementHandle(this, childIndex);
            DestroyElement(childHandle);
        }

        // Clear the element data (capture the id first so we can drop it from the lookup)
        int destroyedId = elementData.ID;
        elementData = default;
        if (_idToIndex.TryGetValue(destroyedId, out int mappedIdx) && mappedIdx == handle.Index)
            _idToIndex.Remove(destroyedId);
        _freeIndices.Push(handle.Index);
    }

    /// <summary> Returns the ElementHandle of the root element, or throws InvalidOperationException if the root element has not been initialized. </summary>
    public ElementHandle GetRootElementHandle()
    {
        if (_rootElementIndex == -1)
            throw new InvalidOperationException("Root element not initialized");
        return new ElementHandle(this, _rootElementIndex);
    }

    internal void InitializeRootElement(float width, float height)
    {
        ElementHandle rootHandle = CreateElement(0);
        _rootElementIndex = rootHandle.Index;

        ref ElementData rootData = ref rootHandle.Data;
        rootData._elementStyle.SetDirectValue(GuiProp.Width, UnitValue.Pixels(width));
        rootData._elementStyle.SetDirectValue(GuiProp.Height, UnitValue.Pixels(height));
    }

    internal void ClearElements()
    {
        _usedSlotCount = Math.Max(_usedSlotCount, _elementCount);
        _elementCount = 0;
        _freeIndices.Clear();
        _rootElementIndex = -1;
        _idToIndex.Clear();
    }

    /// <summary>
    /// Empties the slots earlier frames filled and this one didn't reuse, so the callbacks and text of elements that are
    /// gone can be collected. Their child and command lists are kept for later elements.
    /// </summary>
    private void EndOfFrameCleanupElements()
    {
        for (int i = _elementCount; i < _usedSlotCount; i++)
        {
            ref ElementData elementData = ref _elements[i];
            List<int>? childIndices = RecycleLists(ref elementData);

            elementData = default;
            if (childIndices != null) elementData.ChildIndices = childIndices;
        }
        _usedSlotCount = _elementCount;
    }

    /// <summary>
    /// Hands a slot's command lists back to the pool and returns its child list, emptied, for the slot to keep, or
    /// <c>null</c> when the slot has none, as when it is new or its element was destroyed.
    /// </summary>
    private List<int>? RecycleLists(ref ElementData elementData)
    {
        List<int>? childIndices = elementData.ChildIndices;
        childIndices?.Clear();
        ReturnCommandList(elementData._renderCommands);
        ReturnCommandList(elementData._foregroundRenderCommands);
        return childIndices;
    }

    // Helper method to find element by ID. O(1) via _idToIndex, with an ID re-check so a stale/reused
    // slot can never resolve to the wrong element.
    /// <summary> Returns an ElementHandle for the element with the given numeric ID, or an invalid handle if no element with that ID exists. </summary>
    public ElementHandle FindElementHandleByID(int id)
    {
        if (_idToIndex.TryGetValue(id, out int index) && index >= 0 && index < _elementCount && _elements[index].ID == id)
            return new ElementHandle(this, index);
        return default;
    }

    // Validation method for debugging
    /// <summary> Validates parent-child relationship consistency of all elements. Throws InvalidOperationException if any element has a dangling parent reference, a missing child link, or an out-of-range index. </summary>
    public void ValidateElementIntegrity()
    {
        for (int i = 0; i < _elementCount; i++)
        {
            if (_freeIndices.Contains(i))
                continue;

            ref ElementData element = ref _elements[i];

            // Validate parent-child relationships
            if (element.ParentIndex != -1)
            {
                if (element.ParentIndex < 0 || element.ParentIndex >= _elementCount)
                    throw new InvalidOperationException($"Element {i} has invalid parent index {element.ParentIndex}");

                ref ElementData parent = ref _elements[element.ParentIndex];
                if (!parent.ChildIndices.Contains(i))
                    throw new InvalidOperationException($"Element {i} claims parent {element.ParentIndex} but parent doesn't list it as child");
            }

            foreach (int childIndex in element.ChildIndices)
            {
                if (childIndex < 0 || childIndex >= _elementCount)
                    throw new InvalidOperationException($"Element {i} has invalid child index {childIndex}");

                ref ElementData child = ref _elements[childIndex];
                if (child.ParentIndex != i)
                    throw new InvalidOperationException($"Element {i} claims child {childIndex} but child doesn't reference it as parent");
            }
        }
    }
}
