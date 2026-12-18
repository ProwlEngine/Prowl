// This file is part of the Prowl Game Engine
// Based on transform-gizmo (https://github.com/urholaukkarinen/transform-gizmo), used under the MIT option of its MIT OR Apache-2.0 license.
// Copyright (c) Urho Laukkarinen. See THIRD-PARTY-NOTICES.md in the project root.

using System;

using Prowl.Vector;

using static Prowl.OrigamiUI.Gizmo.TransformGizmo;

namespace Prowl.OrigamiUI.Gizmo;

public class RotationSubGizmo : ISubGizmo
{
    public struct RotationParams
    {
        public GizmoDirection Direction;
    }

    public struct RotationState
    {
        public float StartAxisAngle, StartRotationAngle, LastRotationAngle, CurrentDelta;
    }

    private readonly RotationParams _params;
    private RotationState _state;
    private readonly TransformGizmo _gizmo;
    internal bool _focused;

    public RotationSubGizmo(TransformGizmo gizmo, RotationParams parameters)
    {
        _gizmo = gizmo;
        _params = parameters;
        _state = new RotationState();
    }

    public void SetFocused(bool focused)
    {
        this._focused = focused;
    }

    public static float Atan2(float y, float x) => MathF.Atan2(y, x);
    public static Float3 Cross(Float3 x, Float3 y) => Float3.Cross(x, y);

    public bool Pick(Ray ray, Float2 screenPos, out float t)
    {
        float radius = ArcRadius();
        Float3 origin = _gizmo.Translation;
        Float3 normal = GizmoUtils.GizmoNormal(_gizmo, _params.Direction);
        Float3 tangent = Tangent();

        (float planeT, float distFromGizmoOrigin) = GizmoUtils.RayToPlaneOrigin(normal, origin, ray.Origin, ray.Direction);
        float distFromGizmoEdge = MathF.Abs(distFromGizmoOrigin - radius);

        Float3 hitPos = ray.Origin + ray.Direction * planeT;
        var dirToOrigin = Float3.Normalize(origin - hitPos);
        Float3 nearestCirclePos = hitPos + dirToOrigin * (distFromGizmoOrigin - radius);

        var offset = Float3.Normalize(nearestCirclePos - origin);

        float angle;
        if (_params.Direction == GizmoDirection.View)
        {
            angle = Atan2(Float3.Dot(Cross(tangent, normal), offset), Float3.Dot(tangent, offset));
            //Console.WriteLine($"radius: {radius}");
        }
        else
        {
            Float3 forward = _gizmo.ViewForward * -1;
            angle = Atan2(Float3.Dot(Cross(offset, forward), normal), Float3.Dot(offset, forward));
        }

        float rotationAngle = RotationAngle(screenPos) ?? 0.0f;
        _state.StartAxisAngle = angle;
        _state.StartRotationAngle = rotationAngle;
        _state.LastRotationAngle = rotationAngle;
        _state.CurrentDelta = 0;

        t = planeT;
        return distFromGizmoEdge <= _gizmo._focusDistance && MathF.Abs(angle) < ArcAngle();
    }

    public GizmoResult? Update(Ray ray, Float2 screenPos)
    {
        float? rotationAngle = RotationAngle(screenPos);
        if (!rotationAngle.HasValue)
            return null;

        if (_gizmo.Snapping)
        {
            rotationAngle = GizmoUtils.RoundToInterval(rotationAngle.Value - _state.StartRotationAngle, _gizmo.SnapAngle * GizmoUtils.Deg2Rad)
                            + _state.StartRotationAngle;
        }

        float angleDelta = rotationAngle.Value - _state.LastRotationAngle;

        if (angleDelta > MathF.PI)
            angleDelta -= MathF.Tau;
        else if (angleDelta < -MathF.PI)
            angleDelta += MathF.Tau;

        _state.LastRotationAngle = rotationAngle.Value;
        _state.CurrentDelta += angleDelta;

        Float3 normal = GizmoUtils.GizmoNormal(_gizmo, _params.Direction);

        return new GizmoResult
        {
            RotationAxis = normal,
            RotationDelta = -angleDelta,
            TotalRotation = _state.CurrentDelta,
            IsViewAxis = _params.Direction == GizmoDirection.View
        };
    }

