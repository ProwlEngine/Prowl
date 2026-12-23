// This file is part of the Prowl Game Engine
// Its LSCM stage follows Bruno Levy's OpenNL (https://github.com/BrunoLevy/OpenNL, nl_api.c) and geogram
// (https://github.com/BrunoLevy/geogram, mesh_LSCM.cpp): the conformal relations, the two pinned vertices and the
// locked/free row assembly. Modified for Prowl: translated to C#. The original notice follows.
//
// Copyright (c) 2000-2022 Inria
// All rights reserved.
//
// Redistribution and use in source and binary forms, with or without
// modification, are permitted provided that the following conditions are met:
//
// * Redistributions of source code must retain the above copyright notice,
// this list of conditions and the following disclaimer.
// * Redistributions in binary form must reproduce the above copyright notice,
// this list of conditions and the following disclaimer in the documentation
// and/or other materials provided with the distribution.
// * Neither the name of the ALICE Project-Team nor the names of its
// contributors may be used to endorse or promote products derived from this
// software without specific prior written permission.
//
// THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
// AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
// IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE
// ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE
// LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR
// CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF
// SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS
// INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN
// CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE)
// ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE
// POSSIBILITY OF SUCH DAMAGE.

using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Unwrapper;

/// <summary>
/// Per-chart UV flattener. First runs angle-based flattening (LinABF) to find consistent
/// triangle angles, then a conformal least-squares solve (LSCM) to recover 2D positions.
/// </summary>
internal sealed class UvFlattener
{
    public const double DefaultTolerance = 1e-8;
    public const double DefaultIterationBudget = 25.0;

    private readonly MeshRegion _region;
    private readonly HalfEdgeMesh _workMesh = new();
    private readonly Dictionary<int, int> _vertexBackMap = [];

    // Angle system: one variable per triangle corner.
    private SparseMatrix _angleMatrix = new();
    private double[] _angleRhs = System.Array.Empty<double>();
    private int[] _cornerToVar = System.Array.Empty<int>();
    private double[] _initialAngle = System.Array.Empty<double>();
    private double[] _solvedAngle = System.Array.Empty<double>();

    // Conformal system: two variables per non-locked vertex.
    private SparseMatrix _conformalMatrix = new();
    private double[] _conformalRhs = System.Array.Empty<double>();
    private double[] _uv = System.Array.Empty<double>();

    // Solver + scratch matrices kept alive across calls so repeated solves (every merge trial,
    // every flatten) don't allocate fresh buffers.
    private readonly CgSolver _cg = new();
    private readonly SparseMatrix _transpose = new();
    private readonly SparseMatrix _normalEqs = new();
    private readonly SparseMatrix _jacobi = new();
    private readonly SparseMatrixAssembler _assembler = new(64);

    private Double3 _origin3D;

    public UvFlattener(MeshRegion region) => _region = region;

    /// <summary>
    /// Build a private working mesh from the region (so we don't perturb the parent),
    /// then recentre the geometry so the solver works in well-scaled coordinates.
    /// </summary>
    public void Setup()
    {
        var vertexList = new List<int>(3 * _region.Triangles.Length);
        _region.CollectVertices(vertexList, _vertexBackMap);
        _workMesh.BuildFromRegion(_region, vertexList, _vertexBackMap);

        int vCount = _workMesh.Vertices.Count;
        _origin3D = default;
        double invN = 1.0 / vCount;
        for (int v = 0; v < vCount; ++v) _origin3D += _workMesh.Vertices[v].Position * invN;
        for (int v = 0; v < vCount; ++v) _workMesh.Vertices[v].Position -= _origin3D;
    }

