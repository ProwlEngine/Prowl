// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Clay.Importer;
using Prowl.Clay.Intermediate;
using Prowl.Clay.PostProcess;
using Prowl.Vector;

namespace Prowl.Clay.Formats.Fbx;

/// <summary>
/// Builds the <see cref="IntermediateNode"/> hierarchy from FBX <c>Model</c> objects, including
/// the full FBX transform pipeline (translation + rotation pivots, offsets, pre-/post-rotation,
/// rotation order, geometric transform).
/// </summary>
/// <remarks>
/// FBX's "Transform" on a Model is the product of nine 4x4 matrices applied in this order:
/// <code>
///   World = Parent * T * Roff * Rp * Rpre * R * Rpost^-1 * Rp^-1 * Soff * Sp * S * Sp^-1
/// </code>
/// We collapse that into a single local TRS by composing the whole chain and decomposing the
/// resulting matrix. Geometric translation/rotation/scale (a per-node "object-space" offset that
/// FBX applies between the node transform and the geometry, NOT inherited by children) is baked
/// directly into the geometry vertices because our node has a single TRS, not a separate slot
/// for it.
/// </remarks>
internal static class FbxModelMapper
{
    public sealed class ModelMapping
    {
        public required IntermediateNode Root { get; init; }
        public required Dictionary<long, IntermediateNode> NodesByFbxId { get; init; }
        /// <summary>
        /// FBX nodes carry separate PreRotation / PostRotation chains that are baked into the
        /// node's <see cref="IntermediateNode.LocalRotation"/> at bind time. Lcl Rotation
        /// animation curves only animate the middle "R" slot of the chain, so any animation
        /// sample that overwrites LocalRotation must compose <c>Pre * R * inverse(Post)</c> to
        /// stay consistent with the baked bind pose. This map carries those (pre, post) Quats so
        /// <see cref="FbxAnimationMapper"/> can apply them.
        /// </summary>
        public required Dictionary<long, (Prowl.Vector.Quaternion Pre, Prowl.Vector.Quaternion Post)> RotationOffsets { get; init; }
    }

    public static ModelMapping Map(
        FbxDocument doc,
        FbxMeshMapper.MeshMapping meshMapping,
        FbxMaterialMapper.MaterialMapping materialMapping,
        IntermediateScene scene,
        ImportContext ctx)
    {
        // 1. Build a flat list of every Model object (excluding RootNode itself which is the
        // virtual scene root referenced by id 0).
        var nodesByFbxId = new Dictionary<long, IntermediateNode>();
        var rotationOffsets = new Dictionary<long, (Prowl.Vector.Quaternion Pre, Prowl.Vector.Quaternion Post)>();
        var modelObjects = new List<FbxObject>();
        foreach (FbxObject obj in doc.Objects.Values)
        {
            if (obj.ObjectType != "Model") continue;
            modelObjects.Add(obj);
            var n = new IntermediateNode
            {
                Name = string.IsNullOrEmpty(obj.Name) ? $"Model_{obj.Id}" : obj.Name,
            };
            (Quaternion pre, Quaternion post) = ComposeTRSFromProperties(obj.Properties, n);
            nodesByFbxId[obj.Id] = n;
            rotationOffsets[obj.Id] = (pre, post);
        }

        // 2. Parent each node via OO connections (Model -> Model destination).
        foreach (FbxObject src in modelObjects)
        {
            if (!doc.ConnectionsBySource.TryGetValue(src.Id, out List<FbxConnection>? conns)) continue;
            foreach (FbxConnection c in conns)
            {
                if (c.Type != "OO") continue;
                if (!doc.Objects.TryGetValue(c.Destination, out FbxObject? dst)) continue;
                if (dst.ObjectType != "Model") continue;
                IntermediateNode childNode = nodesByFbxId[src.Id];
                IntermediateNode parentNode = nodesByFbxId[dst.Id];
                if (ReferenceEquals(childNode, parentNode)) continue;
                // A Model with OO connections to two Models would otherwise land in both children
                // lists while its single Parent pointer names one of them, so the depth-first walk
                // reaches it twice. The first connection wins.
                if (childNode.Parent is not null)
                {
                    ctx.Log.Warning($"Model '{childNode.Name}' is connected to more than one parent; keeping the first.", "FbxModelMapper");
                    continue;
                }

                childNode.Parent = parentNode;
                parentNode.Children.Add(childNode);
            }
        }

        // 3. Wire mesh + skin references onto each Model node.
        foreach (FbxObject modelObj in modelObjects)
        {
            IntermediateNode node = nodesByFbxId[modelObj.Id];
            AttachMeshes(modelObj, node, doc, meshMapping, materialMapping, scene, ctx);
        }

        // 4. Build the scene root: a synthetic root with the orphans (models that had no parent)
        // as its children. FBX's RootNode id 0 isn't typically materialized as an object.
        var root = new IntermediateNode { Name = "<RootNode>" };
        foreach (IntermediateNode node in nodesByFbxId.Values)
        {
            if (node.Parent is null)
            {
                node.Parent = root;
                root.Children.Add(node);
            }
        }

        NodeGraph.ValidateNoCycles(nodesByFbxId.Values);

        scene.Nodes.Clear();
        NodeGraph.Flatten(root, scene.Nodes);

        return new ModelMapping
        {
            Root = root,
            NodesByFbxId = nodesByFbxId,
            RotationOffsets = rotationOffsets,
        };
    }

