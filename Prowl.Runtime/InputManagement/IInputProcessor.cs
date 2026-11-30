// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>Interface for input processors that transform input values.</summary>
public interface IInputProcessor
{
    /// <summary>Process a float value.</summary>
    float Process(float value);

    /// <summary>Process a Vector2 value.</summary>
    Float2 Process(Float2 value);
}

/// <summary>Normalizes vector input to have a magnitude of at most 1.</summary>
public class NormalizeProcessor : IInputProcessor
{
    public float Process(float value) => Maths.Clamp(value, -1.0f, 1.0f);

    public Float2 Process(Float2 value) => ClampLength(value);

    internal static Float2 ClampLength(Float2 value)
    {
        float length = Float2.Length(value);
        return length > 1f ? value / length : value;
    }
}

/// <summary>Inverts the input value.</summary>
public class InvertProcessor : IInputProcessor
{
    public bool InvertX { get; set; } = true;
    public bool InvertY { get; set; } = true;
    public float Process(float value) => InvertX ? -value : value;
    public Float2 Process(Float2 value) => new(InvertX ? -value.X : value.X, InvertY ? -value.Y : value.Y);
}

/// <summary>Scales the input value by a multiplier.</summary>
public class ScaleProcessor(float scale) : IInputProcessor
{
    public float Scale { get; set; } = scale;

    public float Process(float value) => value * Scale;
    public Float2 Process(Float2 value) => value * Scale;
}

/// <summary>Clamps the input value to a specified range.</summary>
public class ClampProcessor(float min, float max) : IInputProcessor
{
    public float Min { get; set; } = min;
    public float Max { get; set; } = max;

    public float Process(float value) => Maths.Clamp(value, Min, Max);
    public Float2 Process(Float2 value) => new(Maths.Clamp(value.X, Min, Max), Maths.Clamp(value.Y, Min, Max));
}

/// <summary>Applies a deadzone to the input value. Values below the threshold are set to zero.</summary>
public class DeadzoneProcessor(float threshold = 0.2f) : IInputProcessor
{
    public float Threshold { get; set; } = threshold;

    public float Process(float value)
    {
        if (Maths.Abs(value) < Threshold)
            return 0f;

        // Rescale the value to start from 0 after the deadzone
        float sign = Maths.Sign(value);
        float adjustedValue = (Maths.Abs(value) - Threshold) / (1.0f - Threshold);
        return sign * adjustedValue;
    }

    public Float2 Process(Float2 value)
    {
        float magnitude = Float2.Length(value);
        if (magnitude < Threshold)
            return Float2.Zero;

        // Radial deadzone - preserve direction
        float adjustedMagnitude = (magnitude - Threshold) / (1.0f - Threshold);
        return value * (adjustedMagnitude / magnitude);
    }
}

/// <summary>Applies an exponential curve to the input for more precise control at low values.</summary>
public class ExponentialProcessor(float exponent = 2.0f) : IInputProcessor
{
    public float Exponent { get; set; } = exponent;

    public float Process(float value) => Maths.Sign(value) * Maths.Pow(Maths.Abs(value), Exponent);
    public Float2 Process(Float2 value) => new(Process(value.X), Process(value.Y));
}