    /// <summary>
    /// Assemble the LinABF sparse system. Three constraint blocks: vertex consistency (interior
    /// star angles must sum to 2π), triangle consistency (per-face corners must sum to π), and
    /// wheel consistency (log-sine product around each interior vertex). All premultiplied by Da
    /// so values stay scaled.
    /// </summary>
    public void BuildAngleSystem()
    {
        int cornerCount = 3 * _workMesh.Triangles.Count;
        _cornerToVar = new int[cornerCount];
        for (int i = 0; i < cornerCount; ++i) _cornerToVar[i] = -1;
        _initialAngle = new double[cornerCount];
        _solvedAngle = new double[cornerCount];

        // Number every corner; the index gives this corner's variable slot.
        int nextVar = 0;
        for (int faceI = 0; faceI < _workMesh.Triangles.Count; ++faceI)
        {
            HalfEdge edge = _workMesh.Triangles[faceI].FirstEdge!;
            for (int side = 0; side < 3; ++side)
            {
                _cornerToVar[edge.Index] = nextVar++;
                edge = edge.Next!;
            }
        }

        int interiorVertexCount = 0;
        // Initial estimate: weight star corner angles around each interior vertex to sum to 2π.
        for (int vertexI = 0; vertexI < _workMesh.Vertices.Count; ++vertexI)
        {
            Vertex v = _workMesh.Vertices[vertexI];
            double ratio = 1.0;
            if (!MeshOps.TouchesBorder(v))
            {
                ratio = (2.0 * System.Math.PI) / SumStarAngles(v);
                ++interiorVertexCount;
            }

            HalfEdge edge = v.IncidentEdge!;
            HalfEdge start = edge;
            do
            {
                if (!MeshOps.IsBorderEdge(edge))
                    _initialAngle[_cornerToVar[edge.Index]] = MeshOps.CornerAngleAt(edge) * ratio;
                edge = MeshOps.StepAroundVertex(edge);
            } while (edge != start);
        }

        // Total constraint count: 2 per interior vertex + 1 per face.
        int constraintCount = 2 * interiorVertexCount + _workMesh.Triangles.Count;
        _angleRhs = new double[constraintCount];

        SparseMatrixAssembler assembler = _assembler;
        assembler.Clear();
        int row = 0;

        // ---- Block 1: vertex consistency ----
        for (int vertexI = 0; vertexI < _workMesh.Vertices.Count; ++vertexI)
        {
            Vertex v = _workMesh.Vertices[vertexI];
            if (MeshOps.TouchesBorder(v)) continue;

            _angleRhs[row] = 2.0 * System.Math.PI;
            HalfEdge edge = v.IncidentEdge!;
            HalfEdge start = edge;
            do
            {
                int varI = _cornerToVar[edge.Index];
                assembler.SetEntry(row, varI, 1.0 * _initialAngle[varI]);
                _angleRhs[row] -= _initialAngle[varI];
                edge = MeshOps.StepAroundVertex(edge);
            } while (edge != start);
            ++row;
        }

        // ---- Block 2: triangle consistency ----
        for (int faceI = 0; faceI < _workMesh.Triangles.Count; ++faceI)
        {
            _angleRhs[row] = System.Math.PI;
            HalfEdge edge = _workMesh.Triangles[faceI].FirstEdge!;
            for (int side = 0; side < 3; ++side)
            {
                int varI = _cornerToVar[edge.Index];
                assembler.SetEntry(row, varI, 1.0 * _initialAngle[varI]);
                _angleRhs[row] -= _initialAngle[varI];
                edge = edge.Next!;
            }
            ++row;
        }

        // ---- Block 3: wheel consistency ----
        for (int vertexI = 0; vertexI < _workMesh.Vertices.Count; ++vertexI)
        {
            Vertex v = _workMesh.Vertices[vertexI];
            if (MeshOps.TouchesBorder(v)) continue;

            _angleRhs[row] = 0.0;
            HalfEdge edge = v.IncidentEdge!;
            HalfEdge start = edge;
            do
            {
                int nextVarI = _cornerToVar[edge.Next!.Index];
                int prevVarI = _cornerToVar[edge.Previous!.Index];

                double aNext = _initialAngle[nextVarI];
                double aPrev = _initialAngle[prevVarI];

                assembler.SetEntry(row, nextVarI, aNext * (System.Math.Cos(aNext) / System.Math.Sin(aNext)));
                assembler.SetEntry(row, prevVarI, aPrev * (-System.Math.Cos(aPrev) / System.Math.Sin(aPrev)));
                _angleRhs[row] += System.Math.Log(System.Math.Max(System.Math.Sin(aPrev), NumericHelpers.Tiny))
                                - System.Math.Log(System.Math.Max(System.Math.Sin(aNext), NumericHelpers.Tiny));
                edge = MeshOps.StepAroundVertex(edge);
            } while (edge != start);
            ++row;
        }

        assembler.Finalize(_angleMatrix, constraintCount, 3 * _workMesh.Triangles.Count);
    }