    private static void AttachMeshes(
        FbxObject modelObj, IntermediateNode node, FbxDocument doc,
        FbxMeshMapper.MeshMapping meshMapping,
        FbxMaterialMapper.MaterialMapping materialMapping,
        IntermediateScene scene, ImportContext ctx)
    {
        // Materials are connected directly from Material -> Model (OO). Collect them in order.
        var materialSlot = new List<int>();
        if (doc.ConnectionsByDestination.TryGetValue(modelObj.Id, out List<FbxConnection>? conns))
        {
            foreach (FbxConnection c in conns)
            {
                if (c.Type != "OO") continue;
                if (!doc.Objects.TryGetValue(c.Source, out FbxObject? srcObj)) continue;
                if (srcObj.ObjectType != "Material") continue;
                materialSlot.Add(materialMapping.MaterialIndex.GetValueOrDefault(srcObj.Id, -1));
            }
        }

        // Find every Geometry attached to this Model. For each, look up the IntermediateMeshes
        // we already produced (one per material slot).
        bool firstMeshOnNode = true;
        if (doc.ConnectionsByDestination.TryGetValue(modelObj.Id, out List<FbxConnection>? conns2))
        {
            foreach (FbxConnection c in conns2)
            {
                if (c.Type != "OO") continue;
                if (!doc.Objects.TryGetValue(c.Source, out FbxObject? srcObj)) continue;
                if (srcObj.ObjectType != "Geometry" || srcObj.Subtype != "Mesh") continue;
                if (!meshMapping.GeometryToMeshes.TryGetValue(srcObj.Id, out FbxMeshMapper.GeometryMapping? range)) continue;
                if (range.MeshCount == 0) continue;

                // Bake geometric transform onto the geometry's vertices (if any).
                IntermediateNode owner = node;
                if (ApplyGeometricTransform(modelObj, range, scene) is { } offset)
                {
                    SceneBakerHelpers.DecomposeMatrix(offset, out Float3 t, out Quaternion r, out Float3 s);
                    owner = new IntermediateNode { Name = $"{node.Name}_geometry", Parent = node, LocalPosition = t, LocalRotation = r, LocalScale = s };
                    node.Children.Add(owner);
                }

                // Resolve per-mesh material from the per-slot table.
                for (int i = 0; i < range.MeshCount; i++)
                {
                    int meshIdx = range.FirstMeshIndex + i;
                    int slot = meshMapping.MaterialSlotPerMesh[meshIdx];
                    scene.Meshes[meshIdx].MaterialIndex = slot < materialSlot.Count ? materialSlot[slot] : -1;
                }

                if (firstMeshOnNode || owner != node)
                {
                    owner.MeshIndex = range.FirstMeshIndex;
                    firstMeshOnNode &= owner != node;
                    for (int i = 1; i < range.MeshCount; i++)
                    {
                        var sub = new IntermediateNode
                        {
                            Name = $"{node.Name}_slot{i}",
                            Parent = owner,
                            MeshIndex = range.FirstMeshIndex + i,
                        };
                        owner.Children.Add(sub);
                    }
                }
                else
                {
                    for (int i = 0; i < range.MeshCount; i++)
                    {
                        var sub = new IntermediateNode
                        {
                            Name = $"{node.Name}_geom{srcObj.Id}_slot{i}",
                            Parent = node,
                            MeshIndex = range.FirstMeshIndex + i,
                        };
                        node.Children.Add(sub);
                    }
                }
            }
        }
        _ = ctx;
    }

