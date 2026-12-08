// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// Stamps an area over a world region during navmesh bakes, independent of which objects the
/// geometry came from — mark a danger zone, make a doorway expensive, or (with Not Walkable)
/// erase walkability inside the box. The volume only
/// re-marks surface that geometry produced; it never creates walkable surface. Applied during
/// full bakes AND partial rebuilds whose tiles intersect it; like modifiers, changing a
/// volume does not rebake anything by itself. When toggling or moving a volume at runtime,
/// rebuild its ENTIRE footprint region — rebuilding a sub-region leaves the stamp
/// half-applied in the untouched tiles.
/// </summary>
[AddComponentMenu("Navigation/NavMesh Modifier Volume")]
[ComponentIcon("\uf1b2")] // cube icon
public class NavMeshModifierVolume : Component
{
    [Tooltip("Volume center, local to this GameObject.")]
    [SerializeField] [FormerlySerializedAs("center")] private Float3 _center;

    [Tooltip("Volume size, local to this GameObject (scaled and rotated by the Transform).")]
    [SerializeField] [FormerlySerializedAs("size")] private Float3 _size = new(4, 3, 4);

    [Tooltip("The area stamped inside the volume. Not Walkable erases walkability (punches a hole).")]
    [SerializeField] [FormerlySerializedAs("area")] private NavMeshArea _area = NavMeshAreas.Walkable;

    [Tooltip("Agent types whose bakes this volume affects.")]
    [SerializeField] [FormerlySerializedAs("agentTypes")] private NavMeshAgentTypeSet _agentTypes = new();

    public Float3 Center { get => _center; set => _center = value; }
    public Float3 Size { get => _size; set => _size = value; }
    public NavMeshArea Area { get => _area; set => _area = value; }
    public NavMeshAgentTypeSet AgentTypes { get => _agentTypes; set => _agentTypes = value ?? new(); }

    /// <summary>Does this volume apply to bakes for the given agent type?</summary>
    public bool AffectsAgentType(NavMeshAgentTypeId agentTypeId) => _agentTypes.Contains(agentTypeId);

    /// <summary>The world-space convex prism this volume marks (rotation and scale applied).</summary>
    public NavMeshAreaVolume ComputeAreaVolume()
        => NavMeshAreaVolume.FromOrientedBox(Transform.LocalToWorldMatrix, Center, Size, Area);

    public override void DrawGizmosSelected()
    {
        // Wire box in the same per-area colour the scene-view navmesh overlay uses, drawn
        // under the full transform so the gizmo shows the same rotated/scaled region the bake
        // marks (same idiom as BoxCollider.DrawGizmos).
        Color c = NavMeshDebugDisplay.AreaColor(Area);
        Debug.PushMatrix(Transform.LocalToWorldMatrix);
        Debug.DrawWireCube(Center, Size * 0.5f, new Color(c.R, c.G, c.B, 1f));
        Debug.PopMatrix();
    }
}
