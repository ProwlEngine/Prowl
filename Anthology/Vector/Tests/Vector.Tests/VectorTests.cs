// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

using Xunit;

namespace Prowl.Vector.Tests;

/// <summary>
/// The nine vector types repeat the same members per component, so most of these run over all of them by reflection.
/// </summary>
public class VectorTests
{
    private static readonly Type[] s_types =
        [typeof(Float2), typeof(Float3), typeof(Float4), typeof(Double2), typeof(Double3), typeof(Double4), typeof(Int2), typeof(Int3), typeof(Int4)];

    public static TheoryData<Type> Types => [.. s_types];

    private static bool IsVector(Type type) => s_types.Contains(type);

    private static int Size(Type vector) => vector.Name[^1] - '0';

    private static Type Scalar(Type vector) => vector.GetProperty("Item")!.PropertyType;

    private static object[] Parts(object value) => IsVector(value.GetType())
        ? [.. Enumerable.Range(0, Size(value.GetType())).Select(i => value.GetType().GetProperty("Item")!.GetValue(value, [i])!)]
        : [value];

    /// <summary>A vector counting up from a number.</summary>
    private static object Counting(Type vector, int from) => Activator.CreateInstance(vector,
        [.. Enumerable.Range(from, Size(vector)).Select(i => Convert.ChangeType(i, Scalar(vector), CultureInfo.InvariantCulture))])!;

    private static object Argument(Type type, int from) => IsVector(type) ? Counting(type, from) : Convert.ChangeType(from, type, CultureInfo.InvariantCulture);