    public void Draw(Prowl.Quill.Canvas canvas)
    {
        Float4x4 transform = RotationMatrix();

        using (_gizmo._draw3D.Matrix(_gizmo._viewProjection * transform))
        {
            Color32 color = GizmoUtils.GizmoColor(_gizmo, _focused, _params.Direction);
            var stroke = new Stroke3D() { Thickness = _gizmo.StrokeWidth, Color = color };

            float radius = ArcRadius();

            if (!_focused)
            {
                float angle = ArcAngle();
                _gizmo._draw3D.Arc(radius, (MathF.PI / 2 - angle) * GizmoUtils.Rad2Deg, (MathF.PI / 2 + angle) * GizmoUtils.Rad2Deg, stroke);
            }
            else
            {
                float startAngle = _state.StartAxisAngle + MathF.PI / 2;
                float endAngle = startAngle + _state.CurrentDelta;

                if (startAngle > endAngle)
                {
                    (startAngle, endAngle) = (endAngle, startAngle);
                }

                endAngle += 1e-5f;

                float totalAngle = endAngle - startAngle;
                int fullCircles = (int)MathF.Abs(totalAngle / MathF.Tau);

                endAngle -= MathF.Tau * fullCircles;

                float startAngle2 = endAngle;
                float endAngle2 = startAngle + MathF.Tau;

                if (Float3.Dot(_gizmo.ViewForward, GizmoUtils.GizmoNormal(_gizmo, _params.Direction)) < 0)
                {
                    (startAngle, endAngle) = (endAngle, startAngle);
                    (startAngle2, endAngle2) = (endAngle2, startAngle2);
                }

                _gizmo._draw3D.Polyline([
                    new Float3(MathF.Cos(startAngle) * radius, 0, MathF.Sin(startAngle) * radius),
                    Float3.Zero,
                    new Float3(MathF.Cos(endAngle) * radius, 0, MathF.Sin(endAngle) * radius)
                ], stroke);

                Stroke3D w = stroke;
                if (fullCircles > 0)
                {
                    w.Color.A = (byte)(stroke.Color.A * MathF.Min(0.25f * fullCircles, 1f));
                    _gizmo._draw3D.Sector(radius, startAngle2 * GizmoUtils.Rad2Deg, endAngle2 * GizmoUtils.Rad2Deg, w);
                }

                w.Color.A = (byte)(stroke.Color.A * MathF.Min(0.25f * (fullCircles + 1), 1f));
                _gizmo._draw3D.Sector(radius, startAngle * GizmoUtils.Rad2Deg, endAngle * GizmoUtils.Rad2Deg, w);

                _gizmo._draw3D.Circle(radius, stroke);

                if (_gizmo.Snapping)
                {
                    float strokeWidth = stroke.Thickness / 2;
                    for (int i = 0; i <= MathF.Tau / (_gizmo.SnapAngle * GizmoUtils.Deg2Rad); i++)
                    {
                        float angle = i * (_gizmo.SnapAngle * GizmoUtils.Deg2Rad) + endAngle;
                        var pos = new Float3(MathF.Cos(angle), 0, MathF.Sin(angle));
                        _gizmo._draw3D.LineSegment(pos * radius * 1.1f, pos * radius * 1.2f, new Stroke3D() { Thickness = strokeWidth, Color = stroke.Color });
                    }
                }
            }
        }
    }

    private float ArcAngle()
    {
        float dot = MathF.Abs(Float3.Dot(GizmoUtils.GizmoNormal(_gizmo, _params.Direction), _gizmo.ViewForward));
        const float MinDot = 0.990f;
        const float MaxDot = 0.995f;

        float angle = MathF.Min(1, MathF.Max(0, dot - MinDot) / (MaxDot - MinDot)) * (MathF.PI / 2) + (MathF.PI / 2);
        return MathF.Abs(angle - MathF.PI) < 1e-2f ? MathF.PI : angle;
    }

