// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Motion;
using Prowl.Vector;

namespace Prowl.Runtime.AnimationNodes;

[MovedFrom("Prowl.Runtime")]
public sealed class CachedValueNode : AnimationGraphNode
{
    private readonly InputPin _value = NumberInput("Value", optional: false), _sample = FlagInput("Sample");
    private readonly ChoiceSetting<CachedValueMode> _mode = Choice("Mode", CachedValueMode.OnEntry);

    public CachedValueNode() : base(AnimationNodeIds.CachedValue, "Hold Value", "Values", "Samples its input once and holds it.")
    {
        Pins(_value, _sample);
        Settings(_mode);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddCachedValue(ctx.Input(r, _value), ctx.Input(r, _sample), r.Get(_mode));
}

[MovedFrom("Prowl.Runtime")]
public sealed class ConstBoolNode : AnimationGraphNode
{
    private readonly FlagSetting _value = Toggle("Value");

    public ConstBoolNode() : base(AnimationNodeIds.ConstBool, "Flag", "Values", "A fixed true or false.")
    {
        Settings(_value);
    }

    public override NodePinKind Output => NodePinKind.Flag;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddConstBool(r.Get(_value));
}

[MovedFrom("Prowl.Runtime")]
public sealed class ConstFloatNode : AnimationGraphNode
{
    private readonly NumberSetting _value = Number("Value");

    public ConstFloatNode() : base(AnimationNodeIds.ConstFloat, "Number", "Values", "A fixed number.")
    {
        Settings(_value);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddConstFloat(r.Get(_value));
}

[MovedFrom("Prowl.Runtime")]
public sealed class ConstIdNode : AnimationGraphNode
{
    private readonly TextSetting _value = Name("Value");

    public ConstIdNode() : base(AnimationNodeIds.ConstId, "Name", "Values", "A fixed name, for matching against events and states.")
    {
        Settings(_value);
    }

    public override NodePinKind Output => NodePinKind.Id;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddConstId(ctx.Id(r, _value));
}

[MovedFrom("Prowl.Runtime")]
public sealed class ConstIntNode : AnimationGraphNode
{
    private readonly IntegerSetting _value = Count("Value");

    public ConstIntNode() : base(AnimationNodeIds.ConstInt, "Whole Number", "Values", "A fixed integer.")
    {
        Settings(_value);
    }

    public override NodePinKind Output => NodePinKind.Integer;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddConstInt(r.Get(_value));
}

[MovedFrom("Prowl.Runtime")]
public sealed class ConstVectorNode : AnimationGraphNode
{
    private readonly VectorSetting _value = new("Value");

    public ConstVectorNode() : base(AnimationNodeIds.ConstVector, "Vector", "Values", "A fixed direction or position.")
    {
        Settings(_value);
    }

    public override NodePinKind Output => NodePinKind.Vector;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddConstVector(r.Get(_value));
}

[MovedFrom("Prowl.Runtime")]
public sealed class CurveNode : AnimationGraphNode
{
    private readonly InputPin _value = NumberInput("Value", optional: false);
    private readonly AssetSetting _curve = Asset("Curve", NodeValueKind.Curve);

    public CurveNode() : base(AnimationNodeIds.Curve, "Curve", "Values", "Shapes a number through an authored curve.")
    {
        Pins(_value);
        Settings(_curve);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Curve(r, _curve) is { } shape ? ctx.Graph.AddCurve(ctx.Input(r, _value), shape) : ctx.Input(r, _value);
}

[MovedFrom("Prowl.Runtime")]
public sealed class FloatAngleNode : AnimationGraphNode
{
    private readonly InputPin _degrees = NumberInput("Degrees", optional: false);
    private readonly ChoiceSetting<AngleOp> _op = Choice("Op", AngleOp.ClampTo180);

    public FloatAngleNode() : base(AnimationNodeIds.FloatAngle, "Angle", "Values", "Wraps or flips an angle in degrees.")
    {
        Pins(_degrees);
        Settings(_op);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddFloatAngleMath(ctx.Input(r, _degrees), r.Get(_op));
}

[MovedFrom("Prowl.Runtime")]
public sealed class FloatCompareNode : AnimationGraphNode
{
    private readonly InputPin _a = NumberInput("A", optional: false), _b = NumberInput("B", optional: false);
    private readonly ChoiceSetting<CompareOp> _op = Choice("Op", CompareOp.Greater);

