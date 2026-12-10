// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.InteropServices;

namespace Prowl.Clay.Intermediate;

/// <summary>
/// The faces of an <see cref="IntermediateMesh"/>, with every face's indices packed into one flat buffer.
/// </summary>
/// <remarks>
/// Spans returned by <see cref="IndicesOf(int)"/> and <see cref="AllIndices"/> point into the buffer,
/// so they stop tracking it once a face is added.
/// </remarks>
public sealed class FaceList
{
    private readonly List<IntermediateFace> _faces;
    private readonly List<int> _indices;

    /// <summary>Creates an empty face list.</summary>
    public FaceList() : this(0, 0) { }

    /// <summary>Creates an empty face list with room reserved for the given number of faces and indices.</summary>
    /// <param name="faceCapacity">The number of faces to reserve room for.</param>
    /// <param name="indexCapacity">The number of indices, across all faces, to reserve room for.</param>
    public FaceList(int faceCapacity, int indexCapacity)
    {
        _faces = [with(faceCapacity)];
        _indices = [with(indexCapacity)];
    }

    /// <summary>The number of faces.</summary>
    public int Count => _faces.Count;

    /// <summary>Gets a face by its position in the list.</summary>
    /// <param name="face">The index of the face.</param>
    /// <returns>The face, which locates its indices in the shared buffer.</returns>
    public IntermediateFace this[int face] => _faces[face];

    /// <summary>Gets the indices of a face by its position in the list.</summary>
    /// <param name="face">The index of the face.</param>
    /// <returns>The face's vertex indices, which can be written to in place.</returns>
    public Span<int> IndicesOf(int face) => IndicesOf(_faces[face]);

    /// <summary>Gets the indices of a face.</summary>
    /// <param name="face">A face from this list.</param>
    /// <returns>The face's vertex indices, which can be written to in place.</returns>
    public Span<int> IndicesOf(IntermediateFace face) => CollectionsMarshal.AsSpan(_indices).Slice(face.Start, face.Count);

    /// <summary>Every index of every face, in face order.</summary>
    public Span<int> AllIndices => CollectionsMarshal.AsSpan(_indices);

    /// <summary>Gets the faces as a span.</summary>
    /// <returns>Every face, in order.</returns>
    public ReadOnlySpan<IntermediateFace> AsSpan() => CollectionsMarshal.AsSpan(_faces);

    /// <summary>Gets an enumerator over the faces, so the list can be used in <c>foreach</c>.</summary>
    /// <returns>An enumerator over the faces, in order.</returns>
    public List<IntermediateFace>.Enumerator GetEnumerator() => _faces.GetEnumerator();

    /// <summary>Reserves room for at least the given number of faces and indices in total.</summary>
    /// <param name="faces">The total number of faces to make room for.</param>
    /// <param name="indices">The total number of indices, across all faces, to make room for.</param>
    public void EnsureCapacity(int faces, int indices)
    {
        _faces.EnsureCapacity(faces);
        _indices.EnsureCapacity(indices);
    }

    /// <summary>Appends a face with any number of indices.</summary>
    /// <param name="indices">The face's vertex indices.</param>
    /// <param name="material">The face's material index, or <see cref="IntermediateFace.InheritMaterial"/> to use the mesh's.</param>
    /// <param name="smoothingGroup">The face's smoothing group, or <see cref="IntermediateFace.NoSmoothingGroup"/> if the source gave none.</param>
    public void Add(ReadOnlySpan<int> indices, int material = IntermediateFace.InheritMaterial, int smoothingGroup = IntermediateFace.NoSmoothingGroup)
    {
        _faces.Add(new IntermediateFace { Start = _indices.Count, Count = indices.Length, Material = material, SmoothingGroup = smoothingGroup });
        _indices.AddRange(indices);
    }

    /// <summary>Appends a triangle.</summary>
    /// <param name="a">The first vertex index.</param>
    /// <param name="b">The second vertex index.</param>
    /// <param name="c">The third vertex index.</param>
    /// <param name="material">The face's material index, or <see cref="IntermediateFace.InheritMaterial"/> to use the mesh's.</param>
    /// <param name="smoothingGroup">The face's smoothing group, or <see cref="IntermediateFace.NoSmoothingGroup"/> if the source gave none.</param>
    public void AddTriangle(int a, int b, int c, int material = IntermediateFace.InheritMaterial, int smoothingGroup = IntermediateFace.NoSmoothingGroup)
    {
        _faces.Add(new IntermediateFace { Start = _indices.Count, Count = 3, Material = material, SmoothingGroup = smoothingGroup });
        _indices.Add(a);
        _indices.Add(b);
        _indices.Add(c);
    }

    /// <summary>
    /// Appends one triangle per three entries of <paramref name="indices"/>, ignoring any remainder.
    /// The triangles inherit the mesh's material and have no smoothing group.
    /// </summary>
    /// <param name="indices">The vertex indices, three per triangle.</param>
    public void AddTriangles(ReadOnlySpan<uint> indices)
    {
        int triCount = indices.Length / 3;
        int firstFace = _faces.Count, firstIndex = _indices.Count;
        CollectionsMarshal.SetCount(_faces, firstFace + triCount);
        CollectionsMarshal.SetCount(_indices, firstIndex + triCount * 3);
        Span<IntermediateFace> faces = CollectionsMarshal.AsSpan(_faces).Slice(firstFace);
        Span<int> dst = CollectionsMarshal.AsSpan(_indices).Slice(firstIndex);
        for (int t = 0; t < triCount; t++)
        {
            faces[t] = new IntermediateFace { Start = firstIndex + t * 3, Count = 3, Material = IntermediateFace.InheritMaterial, SmoothingGroup = IntermediateFace.NoSmoothingGroup };
            dst[t * 3] = (int)indices[t * 3];
            dst[t * 3 + 1] = (int)indices[t * 3 + 1];
            dst[t * 3 + 2] = (int)indices[t * 3 + 2];
        }
    }

    /// <summary>Appends a face with the same material and smoothing group as <paramref name="like"/>.</summary>
    /// <param name="indices">The face's vertex indices.</param>
    /// <param name="like">The face whose material and smoothing group the new face takes.</param>
    public void Add(ReadOnlySpan<int> indices, IntermediateFace like) => Add(indices, like.Material, like.SmoothingGroup);

    /// <summary>Removes every face and index.</summary>
    public void Clear()
    {
        _faces.Clear();
        _indices.Clear();
    }

    /// <summary>Removes every face flagged in <paramref name="remove"/> and packs the survivors' indices together.</summary>
    /// <param name="remove">One flag per face, <c>true</c> for each face to remove.</param>
    /// <returns>The number of faces removed.</returns>
    public int RemoveAll(ReadOnlySpan<bool> remove)
    {
        Span<IntermediateFace> faces = CollectionsMarshal.AsSpan(_faces);
        Span<int> indices = CollectionsMarshal.AsSpan(_indices);
        int keptFaces = 0, keptIndices = 0;
        for (int f = 0; f < faces.Length; f++)
        {
            if (remove[f]) continue;
            IntermediateFace face = faces[f];
            if (face.Start != keptIndices)
            {
                indices.Slice(face.Start, face.Count).CopyTo(indices.Slice(keptIndices));
                face.Start = keptIndices;
            }
            faces[keptFaces++] = face;
            keptIndices += face.Count;
        }
        int removed = faces.Length - keptFaces;
        _faces.RemoveRange(keptFaces, removed);
        _indices.RemoveRange(keptIndices, _indices.Count - keptIndices);
        return removed;
    }
}