    public static Float4x4 RotationFromTo(Float3 fromVector, Float3 toVector)
    {
        // Normalize the input vectors
        fromVector = Float3.Normalize(fromVector);
        toVector = Float3.Normalize(toVector);

        // Calculate the axis of rotation
        Float3 axis = Float3.Cross(fromVector, toVector);

        // Check if the vectors are parallel
        if (Float3.LengthSquared(axis) < 1e-8f)
        {
            // If the vectors are parallel and pointing in the same direction, return the identity matrix
            if (Float3.Dot(fromVector, toVector) > 0f)
            {
                return Float4x4.Identity;
            }
            // If the vectors are parallel and pointing in opposite directions, find a perpendicular vector
            else
            {
                axis = Float3.Cross(fromVector, Float3.UnitX);
                if (Float3.LengthSquared(axis) < 1e-8f)
                {
                    axis = Float3.Cross(fromVector, Float3.UnitZ);
                }
            }
        }

        // Calculate the angle between the vectors
        float angle = (float)MathF.Acos(Float3.Dot(fromVector, toVector));

        // Create the rotation matrix using axis-angle rotation
        return Float4x4.FromAxisAngle(axis, angle);
    }

    private Float4x4 RotationMatrix()
    {
        if (_params.Direction == GizmoDirection.View)
        {
            var r = new Float4x4(
                _gizmo.ViewUp.X, _gizmo.ViewUp.Y, _gizmo.ViewUp.Z, 0,
                -_gizmo.ViewForward.X, -_gizmo.ViewForward.Y, -_gizmo.ViewForward.Z, 0,
                -_gizmo.ViewRight.X, -_gizmo.ViewRight.Y, -_gizmo.ViewRight.Z, 0,
                0, 0, 0, 1
            );

            return Float4x4.CreateTranslation(_gizmo.Translation) * r;
        }

        Float3 localNormal = GizmoUtils.GizmoLocalNormal(_gizmo, _params.Direction);
        //var rotation = GizmoUtils.RotationAlign(Float3.up, localNormal);
        Float4x4 rotation = RotationFromTo(Float3.UnitY, localNormal);

        if (_gizmo.Orientation == GizmoOrientation.Local)
        {
            //rotation = Float4.Transform(new Float4(rotation, 0), _gizmo.Rotation).Xyz;
            rotation = Float4x4.CreateFromQuaternion(_gizmo.Rotation) * rotation;
        }

        Float3 tangent = Tangent();
        Float3 normal = GizmoUtils.GizmoNormal(_gizmo, _params.Direction);
        Float3 forward = _gizmo.ViewForward * -1; // (_gizmo.LeftHanded ? -1 : 1);
        float angle = Atan2(Float3.Dot(Float3.Cross(tangent, forward), normal), Float3.Dot(tangent, forward));

        //rotation = Float4x4.CreateFromQuaternion(Quaternion.AngleAxis(angle, normal)) * rotation;
        rotation = Float4x4.FromAxisAngle(normal, angle) * rotation;

        return Float4x4.CreateTranslation(_gizmo.Translation) * rotation;
    }

    private float? RotationAngle(Float2 cursorPos)
    {
        Float2? gizmoPos = GizmoUtils.WorldToScreen(_gizmo.Viewport, (_gizmo._viewProjection * _gizmo._model), Float3.Zero);
        if (!gizmoPos.HasValue)
            return null;

        var delta = Float2.Normalize(cursorPos - gizmoPos.Value);

        if (float.IsNaN(delta.X) || float.IsNaN(delta.Y))
            return null;

        float angle = Atan2(delta.Y, delta.X);
        if (Float3.Dot(_gizmo.ViewForward, GizmoUtils.GizmoNormal(_gizmo, _params.Direction)) < 0)
            angle *= -1;

        return angle;
    }

    private Float3 Tangent()
    {
        Float3 tangent = _params.Direction switch
        {
            GizmoDirection.X or GizmoDirection.Y => Float3.UnitZ,
            GizmoDirection.Z => -Float3.UnitY,
            GizmoDirection.View => -_gizmo.ViewRight,
            _ => throw new ArgumentOutOfRangeException()
        };

        if (_gizmo.Orientation == GizmoOrientation.Local && _params.Direction != GizmoDirection.View)
            tangent = QuatTransform(_gizmo.Rotation, tangent);

        return tangent;
    }

    private float ArcRadius()
    {
        return _params.Direction == GizmoDirection.View
            ? GizmoUtils.OuterCircleRadius(_gizmo)
            : _gizmo._scaleFactor * _gizmo.GizmoSize;
    }


