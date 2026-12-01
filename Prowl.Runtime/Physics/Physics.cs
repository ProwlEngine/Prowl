// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Jitter2.Collision;
using Jitter2.Collision.Shapes;

using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// Physics queries and collision filtering against <see cref="Resources.Scene.Active"/>, the scene whose code is running.
/// Every call forwards to that scene's <see cref="PhysicsWorld"/>, so it never drifts from the instance API. Main thread only.
/// </summary>
public static class Physics
{
    private static PhysicsWorld World => Resources.Scene.Active.Physics;

    /// <summary>The active scene's gravity.</summary>
    public static Float3 Gravity
    {
        get => World.Gravity;
        set => World.Gravity = value;
    }

    public static void IgnoreCollisionBetween(Rigidbody3D bodyA, Rigidbody3D bodyB) => World.IgnoreCollisionBetween(bodyA, bodyB);
    public static void EnableCollisionBetween(Rigidbody3D bodyA, Rigidbody3D bodyB) => World.EnableCollisionBetween(bodyA, bodyB);
    public static void IgnoreCollisionsBetween(IEnumerable<(Rigidbody3D A, Rigidbody3D B)> pairs) => World.IgnoreCollisionsBetween(pairs);
    public static void EnableCollisionsBetween(IEnumerable<(Rigidbody3D A, Rigidbody3D B)> pairs) => World.EnableCollisionsBetween(pairs);
    public static void ClearIgnoredCollisions() => World.ClearIgnoredCollisions();
    public static bool Raycast(Float3 origin, Float3 direction, float maxDistance = float.MaxValue, QueryFilter filter = default) => World.Raycast(origin, direction, maxDistance, filter);
    public static bool Raycast(Float3 origin, Float3 direction, out RaycastHit hitInfo) => World.Raycast(origin, direction, out hitInfo);
    public static bool Raycast(Float3 origin, Float3 direction, float maxDistance, out RaycastHit hitInfo, QueryFilter filter = default) => World.Raycast(origin, direction, maxDistance, out hitInfo, filter);
    public static int RaycastAll(Float3 origin, Float3 direction, float maxDistance, List<RaycastHit> hits, QueryFilter filter = default) => World.RaycastAll(origin, direction, maxDistance, hits, filter);
    public static bool Linecast(Float3 from, Float3 to, out RaycastHit hitInfo, QueryFilter filter = default) => World.Linecast(from, to, out hitInfo, filter);
    public static bool Linecast(Float3 from, Float3 to, QueryFilter filter = default) => World.Linecast(from, to, filter);
    public static int ShapeCastAll<TShape>(TShape shape, Quaternion orientation, Float3 origin, Float3 direction, float maxDistance, List<ShapeCastHit> hits, QueryFilter filter = default) where TShape : ISupportMappable => World.ShapeCastAll(shape, orientation, origin, direction, maxDistance, hits, filter);
    public static bool ShapeCast<TShape>(TShape shape, Quaternion orientation, Float3 origin, Float3 direction, float maxDistance, out ShapeCastHit hitInfo, QueryFilter filter = default) where TShape : ISupportMappable => World.ShapeCast(shape, orientation, origin, direction, maxDistance, out hitInfo, filter);
    public static bool ShapeCast(RigidBodyShape shape, Float3 origin, Float3 direction, float maxDistance, out ShapeCastHit hitInfo) => World.ShapeCast(shape, origin, direction, maxDistance, out hitInfo);
    public static bool SphereCast(Float3 origin, float radius, Float3 direction, float maxDistance, out ShapeCastHit hitInfo, QueryFilter filter = default) => World.SphereCast(origin, radius, direction, maxDistance, out hitInfo, filter);
    public static int SphereCastAll(Float3 origin, float radius, Float3 direction, float maxDistance, List<ShapeCastHit> hits, QueryFilter filter = default) => World.SphereCastAll(origin, radius, direction, maxDistance, hits, filter);
    public static bool CapsuleCast(Float3 point1, Float3 point2, float radius, Float3 direction, float maxDistance, out ShapeCastHit hitInfo, QueryFilter filter = default) => World.CapsuleCast(point1, point2, radius, direction, maxDistance, out hitInfo, filter);
    public static int CapsuleCastAll(Float3 point1, Float3 point2, float radius, Float3 direction, float maxDistance, List<ShapeCastHit> hits, QueryFilter filter = default) => World.CapsuleCastAll(point1, point2, radius, direction, maxDistance, hits, filter);
    public static bool BoxCast(Float3 origin, Float3 size, Quaternion orientation, Float3 direction, float maxDistance, out ShapeCastHit hitInfo, QueryFilter filter = default) => World.BoxCast(origin, size, orientation, direction, maxDistance, out hitInfo, filter);
    public static int BoxCastAll(Float3 origin, Float3 size, Quaternion orientation, Float3 direction, float maxDistance, List<ShapeCastHit> hits, QueryFilter filter = default) => World.BoxCastAll(origin, size, orientation, direction, maxDistance, hits, filter);
    public static bool CylinderCast(Float3 origin, float radius, float height, Quaternion orientation, Float3 direction, float maxDistance, out ShapeCastHit hitInfo, QueryFilter filter = default) => World.CylinderCast(origin, radius, height, orientation, direction, maxDistance, out hitInfo, filter);
    public static int CylinderCastAll(Float3 origin, float radius, float height, Quaternion orientation, Float3 direction, float maxDistance, List<ShapeCastHit> hits, QueryFilter filter = default) => World.CylinderCastAll(origin, radius, height, orientation, direction, maxDistance, hits, filter);
    public static bool ConeCast(Float3 origin, float radius, float height, Quaternion orientation, Float3 direction, float maxDistance, out ShapeCastHit hitInfo, QueryFilter filter = default) => World.ConeCast(origin, radius, height, orientation, direction, maxDistance, out hitInfo, filter);
    public static int ConeCastAll(Float3 origin, float radius, float height, Quaternion orientation, Float3 direction, float maxDistance, List<ShapeCastHit> hits, QueryFilter filter = default) => World.ConeCastAll(origin, radius, height, orientation, direction, maxDistance, hits, filter);
    public static int Overlap<TShape>(TShape shape, Quaternion orientation, Float3 position, List<ShapeCastHit> hits, QueryFilter filter = default) where TShape : ISupportMappable => World.Overlap(shape, orientation, position, hits, filter);
    public static int OverlapSphere(Float3 position, float radius, List<ShapeCastHit> hits, QueryFilter filter = default) => World.OverlapSphere(position, radius, hits, filter);
    public static int OverlapCapsule(Float3 point1, Float3 point2, float radius, List<ShapeCastHit> hits, QueryFilter filter = default) => World.OverlapCapsule(point1, point2, radius, hits, filter);
    public static int OverlapBox(Float3 position, Float3 size, Quaternion orientation, List<ShapeCastHit> hits, QueryFilter filter = default) => World.OverlapBox(position, size, orientation, hits, filter);
    public static int OverlapCylinder(Float3 position, float radius, float height, Quaternion orientation, List<ShapeCastHit> hits, QueryFilter filter = default) => World.OverlapCylinder(position, radius, height, orientation, hits, filter);
    public static int OverlapCone(Float3 position, float radius, float height, Quaternion orientation, List<ShapeCastHit> hits, QueryFilter filter = default) => World.OverlapCone(position, radius, height, orientation, hits, filter);
    public static bool CheckSphere(Float3 position, float radius, QueryFilter filter = default) => World.CheckSphere(position, radius, filter);
    public static bool CheckCapsule(Float3 point1, Float3 point2, float radius, QueryFilter filter = default) => World.CheckCapsule(point1, point2, radius, filter);
    public static bool CheckBox(Float3 position, Float3 size, Quaternion orientation, QueryFilter filter = default) => World.CheckBox(position, size, orientation, filter);
    public static bool CheckCylinder(Float3 position, float radius, float height, Quaternion orientation, QueryFilter filter = default) => World.CheckCylinder(position, radius, height, orientation, filter);
    public static bool CheckCone(Float3 position, float radius, float height, Quaternion orientation, QueryFilter filter = default) => World.CheckCone(position, radius, height, orientation, filter);
}