    public FloatCompareNode() : base(AnimationNodeIds.FloatCompare, "Compare", "Values", "Tests two numbers against each other.")
    {
        Pins(_a, _b);
        Settings(_op);
    }

    public override NodePinKind Output => NodePinKind.Flag;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddFloatCompare(ctx.Input(r, _a), ctx.Input(r, _b), r.Get(_op));
}

[MovedFrom("Prowl.Runtime")]
public sealed class FloatEaseNode : AnimationGraphNode
{
    private readonly InputPin _value = NumberInput("Value", optional: false);
    private readonly NumberSetting _seconds = Number("Seconds", 0.2f), _startValue = Number("StartValue", label: "Start Value");
    private readonly ChoiceSetting<EasingOp> _easing = Choice("Easing", EasingOp.EaseInOut);
    private readonly FlagSetting _useStart = Toggle("UseStartValue", label: "Use Start Value");

    public FloatEaseNode() : base(AnimationNodeIds.FloatEase, "Ease", "Values", "Eases toward its input rather than jumping to it.")
    {
        Pins(_value);
        Settings(_seconds, _easing, _useStart, _startValue);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddFloatEase(ctx.Input(r, _value), r.Get(_seconds), r.Get(_easing), r.Get(_useStart), r.Get(_startValue));
}

[MovedFrom("Prowl.Runtime")]
public sealed class FloatMathNode : AnimationGraphNode
{
    private readonly InputPin _a = NumberInput("A", optional: false), _b = NumberInput("B", optional: false);
    private readonly ChoiceSetting<FloatMathOp> _op = Choice("Op", FloatMathOp.Add);

    public FloatMathNode() : base(AnimationNodeIds.FloatMath, "Maths", "Values", "Combines two numbers, or changes one.")
    {
        Pins(_a, _b);
        Settings(_op);
    }

    public override NodePinKind Output => NodePinKind.Number;

    protected override bool PinShown(GraphNodeRecord r, InputPin pin)
        => pin != _b || !FloatMathDefinition.IsUnary(r.Get(_op));

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => FloatMathDefinition.IsUnary(r.Get(_op))
        ? ctx.Graph.AddNode(new FloatMathDefinition(ctx.Input(r, _a), -1, r.Get(_op)))
        : ctx.Graph.AddFloatMath(ctx.Input(r, _a), ctx.Input(r, _b), r.Get(_op));
}

[MovedFrom("Prowl.Runtime")]
public sealed class FloatRangeNode : AnimationGraphNode
{
    private readonly InputPin _value = NumberInput("Value", optional: false);
    private readonly NumberSetting _min = Number("Min"), _max = Number("Max", 1f);
    private readonly FlagSetting _inclusive = Toggle("Inclusive", true);

    public FloatRangeNode() : base(AnimationNodeIds.FloatRange, "In Range", "Values", "True while a number sits between two bounds.")
    {
        Pins(_value);
        Settings(_min, _max, _inclusive);
    }

    public override NodePinKind Output => NodePinKind.Flag;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddFloatRangeComparison(ctx.Input(r, _value), r.Get(_min), r.Get(_max), r.Get(_inclusive));
}

[MovedFrom("Prowl.Runtime")]
public sealed class FloatRemapNode : AnimationGraphNode
{
    private readonly InputPin _value = NumberInput("Value", optional: false);
    private readonly NumberSetting _inMin = Number("InMin", label: "In Min"), _inMax = Number("InMax", 1f, "In Max");
    private readonly NumberSetting _outMin = Number("OutMin", label: "Out Min"), _outMax = Number("OutMax", 1f, "Out Max");
    private readonly FlagSetting _clamp = Toggle("Clamp");

    public FloatRemapNode() : base(AnimationNodeIds.FloatRemap, "Remap", "Values", "Maps a number from one range onto another. Clamp stops it at the ends, which with the same range on both sides is a plain clamp.")
    {
        Pins(_value);
        Settings(_inMin, _inMax, _outMin, _outMax, _clamp);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddNode(new FloatRemapDefinition(ctx.Input(r, _value), r.Get(_inMin), r.Get(_inMax), r.Get(_outMin), r.Get(_outMax))
        {
            Clamp = r.Get(_clamp),
        });
}

[MovedFrom("Prowl.Runtime")]
public sealed class FloatSpringNode : AnimationGraphNode
{
    private readonly InputPin _value = NumberInput("Value", optional: false);
    private readonly NumberSetting _frequency = Number("Frequency", 4f), _damping = Number("Damping", 1f);

