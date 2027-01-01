# Auto Colliders

Automatically generates colliders when importing models, using one of three methods:
- **Primitives:** adds multiple simple colliders to the prefab that approximate the shape of the mesh using boxes, spheres, capsules and cylinders. This is generally the least expensive at runtime, but it doesn't fit organic shapes very closely. The algorithm is based on [Convex Primitive Decomposition for Collision Detection](https://arxiv.org/abs/2602.07369) by Julian Knodt and Xifeng Gao (2026).
- **Convex Hulls:** adds one or more convex mesh colliders to the prefab that use newly generated convex hull meshes. Needs watertight meshes. The algorithm and code are based on [CoACD](https://github.com/SarahWeiii/CoACD), used under the MIT license.
- **Mesh:** adds a mesh collider that references the mesh. No simplification is performed, so this is only suitable for game objects that don't move, and works best with low detail meshes.

To use this feature, open the Package Manager, go to the **Default** tab, select **Auto Colliders** and click **Add to Project**. Then choose a method on the Colliders tab of a model's import settings.

## Limits

These limits apply to each mesh separately. A mesh that goes over one gets a mesh collider of its exact triangles instead, and a warning in the console says why.

| | Primitives | Convex Hulls |
| --- | --- | --- |
| Colliders | **Max Per Mesh** | **Max Per Mesh** |
| Triangles | 150,000 | 50,000 |
| Longest side | No limit | 40 m |

The amount of work done for each mesh is limited too, so a complex shape can fail with far fewer triangles than this. Raising **Max Error** can help, as can splitting the mesh up or simplifying it. Raising **Max Per Mesh** doesn't.

**Max Error** is a percentage of the diagonal of the mesh's bounding box, but the distance it comes to is kept within a fixed range:

| | Primitives | Convex Hulls |
| --- | --- | --- |
| Minimum | 0.01 m | 0.01 m, or 0.625% of the mesh's longest side if that's larger |
| Maximum | 0.25 m | 0.25 m |

For example, at the default of 3%, meshes more than about 8 m across use the 0.25 m maximum, so raising the percentage makes no difference to them. In places, a primitive can reach up to 1.5 times this distance.

The **Mesh** method has no limits, but non-convex mesh colliders with more than 5,000 triangles are slow, and log a warning when they're created.