    public static Float3 QuatTransform(Quaternion rotation, Float3 point)
    {
        float x = rotation.X * 2.0f;
        float y = rotation.Y * 2.0f;
        float z = rotation.Z * 2.0f;
        float xx = rotation.X * x;
        float yy = rotation.Y * y;
        float zz = rotation.Z * z;
        float xy = rotation.X * y;
        float xz = rotation.X * z;
        float yz = rotation.Y * z;
        float wx = rotation.W * x;
        float wy = rotation.W * y;
        float wz = rotation.W * z;

        Float3 res = default;
        res.X = (1.0f - (yy + zz)) * point.X + (xy - wz) * point.Y + (xz + wy) * point.Z;
        res.Y = (xy + wz) * point.X + (1.0f - (xx + zz)) * point.Y + (yz - wx) * point.Z;
        res.Z = (xz - wy) * point.X + (yz + wx) * point.Y + (1.0f - (xx + yy)) * point.Z;
        return res;
    }
}

public class ScaleSubGizmo : ISubGizmo
{
    public struct ScaleParams
    {
        public TransformGizmoMode Mode;
        public GizmoDirection Direction;
        public TransformKind TransformKind;
    }

    public struct ScaleState
    {
        public float StartDelta;
        public Float2 StartPos;
        public Float3 StartScale;
        public Float3 Scale;
        public Float3 ScaleDelta;
    }

    private readonly ScaleParams _params;
    private ScaleState _state;
    private readonly TransformGizmo _gizmo;
    internal bool _focused;

    public ScaleSubGizmo(TransformGizmo gizmo, ScaleParams parameters)
    {
        _gizmo = gizmo;
        _params = parameters;
        _state = new ScaleState();
    }

    public void SetFocused(bool focused)
    {
        this._focused = focused;
    }

    // Scale only exists along the object's own axes, so its handles follow them whatever the gizmo's orientation
    public bool Pick(Ray ray, Float2 screenPos, out float t)
    {
        TransformGizmo.GizmoOrientation saved = _gizmo.Orientation;
        _gizmo.Orientation = TransformGizmo.GizmoOrientation.Local;
        try { return PickLocal(ray, screenPos, out t); }
        finally { _gizmo.Orientation = saved; }
    }

    private bool PickLocal(Ray ray, Float2 screenPos, out float t)
    {
        if (_params.Mode == TransformGizmoMode.ScaleUniform)
        {
            // If were scale Uniform and Translate view exists
            if (_gizmo._mode.HasFlag(TransformGizmoMode.TranslateView))
            {
                // then we only show if ctrl is pressed
                if (!_gizmo.IsShiftDown)
                {
                    t = float.NaN;
                    return false;
                }
            }
        }

        PickResult pickResult = PickResult.None;
        switch (_params.TransformKind)
        {
            case TransformKind.Plane when _params.Direction == GizmoDirection.View:
                pickResult = GizmoUtils.PickCircle(_gizmo, ray, GizmoUtils.InnerCircleRadius(_gizmo), true);
                break;
            case TransformKind.Plane:
                pickResult = GizmoUtils.PickPlane(_gizmo, ray, _params.Direction);
                break;
            case TransformKind.Axis:
                pickResult = GizmoUtils.PickArrow(_gizmo, ray, _params.Direction, _params.Mode);
                break;
        }

        float? startDelta = DistanceFromOrigin2D(_gizmo, screenPos);
        _state.StartDelta = startDelta ?? 0;
        _state.StartPos = screenPos;
        _state.StartScale = _gizmo.Scale;
        _state.Scale = Float3.One;
        _state.ScaleDelta = Float3.One;

        t = pickResult.T;
        return pickResult.Picked;
    }

