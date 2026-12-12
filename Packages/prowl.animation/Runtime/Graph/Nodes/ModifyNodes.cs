// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Motion;

namespace Prowl.Runtime.AnimationNodes;

[MovedFrom("Prowl.Runtime")]
public sealed class InertialBlendNode : AnimationGraphNode
{
    private readonly InputPin _pose = PoseInput(), _trigger = FlagInput("Trigger");
    private readonly NumberSetting _seconds = Number("Seconds", 0.2f);

    public InertialBlendNode() : base(AnimationNodeIds.InertialBlend, "Inertial Blend", "Modify", "Smooths a sudden pose change out over time.")
    {
        Pins(_pose, _trigger);
        Settings(_seconds);
    }

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddInertialBlend(ctx.Input(r, _pose), r.Get(_seconds), ctx.Input(r, _trigger));
}

[MovedFrom("Prowl.Runtime")]
public sealed class MirrorNode : AnimationGraphNode
{
    private readonly InputPin _pose = PoseInput(), _enabled = FlagInput("Enabled");

    public MirrorNode() : base(AnimationNodeIds.Mirror, "Mirror", "Modify", "Swaps left and right, while Enabled reads true or is left unwired.")
    {
        Pins(_pose, _enabled);
    }

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddMirror(ctx.Input(r, _pose), ctx.Input(r, _enabled));
}

[MovedFrom("Prowl.Runtime")]
public sealed class PassthroughNode : AnimationGraphNode
{
    private readonly InputPin _pose = PoseInput();

    public PassthroughNode() : base(AnimationNodeIds.Passthrough, "Passthrough", "Modify", "Hands its input straight on, for keeping a graph tidy.")
    {
        Pins(_pose);
    }

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddPassthrough(ctx.Input(r, _pose));
}

[MovedFrom("Prowl.Runtime")]
public sealed class PoseSmoothingNode : AnimationGraphNode
{
    private readonly InputPin _pose = PoseInput();
    private readonly NumberSetting _halfLife = Driven("HalfLife", 0.1f, "Half Life");

    public PoseSmoothingNode() : base(AnimationNodeIds.PoseSmoothing, "Pose Smoothing", "Modify", "Damps the pose so it lags and settles.")
    {
        Pins(_pose);
        Settings(_halfLife);
    }

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddPoseSmoothing(ctx.Input(r, _pose), ctx.Get(r, _halfLife));
}

[MovedFrom("Prowl.Runtime")]
public sealed class PoseSnapshotNode : AnimationGraphNode
{
    private readonly InputPin _pose = PoseInput(), _hold = FlagInput("Hold", optional: false);

    public PoseSnapshotNode() : base(AnimationNodeIds.PoseSnapshot, "Pose Snapshot", "Modify", "Freezes the pose while a flag reads true.")
    {
        Pins(_pose, _hold);
    }

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddPoseSnapshot(ctx.Input(r, _pose), ctx.Input(r, _hold));
}

[MovedFrom("Prowl.Runtime")]
public sealed class SpeedScaleNode : AnimationGraphNode
{
    private readonly InputPin _pose = PoseInput();
    private readonly WiredNumber _speed = new("Speed", 1f);

    public SpeedScaleNode() : base(AnimationNodeIds.SpeedScale, "Speed Scale", "Modify", "Plays its input faster or slower.")
    {
        Pins(_pose, _speed.Pin);
        Settings(_speed);
    }

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
    {
        return ctx.Graph.AddSpeedScale(ctx.Input(r, _pose), ctx.Get(r, _speed));
    }
}