    /// <summary>Solve C C^T y = b via preconditioned CG, then recover alpha = alpha0 * (1 + C^T y).</summary>
    public void SolveAngleSystem(double tolerance, double iterationBudget)
    {
        SparseMatrix.Transpose(_angleMatrix, _transpose);
        SparseMatrix.MultiplyByTranspose(_angleMatrix, _transpose, _normalEqs);
        SparseMatrix.BuildJacobiInverse(_normalEqs, _jacobi);

        double[] dualVar = new double[_normalEqs.ColumnCount];
        _cg.Solve(_normalEqs.ColumnCount, _normalEqs, _jacobi, _angleRhs, dualVar, tolerance, (int)(iterationBudget * _normalEqs.ColumnCount));
        SparseMatrix.Multiply(_solvedAngle, _transpose, dualVar);

        int cornerCount = 3 * _workMesh.Triangles.Count;
        for (int a = 0; a < cornerCount; ++a)
            _solvedAngle[a] = _initialAngle[a] * (1.0 + _solvedAngle[a]);
    }

    public void EvaluateAngularDistortion(out DistortionStats stats)
        => DistortionMetrics.EvaluateAngularOnly(_workMesh, _solvedAngle, out stats);

    /// <summary>
    /// Run LSCM with the LinABF-computed angles. Picks an initial PCA-like projection, locks the
    /// two extremes along the dominant axis, and solves a least-squares conformal system.
    /// </summary>
    /// <param name="tolerance">Residual the conjugate gradient solve stops at.</param>
    /// <param name="iterationBudget">Most solver iterations, per unknown.</param>
    /// <param name="pins">
    /// Vertices to hold at given UVs, keyed by their index in the region's mesh. With two or more, they replace the
    /// two vertices the solve would lock by itself, and the layout comes out in the pins' own scale and place.
    /// </param>
    public void SolveConformalLayout(double tolerance, double iterationBudget, IReadOnlyDictionary<int, Double2>? pins = null)
    {
        int vertexCount = _workMesh.Vertices.Count;
        _uv = new double[2 * vertexCount];

        var rowBuffer = new ConformalRowBuffer();
        SparseMatrixAssembler assembler = _assembler;
        assembler.Clear();

        int[] lockedVertex = { -1, -1 };
        ComputeInitialProjection(_uv, lockedVertex);

        bool[] locked = new bool[vertexCount];
        int pinned = 0;
        if (pins != null)
        {
            foreach (KeyValuePair<int, Double2> pin in pins)
            {
                if (!_vertexBackMap.TryGetValue(pin.Key, out int work) || locked[work]) continue;
                locked[work] = true;
                _uv[2 * work + 0] = pin.Value.X;
                _uv[2 * work + 1] = pin.Value.Y;
                ++pinned;
            }
        }
        if (pinned < 2)
        {
            System.Array.Clear(locked);
            ComputeInitialProjection(_uv, lockedVertex);
            locked[lockedVertex[0]] = locked[lockedVertex[1]] = true;
        }

        int[] slot = new int[vertexCount];
        int freeCount = 0;
        for (int v = 0; v < vertexCount; ++v) slot[v] = locked[v] ? -1 : freeCount++;
        rowBuffer.Locked = locked;
        rowBuffer.Slot = slot;
        _conformalRhs = new double[2 * freeCount];
        if (freeCount == 0) return;

        for (int faceI = 0; faceI < _workMesh.Triangles.Count; ++faceI)
        {
            HalfEdge edge = _workMesh.Triangles[faceI].FirstEdge!;
            int[] vertexIndex =
            {
                edge.Apex!.Index,
                edge.Next!.Apex!.Index,
                edge.Next!.Next!.Apex!.Index,
            };
            double[] vertexAngle = { _solvedAngle[3 * faceI + 0], _solvedAngle[3 * faceI + 1], _solvedAngle[3 * faceI + 2] };
            double[] vertexSin = { System.Math.Sin(vertexAngle[0]), System.Math.Sin(vertexAngle[1]), System.Math.Sin(vertexAngle[2]) };

            // Rotate (right shift) so the vertex with the largest sine sits at slot 2 —
            // numerically friendlier for the coefficient construction below.
            if (vertexSin[0] > vertexSin[1] && vertexSin[0] > vertexSin[2])
            {
                RotateRight(vertexIndex); RotateRight(vertexAngle); RotateRight(vertexSin);
                RotateRight(vertexIndex); RotateRight(vertexAngle); RotateRight(vertexSin);
            }
            else if (vertexSin[1] > vertexSin[0] && vertexSin[1] > vertexSin[2])
            {
                RotateRight(vertexIndex); RotateRight(vertexAngle); RotateRight(vertexSin);
            }

            double sScale = System.Math.Sin(vertexAngle[1]) / System.Math.Sin(vertexAngle[2]);
            double cFx = System.Math.Cos(vertexAngle[0]) * sScale;
            double cFy = System.Math.Sin(vertexAngle[0]) * sScale;

            double weight = System.Math.Sqrt(_workMesh.FaceAttributes[faceI].Area);

            // Real-part equation (the "u" half of the conformal complex map).
            double[] uRow = { 1.0 - cFx, cFy, cFx, -cFy };
            PushVertexCoefficient(rowBuffer, vertexIndex[0], uRow, 0, _uv, 2 * vertexIndex[0]);
            PushVertexCoefficient(rowBuffer, vertexIndex[1], uRow, 2, _uv, 2 * vertexIndex[1]);
            PushScalarCoefficient(rowBuffer, 2 * vertexIndex[2] + 0, -1.0, _uv[2 * vertexIndex[2] + 0]);
            CommitRow(rowBuffer, assembler, weight);

            // Imaginary-part equation (the "v" half).
            double[] vRow = { -cFy, 1.0 - cFx, cFy, cFx };
            PushVertexCoefficient(rowBuffer, vertexIndex[0], vRow, 0, _uv, 2 * vertexIndex[0]);
            PushVertexCoefficient(rowBuffer, vertexIndex[1], vRow, 2, _uv, 2 * vertexIndex[1]);
            PushScalarCoefficient(rowBuffer, 2 * vertexIndex[2] + 1, -1.0, _uv[2 * vertexIndex[2] + 1]);
            CommitRow(rowBuffer, assembler, weight);
        }

        assembler.Finalize(_conformalMatrix, _conformalRhs.Length, _conformalRhs.Length);

        SparseMatrix.BuildJacobiInverse(_conformalMatrix, _jacobi);

        // Initial guess copied from the PCA projection, locked verts excluded.
        var guess = new List<double>(_conformalMatrix.ColumnCount);
        for (int vertexI = 0; vertexI < _workMesh.Vertices.Count; ++vertexI)
        {
            if (!locked[vertexI])
            {
                guess.Add(_uv[2 * vertexI + 0]);
                guess.Add(_uv[2 * vertexI + 1]);
            }
        }
        double[] x = guess.ToArray();

        _cg.Solve(_conformalMatrix.ColumnCount, _conformalMatrix, _jacobi, _conformalRhs, x, tolerance, (int)(iterationBudget * _conformalMatrix.ColumnCount));

        // Splat solution back into _uv, skipping locked slots.
        int read = 0;
        for (int vertexI = 0; vertexI < _workMesh.Vertices.Count; ++vertexI)
        {
            if (!locked[vertexI])
            {
                _uv[2 * vertexI + 0] = x[read++];
                _uv[2 * vertexI + 1] = x[read++];
            }
        }
    }