    public FloatSpringNode() : base(AnimationNodeIds.FloatSpring, "Spring", "Values", "Chases its input under a spring, so it never jumps.")
    {
        Pins(_value);
        Settings(_frequency, _damping);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddFloatSpring(ctx.Input(r, _value), r.Get(_frequency), r.Get(_damping));
}

[MovedFrom("Prowl.Runtime")]
public sealed class IdComparisonNode : AnimationGraphNode
{
    private readonly InputPin _name = NameInput("Name");
    private readonly ChoiceSetting<IdComparison> _comparison = Choice("Comparison", IdComparison.Matches);
    private readonly TextSetting _names = TextList("Names");

    public IdComparisonNode() : base(AnimationNodeIds.IdComparison, "Name Matches", "Values", "Tests a name against a comma separated list.")
    {
        Pins(_name);
        Settings(_comparison, _names);
    }

    public override NodePinKind Output => NodePinKind.Flag;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddIdComparison(ctx.Input(r, _name), r.Get(_comparison), ctx.Ids(r, _names));
}

[MovedFrom("Prowl.Runtime")]
public sealed class IdToFloatNode : AnimationGraphNode
{
    private readonly InputPin _name = NameInput("Name");
    private readonly TextSetting _values = TextList("Values");
    private readonly TextSetting _names;
    private readonly NumberSetting _fallback = Number("Default");

    public IdToFloatNode() : base(AnimationNodeIds.IdToFloat, "Name To Number", "Values", "Maps each name in a list to the number beside it.")
    {
        _names = new TextSetting("Names") { List = true, PairedWith = _values };
        Pins(_name);
        Settings(_names, _values, _fallback);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
    {
        StringID[] ids = ctx.Ids(r, _names);
        float[] numbers = ctx.Numbers(r, _values);
        int count = Math.Min(ids.Length, numbers.Length);
        return count == 0
            ? ctx.Graph.AddConstFloat(r.Get(_fallback))
            : ctx.Graph.AddIdToFloat(ctx.Input(r, _name), ids[..count], numbers[..count], r.Get(_fallback));
    }
}

[MovedFrom("Prowl.Runtime")]
public sealed class LogicNode : AnimationGraphNode
{
    private readonly InputPin _a = FlagInput("A", optional: false), _b = FlagInput("B", optional: false);
    private readonly ChoiceSetting<BoolOp> _op = Choice("Op", BoolOp.And);

    public LogicNode() : base(AnimationNodeIds.Logic, "Logic", "Values", "And, Or, or Not of flags.")
    {
        Pins(_a, _b);
        Settings(_op);
    }

    public override NodePinKind Output => NodePinKind.Flag;

    protected override bool PinShown(GraphNodeRecord r, InputPin pin)
        => pin != _b || r.Get(_op) != BoolOp.Not;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => r.Get(_op) switch
        {
            BoolOp.Not => ctx.Graph.AddNot(ctx.Input(r, _a)),
            BoolOp.Or => ctx.Graph.AddOr(ctx.Input(r, _a), ctx.Input(r, _b)),
            _ => ctx.Graph.AddAnd(ctx.Input(r, _a), ctx.Input(r, _b)),
        };
}

[MovedFrom("Prowl.Runtime")]
public sealed class NoiseNode : AnimationGraphNode
{
    private readonly NumberSetting _frequency = Number("Frequency", 1f), _amplitude = Number("Amplitude", 1f);
    private readonly IntegerSetting _seed = Count("Seed", 1), _octaves = Count("Octaves", 1);

    public NoiseNode() : base(AnimationNodeIds.Noise, "Noise", "Values", "A wandering number, for idle variation.")
    {
        Settings(_frequency, _amplitude, _seed, _octaves);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddNoise(r.Get(_frequency), r.Get(_amplitude), (uint)r.Get(_seed), r.Get(_octaves));
}

[MovedFrom("Prowl.Runtime")]
public sealed class ParameterNode : AnimationGraphNode
{
    /// <summary>The parameter read, which a Virtual Parameter names the same way.</summary>
    public static readonly TextSetting NameSetting = new("Name");

