/*
** SGI FREE SOFTWARE LICENSE B (Version 2.0, Sept. 18, 2008) 
** Copyright (C) 2011 Silicon Graphics, Inc.
** All Rights Reserved.
**
** Permission is hereby granted, free of charge, to any person obtaining a copy
** of this software and associated documentation files (the "Software"), to deal
** in the Software without restriction, including without limitation the rights
** to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies
** of the Software, and to permit persons to whom the Software is furnished to do so,
** subject to the following conditions:
** 
** The above copyright notice including the dates of first publication and either this
** permission notice or a reference to http://oss.sgi.com/projects/FreeB/ shall be
** included in all copies or substantial portions of the Software. 
**
** THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
** INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A
** PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL SILICON GRAPHICS, INC.
** BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT,
** TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE
** OR OTHER DEALINGS IN THE SOFTWARE.
** 
** Except as contained in this notice, the name of Silicon Graphics, Inc. shall not
** be used in advertising or otherwise to promote the sale, use or other dealings in
** this Software without prior written authorization from Silicon Graphics, Inc.
*/
/*
** Original Author: Eric Veach, July 1994.
** libtess2: Mikko Mononen, http://code.google.com/p/libtess2/.
** LibTessDotNet: Remi Gillig, https://github.com/speps/LibTessDotNet
*/

#nullable disable

using System;
using System.Diagnostics;

using Prowl.Vector;

using Real = System.Single;

namespace Prowl.Quill.External
{
    namespace LibTessDotNet
    {
        internal enum WindingRule
        {
            EvenOdd,
            NonZero,
            Positive,
            Negative,
            AbsGeqTwo
        }

        internal partial class Tess
        {
            private readonly Mesh _mesh = new Mesh();
            private WindingRule _windingRule;

            private Dict<ActiveRegion> _dict;
            private PriorityQueue _pq;
            private MeshUtils.Vertex _event;

            private const Real SentinelCoord = 4e30f;

            /// <summary>
            /// TessellateMonoRegion( face ) tessellates a monotone region
            /// (what else would it do??)  The region must consist of a single
            /// loop of half-edges (see mesh.h) oriented CCW.  "Monotone" in this
            /// case means that any vertical line intersects the interior of the
            /// region in a single interval.  
            /// 
            /// Tessellation consists of adding interior edges (actually pairs of
            /// half-edges), to split the region into non-overlapping triangles.
            /// 
            /// The basic idea is explained in Preparata and Shamos (which I don't
            /// have handy right now), although their implementation is more
            /// complicated than this one.  The are two edge chains, an upper chain
            /// and a lower chain.  We process all vertices from both chains in order,
            /// from right to left.
            /// 
            /// The algorithm ensures that the following invariant holds after each
            /// vertex is processed: the untessellated region consists of two
            /// chains, where one chain (say the upper) is a single edge, and
            /// the other chain is concave.  The left vertex of the single edge
            /// is always to the left of all vertices in the concave chain.
            /// 
            /// Each step consists of adding the rightmost unprocessed vertex to one
            /// of the two chains, and forming a fan of triangles from the rightmost
            /// of two chain endpoints.  Determining whether we can add each triangle
            /// to the fan is a simple orientation test.  By making the fan as large
            /// as possible, we restore the invariant (check it yourself).
            /// </summary>
            private static void TessellateMonoRegion(MeshUtils.Face face)
            {
                // All edges are oriented CCW around the boundary of the region.
                // First, find the half-edge whose origin vertex is rightmost.
                // Since the sweep goes from left to right, face->anEdge should
                // be close to the edge we want.
                MeshUtils.Edge up = face._anEdge;
                Debug.Assert(up._lnext != up && up._lnext._lnext != up);

                while (Geom.VertLeq(up._Dst, up._org)) up = up._Lprev;
                while (Geom.VertLeq(up._org, up._Dst)) up = up._lnext;

                MeshUtils.Edge lo = up._Lprev;

                while (up._lnext != lo)
                {
                    if (Geom.VertLeq(up._Dst, lo._org))
                    {
                        // up.Dst is on the left. It is safe to form triangles from lo.Org.
                        // The EdgeGoesLeft test guarantees progress even when some triangles
                        // are CW, given that the upper and lower chains are truly monotone.
                        while (lo._lnext != up && (Geom.EdgeGoesLeft(lo._lnext)
                            || Geom.EdgeSign(lo._org, lo._Dst, lo._lnext._Dst) <= 0.0f))
                        {
                            lo = Mesh.Connect(lo._lnext, lo)._sym;
                        }
                        lo = lo._Lprev;
                    }
                    else
                    {
                        // lo.Org is on the left.  We can make CCW triangles from up.Dst.
                        while (lo._lnext != up && (Geom.EdgeGoesRight(up._Lprev)
                            || Geom.EdgeSign(up._Dst, up._org, up._Lprev._org) >= 0.0f))
                        {
                            up = Mesh.Connect(up, up._Lprev)._sym;
                        }
                        up = up._lnext;
                    }
                }

                // Now lo.Org == up.Dst == the leftmost vertex.  The remaining region
                // can be tessellated in a fan from this leftmost vertex.
                Debug.Assert(lo._lnext != up);
                while (lo._lnext._lnext != up)
                {
                    lo = Mesh.Connect(lo._lnext, lo)._sym;
                }
            }