    [Theory]
    [MemberData(nameof(Types))]
    public void SwizzlesReadAndWriteTheComponentsTheyName(Type type)
    {
        PropertyInfo[] swizzles = [.. type.GetProperties().Where(p => Regex.IsMatch(p.Name, "^[XYZW]{2,4}$"))];

        Assert.NotEmpty(swizzles);
        foreach (PropertyInfo swizzle in swizzles)
        {
            object vector = Counting(type, 1);
            int[] indices = [.. swizzle.Name.Select(c => "XYZW".IndexOf(c))];
            Assert.True(indices.Select(i => Parts(vector)[i]).SequenceEqual(Parts(swizzle.GetValue(vector)!)), swizzle.Name);

            if (!swizzle.CanWrite) continue;
            object[] expected = Parts(vector);
            object written = Counting(swizzle.PropertyType, 11);
            for (int i = 0; i < indices.Length; i++) expected[indices[i]] = Parts(written)[i];
            swizzle.SetValue(vector, written);
            Assert.True(expected.SequenceEqual(Parts(vector)), swizzle.Name);
        }
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void OperatorsWorkOnEachComponent(Type type)
    {
        var operators = new Dictionary<string, Func<dynamic, dynamic, dynamic>>
        {
            ["op_Addition"] = (a, b) => a + b,
            ["op_Subtraction"] = (a, b) => a - b,
            ["op_Multiply"] = (a, b) => a * b,
            ["op_Division"] = (a, b) => a / b,
            ["op_Modulus"] = (a, b) => a % b,
            ["op_BitwiseAnd"] = (a, b) => a & b,
            ["op_BitwiseOr"] = (a, b) => a | b,
            ["op_ExclusiveOr"] = (a, b) => a ^ b,
            ["op_LeftShift"] = (a, b) => a << b,
            ["op_RightShift"] = (a, b) => a >> b,
            ["op_UnaryNegation"] = (a, _) => -a,
            ["op_OnesComplement"] = (a, _) => ~a,
        };

        foreach (MethodInfo method in type.GetMethods().Where(m => m.IsSpecialName && operators.ContainsKey(m.Name) && IsVector(m.ReturnType)))
        {
            ParameterInfo[] parameters = method.GetParameters();
            object[] arguments = [.. parameters.Select((p, i) => Argument(p.ParameterType, i == 0 ? 21 : 3))];
            object[] left = Parts(arguments[0]), right = Parts(arguments[^1]);
            object[] actual = Parts(method.Invoke(null, arguments)!);
            for (int i = 0; i < Size(type); i++)
            {
                object expected = operators[method.Name](left[i % left.Length], right[i % right.Length]);
                Assert.True(Math.Abs(Convert.ToDouble(expected, CultureInfo.InvariantCulture) - Convert.ToDouble(actual[i], CultureInfo.InvariantCulture)) < 1e-5, $"{method}: {expected} but got {actual[i]}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void ConstructorsAndConversionsKeepTheOrderOfTheComponents(Type type)
    {
        int size = Size(type);
        foreach (ConstructorInfo constructor in type.GetConstructors())
        {
            Type[] parameters = [.. constructor.GetParameters().Select(p => p.ParameterType)];
            if (!parameters.All(p => IsVector(p) || p == Scalar(type))) continue;

            int next = 1;
            object[] arguments = [.. parameters.Select(p => { object a = Argument(p, next); next += Parts(a).Length; return a; })];
            object[] given = [.. arguments.SelectMany(Parts)];
            Assert.Equal(Enumerable.Range(0, size).Select(i => Convert.ToDouble(given[i % given.Length], CultureInfo.InvariantCulture)), Parts(constructor.Invoke(arguments)).Select(Convert.ToDouble));
        }

        foreach (MethodInfo method in type.GetMethods().Where(m => m.Name is "op_Implicit" or "op_Explicit"))
        {
            Type from = method.GetParameters()[0].ParameterType;
            if (!IsVector(from) || !IsVector(method.ReturnType)) continue;
            double[] given = [.. Parts(Counting(from, 1)).Select(Convert.ToDouble)];
            Assert.Equal(Enumerable.Range(0, Size(method.ReturnType)).Select(i => i < given.Length ? given[i] : 0), Parts(method.Invoke(null, [Counting(from, 1)])!).Select(Convert.ToDouble));
        }
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void IndexersConstantsAndEquality(Type type)
    {
        int size = Size(type);
        PropertyInfo item = type.GetProperty("Item")!;
        object vector = Counting(type, 1);
        for (int i = 0; i < size; i++)
        {
            object changed = Counting(type, 1);
            item.SetValue(changed, Convert.ChangeType(9, Scalar(type), CultureInfo.InvariantCulture), [i]);
            Assert.Equal(Enumerable.Range(0, size).Select(j => j == i ? 9.0 : j + 1), Parts(changed).Select(Convert.ToDouble));
            Assert.NotEqual(vector, changed);
            Assert.False((bool)type.GetMethod("op_Equality", [type, type])!.Invoke(null, [vector, changed])!);
            Assert.True((bool)type.GetMethod("op_Inequality", [type, type])!.Invoke(null, [vector, changed])!);
            Assert.Equal(Enumerable.Range(0, size).Select(j => j == i ? 1.0 : 0), Parts(Constant("Unit" + "XYZW"[i])).Select(Convert.ToDouble));
        }

        Assert.IsAssignableFrom<Exception>(Record.Exception(() => item.GetValue(vector, [size])));
        Assert.Equal(vector, Counting(type, 1));
        Assert.Equal(vector.GetHashCode(), Counting(type, 1).GetHashCode());
        Assert.All(Parts(Constant("Zero")), p => Assert.Equal(0, Convert.ToDouble(p, CultureInfo.InvariantCulture)));
        Assert.All(Parts(Constant("One")), p => Assert.Equal(1, Convert.ToDouble(p, CultureInfo.InvariantCulture)));
        Assert.Equal(Parts(vector), ((Array)type.GetMethod("ToArray")!.Invoke(vector, null)!).Cast<object>());

        object Constant(string name) => type.GetProperty(name)?.GetValue(null) ?? type.GetField(name)!.GetValue(null)!;
    }

    [Fact]
    public void BuildsFromCollections()
    {
        Assert.Equal(new Float3(1, 2, 3), new Float3([1f, 2f, 3f]));
        Assert.Equal(new Float3(1, 2, 3), new Float3(new List<float> { 1, 2, 3 }));
        Assert.Equal(new Double4(1, 2, 3, 4), new Double4(new ReadOnlySpan<double>([1, 2, 3, 4])));
        Assert.Equal(new Int2(1, 2), new Int2((Span<int>)[1, 2]));
        Assert.ThrowsAny<ArgumentException>(() => new Float3(new float[2]));
    }

    [Fact]
    public void ConvertsToAndFromSystemNumerics()
    {
        System.Numerics.Vector2 v2 = new Float2(1, 2);
        System.Numerics.Vector3 v3 = new Float3(1, 2, 3);
        System.Numerics.Vector4 v4 = new Float4(1, 2, 3, 4);

        Assert.Equal(new(1, 2), v2);
        Assert.Equal(new(1, 2, 3), v3);
        Assert.Equal(new(1, 2, 3, 4), v4);
        Assert.Equal(new Float2(1, 2), (Float2)v2);
        Assert.Equal(new Float3(1, 2, 3), (Float3)v3);
        Assert.Equal(new Float4(1, 2, 3, 4), (Float4)v4);
    }

    [Fact]
    public void LengthsDistancesAndDots()
    {
        Assert.Equal(5f, Float2.Length(new Float2(3, 4)));
        Assert.Equal(3f, Float3.Length(new Float3(1, 2, 2)));
        Assert.Equal(4f, Float4.Length(new Float4(2, 2, 2, 2)));
        Assert.Equal(25f, Float2.LengthSquared(new Float2(3, 4)));
        Assert.Equal(5f, Float2.Distance(new Float2(1, 1), new Float2(4, 5)));
        Assert.Equal(9f, Float3.DistanceSquared(new Float3(1, 1, 1), new Float3(2, 3, 3)));
        Assert.Equal(4f, Float4.Distance(Float4.One, new Float4(3, 3, 3, 3)));
        Assert.Equal(11f, Float2.Dot(new Float2(1, 2), new Float2(3, 4)));
        Assert.Equal(32f, Float3.Dot(new Float3(1, 2, 3), new Float3(4, 5, 6)));
        Assert.Equal(70f, Float4.Dot(new Float4(1, 2, 3, 4), new Float4(5, 6, 7, 8)));
        Assert.Equal(32, Int3.Dot(new Int3(1, 2, 3), new Int3(4, 5, 6)));

        Assert.Equal(new Float2(0.6f, 0.8f), Float2.Normalize(new Float2(3, 4)));
        Assert.Equal(new Float4(0.5f), Float4.Normalize(new Float4(2)));
        Assert.Equal(Float3.UnitY, Float3.NormalizeSafe(Float3.Zero, Float3.UnitY));
        TestUtil.AssertClose(new Float3(0, 0, 1), Float3.NormalizeSafe(new Float3(0, 0, 7), Float3.UnitY));
    }

    [Fact]
    public void AnglesAndDirections()
    {
        Assert.Equal(Float3.UnitZ, Float3.Cross(Float3.UnitX, Float3.UnitY));
        TestUtil.AssertClose(MathF.PI / 2, Float2.AngleBetween(new Float2(2, 0), new Float2(0, 3)));
        TestUtil.AssertClose(MathF.PI / 4, Float3.AngleBetween(Float3.UnitX, new Float3(1, 1, 0)));
        TestUtil.AssertClose(MathF.PI, Float4.AngleBetween(Float4.UnitW, -Float4.UnitW));
        TestUtil.AssertClose(MathF.PI / 2, Float3.SignedAngleBetween(Float3.UnitX, Float3.UnitY, Float3.UnitZ));
        TestUtil.AssertClose(-MathF.PI / 2, Float3.SignedAngleBetween(Float3.UnitX, Float3.UnitY, -Float3.UnitZ));

        Assert.True(Float3.IsParallel(new Float3(1, 2, 3), new Float3(-2, -4, -6)));
        Assert.False(Float3.IsParallel(Float3.UnitX, new Float3(1, 1, 0)));
        Assert.True(Float2.IsPerpendicular(new Float2(1, 2), new Float2(-2, 1)));
        Assert.False(Float4.IsPerpendicular(Float4.UnitX, Float4.One));

        Assert.Equal(new Float3(3, 0, 0), Float3.Project(new Float3(3, 4, 5), new Float3(2, 0, 0)));
        Assert.Equal(new Float3(3, 0, 5), Float3.ProjectOntoPlane(new Float3(3, 4, 5), Float3.UnitY));
        Assert.Equal(new Float3(1, 1, 0), Float3.Reflect(new Float3(1, -1, 0), Float3.UnitY));

        // Snell's law, and nothing past the critical angle
        Float3 into = Float3.Normalize(new Float3(1, -1, 0));
        Float3 bent = Float3.Refract(into, Float3.UnitY, 1f / 1.5f);
        TestUtil.AssertClose(into.X / 1.5f, bent.X);
        TestUtil.AssertClose(1f, Float3.Length(bent));
        Assert.Equal(Float3.Zero, Float3.Refract(into, Float3.UnitY, 1.5f));
    }

    [Fact]
    public void OrthoNormalizeSquaresUpAFrame()
    {
        Float3 normal = new(0, 0, 2), tangent = new(1, 0, 1), binormal = new(1, 1, 1);
        Float3.OrthoNormalize(ref normal, ref tangent, ref binormal);

        TestUtil.AssertClose(Float3.UnitZ, normal);
        TestUtil.AssertClose(Float3.UnitX, tangent);
        TestUtil.AssertClose(Float3.UnitY, binormal);
    }

    [Fact]
    public void MoveTowardsStopsAtTheTarget()
    {
        Assert.Equal(new Float2(1, 0), Float2.MoveTowards(Float2.Zero, new Float2(5, 0), 1));
        Assert.Equal(new Float3(0, 2, 0), Float3.MoveTowards(Float3.Zero, new Float3(0, 2, 0), 5));
        Assert.Equal(new Float4(0, 0, 0, 1), Float4.MoveTowards(Float4.Zero, new Float4(0, 0, 0, 4), 1));
        TestUtil.AssertClose(new Float3(0, 2, 0), Float3.ClampLength(new Float3(0, 8, 0), 2));
        Assert.Equal(new Float3(0, 1, 0), Float3.ClampLength(new Float3(0, 1, 0), 2));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(135)] // Past a right angle, where the dot product turns negative
    [InlineData(179)]
    public void SlerpTurnsAtAnEvenRate(float degrees)
    {
        float angle = degrees * Maths.Deg2Rad;
        var end = new Float2(MathF.Cos(angle), MathF.Sin(angle));
        foreach (float t in (float[])[0f, 0.25f, 0.5f, 1f])
        {
            // From length 1 to length 3, so the length is blended too
            float length = 1 + 2 * t;
            var expected = new Float3(MathF.Cos(angle * t) * length, MathF.Sin(angle * t) * length, 0);

            TestUtil.AssertClose(expected, new Float3(Float2.Slerp(Float2.UnitX, end * 3, t), 0), 1e-3f);
            TestUtil.AssertClose(expected, Float3.Slerp(Float3.UnitX, new Float3(end * 3, 0), t), 1e-3f);
            TestUtil.AssertClose(expected, Float4.Slerp(Float4.UnitX, new Float4(end.X * 3, end.Y * 3, 0, 0), t).XYZ, 1e-3f);
        }
    }

    [Fact]
    public void SlerpBetweenOppositeVectorsGoesRoundRatherThanThrough()
    {
        TestUtil.AssertClose(1f, Float2.Length(Float2.Slerp(Float2.UnitX, -Float2.UnitX, 0.5f)));
        TestUtil.AssertClose(1f, Float3.Length(Float3.Slerp(Float3.UnitX, -Float3.UnitX, 0.5f)));
        TestUtil.AssertClose(1f, Float4.Length(Float4.Slerp(Float4.UnitX, -Float4.UnitX, 0.5f)));
        TestUtil.AssertClose(-Float3.UnitX, Float3.Slerp(Float3.UnitX, -Float3.UnitX, 1f));
        TestUtil.AssertClose(-Float3.UnitY, Float3.Slerp(Float3.UnitY, -Float3.UnitY, 1f));
    }

    [Fact]
    public void SlerpUnclampedGoesPastTheEnds()
    {
        TestUtil.AssertClose(new Float3(-3, 0, 0), Float3.SlerpUnclamped(Float3.UnitX, new Float3(0, 2, 0), 2f), 1e-3f);
        TestUtil.AssertClose(new Float3(0, 2, 0), Float3.Slerp(Float3.UnitX, new Float3(0, 2, 0), 2f), 1e-3f);
    }
}