    /// <summary>Pull computed UVs out of the working mesh and into the supplied chart.</summary>
    public void ExtractUvs(UvChart chart)
    {
        for (int faceI = 0; faceI < _region.Triangles.Length; ++faceI)
        {
            int srcFace = _region.Triangles[faceI];
            HalfEdge e0 = _region.Mesh.Triangles[srcFace].FirstEdge!;
            HalfEdge e1 = e0.Next!;
            HalfEdge e2 = e1.Next!;

            int s0 = _vertexBackMap[e0.Apex!.Index];
            int s1 = _vertexBackMap[e1.Apex!.Index];
            int s2 = _vertexBackMap[e2.Apex!.Index];

            chart.UVs[3 * faceI + 0] = new Double2(_uv[2 * s0 + 0], _uv[2 * s0 + 1]);
            chart.UVs[3 * faceI + 1] = new Double2(_uv[2 * s1 + 0], _uv[2 * s1 + 1]);
            chart.UVs[3 * faceI + 2] = new Double2(_uv[2 * s2 + 0], _uv[2 * s2 + 1]);
        }

        chart.Origin3D = _origin3D;
        chart.RefreshUvArea();
    }

    public void ExtractAndFinaliseUvs(UvChart chart)
    {
        ExtractUvs(chart);
        chart.TightenAndOrient();
        chart.NormaliseToSurfaceArea();
    }