            /// <summary>
            /// TessellateInterior( mesh ) tessellates each region of
            /// the mesh which is marked "inside" the polygon. Each such region
            /// must be monotone.
            /// </summary>
            private void TessellateInterior()
            {
                MeshUtils.Face f, next;
                for (f = _mesh._fHead._next; f != _mesh._fHead; f = next)
                {
                    // Make sure we don't try to tessellate the new triangles.
                    next = f._next;
                    if (f._inside)
                    {
                        TessellateMonoRegion(f);
                    }
                }
            }

            /// <summary>Adds a closed contour of at least three points.</summary>
            public void AddContour(ReadOnlySpan<Float2> points) => _mesh.AddLoop(points);

            /// <summary>
            /// Tessellates into triangles over a list of points holding every boundary corner first, followed by
            /// the points inside. Each corner links to the next one along its edge, with the inside on the left.
            /// Where several boundaries touch in one point, each gets its own corner. Returns the corner count.
            /// </summary>
            public int TessellateFill(WindingRule windingRule, GeometryBuffer<Float2> points, GeometryBuffer<int> next, GeometryBuffer<int> triangles)
            {
                points.Clear();
                next.Clear();
                triangles.Clear();
                if (_mesh.IsEmpty)
                    return 0;

                try
                {
                    return BuildFill(windingRule, points, next, triangles);
                }
                finally
                {
                    _mesh.Release();
                }
            }

            private int BuildFill(WindingRule windingRule, GeometryBuffer<Float2> points, GeometryBuffer<int> next, GeometryBuffer<int> triangles)
            {
                _windingRule = windingRule;
                ComputeInterior();
                TessellateInterior();

                for (MeshUtils.Vertex v = _mesh._vHead._next; v != _mesh._vHead; v = v._next)
                    v._n = MeshUtils.Undef;

                for (MeshUtils.Edge e = _mesh._eHead._next; e != _mesh._eHead; e = e._next)
                {
                    if (e._lface._inside != e._Rface._inside)
                        AddCorner(e._lface._inside ? e : e._sym, points);
                }

                int corners = points._count;
                next.SetCount(corners);
                for (MeshUtils.Face f = _mesh._fHead._next; f != _mesh._fHead; f = f._next)
                {
                    if (!f._inside) continue;

                    MeshUtils.Edge e = f._anEdge;
                    do
                    {
                        MeshUtils.Vertex v = e._org;
                        if (v._n == MeshUtils.Undef)
                        {
                            v._n = points._count;
                            points.Add(new Float2(v._s, v._t));
                        }
                        triangles.Add(v._n == BoundaryVertex ? e._corner : v._n);

                        if (!e._Rface._inside)
                            next._array[e._corner] = e._cornerEnd;
                        e = e._lnext;
                    } while (e != f._anEdge);
                }

                return corners;
            }

            private const int BoundaryVertex = -2;

            /// <summary>Gives the triangles between a boundary edge and the boundary edge leading into its origin a corner of their own.</summary>
            private static void AddCorner(MeshUtils.Edge boundary, GeometryBuffer<Float2> points)
            {
                int corner = points._count;
                MeshUtils.Vertex v = boundary._org;
                v._n = BoundaryVertex;
                points.Add(new Float2(v._s, v._t));

                MeshUtils.Edge e = boundary;
                while (true)
                {
                    e._corner = corner;
                    e = e._onext;
                    if (!e._lface._inside)
                        break;
                }
                e._sym._cornerEnd = corner;
            }
        }
    }
}
