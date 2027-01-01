// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;

namespace Prowl.Runtime;

/// <summary>
/// Changes how this GameObject (and, by default, its children) contributes to navmesh bakes:
/// exclude it entirely, or override the area its geometry is stamped with. Resolved at
/// geometry-collection time — the nearest modifier up the
/// hierarchy wins, an object's own modifier always beats an inherited one, and a modifier
/// with <see cref="ApplyToChildren"/> off covers only its own object. Changing a modifier
/// does not rebake anything by itself; rebuild the surface (or the affected tiles) to apply.
/// One modifier per GameObject: additional NavMeshModifier components on the same object are
/// ignored.
/// </summary>
[AddComponentMenu("Navigation/NavMesh Modifier")]
[ComponentIcon("\uf5ae")] // pen ruler
public class NavMeshModifier : Component
{
    [Tooltip("Exclude this object's geometry from navmesh bakes entirely.")]
    [SerializeField] [FormerlySerializedAs("ignoreFromBuild")] private bool _ignoreFromBuild;

    [Tooltip("Stamp this object's bake geometry with Area instead of the surface's default.")]
    [SerializeField] [FormerlySerializedAs("overrideArea")] private bool _overrideArea;

    [Tooltip("The area applied when Override Area is on.")]
    [EnableIf(nameof(OverrideArea))]
    [SerializeField] [FormerlySerializedAs("area")] private NavMeshArea _area = NavMeshAreas.Walkable;

    [Tooltip("Also apply to child objects. A child's own modifier always takes precedence.")]
    [SerializeField] [FormerlySerializedAs("applyToChildren")] private bool _applyToChildren = true;

    [Tooltip("Agent types whose bakes this modifier affects.")]
    [SerializeField] [FormerlySerializedAs("agentTypes")] private NavMeshAgentTypeSet _agentTypes = new();

    public bool IgnoreFromBuild { get => _ignoreFromBuild; set => _ignoreFromBuild = value; }
    public bool OverrideArea { get => _overrideArea; set => _overrideArea = value; }
    public NavMeshArea Area { get => _area; set => _area = value; }
    public bool ApplyToChildren { get => _applyToChildren; set => _applyToChildren = value; }
    public NavMeshAgentTypeSet AgentTypes { get => _agentTypes; set => _agentTypes = value ?? new(); }

    /// <summary>Does this modifier apply to bakes for the given agent type?</summary>
    public bool AffectsAgentType(NavMeshAgentTypeId agentTypeId) => _agentTypes.Contains(agentTypeId);
}