    public ParameterNode() : base(AnimationNodeIds.Parameter, "Parameter", "Values", "Reads a value the game sets on the animator.")
    {
        Settings(NameSetting);
    }

    public override NodePinKind Output => NodePinKind.Number;

    // Made by dragging a parameter out of the graph editor's side panel.
    public override bool Hidden => true;

    public override NodePinKind OutputOf(AnimationGraph? asset, GraphNodeRecord r)
    {
        if (asset.IsNotValid()) return Output;
        string name = r.Get(NameSetting);
        foreach (GraphParameterRecord parameter in asset.Parameters)
            if (parameter.Name == name) return PinKindOf(parameter.Kind);
        return Output;
    }

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
    {
        string name = r.Get(NameSetting);
        if (ctx.Parameters.TryGetValue(name, out int index)) return index;
        if (ctx.VirtualParameter(name) is { } named) return ctx.Node(named.Id);
        Debug.LogWarning($"[AnimationGraph] A node reads the parameter '{name}', which the graph does not declare.");
        return -1;
    }
}

[MovedFrom("Prowl.Runtime")]
public sealed class PickNumberNode : AnimationGraphNode
{
    private readonly InputPin _condition = FlagInput("Condition", optional: false, variadic: true), _value = NumberInput("Value", variadic: true);
    private readonly NumberSetting _fallback = Driven("Default"), _easeTime = Number("EaseTime", 0.2f, "Ease Time");
    private readonly ChoiceSetting<EasingOp> _easing = Choice("Easing", EasingOp.None);

    public PickNumberNode() : base(AnimationNodeIds.PickNumber, "Choose Number", "Values", "The value beside the first condition that reads true, or the default when none does.")
    {
        Pins(_condition, _value);
        Settings(_fallback, _easeTime, _easing);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
    {
        FloatInput otherwise = ctx.Get(r, _fallback);
        List<PinGroup> options = ctx.Groups(r);
        if (options.Count == 0) return otherwise.IsDriven ? otherwise.NodeIndex : ctx.Graph.AddConstFloat(otherwise.Constant);

        int[] conditions = new int[options.Count];
        var values = new FloatInput[options.Count];
        for (int i = 0; i < options.Count; i++)
        {
            conditions[i] = ctx.Input(options[i], _condition);
            // An unwired value reads the number kept on its condition.
            int wired = ctx.Input(options[i], _value);
            float kept = options[i].Entry.Value;
            values[i] = wired >= 0 ? FloatInput.From(wired, kept) : FloatInput.Of(kept);
        }
        return ctx.Graph.AddNode(new FloatSelectorDefinition(conditions, values, otherwise, r.Get(_easeTime), r.Get(_easing)));
    }
}

[MovedFrom("Prowl.Runtime")]
public sealed class TargetInfoNode : AnimationGraphNode
{
    private readonly InputPin _target = TargetInput();
    private readonly ChoiceSetting<TargetField> _info = Choice("Info", TargetField.Distance);

    public TargetInfoNode() : base(AnimationNodeIds.TargetInfo, "Target Info", "Values", "Reads something out of a target: whether it is set, its point, a distance or an angle.")
    {
        Pins(_target);
        Settings(_info);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override NodePinKind OutputOf(AnimationGraph? asset, GraphNodeRecord r)
        => r.Get(_info) switch
        {
            TargetField.IsSet => NodePinKind.Flag,
            TargetField.Point => NodePinKind.Vector,
            _ => NodePinKind.Number,
        };

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => r.Get(_info) switch
        {
            TargetField.IsSet => ctx.Graph.AddIsTargetSet(ctx.Input(r, _target)),
            TargetField.Point => ctx.Graph.AddTargetPoint(ctx.Input(r, _target)),
            TargetField field => ctx.Graph.AddTargetInfo(ctx.Input(r, _target), ToTargetInfo(field)),
        };

    private static TargetInfo ToTargetInfo(TargetField field) => field switch
    {
        TargetField.AngleHorizontal => TargetInfo.AngleHorizontal,
        TargetField.AngleVertical => TargetInfo.AngleVertical,
        TargetField.DistanceHorizontalOnly => TargetInfo.DistanceHorizontalOnly,
        TargetField.DistanceVerticalOnly => TargetInfo.DistanceVerticalOnly,
        TargetField.DeltaOrientationX => TargetInfo.DeltaOrientationX,
        TargetField.DeltaOrientationY => TargetInfo.DeltaOrientationY,
        TargetField.DeltaOrientationZ => TargetInfo.DeltaOrientationZ,
        _ => TargetInfo.Distance,
    };
}

/// <summary>What a Target Info node reads out of a target.</summary>
public enum TargetField
{
    IsSet,
    Point,
    AngleHorizontal,
    AngleVertical,
    Distance,
    DistanceHorizontalOnly,
    DistanceVerticalOnly,
    DeltaOrientationX,
    DeltaOrientationY,
    DeltaOrientationZ,
}

[MovedFrom("Prowl.Runtime")]
public sealed class TargetOffsetNode : AnimationGraphNode
{
    private readonly InputPin _target = TargetInput();
    private readonly VectorSetting _rotation = new("Rotation"), _translation = new("Translation");