    /// <summary>Project geometry along its two longest extents; lock the extreme U vertices.</summary>
    private void ComputeInitialProjection(double[] uv, int[] lockedVertex)
    {
        Double3 vMin = new(1e32, 1e32, 1e32), vMax = new(-1e32, -1e32, -1e32);
        for (int v = 0; v < _workMesh.Vertices.Count; ++v)
        {
            Double3 p = _workMesh.Vertices[v].Position;
            if (p.X < vMin.X) vMin.X = p.X;
            if (p.Y < vMin.Y) vMin.Y = p.Y;
            if (p.Z < vMin.Z) vMin.Z = p.Z;
            if (p.X > vMax.X) vMax.X = p.X;
            if (p.Y > vMax.Y) vMax.Y = p.Y;
            if (p.Z > vMax.Z) vMax.Z = p.Z;
        }
        Double3 ext = vMax - vMin;
        Double3[] basis = { new(1, 0, 0), new(0, 1, 0), new(0, 0, 1) };
        // 3-element bubble sort by extent.
        SwapByExtent(ref ext.X, ref ext.Y, ref basis[0], ref basis[1]);
        SwapByExtent(ref ext.Y, ref ext.Z, ref basis[1], ref basis[2]);
        SwapByExtent(ref ext.X, ref ext.Y, ref basis[0], ref basis[1]);

        Double3 axisU = basis[2];
        Double3 axisV = basis[1];

        // Ensure the basis is right-handed relative to the first face's winding;
        // LSCM handles mirrored initial guesses badly.
        {
            HalfEdge edge = _workMesh.Triangles[0].FirstEdge!;
            Double3 t0 = edge.Apex!.Position;
            Double3 t1 = edge.Next!.Apex!.Position;
            Double3 t2 = edge.Next!.Next!.Apex!.Position;
            Double3 axisW = Double3.Cross(axisU, axisV);
            Double3 triNormal = Double3.Cross(t1 - t0, t2 - t0);
            if (Double3.Dot(axisW, triNormal) < 0.0) axisU = -axisU;
        }

        double uMin = 1e32, uMax = -1e32;
        for (int vertexI = 0; vertexI < _workMesh.Vertices.Count; ++vertexI)
        {
            Double3 p = _workMesh.Vertices[vertexI].Position;
            double vu = Double3.Dot(p, axisU);
            double vv = Double3.Dot(p, axisV);
            uv[2 * vertexI + 0] = vu;
            uv[2 * vertexI + 1] = vv;
            if (vu < uMin) { lockedVertex[0] = vertexI; uMin = vu; }
            if (vu > uMax) { lockedVertex[1] = vertexI; uMax = vu; }
        }

        if (lockedVertex[0] > lockedVertex[1]) (lockedVertex[0], lockedVertex[1]) = (lockedVertex[1], lockedVertex[0]);
    }

