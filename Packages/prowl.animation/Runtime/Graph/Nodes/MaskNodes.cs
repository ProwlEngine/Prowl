// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Motion;

namespace Prowl.Runtime.AnimationNodes;

[MovedFrom("Prowl.Runtime")]
public sealed class BoneMaskNode : AnimationGraphNode
{
    private readonly TextSetting _bones = BoneList("Bones");
    private readonly NumberSetting _rest = Number("Rest Weight");

    public BoneMaskNode() : base(AnimationNodeIds.BoneMask, "Bone Mask", "Masks", "A mask seeded from bones and their weights, spread down the hierarchy. Bones no seed reaches take the rest weight.")
    {
        Settings(_bones, _rest);
    }

    public override NodePinKind Output => NodePinKind.Mask;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
    {
        (StringID Bone, float Weight)[] seeds = ctx.Bones(r, _bones);
        return seeds.Length == 0
            ? ctx.Graph.AddFixedWeightBoneMask(r.Get(_rest))
            : ctx.Graph.AddNode(new HierarchicalBoneMaskDefinition(seeds) { RestWeight = r.Get(_rest) });
    }
}

[MovedFrom("Prowl.Runtime")]
public sealed class MaskAssetNode : AnimationGraphNode
{
    private readonly AssetSetting _mask = Asset("Mask", NodeValueKind.Mask);

    public MaskAssetNode() : base(AnimationNodeIds.MaskAsset, "Mask Asset", "Masks", "A mask saved as an asset.")
    {
        Settings(_mask);
    }

    public override NodePinKind Output => NodePinKind.Mask;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Mask(r, _mask) is { } bones ? ctx.Graph.AddStaticBoneMask(bones) : ctx.Graph.AddFixedWeightBoneMask(1f);
}

[MovedFrom("Prowl.Runtime")]
public sealed class MaskBlendNode : AnimationGraphNode
{
    private readonly InputPin _a = MaskInput("A", optional: false), _b = MaskInput("B", optional: false), _blend = NumberInput("Blend", optional: false);

    public MaskBlendNode() : base(AnimationNodeIds.MaskBlend, "Blend Masks", "Masks", "Mixes two masks by a number.")
    {
        Pins(_a, _b, _blend);
    }

    public override NodePinKind Output => NodePinKind.Mask;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddBoneMaskBlend(ctx.Input(r, _a), ctx.Input(r, _b), ctx.Input(r, _blend));
}

[MovedFrom("Prowl.Runtime")]
public sealed class MaskSelectorNode : AnimationGraphNode
{
    private readonly InputPin _index = IntegerInput("Index", optional: false), _masks = MaskInput("Masks", variadic: true);

    public MaskSelectorNode() : base(AnimationNodeIds.MaskSelector, "Choose Mask", "Masks", "Picks whichever mask an integer chooses.")
    {
        Pins(_index, _masks);
    }

    public override NodePinKind Output => NodePinKind.Mask;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
    {
        int[] options = ctx.Inputs(r, _masks);
        return options.Length == 0 ? ctx.Graph.AddFixedWeightBoneMask(1f) : ctx.Graph.AddBoneMaskSelector(ctx.Input(r, _index), options);
    }
}