    public TargetOffsetNode() : base(AnimationNodeIds.TargetOffset, "Offset Target", "Values", "Shifts and turns a target by a fixed amount.")
    {
        Pins(_target);
        Settings(_rotation, _translation);
    }

    public override NodePinKind Output => NodePinKind.Target;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddTargetOffset(ctx.Input(r, _target), Quaternion.FromEuler(r.Get(_rotation)), r.Get(_translation));
}

[MovedFrom("Prowl.Runtime")]
public sealed class TimerNode : AnimationGraphNode
{
    private readonly InputPin _reset = FlagInput("Reset");
    private readonly NumberSetting _loop = Number("Loop");
    private readonly FlagSetting _normalized = Toggle("Normalized");

    public TimerNode() : base(AnimationNodeIds.Timer, "Timer", "Values", "Counts seconds, optionally looping.")
    {
        Pins(_reset);
        Settings(_loop, _normalized);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddTimer(r.Get(_loop), r.Get(_normalized), ctx.Input(r, _reset));
}

[MovedFrom("Prowl.Runtime")]
public sealed class VectorCreateNode : AnimationGraphNode
{
    private readonly InputPin _x = NumberInput("X", optional: false), _y = NumberInput("Y", optional: false), _z = NumberInput("Z", optional: false);

    public VectorCreateNode() : base(AnimationNodeIds.VectorCreate, "Make Vector", "Values", "Builds a vector from three numbers.")
    {
        Pins(_x, _y, _z);
    }

    public override NodePinKind Output => NodePinKind.Vector;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddVectorCreate(ctx.Input(r, _x), ctx.Input(r, _y), ctx.Input(r, _z));
}

[MovedFrom("Prowl.Runtime")]
public sealed class VectorInfoNode : AnimationGraphNode
{
    private readonly InputPin _vector = VectorInput("Vector");
    private readonly ChoiceSetting<VectorComponent> _component = Choice("Component", VectorComponent.X);

    public VectorInfoNode() : base(AnimationNodeIds.VectorInfo, "Vector Component", "Values", "Reads one component of a vector, or its length.")
    {
        Pins(_vector);
        Settings(_component);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddVectorInfo(ctx.Input(r, _vector), r.Get(_component));
}

[MovedFrom("Prowl.Runtime")]
public sealed class VectorNegateNode : AnimationGraphNode
{
    private readonly InputPin _vector = VectorInput("Vector");

    public VectorNegateNode() : base(AnimationNodeIds.VectorNegate, "Negate Vector", "Values", "Points a vector the other way.")
    {
        Pins(_vector);
    }

    public override NodePinKind Output => NodePinKind.Vector;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
        => ctx.Graph.AddVectorNegate(ctx.Input(r, _vector));
}

[MovedFrom("Prowl.Runtime")]
public sealed class VirtualParameterNode : AnimationGraphNode
{
    private readonly InputPin _value = NumberInput("Value", optional: false);

    public VirtualParameterNode() : base(AnimationNodeIds.VirtualParameter, "Virtual Parameter", "Values", "Names a value, which Parameter nodes can then read by that name like any parameter.")
    {
        Pins(_value);
        Settings(ParameterNode.NameSetting);
    }

    public override NodePinKind Output => NodePinKind.Number;

    public override int Build(GraphCompileContext ctx, GraphNodeRecord r)
    {
        string name = r.Get(ParameterNode.NameSetting);
        int value = ctx.Input(r, _value);
        return name.Length > 0 && ctx.ClaimName(r, name) ? ctx.Graph.AddVirtualParameter(name, value) : value;
    }
}
