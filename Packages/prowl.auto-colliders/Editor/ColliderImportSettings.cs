// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;
using Prowl.Runtime;

namespace Prowl.Editor.Colliders;

/// <summary>What a model import adds for its meshes to collide with.</summary>
public enum ColliderGeneration
{
    None,

    /// <summary>A few boxes, spheres, capsules and cylinders around each mesh, which can also move.</summary>
    Primitives,

    /// <summary>
    /// Convex <see cref="MeshCollider"/>s that together follow each mesh, which can also move. They fit uneven shapes with
    /// fewer colliders than <see cref="Primitives"/> but are slower to collide with. Only for watertight meshes.
    /// </summary>
    ConvexHulls,

    /// <summary>
    /// One <see cref="MeshCollider"/> per mesh, of its exact triangles unless it has more than
    /// <see cref="ColliderImportSettings.MaxTriangles"/>. Meant for things that don't move.
    /// </summary>
    Mesh,
}

/// <summary>How a model's colliders are made, stored under <see cref="ColliderModelImport.SettingsKey"/> in its import settings.</summary>
public sealed class ColliderImportSettings : ISerializable
{
    public const string ModeKey = "mode";
    public const string MaxErrorPercentKey = "maxErrorPercent";
    public const string MaxCollidersKey = "maxColliders";
    public const string MaxTrianglesKey = "maxTriangles";

    public ColliderGeneration Mode = ColliderGeneration.None;

    /// <summary>
    /// How far a collider may reach past its mesh into open space, in percent of the mesh's size. The distance
    /// that comes to is kept within fixed limits.
    /// Gaps up to about twice as wide can be filled in, such as those between the rungs of a ladder.
    /// </summary>
    public float MaxErrorPercent = 3f;

    /// <summary>A mesh that needs more primitives or hulls than this gets a <see cref="MeshCollider"/> instead.</summary>
    public int MaxColliders = 64;

    /// <summary>
    /// A mesh with more triangles than this is simplified for its collider, or none are when it is 0. Only for
    /// <see cref="ColliderGeneration.Mesh"/>.
    /// </summary>
    public int MaxTriangles;

    public void Serialize(ref EchoObject compound, SerializationContext ctx)
    {
        compound[ModeKey] = new EchoObject((int)Mode);
        compound[MaxErrorPercentKey] = new EchoObject(MaxErrorPercent);
        compound[MaxCollidersKey] = new EchoObject(MaxColliders);
        compound[MaxTrianglesKey] = new EchoObject(MaxTriangles);
    }

    public void Deserialize(EchoObject value, SerializationContext ctx)
    {
        if (value.TryGet(ModeKey, out EchoObject? mode)) Mode = (ColliderGeneration)mode.IntValue;
        if (value.TryGet(MaxErrorPercentKey, out EchoObject? percent)) MaxErrorPercent = percent.FloatValue;
        if (value.TryGet(MaxCollidersKey, out EchoObject? max)) MaxColliders = max.IntValue;
        if (value.TryGet(MaxTrianglesKey, out EchoObject? triangles)) MaxTriangles = triangles.IntValue;
    }
}