    private static void SwapByExtent(ref double a, ref double b, ref Double3 b1, ref Double3 b2)
    {
        if (NumericHelpers.ApproxGreater(a, b, 1e-6))
        {
            (a, b) = (b, a);
            (b1, b2) = (b2, b1);
        }
    }

    /// <summary>
    /// Add a single (index, value) term to the row. Vars of a locked vertex go into a separate bucket;
    /// otherwise the index is collapsed past the locked vertices before being recorded.
    /// </summary>
    private static void PushScalarCoefficient(ConformalRowBuffer buf, int index, double value, double currentVarValue)
    {
        int vertex = index / 2;
        if (buf.Locked[vertex])
        {
            buf.LockedTerms.Add((index, value));
            buf.LockedValues.Add((index, currentVarValue));
        }
        else
        {
            buf.Free.Add((2 * buf.Slot[vertex] + index % 2, value));
        }
    }

    /// <summary>Two-component variant: pushes both (2v, 2v+1) at once.</summary>
    private static void PushVertexCoefficient(ConformalRowBuffer buf, int vertexIndex, double[] values, int valueOffset, double[] currentVars, int currentVarOffset)
    {
        if (buf.Locked[vertexIndex])
        {
            buf.LockedTerms.Add((2 * vertexIndex + 0, values[valueOffset + 0]));
            buf.LockedTerms.Add((2 * vertexIndex + 1, values[valueOffset + 1]));
            buf.LockedValues.Add((2 * vertexIndex + 0, currentVars[currentVarOffset + 0]));
            buf.LockedValues.Add((2 * vertexIndex + 1, currentVars[currentVarOffset + 1]));
        }
        else
        {
            int idx = buf.Slot[vertexIndex];
            buf.Free.Add((2 * idx + 0, values[valueOffset + 0]));
            buf.Free.Add((2 * idx + 1, values[valueOffset + 1]));
        }
    }

    /// <summary>Materialise the row into normal-equation entries and update the RHS.</summary>
    private void CommitRow(ConformalRowBuffer buf, SparseMatrixAssembler assembler, double weight)
    {
        double w2 = weight * weight;
        for (int i = 0; i < buf.Free.Count; ++i)
        {
            for (int j = 0; j < buf.Free.Count; ++j)
            {
                assembler.AccumulateEntry(buf.Free[i].Index, buf.Free[j].Index,
                    buf.Free[i].Value * buf.Free[j].Value * w2);
            }
        }

        // Locked contributions move to the right-hand side.
        double s = 0.0;
        for (int i = 0; i < buf.LockedTerms.Count; ++i)
            s += buf.LockedTerms[i].Value * buf.LockedValues[i].Value;

        s *= w2;
        for (int i = 0; i < buf.Free.Count; ++i)
            _conformalRhs[buf.Free[i].Index] -= s * buf.Free[i].Value;

        buf.Free.Clear();
        buf.LockedTerms.Clear();
        buf.LockedValues.Clear();
    }

    private static double SumStarAngles(Vertex v)
    {
        double sum = 0.0;
        HalfEdge edge = v.IncidentEdge!;
        HalfEdge start = edge;
        do
        {
            sum += MeshOps.CornerAngleAt(edge);
            edge = MeshOps.StepAroundVertex(edge);
        } while (edge != start);
        return sum;
    }

    // Right rotation: (a, b, c) -> (c, a, b). After up to two of these, the largest sine sits at slot 2.
    private static void RotateRight<T>(T[] a) { T? tmp = a[2]; a[2] = a[1]; a[1] = a[0]; a[0] = tmp; }
}

/// <summary>Scratch storage for assembling one LSCM row at a time.</summary>
internal sealed class ConformalRowBuffer
{
    public List<(int Index, double Value)> Free = [with(6)];
    public List<(int Index, double Value)> LockedTerms = [with(6)];
    public List<(int Index, double Value)> LockedValues = [with(6)];

    /// <summary>Which vertices are held in place, and for the others their place among the free ones.</summary>
    public bool[] Locked = System.Array.Empty<bool>();
    public int[] Slot = System.Array.Empty<int>();
}
