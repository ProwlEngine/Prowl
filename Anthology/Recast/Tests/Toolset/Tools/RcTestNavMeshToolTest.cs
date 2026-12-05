using System.Collections.Generic;
using System.IO;

using Prowl.Recast.Core;
using Prowl.Recast.Core.Numerics;
using Prowl.Recast.Detour;
using Prowl.Recast.Detour.Io;
using Prowl.Recast.Toolset.Tools;

namespace Prowl.Recast.Toolset.Tests.Tools;

public class RcTestNavMeshToolTest
{
    private readonly DtNavMeshQuery _query;
    private readonly long _startRef;
    private readonly RcVec3f _center = new RcVec3f(39.587433f, -0.13924503f, -29.736252f);
    private readonly DtQueryDefaultFilter _filter = new DtQueryDefaultFilter();

    public RcTestNavMeshToolTest()
    {
        using var stream = new MemoryStream(RcIO.ReadFileIfFound("all_tiles_navmesh.bin"));
        using var reader = new BinaryReader(stream);
        var mesh = new DtMeshSetReader().Read(reader, 6);
        _query = new DtNavMeshQuery(mesh);
        var status = _query.FindNearestPoly(_center, new RcVec3f(2, 4, 2), _filter,
            out _startRef, out var nearest, out var overPoly);
        Assert.True(status.Succeeded());
        Assert.NotEqual(0, _startRef);
        Assert.False(overPoly);
        Assert.Equal(0.14755693f, RcVec.Dist2D(_center, nearest), 1e-6f);
    }

    [Theory]
    [InlineData(0.120082453f)]
    [InlineData(0f)]
    public void ReturnsFailureWhenCircleDoesNotOverlapNavMesh(float radius)
    {
        var points = new List<RcVec3f>();
        var end = new RcVec3f(_center.X + radius, _center.Y, _center.Z);

        var status = RcTestNavMeshTool.FindRandomPointAroundCircle(_query, _startRef, _startRef,
            _center, end, _filter, true, 300, ref points);

        Assert.Equal(DtStatus.DT_FAILURE.Value, status.Value);
        Assert.Empty(points);
    }

    [Fact]
    public void ReturnsInvalidParameterInsteadOfRetryingInvalidReference()
    {
        var points = new List<RcVec3f>();
        var end = new RcVec3f(_center.X + 1, _center.Y, _center.Z);

        var status = RcTestNavMeshTool.FindRandomPointAroundCircle(_query, -1, _startRef,
            _center, end, _filter, true, 300, ref points);

        Assert.Equal((DtStatus.DT_FAILURE | DtStatus.DT_INVALID_PARAM).Value, status.Value);
        Assert.Empty(points);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacesPreviousPointsWithRequestedCount(bool constrainByCircle)
    {
        var points = new List<RcVec3f> { RcVec3f.Zero, RcVec3f.Zero };
        var end = new RcVec3f(_center.X + 0.3f, _center.Y, _center.Z);

        var status = RcTestNavMeshTool.FindRandomPointAroundCircle(_query, _startRef, _startRef,
            _center, end, _filter, constrainByCircle, 30, ref points);

        Assert.True(status.Succeeded());
        Assert.Equal(30, points.Count);
        foreach (var point in points)
        {
            Assert.True(point.IsFinite());
            _query.ClosestPointOnPoly(_startRef, point, out var closest, out var overPoly);
            Assert.True(overPoly);
            Assert.True(RcVec.Dist2D(point, closest) < 1e-5f);
            if (constrainByCircle)
            {
                Assert.True(RcVec.Dist2D(_center, point) <= 0.30001f);
            }
        }
    }
}
