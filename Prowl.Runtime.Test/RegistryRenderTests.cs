// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Graphite.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>Records DrawGizmos invocations.</summary>
public sealed class GizmoProbe : Component
{
    public int Calls;
    public override void DrawGizmos() => Calls++;
}

/// <summary>Moves what is drawn, then throws before moving it back.</summary>
public sealed class ThrowingMatrixGizmoProbe : Component
{
    public override void DrawGizmos()
    {
        Debug.PushMatrix(Float4x4.CreateTranslation(new Float3(5, 0, 0)));
        throw new InvalidOperationException("Gizmo failed");
    }
}

/// <summary>Draws a line from the origin.</summary>
public sealed class LineGizmoProbe : Component
{
    public override void DrawGizmos() => Debug.DrawLine(Float3.Zero, Float3.UnitX, Color.White);
}

/// <summary>
/// Gizmo callbacks are driven by the per scene component registry (the same mechanism as Update), honour the
/// NoGizmos hide flag and run regardless of play mode.
/// </summary>
public class RegistryRenderTests : RuntimeTestBase
{
    [Fact]
    public void DrawGizmos_RunsEvenWhenNotPlaying()
    {
        Application.IsPlaying = false;
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        GizmoProbe probe = go.AddComponent<GizmoProbe>();
        scene.Add(go);

        scene.DrawGizmos();

        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public void DrawGizmos_SkipsNoGizmosHideFlag()
    {
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        GizmoProbe probe = go.AddComponent<GizmoProbe>();
        probe.HideFlags = HideFlags.NoGizmos;
        scene.Add(go);

        scene.DrawGizmos();

        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public void DrawGizmos_SkipsNoGizmosHideFlagOnGameObject()
    {
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        GizmoProbe probe = go.AddComponent<GizmoProbe>();
        go.HideFlags = HideFlags.NoGizmos;
        scene.Add(go);

        scene.DrawGizmos();

        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public void DrawGizmos_ThrowingGizmoDoesNotMoveTheOthers()
    {
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        go.AddComponent<ThrowingMatrixGizmoProbe>();
        go.AddComponent<LineGizmoProbe>();
        scene.Add(go);

        bool previous = Debug.GameDrawsGizmos;
        Debug.GameDrawsGizmos = true;
        try { scene.DrawGizmos(); }
        finally { Debug.GameDrawsGizmos = previous; }

        GizmoBatch batch = scene.Gizmos.Batch;
        Assert.Equal(1, batch.PrimitiveCount);
        Assert.True(batch.TryGetLine(0, out Float3 start, out _));
        Assert.Equal(Float3.Zero, start);
    }
}
