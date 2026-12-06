/*
recast4j copyright (c) 2021-2026 Piotr Piastucki piotr@jtilia.org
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

using Prowl.Recast.Core.Numerics;

namespace Prowl.Recast.Detour.Crowd.Tests;

public class DtPathCorridorTest
{
    private readonly DtPathCorridor corridor = new DtPathCorridor();
    private readonly IDtQueryFilter filter = new DtQueryDefaultFilter();

    public DtPathCorridorTest()
    {
        corridor.Init(256);
        corridor.Reset(0, new RcVec3f(10, 20, 30));
    }

    [Fact]
    public void ShouldKeepOriginalPathInFindCornersWhenNothingCanBePruned()
    {
        var straightPath = new DtStraightPath[4];
        straightPath[0] = new DtStraightPath(new RcVec3f(11, 20, 30.00001f), 0, 0);
        straightPath[1] = new DtStraightPath(new RcVec3f(12, 20, 30.00002f), 0, 0);
        straightPath[2] = new DtStraightPath(new RcVec3f(11f, 21, 32f), 0, 0);
        straightPath[3] = new DtStraightPath(new RcVec3f(11f, 21, 32f), 0, 0);
        var query = new DtNavMeshQueryMock(straightPath, DtStatus.DT_SUCCESS);

        Span<DtStraightPath> path = stackalloc DtStraightPath[8];
        var npath = corridor.FindCorners(path, 8, query, filter);
        Assert.Equal(4, npath);
        Assert.Equal(straightPath, path.Slice(0, npath).ToArray());
    }


    [Fact]
    public void ShouldPrunePathInFindCorners()
    {
        DtStraightPath[] straightPath = new DtStraightPath[5];
        straightPath[0] = (new DtStraightPath(new RcVec3f(10, 20, 30.00001f), 0, 0)); // too close
        straightPath[1] = (new DtStraightPath(new RcVec3f(10, 20, 30.00002f), 0, 0)); // too close
        straightPath[2] = (new DtStraightPath(new RcVec3f(11f, 21, 32f), 0, 0));
        straightPath[3] = (new DtStraightPath(new RcVec3f(12f, 22, 33f), DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION, 0)); // offmesh
        straightPath[4] = (new DtStraightPath(new RcVec3f(11f, 21, 32f), DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION, 0)); // offmesh

        var query = new DtNavMeshQueryMock(straightPath, DtStatus.DT_SUCCESS);

        Span<DtStraightPath> path = stackalloc DtStraightPath[8];
        int npath = corridor.FindCorners(path, 8, query, filter);
        Assert.Equal(2, npath);
        Assert.Equal(new DtStraightPath[] { straightPath[2], straightPath[3] }, path.Slice(0, npath).ToArray());
    }

    [Fact]
    public void TestMergeCorridorStartMovedEmptyInput()
    {
        long[] path = Array.Empty<long>();
        long[] visited = Array.Empty<long>();

        int npath = DtPathUtils.MergeCorridorStartMoved(path, 0, 0, visited, 0);

        Assert.Equal(0, npath);
    }

    [Fact]
    public void TestMergeCorridorStartMovedEmptyVisited()
    {
        long[] path = { 1L };
        long[] visited = Array.Empty<long>();

        int npath = DtPathUtils.MergeCorridorStartMoved(path, 1, path.Length, visited, 0);

        Assert.Equal(1, npath);
        Assert.Equal(new long[] { 1L }, path.AsSpan(0, npath).ToArray());
    }

    [Fact]
    public void TestMergeCorridorStartMovedEmptyPath()
    {
        long[] path = Array.Empty<long>();
        long[] visited = { 1L };

        int npath = DtPathUtils.MergeCorridorStartMoved(path, 0, 0, visited, visited.Length);

        Assert.Equal(0, npath);
    }

    [Fact]
    public void TestMergeCorridorStartMovedStripVisitedPointsFromPath()
    {
        long[] path = { 1L, 2L };
        long[] visited = { 1L, 2L };

        int npath = DtPathUtils.MergeCorridorStartMoved(path, 2, path.Length, visited, visited.Length);

        Assert.Equal(1, npath);
        Assert.Equal(new long[] { 2L }, path.AsSpan(0, npath).ToArray());
    }

    [Fact]
    public void TestMergeCorridorStartMovedAddVisitedPointsNotInPath()
    {
        long[] path = new long[4];
        path[0] = 1L;
        path[1] = 2L;
        long[] visited = { 1L, 2L, 3L, 4L };

        int npath = DtPathUtils.MergeCorridorStartMoved(path, 2, path.Length, visited, visited.Length);

        Assert.Equal(3, npath);
        Assert.Equal(new long[] { 4L, 3L, 2L }, path.AsSpan(0, npath).ToArray());
    }

    [Fact]
    public void TestMergeCorridorStartMovedAddVisitedPointsUpToCapacity()
    {
        long[] path = new long[4];
        path[0] = 1L;
        path[1] = 2L;
        long[] visited = { 1L, 2L, 3L, 4L, 5L };

        int npath = DtPathUtils.MergeCorridorStartMoved(path, 2, path.Length, visited, visited.Length);

        Assert.Equal(path.Length, npath);
        Assert.Equal(new long[] { 5L, 4L, 3L, 2L }, path);
    }

    [Fact]
    public void TestMergeCorridorStartMovedNoIntersectionWithVisited()
    {
        long[] path = { 1L, 2L };
        long[] visited = { 3L, 4L };

        int npath = DtPathUtils.MergeCorridorStartMoved(path, 2, path.Length, visited, visited.Length);

        Assert.Equal(2, npath);
        Assert.Equal(new long[] { 1L, 2L }, path.AsSpan(0, npath).ToArray());
    }

    [Fact]
    public void TestMergeCorridorStartMovedSaveUnvisitedPathPoints()
    {
        long[] path = new long[3];
        path[0] = 1L;
        path[1] = 2L;
        long[] visited = { 1L, 3L };

        int npath = DtPathUtils.MergeCorridorStartMoved(path, 2, path.Length, visited, visited.Length);

        Assert.Equal(3, npath);
        Assert.Equal(new long[] { 3L, 1L, 2L }, path);
    }
}