    /// <summary>
    /// Composes the nine-component FBX transform from the property table, decomposes it into TRS,
    /// and assigns to <paramref name="node"/>. Returns the pre- and post-rotation quaternions so
    /// downstream animation can re-apply them at every sample point (Lcl Rotation curves only
    /// drive the middle "R" of the chain, not the surrounding Pre/Post).
    /// </summary>
    private static (Quaternion Pre, Quaternion Post) ComposeTRSFromProperties(FbxPropertyTable p, IntermediateNode node)
    {
        ReadVec3(p, "Lcl Translation", out Float3 lclT, Float3.Zero);
        ReadVec3(p, "Lcl Rotation", out Float3 lclR, Float3.Zero);
        ReadVec3(p, "Lcl Scaling", out Float3 lclS, Float3.One);

        ReadVec3(p, "RotationOffset", out Float3 rotOff, Float3.Zero);
        ReadVec3(p, "RotationPivot", out Float3 rotPiv, Float3.Zero);
        ReadVec3(p, "ScalingOffset", out Float3 scaleOff, Float3.Zero);
        ReadVec3(p, "ScalingPivot", out Float3 scalePiv, Float3.Zero);
        ReadVec3(p, "PreRotation", out Float3 preRot, Float3.Zero);
        ReadVec3(p, "PostRotation", out Float3 postRot, Float3.Zero);

        int rotOrder = p.GetIntOr("RotationOrder", 0); // 0 = XYZ Euler (default)

        // Compose: T * Roff * Rp * Rpre * R * Rpost^-1 * Rp^-1 * Soff * Sp * S * Sp^-1.
        // Build the rotation matrices as quaternions for stability.
        Quaternion r = EulerToQuat(lclR, rotOrder);
        Quaternion rpre = EulerToQuat(preRot, 0);    // pre/post are always XYZ regardless of RotationOrder
        Quaternion rpost = EulerToQuat(postRot, 0);

        Float4x4 m = Float4x4.Identity;
        m *= Float4x4.CreateTranslation(lclT);
        m *= Float4x4.CreateTranslation(rotOff);
        m *= Float4x4.CreateTranslation(rotPiv);
        m *= Float4x4.CreateFromQuaternion(rpre);
        m *= Float4x4.CreateFromQuaternion(r);
        m *= Float4x4.CreateFromQuaternion(Quaternion.Conjugate(rpost));
        m *= Float4x4.CreateTranslation(-rotPiv);
        m *= Float4x4.CreateTranslation(scaleOff);
        m *= Float4x4.CreateTranslation(scalePiv);
        m *= Float4x4.CreateScale(lclS);
        m *= Float4x4.CreateTranslation(-scalePiv);

        SceneBakerHelpers.DecomposeMatrix(m, out Float3 t, out Quaternion rDecomposed, out Float3 s);
        node.LocalPosition = t;
        node.LocalRotation = rDecomposed;
        node.LocalScale = s;
        return (rpre, rpost);
    }

