// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Numerics;

using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Quill;

public partial class Canvas
{
    private CanvasSnapshot? _capture;
    private int _captureVertexStart;
    private int _captureIndexStart;
    private int _captureDrawCall;
    private int _captureDrawCallElements;
    private int _captureStateDepth = -1;
    private bool _captureBroken;
    private ProwlCanvasState _captureState;
    private int _captureAnchorVersion;
    private int _captureTextDraws;
    private int _captureTessellations;
    private int _captureNewDrawCallRequests;

    private int _anchorVersion;
    private int _newDrawCallRequests;
    internal int _textDraws;
    private int _tessellations;

    /// <summary>True between <see cref="BeginSnapshot"/> and <see cref="EndSnapshot"/>.</summary>
    public bool IsCapturing => _capture != null;

    /// <summary>
    /// Starts recording everything drawn until <see cref="EndSnapshot"/> into <paramref name="snapshot"/>.
    /// (<paramref name="x"/>, <paramref name="y"/>) is the anchor in the current local space, and
    /// passing a different anchor to <see cref="DrawSnapshot"/> moves the geometry with it.
    /// Snapshots do not nest, but a snapshot can be replayed while another is being recorded.
    /// </summary>
    public void BeginSnapshot(CanvasSnapshot snapshot, float x, float y)
    {
        if (_capture != null) throw new InvalidOperationException("A snapshot is already being captured.");

        _capture = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        snapshot._owner = this;
        _captureVertexStart = _vertices._count;
        _captureIndexStart = _indices._count;
        _captureDrawCall = _drawCalls.Count - 1;
        _captureDrawCallElements = _captureDrawCall >= 0 ? _drawCalls[_captureDrawCall].ElementCount : 0;
        _captureStateDepth = _savedStateCount;
        _captureBroken = false;
        _state._uniformsShared = true;
        _captureState = _state;
        _captureAnchorVersion = _anchorVersion;
        _captureTextDraws = _textDraws;
        _captureTessellations = _tessellations;
        _captureNewDrawCallRequests = _newDrawCallRequests;

        ref readonly Transform2D t = ref _state._transform;
        snapshot._originX = t.A * x + t.C * y + t.E;
        snapshot._originY = t.B * x + t.D * y + t.F;
        snapshot._a = t.A;
        snapshot._b = t.B;
        snapshot._c = t.C;
        snapshot._d = t.D;
        snapshot._framebufferScale = _framebufferScale;
        snapshot._globalAlpha = _globalAlpha;
        snapshot._antiAlias = _antiAlias;
        snapshot._incomingBrush = _state._brush;
        snapshot._incomingBrushIsPlain = IsPlain(in _state._brush);
        snapshot._incomingScissor = _state._scissor;
        snapshot._incomingScissorExtent = _state._scissorExtent;
        snapshot._atlasVersion = _scribeRenderer.FontEngine.AtlasVersion;
        snapshot.IsValid = false;
    }

    /// <summary>
    /// Stops recording and stores the geometry. Returns false when the drawing cannot be replayed
    /// faithfully, for example when it left canvas state changed or restored a state saved before
    /// the capture began. The geometry is still drawn this frame either way.
    /// </summary>
    public bool EndSnapshot()
    {
        CanvasSnapshot s = _capture ?? throw new InvalidOperationException("No snapshot is being captured.");
        int savedStates = _captureStateDepth;
        _capture = null;
        _captureStateDepth = -1;

        bool valid = !_captureBroken
            && _savedStateCount == savedStates
            && _globalAlpha == s._globalAlpha
            && _antiAlias == s._antiAlias
            && _scribeRenderer.FontEngine.AtlasVersion == s._atlasVersion
            && SameStateAsCapture();

        int vertexCount = _vertices._count - _captureVertexStart;
        int indexCount = _indices._count - _captureIndexStart;
        s.EnsureCapacity(vertexCount, indexCount);
        Array.Copy(_vertices._array, _captureVertexStart, s._vertices, 0, vertexCount);

        // Rebase to zero. An index below the captured range wraps to a huge value and fails the bound too.
        uint start = (uint)_captureVertexStart;
        uint max = 0;
        uint[] src = _indices._array;
        uint[] dst = s._indices;
        for (int i = 0; i < indexCount; i++)
        {
            uint index = src[_captureIndexStart + i] - start;
            dst[i] = index;
            if (index > max) max = index;
        }
        if (indexCount > 0 && max >= (uint)vertexCount)
            valid = false;

        int previousSegments = s._segmentCount;
        s._segmentCount = 0;
        s._hasCustomShader = false;
        int total = 0;
        for (int d = Math.Max(_captureDrawCall, 0); d < _drawCalls.Count; d++)
        {
            ref readonly DrawCall call = ref _drawCalls[d];
            int elements = call.ElementCount - (d == _captureDrawCall ? _captureDrawCallElements : 0);
            if (elements <= 0)
                continue;

            // A fresh draw call whose state matches the one before it was split on request.
            bool fresh = d != _captureDrawCall || _captureDrawCallElements == 0;
            bool forced = fresh && d > 0 && SameDrawState(in _drawCalls[d - 1], in call.Brush, in call._scissor, call._scissorExtent, call._fontAtlas, in call._textEffect);

            s.AddSegment(new CanvasSnapshot.Segment {
                ElementCount = elements,
                Brush = call.Brush,
                Scissor = call._scissor,
                ScissorExtent = call._scissorExtent,
                FontAtlas = call._fontAtlas,
                TextEffect = call._textEffect,
                Forced = forced,
            });
            s._hasCustomShader |= call.Brush.Shader != null;
            total += elements;
        }
        s.TrimSegments(previousSegments);

        s._vertexCountInternal = vertexCount;
        s._indexCountInternal = indexCount;
        s._hasText = _textDraws != _captureTextDraws;
        s._hasTessellation = _tessellations != _captureTessellations;
        s._endFontAtlas = _currentFontAtlas;
        s._endTextEffect = _currentTextEffect;
        s._pinned = _anchorVersion != _captureAnchorVersion;
        s._endsWithNewDrawCallRequest = _isNewDrawCallRequested && _newDrawCallRequests != _captureNewDrawCallRequests;
        s.IsValid = valid && total == indexCount;
        return s.IsValid;
    }

