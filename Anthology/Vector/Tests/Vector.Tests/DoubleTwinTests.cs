// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

using Xunit;

namespace Prowl.Vector.Tests;

/// <summary>
/// The double vectors, matrices and maths functions repeat the float ones, which have tests of their own. These run
/// both on the same numbers and compare.
/// </summary>
public class DoubleTwinTests
{
    private static readonly Dictionary<Type, Type> s_twins = new()
    {
        [typeof(float)] = typeof(double),
        [typeof(Float2)] = typeof(Double2),
        [typeof(Float3)] = typeof(Double3),
        [typeof(Float4)] = typeof(Double4),
        [typeof(Float2x2)] = typeof(Double2x2),
        [typeof(Float3x3)] = typeof(Double3x3),
        [typeof(Float4x4)] = typeof(Double4x4),
    };

    private static Type Twin(Type type) => type.IsByRef ? Twin(type.GetElementType()!).MakeByRefType() : s_twins.GetValueOrDefault(type, type);

    /// <summary>The numbers in a float or double value, whatever its shape.</summary>
    private static double[] Numbers(object? value) => value switch
    {
        null => [],
        Quaternion q => [q.X, q.Y, q.Z, q.W],
        IConvertible number => [Convert.ToDouble(number, CultureInfo.InvariantCulture)],
        _ => [.. ((Array)value.GetType().GetMethod("ToArray", Type.EmptyTypes)!.Invoke(value, null)!).Cast<object>().Select(Convert.ToDouble)],
    };

    // Values from 0.1 to 0.9, in the domain of every function, and with matrices that can be inverted
    private static object Sample(Type type, Random random)
    {
        if (type.IsByRef) return Sample(type.GetElementType()!, random);
        float Next() => 0.1f + 0.8f * random.NextSingle();
        if (type == typeof(float)) return Next();
        if (type == typeof(int)) return random.Next(1, 9);
        if (type == typeof(Float2)) return new Float2(Next(), Next());
        if (type == typeof(Float3)) return new Float3(Next(), Next(), Next());
        if (type == typeof(Float4)) return new Float4(Next(), Next(), Next(), Next());
        if (type == typeof(Quaternion)) return Quaternion.Normalize(new Quaternion(Next(), Next(), Next(), Next()));
        if (type == typeof(Float2x2)) return new Float2x2(2 + Next(), Next(), -Next(), 3 + Next());
        if (type == typeof(Float3x3)) return new Float3x3(2 + Next(), Next(), 0, -Next(), 3 + Next(), Next(), 0, -Next(), 2 + Next());
        if (type == typeof(Float4x4)) return new Float4x4(new Float3x3(2 + Next(), Next(), 0, -Next(), 3 + Next(), Next(), 0, -Next(), 2 + Next()), new Float3(Next(), Next(), Next()));
        return type.IsValueType ? Activator.CreateInstance(type)! : throw new NotSupportedException(type.Name);
    }

    private static object[] Samples(MethodInfo method, Random random)
    {
        object[] samples = [.. method.GetParameters().Select(p => Sample(p.ParameterType, random))];
        // A clamp needs its limits in order
        if (method.Name == nameof(Maths.Clamp)) (samples[1], samples[2]) = (((dynamic)samples[1]) * 0.5f, ((dynamic)samples[2]) * 0.5f + 0.4f);
        return samples;
    }

    private static object ToTwin(object value) => Twin(value.GetType()) is var twin && twin == value.GetType() ? value
        : value is float number ? (double)number : Activator.CreateInstance(twin, value)!;

    [Theory]
    [InlineData(typeof(Maths), typeof(Maths))]
    [InlineData(typeof(Float2), typeof(Double2))]
    [InlineData(typeof(Float3), typeof(Double3))]
    [InlineData(typeof(Float4), typeof(Double4))]
    [InlineData(typeof(Float2x2), typeof(Double2x2))]
    [InlineData(typeof(Float3x3), typeof(Double3x3))]
    [InlineData(typeof(Float4x4), typeof(Double4x4))]
    public void DoubleAgreesWithFloat(Type single, Type twin)
    {
        int compared = 0;
        foreach (MethodInfo method in single.GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            Type[] parameters = [.. method.GetParameters().Select(p => p.ParameterType)];
            Type[] twinParameters = [.. parameters.Select(Twin)];
            if (parameters.SequenceEqual(twinParameters) && single == twin) continue;
            // By name, parameters and result, as conversions differ by result alone
            MethodInfo? other = twin.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == method.Name && m.ReturnType == Twin(method.ReturnType) && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(twinParameters));
            if (other == null || method.IsGenericMethod) continue;

            var random = new Random(1);
            object[] arguments = Samples(method, random);
            object[] twinArguments = [.. arguments.Select(ToTwin)];
            double[] expected = [.. Numbers(method.Invoke(null, arguments)), .. arguments.SelectMany(Numbers)];
            double[] actual = [.. Numbers(other.Invoke(null, twinArguments)), .. twinArguments.SelectMany(Numbers)];

            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < expected.Length; i++)
                Assert.True(Math.Abs(expected[i] - actual[i]) <= 1e-3 * Math.Max(1, Math.Abs(expected[i])), $"{method}: {expected[i]} but the double one gives {actual[i]}");
            compared++;
        }

        Assert.True(compared > 10, $"Only {compared} methods were compared");
    }

    [Fact]
    public void VectorMathsAgreesWithScalarMathsOnEachComponent()
    {
        Type[] vectors = [typeof(Float2), typeof(Float3), typeof(Float4)];
        int compared = 0;
        foreach (MethodInfo method in typeof(Maths).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            Type[] parameters = [.. method.GetParameters().Select(p => p.ParameterType)];
            if (!parameters.Any(vectors.Contains) || parameters.Any(p => p.IsByRef)) continue;
            MethodInfo scalar = typeof(Maths).GetMethod(method.Name, [.. parameters.Select(p => vectors.Contains(p) ? typeof(float) : p)])!;
            Assert.True(scalar != null, $"{method} has no scalar form");

            // Several rounds, so clamps and comparisons go each way
            var random = new Random(1);
            for (int round = 0; round < 4; round++)
            {
                object[] arguments = Samples(method, random);
                double[] actual = Numbers(method.Invoke(null, arguments));
                for (int i = 0; i < actual.Length; i++)
                {
                    object[] parts = [.. arguments.Select(a => vectors.Contains(a.GetType()) ? (float)Numbers(a)[i] : a)];
                    double expected = Numbers(scalar.Invoke(null, parts))[0];
                    Assert.True(Math.Abs(expected - actual[i]) < 1e-4, $"{method}: component {i} is {actual[i]} rather than {expected}");
                }
            }

            compared++;
        }

        Assert.True(compared > 100, $"Only {compared} methods were compared");
    }
}
