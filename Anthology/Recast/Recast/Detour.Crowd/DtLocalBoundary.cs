/*
Copyright (c) 2009-2010 Mikko Mononen memon@inside.org
recast4j copyright (c) 2015-2019 Piotr Piastucki piotr@jtilia.org
Prowl.Recast Copyright (c) 2023-2024 Choi Ikpil ikpil@naver.com

This software is provided 'as-is', without any express or implied
warranty.  In no event will the authors be held liable for any damages
arising from the use of this software.
Permission is granted to anyone to use this software for any purpose,
including commercial applications, and to alter it and redistribute it
freely, subject to the following restrictions:
1. The origin of this software must not be misrepresented; you must not
 claim that you wrote the original software. If you use this software
 in a product, an acknowledgment in the product documentation would be
 appreciated but is not required.
2. Altered source versions must be plainly marked as such, and must not be
 misrepresented as being the original software.
3. This notice may not be removed or altered from any source distribution.
*/

using System;

using Prowl.Recast.Core;
using Prowl.Recast.Core.Collections;
using Prowl.Recast.Core.Numerics;


namespace Prowl.Recast.Detour.Crowd;

public class DtLocalBoundary
{
    public const int MAX_LOCAL_SEGS = 8;
    public const int MAX_LOCAL_POLYS = 16;

    private RcVec3f m_center = new RcVec3f();
    private RcFixedArray8<DtSegment> m_segs;
    private int m_nsegs;
    private RcFixedArray16<long> m_polys;
    private int m_npolys;

    public DtLocalBoundary()
    {
        m_center.X = m_center.Y = m_center.Z = float.MaxValue;
    }

    public void Reset()
    {
        m_center.X = m_center.Y = m_center.Z = float.MaxValue;
        m_npolys = 0;
        m_nsegs = 0;
    }

    protected void AddSegment(float dist, RcSegmentVert s)
    {
        // Insert neighbour based on the distance.
        int segIdx;
        if (0 == m_nsegs)
        {
            // First, trivial accept.
            segIdx = 0;
        }
        else if (dist >= m_segs[m_nsegs - 1].d)
        {
            // Further than the last segment, skip.
            if (m_nsegs >= MAX_LOCAL_SEGS)
            {
                return;
            }

            // Last, trivial accept.
            segIdx = m_nsegs;
        }
        else
        {
            // Insert inbetween.
            int i;
            for (i = 0; i < m_nsegs; ++i)
            {
                if (dist <= m_segs[i].d)
                {
                    break;
                }
            }

            int tgt = i + 1;
            int n = Math.Min(m_nsegs - i, MAX_LOCAL_SEGS - tgt);
            if (n > 0)
            {
                Span<DtSegment> segs = m_segs.AsSpan();
                segs.Slice(i, n).CopyTo(segs.Slice(tgt, n));
            }

            segIdx = i;
        }

        m_nsegs++;
        if (m_nsegs > MAX_LOCAL_SEGS)
        {
            m_nsegs = MAX_LOCAL_SEGS;
        }

        ref DtSegment seg = ref m_segs[segIdx];
        seg.s[0] = s.vmin;
        seg.s[1] = s.vmax;
        seg.d = dist;
    }

    public void Update(long startRef, RcVec3f pos, float collisionQueryRange, DtNavMeshQuery navquery, IDtQueryFilter filter)
    {
        const int MAX_SEGS_PER_POLY = DtDetour.DT_VERTS_PER_POLYGON * 3;

        if (startRef == 0)
        {
            Reset();
            return;
        }

        m_center = pos;

        // First query non-overlapping polygons.
        DtStatus status = navquery.FindLocalNeighbourhood(startRef, pos, collisionQueryRange, filter, m_polys.AsSpan(), null, out m_npolys, MAX_LOCAL_POLYS);
        if (status.Succeeded())
        {
            // Secondly, store all polygon edges.
            m_nsegs = 0;
            Span<RcSegmentVert> segs = stackalloc RcSegmentVert[MAX_SEGS_PER_POLY];
            int nsegs = 0;

            for (int j = 0; j < m_npolys; ++j)
            {
                DtStatus result = navquery.GetPolyWallSegments(m_polys[j], filter, segs, null, ref nsegs, MAX_SEGS_PER_POLY);
                if (result.Succeeded())
                {
                    for (int k = 0; k < nsegs; ++k)
                    {
                        ref RcSegmentVert s = ref segs[k];
                        RcVec3f s0 = s.vmin;
                        RcVec3f s3 = s.vmax;

                        // Skip too distant segments.
                        float distSqr = DtUtils.DistancePtSegSqr2D(pos, s0, s3, out float tseg);
                        if (distSqr > RcMath.Sqr(collisionQueryRange))
                        {
                            continue;
                        }

                        AddSegment(distSqr, s);
                    }
                }
            }
        }
    }

    public bool IsValid(DtNavMeshQuery navquery, IDtQueryFilter filter)
    {
        if (m_npolys <= 0)
        {
            return false;
        }

        // Check that all polygons still pass query filter.
        for (int i = 0; i < m_npolys; ++i)
        {
            if (!navquery.IsValidPolyRef(m_polys[i], filter))
            {
                return false;
            }
        }

        return true;
    }

    public RcVec3f GetCenter()
    {
        return m_center;
    }

    public ref RcFixedArray2<RcVec3f> GetSegment(int j)
    {
        return ref m_segs[j].s;
    }

    public int GetSegmentCount()
    {
        return m_nsegs;
    }
}