    public GizmoResult? Update(Ray ray, Float2 screenPos)
    {
        if (_params.TransformKind == TransformKind.Plane && _params.Direction == GizmoDirection.View)
            return UpdateUniform(screenPos);

        float? delta = DistanceFromOrigin2D(_gizmo, screenPos);
        if (!delta.HasValue)
            return null;

        delta /= _state.StartDelta;

        if (_gizmo.Snapping)
            delta = GizmoUtils.RoundToInterval(delta.Value, _gizmo.SnapScale);

        delta = MathF.Max(delta.Value, 1e-4f) - 1.0f;
        Float3 direction = _params.TransformKind switch
        {
            TransformKind.Axis => GizmoUtils.GizmoLocalNormal(_gizmo, _params.Direction),
            TransformKind.Plane when _params.Direction == GizmoDirection.View => Float3.One * 0.01f,
            TransformKind.Plane => Float3.Normalize(GizmoUtils.PlaneBitangent(_params.Direction) + GizmoUtils.PlaneTangent(_params.Direction)),
            _ => Float3.Zero,
        };
        Float3 scale = Float3.One + (direction * delta.Value);
        _state.ScaleDelta = Float3.One + (scale - _state.Scale);
        _state.Scale = scale;


        return new GizmoResult { Scale = scale, StartScale = _state.StartScale, ScaleDelta = _state.ScaleDelta };
    }

    // The uniform handle sits on the gizmo's centre, so its scale follows the drag from where it was grabbed, not the
    // distance to the centre: right or up grows, left or down shrinks, doubling or halving every gizmo length.
    private GizmoResult UpdateUniform(Float2 screenPos)
    {
        float drag = (screenPos.X - _state.StartPos.X) - (screenPos.Y - _state.StartPos.Y);
        float factor = MathF.Pow(2f, drag / MathF.Max(1f, _gizmo.GizmoSize));
        if (_gizmo.Snapping)
            factor = MathF.Max(GizmoUtils.RoundToInterval(factor, _gizmo.SnapScale), _gizmo.SnapScale);

        Float3 scale = Float3.One * factor;
        _state.ScaleDelta = scale / _state.Scale;
        _state.Scale = scale;
        return new GizmoResult { Scale = scale, StartScale = _state.StartScale, ScaleDelta = _state.ScaleDelta };
    }

    public void Draw(Prowl.Quill.Canvas canvas)
    {
        TransformGizmo.GizmoOrientation saved = _gizmo.Orientation;
        _gizmo.Orientation = TransformGizmo.GizmoOrientation.Local;
        try { DrawLocal(canvas); }
        finally { _gizmo.Orientation = saved; }
    }

    private void DrawLocal(Prowl.Quill.Canvas canvas)
    {
        if (_params.Mode == TransformGizmoMode.ScaleUniform)
        {
            // If were scale Uniform and Translate view exists
            if (_gizmo._mode.HasFlag(TransformGizmoMode.TranslateView))
            {
                // then we only show if ctrl is pressed
                if (!_gizmo.IsShiftDown)
                    return;
            }
        }

        Float4x4 transform = Float4x4.CreateTranslation(_gizmo.Translation);
        switch (_params.TransformKind)
        {
            case TransformKind.Axis:
                GizmoUtils.DrawArrow(_gizmo, _focused, transform, _params.Direction, _params.Mode);//, Float3.Dot(_state.Scale, GizmoUtils.GizmoNormal(_gizmo, _params.Direction)));
                break;
            case TransformKind.Plane when _params.Direction == GizmoDirection.View:
                GizmoUtils.DrawQuad(_gizmo, _focused, transform);
                break;
            case TransformKind.Plane:
                GizmoUtils.DrawPlane(_gizmo, _focused, transform, _params.Direction);
                break;
        }
    }

    private static float? DistanceFromOrigin2D(TransformGizmo gizmo, Float2 cursorPos)
    {
        Float2? gizmoPos = GizmoUtils.WorldToScreen(gizmo.Viewport, (gizmo._viewProjection * gizmo._model), Float3.Zero);
        if (!gizmoPos.HasValue)
            return null;

        return Float2.Distance(cursorPos, gizmoPos.Value);
    }
}

public class TranslationSubGizmo : ISubGizmo
{
    public struct TranslationParams
    {
        public TransformGizmoMode Mode;
        public GizmoDirection Direction;
        public TransformKind TransformKind;
    }

    public struct TranslationState
    {
        public Float3 StartPoint, LastPoint, CurrentDelta;
        public Float3 Origin, Normal;
    }

    private readonly TranslationParams _params;
    private TranslationState _state;
    private readonly TransformGizmo _gizmo;
    internal bool _focused;

    public TranslationSubGizmo(TransformGizmo gizmo, TranslationParams parameters)
    {
        _gizmo = gizmo;
        _params = parameters;
        _state = new TranslationState();
    }

    public void SetFocused(bool focused)
    {
        this._focused = focused;
    }