    /// <summary>
    /// Appends a recorded snapshot anchored at (<paramref name="x"/>, <paramref name="y"/>) in the
    /// current local space, merging into the current batch like any other draw. Returns false and
    /// draws nothing when the snapshot does not fit the current state (different rotation, scale,
    /// alpha, brush, or a rebuilt font atlas), in which case the caller should draw and capture again.
    /// </summary>
    public bool DrawSnapshot(CanvasSnapshot snapshot, float x, float y)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        CanvasSnapshot s = snapshot;
        if (!s.IsValid || s._owner != this)
            return false;

        ref readonly Transform2D t = ref _state._transform;
        if (t.A != s._a || t.B != s._b || t.C != s._c || t.D != s._d
            || _framebufferScale != s._framebufferScale
            || _globalAlpha != s._globalAlpha
            || _antiAlias != s._antiAlias
            || (s._hasText && _scribeRenderer.FontEngine.AtlasVersion != s._atlasVersion)
            || !_state._brush.Matches(in s._incomingBrush))
            return false;

        float dx = t.A * x + t.C * y + t.E - s._originX;
        float dy = t.B * x + t.D * y + t.F - s._originY;
        bool moved = dx != 0f || dy != 0f;

        // Only brushes set inside the capture follow the anchor, and custom shader uniforms may
        // hold positions, so any of these can only replay where they were recorded.
        if (moved && (s._pinned || s._hasCustomShader || !s._incomingBrushIsPlain))
            return false;

        // A pinned snapshot may have intersected the scissor it was handed.
        if (s._pinned && (_state._scissorExtent.X != s._incomingScissorExtent.X
            || _state._scissorExtent.Y != s._incomingScissorExtent.Y
            || !DrawCall.SameTransform(in _state._scissor, in s._incomingScissor)))
            return false;

        int vertexCount = s._vertexCountInternal;
        int indexCount = s._indexCountInternal;

        // Replaying inside another capture has to leave the same marks drawing it directly would.
        if (s._hasText) _textDraws++;
        if (s._pinned) _anchorVersion++;

        if (indexCount > 0)
        {
            int vertexBase = _vertices._count;
            _vertices.Reserve(vertexCount);
            Vertex[] vertices = _vertices._array;
            if (moved)
            {
                float px = dx * _framebufferScale;
                float py = dy * _framebufferScale;
                Vertex[] src = s._vertices;
                for (int i = 0; i < vertexCount; i++)
                {
                    ref Vertex v = ref vertices[vertexBase + i];
                    v = src[i];
                    v.X += px;
                    v.Y += py;
                }
            }
            else
            {
                Array.Copy(s._vertices, 0, vertices, vertexBase, vertexCount);
            }
            _vertices._count += vertexCount;

            _indices.Reserve(indexCount);
            AddOffset(s._indices, _indices._array, _indices._count, indexCount, (uint)vertexBase);
            _indices._count += indexCount;

            for (int i = 0; i < s._segmentCount; i++)
            {
                ref readonly CanvasSnapshot.Segment segment = ref s._segments[i];
                Brush brush = segment.Brush;
                if (moved)
                {
                    if (brush.Type != BrushType.None)
                    {
                        brush.Transform.E += dx;
                        brush.Transform.F += dy;
                    }
                    if (brush.Texture != null)
                    {
                        brush.TextureTransform.E += dx;
                        brush.TextureTransform.F += dy;
                    }
                }

                // Shapes never sample the atlas, so only segments holding text need their own.
                object? atlas = s._hasText ? segment.FontAtlas ?? _currentFontAtlas : _currentFontAtlas;
                TextEffect effect = s._hasText ? segment.TextEffect : _currentTextEffect;
                if (s._pinned)
                    AppendSegment(segment.ElementCount, in brush, in segment.Scissor, segment.ScissorExtent, atlas, in effect, segment.Forced);
                else
                    AppendSegment(segment.ElementCount, in brush, in _state._scissor, _state._scissorExtent, atlas, in effect, segment.Forced);
            }
        }

