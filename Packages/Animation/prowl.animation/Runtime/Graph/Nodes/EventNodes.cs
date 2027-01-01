// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Motion;

namespace Prowl.Runtime.AnimationNodes;

[MovedFrom("Prowl.Runtime")]
public sealed class FootEventNode : AnimationGraphNode
{
    private readonly ChoiceSetting<FootPhaseCondition> _phase = Choice("Phase", FootPhaseCondition.LeftFootDown);

    public FootEventNode() : base(AnimationNodeIds.FootEvent, "Foot Phase", "Events", "True while the clip says a foot is in the chosen phase.")
    {
        Settings(_phase);
    }

    public override NodePinKind Output => NodePinKind.Flag;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddFootEventCondition(r.Get(_phase));
}

[MovedFrom("Prowl.Runtime")]
public sealed class IdEventNode : AnimationGraphNode
{
    private readonly TextSetting _names = TextList("Names");
    private readonly FlagSetting _matchAll = Toggle("MatchAll", label: "Match All");

    public IdEventNode() : base(AnimationNodeIds.IdEvent, "Event Fired", "Events", "True on a frame the clip fired one of these named events.")
    {
        Settings(_names, _matchAll);
    }

    public override NodePinKind Output => NodePinKind.Flag;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddIdEventCondition(ctx.Ids(r, _names), r.Get(_matchAll));
}

[MovedFrom("Prowl.Runtime")]
public sealed class TransitionEventNode : AnimationGraphNode
{
    private readonly ChoiceSetting<TransitionRuleCondition> _rule = Choice("Rule", TransitionRuleCondition.AnyAllowed);
    private readonly TextSetting _requireId = Name("RequireId", "Require Id");

    public TransitionEventNode() : base(AnimationNodeIds.TransitionEvent, "Transition Window", "Events", "True while the clip marks a good moment to leave it.")
    {
        Settings(_rule, _requireId);
    }

    public override NodePinKind Output => NodePinKind.Flag;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddTransitionEventCondition(r.Get(_rule), ctx.Id(r, _requireId));
}
