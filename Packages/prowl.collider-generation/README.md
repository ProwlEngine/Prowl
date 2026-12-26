# Collider Generation

Automatically generates colliders when importing models, using one of three methods:
- **Primitives:** adds multiple simple colliders to the prefab that approximate the shape of the mesh using boxes, spheres, capsules and cylinders. This is generally the least expensive at runtime, but it doesn't fit organic shapes very closely. The algorithm is based on [Convex Primitive Decomposition for Collision Detection](https://arxiv.org/abs/2602.07369) by Julian Knodt and Xifeng Gao (2026).
- **Convex Hulls:** adds one or more convex mesh colliders to the prefab that use newly generated convex hull meshes. Needs watertight meshes. The algorithm and code are based on [CoACD](https://github.com/SarahWeiii/CoACD), used under the MIT license.
- **Mesh:** adds a mesh collider that references the mesh. No simplification is performed, so this is only suitable for game objects that don't move, and works best with low detail meshes.

To use this feature, add the package in the Package Manager, then choose a method on the Colliders tab of a model's import settings.