    /// <summary>
    /// Bakes the model's geometric transform (which doesn't inherit to children) directly into
    /// the geometry's vertices. Only applied once per geometry: a later model that places the same
    /// geometry differently gets back the transform from the baked vertices to its own placement.
    /// </summary>
    private static Float4x4? ApplyGeometricTransform(
        FbxObject modelObj, FbxMeshMapper.GeometryMapping range, IntermediateScene scene)
    {
        FbxPropertyTable p = modelObj.Properties;
        bool hasT = p.TryGetVec3("GeometricTranslation", out double gtX, out double gtY, out double gtZ);
        bool hasR = p.TryGetVec3("GeometricRotation", out double grX, out double grY, out double grZ);
        bool hasS = p.TryGetVec3("GeometricScaling", out double gsX, out double gsY, out double gsZ);

        Float3 gt = new((float)gtX, (float)gtY, (float)gtZ);
        Float3 gr = new((float)grX, (float)grY, (float)grZ);
        Float3 gs = hasS ? new Float3((float)gsX, (float)gsY, (float)gsZ) : Float3.One;
        bool identity = gt == Float3.Zero && gr == Float3.Zero && gs == Float3.One;
        Float4x4 geomMatrix = identity ? Float4x4.Identity : Float4x4.CreateTRS(gt, EulerToQuat(gr, 0), gs);

        if (range.Geometric is { } baked)
            return baked == geomMatrix || !Float4x4.Invert(baked, out Float4x4 unbake) ? null : geomMatrix * unbake;

        range.Geometric = geomMatrix;
        if (identity) return null;

        Float4x4 normalMatrix = Float4x4.Invert(geomMatrix, out Float4x4 inverse) ? Float4x4.Transpose(inverse) : geomMatrix;
        for (int m = range.FirstMeshIndex; m < range.FirstMeshIndex + range.MeshCount; m++)
        {
            IntermediateMesh mesh = scene.Meshes[m];
            for (int i = 0; i < mesh.Positions.Count; i++)
            {
                Float3 v = mesh.Positions[i];
                Float4 v4 = geomMatrix * new Float4(v.X, v.Y, v.Z, 1f);
                mesh.Positions[i] = new Float3(v4.X, v4.Y, v4.Z);
            }
            if (mesh.Normals is { } normals)
                for (int i = 0; i < normals.Count; i++)
                    normals[i] = Float3.Normalize(SceneBakerHelpers.TransformVector(normalMatrix, normals[i]));
            if (mesh.Tangents is { } tangents)
                for (int i = 0; i < tangents.Count; i++)
                    tangents[i] = new Float4(Float3.Normalize(SceneBakerHelpers.TransformVector(geomMatrix, tangents[i].XYZ)), tangents[i].W);
        }
        return null;
    }

    private static void ReadVec3(FbxPropertyTable p, string name, out Float3 dst, Float3 fallback)
    {
        if (p.TryGetVec3(name, out double x, out double y, out double z))
            dst = new Float3((float)x, (float)y, (float)z);
        else
            dst = fallback;
    }

    internal static Quaternion EulerToQuat(Float3 eulerDegrees, int rotationOrder)
    {
        float rx = eulerDegrees.X * MathF.PI / 180f;
        float ry = eulerDegrees.Y * MathF.PI / 180f;
        float rz = eulerDegrees.Z * MathF.PI / 180f;
        Quaternion qx = Quaternion.AxisAngle(new Float3(1f, 0f, 0f), rx);
        Quaternion qy = Quaternion.AxisAngle(new Float3(0f, 1f, 0f), ry);
        Quaternion qz = Quaternion.AxisAngle(new Float3(0f, 0f, 1f), rz);

        // FBX rotation orders: 0=XYZ, 1=XZY, 2=YZX, 3=YXZ, 4=ZXY, 5=ZYX, 6=SphericXYZ (rare, skip).
        return rotationOrder switch
        {
            0 => qz * qy * qx, // R = Rz * Ry * Rx (Euler XYZ extrinsic)
            1 => qy * qz * qx,
            2 => qx * qz * qy,
            3 => qz * qx * qy,
            4 => qy * qx * qz,
            5 => qx * qy * qz,
            _ => qz * qy * qx,
        };
    }
}
