using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Motion.Tests;

/// <summary>Values of a game's own types, carried as objects through parameters and custom nodes.</summary>
public class ObjectValues_Tests
{
    private static readonly Skeleton s_skeleton = TestSkeletons.MakeChain();

    /// <summary>A value of a game's own type: a compass heading.</summary>
    private sealed record Heading(float Degrees);

    /// <summary>A value of another game type, to wire in by mistake.</summary>
    private sealed record Speed(float MetresPerSecond);

    // Reads a heading and outputs its degrees.
    private sealed class DegreesDefinition(int input) : ValueNodeDefinition
    {
        public override AnimationValueType ValueType => AnimationValueType.Float;

        public override GraphNodeInstance CreateInstance() => new Instance(input);

        private sealed class Instance(int input) : ValueNodeInstance
        {
            private ValueNodeInstance _input = null!;

            public override void Bind(GraphBindContext context) => _input = context.ValueNode(input, typeof(Heading));

            protected override ParameterValue Compute(GraphContext context)
                => ParameterValue.FromFloat(_input.GetValue(context).As<Heading>()?.Degrees ?? -1f);
        }
    }

    // Reads a Float3, from a Vector or an object, and outputs its X.
    private sealed class FacingXDefinition(int input) : ValueNodeDefinition
    {
        public override AnimationValueType ValueType => AnimationValueType.Float;

        public override GraphNodeInstance CreateInstance() => new Instance(input);

        private sealed class Instance(int input) : ValueNodeInstance
        {
            private ValueNodeInstance _input = null!;

            public override void Bind(GraphBindContext context) => _input = context.ValueNode(input, typeof(Float3));

            protected override ParameterValue Compute(GraphContext context) => ParameterValue.FromFloat(_input.GetValue(context).As<Float3>().X);
        }
    }

    private static (AnimationGraphInstance Instance, int Output) Build(Func<AnimationGraph, int> input)
    {
        var graph = new AnimationGraph();
        int output = graph.AddNode(new DegreesDefinition(input(graph)));
        graph.SetRoot(graph.AddReferencePose());
        return (graph.CreateInstance(s_skeleton), output);
    }

    private static void AssertBindFails(Func<AnimationGraph, int> input)
    {
        var graph = new AnimationGraph();
        graph.AddNode(new DegreesDefinition(input(graph)));
        graph.SetRoot(graph.AddReferencePose());

        Assert.Throws<GraphValidationException>(() => graph.CreateInstance(s_skeleton));
    }

    [Fact]
    public void AnObjectParameter_StartsAtItsDefault()
    {
        (AnimationGraphInstance instance, int degrees) = Build(g => g.AddObjectParameter("Heading", typeof(Heading), new Heading(90f)));

        int index = instance.GetParameterIndex("Heading");
        Assert.Equal(90f, instance.EvaluateValueNode(degrees).AsFloat());
        Assert.Equal(AnimationValueType.Object, instance.GetParameterType(index));
        Assert.Equal(typeof(Heading), instance.GetParameterObjectType(index));
    }

    [Fact]
    public void AnObjectParameter_FlowsIntoACustomNode()
    {
        (AnimationGraphInstance instance, int degrees) = Build(g => g.AddObjectParameter("Heading", typeof(Heading)));

        instance.SetObject(instance.GetParameterIndex("Heading"), new Heading(45f));

        Assert.Equal(45f, instance.EvaluateValueNode(degrees).AsFloat());
        Assert.Equal(45f, Assert.IsType<Heading>(instance.GetObject("Heading")).Degrees);
    }

    [Fact]
    public void AnObjectConstant_FlowsIntoACustomNode()
    {
        (AnimationGraphInstance instance, int degrees) = Build(g => g.AddConstObject(new Heading(12f)));

        Assert.Equal(12f, instance.EvaluateValueNode(degrees).AsFloat());
    }

    [Fact]
    public void AnObjectConstant_IsTheTypeItIsDeclaredAs_EvenWhenNull()
    {
        AssertBindFails(g => g.AddConstObject<Speed?>(null));
        AssertBindFails(g => g.AddConstObject<object>(new Heading(1f)));

        (AnimationGraphInstance instance, int degrees) = Build(g => g.AddConstObject<Heading?>(null));
        Assert.Equal(-1f, instance.EvaluateValueNode(degrees).AsFloat());
    }

    [Fact]
    public void AnObjectConstant_RejectsAValueThatIsNotItsType()
    {
        var graph = new AnimationGraph();

        Assert.Throws<ArgumentException>(() => graph.AddConstObject(new Speed(1f), typeof(Heading)));
        Assert.Throws<ArgumentException>(() => graph.AddConstObject(null, typeof(Float3)));
    }

    [Fact]
    public void AnObjectParameter_RejectsAValueOfAnotherType()
    {
        (AnimationGraphInstance instance, _) = Build(g => g.AddObjectParameter("Heading", typeof(Heading)));

        Assert.Throws<ArgumentException>(() => instance.SetObject(instance.GetParameterIndex("Heading"), new Speed(3f)));
        Assert.Throws<ArgumentException>(() => instance.SetFloat("Heading", 3f));
    }

    [Fact]
    public void AnObjectParameter_RejectsADefaultOfAnotherType()
    {
        var graph = new AnimationGraph();

        Assert.Throws<ArgumentException>(() => graph.AddObjectParameter("Heading", typeof(Heading), new Speed(1f)));
    }