    public bool Pick(Ray ray, Float2 screenPos, out float t)
    {
        if (_params.Mode == TransformGizmoMode.TranslateView)
        {
            // If were TranslateView and scale Uniform exists
            if (_gizmo._mode.HasFlag(TransformGizmoMode.ScaleUniform))
            {
                // then we only show if ctrl is notpressed
                if (_gizmo.IsShiftDown)
                {
                    t = float.NaN;
                    return false;
                }
            }
        }

        PickResult pickResult = PickResult.None;
        switch (_params.TransformKind)
        {
            case TransformKind.Plane when _params.Direction == GizmoDirection.View:
                pickResult = GizmoUtils.PickCircle(_gizmo, ray, GizmoUtils.InnerCircleRadius(_gizmo), true);
                break;
            case TransformKind.Plane:
                pickResult = GizmoUtils.PickPlane(_gizmo, ray, _params.Direction);
                break;
            case TransformKind.Axis:
                pickResult = GizmoUtils.PickArrow(_gizmo, ray, _params.Direction, _params.Mode);
                break;
        }

        _state.StartPoint = pickResult.SubGizmoPoint;
        _state.LastPoint = pickResult.SubGizmoPoint;
        _state.CurrentDelta = Float3.Zero;
        _state.Normal = GizmoUtils.GizmoNormal(_gizmo, _params.Direction);
        _state.Origin = _params.TransformKind == TransformKind.Axis
            ? _gizmo.Translation
            : GizmoUtils.PlaneGlobalOrigin(_gizmo, _params.Direction);

        t = pickResult.T;
        return pickResult.Picked;
    }

    public GizmoResult? Update(Ray ray, Float2 screenPos)
    {

        Float3 newPoint;
        if (_params.TransformKind == TransformKind.Axis)
        {
            (float _, float t) = GizmoUtils.RayToRay(ray.Origin, ray.Direction, _state.Origin, _state.Normal);
            newPoint = _state.Origin + _state.Normal * t;
        }
        else
        {
            newPoint = GizmoUtils.PointOnPlane(_state.Normal, _state.Origin, ray);
        }

        Float3 newDelta = newPoint - _state.StartPoint;

        if (_gizmo.Snapping)
        {
            newDelta = _params.TransformKind == TransformKind.Axis
                ? GizmoUtils.SnapTranslationVector(newDelta, _gizmo)
                : GizmoUtils.SnapTranslationPlane(newDelta, _params.Direction, _gizmo);
            newPoint = _state.StartPoint + newDelta;
        }

        Float3 translationDelta = newPoint - _state.LastPoint;
        Float3 totalTranslation = newPoint - _state.StartPoint;

        if (_gizmo.Orientation == GizmoOrientation.Local)
        {
            //var inverseRotation = Quaternion.Inverse(_gizmo.Rotation);
            //translationDelta = Float4.Transform(new Float4(translationDelta, 0), inverseRotation).Xyz;
            //totalTranslation = Float4.Transform(new Float4(totalTranslation, 0), inverseRotation).Xyz;
        }

        _state.LastPoint = newPoint;
        _state.CurrentDelta = newDelta;

        return new GizmoResult
        {
            TranslationDelta = translationDelta,
            TotalTranslation = totalTranslation
        };
    }

    public void Draw(Prowl.Quill.Canvas canvas)
    {
        if (_params.Mode == TransformGizmoMode.TranslateView)
        {
            // If were TranslateView and scale Uniform exists
            if (_gizmo._mode.HasFlag(TransformGizmoMode.ScaleUniform))
            {
                // then we only show if ctrl is notpressed
                if (_gizmo.IsShiftDown)
                    return;
            }
        }

        Float4x4 transform = Float4x4.CreateTranslation(_gizmo.Translation);
        switch (_params.TransformKind)
        {
            case TransformKind.Axis:
                GizmoUtils.DrawArrow(_gizmo, _focused, transform, _params.Direction, _params.Mode);
                break;
            case TransformKind.Plane when _params.Direction == GizmoDirection.View:
                GizmoUtils.DrawCircle(_gizmo, _focused, transform);
                break;
            case TransformKind.Plane:
                GizmoUtils.DrawPlane(_gizmo, _focused, transform, _params.Direction);
                break;
        }
    }
}
