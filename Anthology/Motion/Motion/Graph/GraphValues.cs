using System;

using Prowl.Vector;

namespace Prowl.Motion;

/// <summary>The data types a graph value node / control parameter can carry.</summary>
public enum AnimationValueType : byte
{
    Bool,
    Int,
    Float,
    Vector,
    Target,
    Id,
    Object
}

/// <summary>
/// A tagged value flowing along the graph's value pins (control parameters, comparisons, math, etc.).
/// A plain struct so graph definitions stay serialization-friendly for the editor.
/// </summary>
public readonly struct ParameterValue
{
    public AnimationValueType Type { get; init; }
    public bool Bool { get; init; }
    public int Int { get; init; }
    public float Float { get; init; }
    public Float3 Vector { get; init; }
    public Target Target { get; init; }
    public StringID Id { get; init; }

    /// <summary>The value, when <see cref="Type"/> is <see cref="AnimationValueType.Object"/>.</summary>
    public object? Object { get; init; }

    public static ParameterValue FromBool(bool v) => new() { Type = AnimationValueType.Bool, Bool = v };
    public static ParameterValue FromInt(int v) => new() { Type = AnimationValueType.Int, Int = v };
    public static ParameterValue FromFloat(float v) => new() { Type = AnimationValueType.Float, Float = v };
    public static ParameterValue FromVector(Float3 v) => new() { Type = AnimationValueType.Vector, Vector = v };
    public static ParameterValue FromTarget(Target v) => new() { Type = AnimationValueType.Target, Target = v };
    public static ParameterValue FromId(StringID v) => new() { Type = AnimationValueType.Id, Id = v };

    /// <summary>
    /// An <see cref="AnimationValueType.Object"/> value.
    /// </summary>
    /// <param name="v">The value.</param>
    /// <returns>The tagged value.</returns>
    public static ParameterValue FromObject(object? v) => new() { Type = AnimationValueType.Object, Object = v };

    /// <summary>
    /// A value of a type, from the value as an object.
    /// </summary>
    /// <param name="type">The value's type.</param>
    /// <param name="value">The value: a <c>bool</c>, <c>int</c>, <c>float</c>, <see cref="Float3"/>, <see cref="Motion.Target"/>
    /// or <see cref="StringID"/> for the built in types, or <c>null</c> for their default; anything for <see cref="AnimationValueType.Object"/>.</param>
    /// <returns>The tagged value.</returns>
    /// <exception cref="ArgumentException">The value is not what <paramref name="type"/> holds.</exception>
    public static ParameterValue From(AnimationValueType type, object? value)
    {
        if (type == AnimationValueType.Object) return FromObject(value);
        if (value == null) return new ParameterValue { Type = type };
        return (type, value) switch
        {
            (AnimationValueType.Bool, bool v) => FromBool(v),
            (AnimationValueType.Int, int v) => FromInt(v),
            (AnimationValueType.Float, float v) => FromFloat(v),
            (AnimationValueType.Vector, Float3 v) => FromVector(v),
            (AnimationValueType.Target, Target v) => FromTarget(v),
            (AnimationValueType.Id, StringID v) => FromId(v),
            _ => throw new ArgumentException($"A {type} value can not be a {value.GetType().Name}.", nameof(value)),
        };
    }

    /// <summary>
    /// A value tagged by its CLR type: a built in type for a <c>bool</c>, <c>int</c>, <c>float</c>,
    /// <see cref="Float3"/>, <see cref="Motion.Target"/> or <see cref="StringID"/>, otherwise <see cref="AnimationValueType.Object"/>.
    /// </summary>
    /// <typeparam name="T">The value's CLR type.</typeparam>
    /// <param name="value">The value.</param>
    /// <returns>The tagged value.</returns>
    public static ParameterValue Of<T>(T value) => value switch
    {
        bool v => FromBool(v),
        int v => FromInt(v),
        float v => FromFloat(v),
        Float3 v => FromVector(v),
        Target v => FromTarget(v),
        StringID v => FromId(v),
        _ => FromObject(value),
    };

    /// <summary>
    /// The CLR type a built in type's values are.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>The CLR type, or <c>null</c> for <see cref="AnimationValueType.Object"/>.</returns>
    public static Type? ClrTypeOf(AnimationValueType type) => type switch
    {
        AnimationValueType.Bool => typeof(bool),
        AnimationValueType.Int => typeof(int),
        AnimationValueType.Float => typeof(float),
        AnimationValueType.Vector => typeof(Float3),
        AnimationValueType.Target => typeof(Target),
        AnimationValueType.Id => typeof(StringID),
        _ => null,
    };

    /// <summary>
    /// The value as an object, boxing a built in one.
    /// </summary>
    /// <returns>The value.</returns>
    public readonly object? ToObject() => Type switch
    {
        AnimationValueType.Bool => Bool,
        AnimationValueType.Int => Int,
        AnimationValueType.Float => Float,
        AnimationValueType.Vector => Vector,
        AnimationValueType.Target => Target,
        AnimationValueType.Id => Id,
        _ => Object,
    };

    /// <summary>
    /// Reads the value as a <typeparamref name="T"/>. A bool, int or float is read as the others are, as
    /// <see cref="AsFloat"/>, <see cref="AsInt"/> and <see cref="AsBool"/> read them.
    /// </summary>
    /// <typeparam name="T">The type to read it as.</typeparam>
    /// <returns>The value, or <c>default</c> when it is something else.</returns>
    public readonly T? As<T>()
    {
        if (Type is AnimationValueType.Bool or AnimationValueType.Int or AnimationValueType.Float)
        {
            if (typeof(T) == typeof(float)) return (T)(object)AsFloat();
            if (typeof(T) == typeof(int)) return (T)(object)AsInt();
            if (typeof(T) == typeof(bool)) return (T)(object)AsBool();
        }
        return ToObject() is T value ? value : default;
    }

    public readonly StringID AsId() => Type == AnimationValueType.Id ? Id : StringID.Invalid;

    /// <summary>Reads the value as a float, coercing bool/int where reasonable.</summary>
    public readonly float AsFloat() => Type switch
    {
        AnimationValueType.Float => Float,
        AnimationValueType.Int => Int,
        AnimationValueType.Bool => Bool ? 1f : 0f,
        _ => 0f
    };

    public readonly bool AsBool() => Type switch
    {
        AnimationValueType.Bool => Bool,
        AnimationValueType.Int => Int != 0,
        AnimationValueType.Float => Float != 0f,
        _ => false
    };

    public readonly int AsInt() => Type switch
    {
        AnimationValueType.Int => Int,
        AnimationValueType.Float => (int)Float,
        AnimationValueType.Bool => Bool ? 1 : 0,
        _ => 0
    };
}