    [Fact]
    public void AnObjectParameter_TakesABuiltInValueOfItsClrType()
    {
        var graph = new AnimationGraph();
        graph.AddObjectParameter("Facing", typeof(Float3));
        graph.SetRoot(graph.AddReferencePose());
        AnimationGraphInstance instance = graph.CreateInstance(s_skeleton);

        instance.SetVector("Facing", new Float3(7f, 0f, 0f));

        Assert.Equal(new Float3(7f, 0f, 0f), instance.GetObject("Facing"));
        Assert.Equal(AnimationValueType.Object, instance.GetParameterValue("Facing").Type);
    }

    [Fact]
    public void AnObjectInput_RejectsABuiltInValueWhenBound()
    {
        AssertBindFails(g => g.AddConstFloat(1f));
    }

    [Fact]
    public void AnObjectInput_RejectsAnotherClrTypeWhenBound()
    {
        AssertBindFails(g => g.AddConstObject(new Speed(1f)));
        AssertBindFails(g => g.AddObjectParameter("Speed", typeof(Speed)));
    }

    [Fact]
    public void AnObjectInputOfAnUnknownType_IsRejectedByATypedInput()
    {
        AssertBindFails(g => g.AddControlParameter("Any", AnimationValueType.Object, ParameterValue.FromObject(new Heading(1f))));
    }

    [Fact]
    public void ATypedInput_TakesABuiltInValueOfItsClrType()
    {
        foreach (Func<AnimationGraph, int> input in new Func<AnimationGraph, int>[]
        {
            g => g.AddConstVector(new Float3(3f, 0f, 0f)),
            g => g.AddConstObject(new Float3(3f, 0f, 0f)),
        })
        {
            var graph = new AnimationGraph();
            int x = graph.AddNode(new FacingXDefinition(input(graph)));
            graph.SetRoot(graph.AddReferencePose());

            Assert.Equal(3f, graph.CreateInstance(s_skeleton).EvaluateValueNode(x).AsFloat());
        }
    }

    [Fact]
    public void ATypedInput_RejectsABuiltInValueOfAnotherClrType()
    {
        var graph = new AnimationGraph();
        graph.AddNode(new FacingXDefinition(graph.AddConstFloat(3f)));
        graph.SetRoot(graph.AddReferencePose());

        Assert.Throws<GraphValidationException>(() => graph.CreateInstance(s_skeleton));
    }

    [Fact]
    public void ACachedObject_KeepsItsType()
    {
        (AnimationGraphInstance instance, int degrees) = Build(g => g.AddCachedValue(g.AddObjectParameter("Heading", typeof(Heading), new Heading(30f))));

        Assert.Equal(30f, instance.EvaluateValueNode(degrees).AsFloat());
        AssertBindFails(g => g.AddCachedValue(g.AddObjectParameter("Speed", typeof(Speed))));
    }

    private static AnimationGraph ChildTaking(string name, Type objectType)
    {
        var child = new AnimationGraph();
        child.AddObjectParameter(name, objectType);
        child.SetRoot(child.AddReferencePose());
        return child;
    }

    private static AnimationGraph ParentLinking(AnimationGraph child, string name, Func<AnimationGraph, int> value)
    {
        var parent = new AnimationGraph();
        int sub = parent.AddReferencedGraph(child);
        parent.LinkGraphParameter(sub, value(parent), name);
        parent.SetRoot(sub);
        return parent;
    }

    [Fact]
    public void ASubGraphLink_IsCheckedWhenBound()
    {
        AnimationGraph child = ChildTaking("Heading", typeof(Heading));

        ParentLinking(child, "Heading", g => g.AddObjectParameter("Heading", typeof(Heading))).CreateInstance(s_skeleton);
        Assert.Throws<GraphValidationException>(() => ParentLinking(child, "Heading", g => g.AddObjectParameter("Speed", typeof(Speed))).CreateInstance(s_skeleton));
        Assert.Throws<GraphValidationException>(() => ParentLinking(child, "Heading",
            g => g.AddControlParameter("Any", AnimationValueType.Object, ParameterValue.FromObject(new Heading(1f)))).CreateInstance(s_skeleton));
    }

    [Fact]
    public void ASubGraphLink_TakesABuiltInValueOfTheChildsClrType()
    {
        AnimationGraph child = ChildTaking("Facing", typeof(Float3));
        AnimationGraph parent = ParentLinking(child, "Facing", g => g.AddConstVector(new Float3(5f, 0f, 0f)));

        AnimationGraphInstance instance = parent.CreateInstance(s_skeleton);
        instance.Update(0f, Transform3D.Identity);
    }

    [Fact]
    public void ABuiltInNumberInput_RejectsAnObjectWhenBound()
    {
        var graph = new AnimationGraph();
        int heading = graph.AddObjectParameter("Heading", typeof(Heading));
        graph.AddNode(new FloatMathDefinition(heading, heading, FloatMathOp.Add));
        graph.SetRoot(graph.AddReferencePose());

        Assert.Throws<GraphValidationException>(() => graph.CreateInstance(s_skeleton));
    }

    [Fact]
    public void ValuesAreTaggedByTheirClrType()
    {
        Assert.Equal(AnimationValueType.Float, ParameterValue.Of(1.5f).Type);
        Assert.Equal(AnimationValueType.Vector, ParameterValue.Of(new Float3(1f, 2f, 3f)).Type);
        Assert.Equal(AnimationValueType.Object, ParameterValue.Of(new Heading(1f)).Type);
    }

    [Fact]
    public void BuiltInValues_RoundTripThroughObjects()
    {
        Assert.Equal(new Float3(1f, 2f, 3f), ParameterValue.From(AnimationValueType.Vector, new Float3(1f, 2f, 3f)).Vector);
        Assert.Equal(4, ParameterValue.FromInt(4).ToObject());
        Assert.Equal(2f, ParameterValue.FromInt(2).As<float>());
        Assert.Throws<ArgumentException>(() => ParameterValue.From(AnimationValueType.Int, 1f));
    }
}