        if (s._hasText)
        {
            SetFontAtlas(s._endFontAtlas);
            SetDrawTextEffect(in s._endTextEffect);
        }
        if (s._endsWithNewDrawCallRequest)
            RequestNewDrawCall();
        _verifiedDrawCall = -1;
        return true;
    }

    private static bool IsPlain(in Brush brush) => brush.Type == BrushType.None && brush.Texture == null && brush.Shader == null;

    private static void AddOffset(uint[] src, uint[] dst, int dstStart, int count, uint offset)
    {
        int i = 0;
        if (System.Numerics.Vector.IsHardwareAccelerated)
        {
            int width = Vector<uint>.Count;
            var add = new Vector<uint>(offset);
            for (; i <= count - width; i += width)
                (new Vector<uint>(src, i) + add).CopyTo(dst, dstStart + i);
        }
        for (; i < count; i++)
            dst[dstStart + i] = src[i] + offset;
    }

    private static bool SameDrawState(in DrawCall call, in Brush brush, in Transform2D scissor, Float2 scissorExtent, object? fontAtlas, in TextEffect textEffect)
        => ReferenceEquals(call._fontAtlas, fontAtlas)
            && call._textEffect.Equals(textEffect)
            && call._scissorExtent.X == scissorExtent.X
            && call._scissorExtent.Y == scissorExtent.Y
            && call.Brush.Matches(in brush)
            && DrawCall.SameTransform(in call._scissor, in scissor);

    // Mirrors AddTriangleCount, but with the state carried by a snapshot segment instead of _state.
    private void AppendSegment(int elements, in Brush brush, in Transform2D scissor, Float2 scissorExtent, object? fontAtlas, in TextEffect textEffect, bool forceNew)
    {
        if (_drawCalls.Count > 0)
        {
            ref DrawCall last = ref _drawCalls.Last;
            if (!forceNew && !_isNewDrawCallRequested && last.ElementCount != 0
                && SameDrawState(in last, in brush, in scissor, scissorExtent, fontAtlas, in textEffect))
            {
                last.ElementCount += elements;
                return;
            }
        }

        ref DrawCall call = ref _drawCalls.Count > 0 && _drawCalls.Last.ElementCount == 0 ? ref _drawCalls.Last : ref _drawCalls.Add();
        call.ElementCount = elements;
        call.Brush = brush;
        call._scissor = scissor;
        call._scissorExtent = scissorExtent;
        call._fontAtlas = fontAtlas;
        call._textEffect = textEffect;
        call._scissorInverse = scissor.Inverse();
        call._brushInverse = brush.Transform.Inverse();
        call._textureInverse = brush.TextureTransform.Inverse();
        call._stateHash = ComputeStateHash(in scissorExtent, in scissor, in brush, fontAtlas, in textEffect);
        _isNewDrawCallRequested = false;
    }

    // Canvas state a capture must hand back unchanged, since replay does not reproduce state changes.
    private bool SameStateAsCapture()
    {
        ref readonly ProwlCanvasState a = ref _state;
        ref readonly ProwlCanvasState b = ref _captureState;
        return DrawCall.SameTransform(in a._transform, in b._transform)
            && DrawCall.SameTransform(in a._scissor, in b._scissor)
            && a._scissorExtent.X == b._scissorExtent.X && a._scissorExtent.Y == b._scissorExtent.Y
            && a._brush.Matches(in b._brush)
            && a._fillColor.Equals(b._fillColor)
            && a._fillMode == b._fillMode
            && a._textEffect.Equals(b._textEffect)
            && a._strokeColor.Equals(b._strokeColor)
            && a._strokeWidth == b._strokeWidth
            && a._strokeScale == b._strokeScale
            && a._strokeJoint == b._strokeJoint
            && a._strokeStartCap == b._strokeStartCap
            && a._strokeEndCap == b._strokeEndCap
            && a._miterLimit == b._miterLimit
            && a._tess_tol == b._tess_tol
            && a._roundingMinDistance == b._roundingMinDistance;
    }
}
