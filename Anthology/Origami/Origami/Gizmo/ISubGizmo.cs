// This file is part of the Prowl Game Engine
// Based on transform-gizmo (https://github.com/urholaukkarinen/transform-gizmo), used under the MIT option of its MIT OR Apache-2.0 license.
// Copyright (c) Urho Laukkarinen. See THIRD-PARTY-NOTICES.md in the project root.

using Prowl.Vector;

namespace Prowl.OrigamiUI.Gizmo;

public interface ISubGizmo
{
    bool Pick(Ray ray, Float2 screenPos, out float t);
    GizmoResult? Update(Ray ray, Float2 screenPos);
    void Draw(Prowl.Quill.Canvas canvas);
    void SetFocused(bool focused);
}
