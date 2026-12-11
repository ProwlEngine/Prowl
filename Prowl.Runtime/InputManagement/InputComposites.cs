// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>Base class for composite bindings that combine multiple inputs into a single value.</summary>
public abstract class InputCompositeBinding : InputInteractionSettings
{
    /// <summary>The component bindings that make up this composite.</summary>
    public Dictionary<string, InputBinding> Parts { get; set; } = [];

    /// <summary>Reads the composite value based on the current state of its component parts.</summary>
    public abstract object ReadValue(IInputHandler inputHandler);

    /// <summary>Runs the combined value through <see cref="InputInteractionSettings.Processors"/>.</summary>
    protected float Process(float value)
    {
        foreach (IInputProcessor processor in Processors)
            value = processor.Process(value);
        return value;
    }

    /// <inheritdoc cref="Process(float)"/>
    protected Float2 Process(Float2 value)
    {
        foreach (IInputProcessor processor in Processors)
            value = processor.Process(value);
        return value;
    }
}

/// <summary>
/// Combines four buttons (up, down, left, right) into a Vector2.
/// Commonly used for WASD or arrow key movement.
/// </summary>
public class Vector2CompositeBinding : InputCompositeBinding
{
    public const string UP = "up";
    public const string DOWN = "down";
    public const string LEFT = "left";
    public const string RIGHT = "right";

    /// <summary>
    /// Whether to normalize the resulting vector to have a maximum magnitude of 1.
    /// Useful to prevent diagonal movement from being faster.
    /// </summary>
    public bool Normalize { get; set; } = true;

    public Vector2CompositeBinding(InputBinding up, InputBinding down, InputBinding left, InputBinding right, bool normalize = true)
    {
        Parts[UP] = up;
        Parts[DOWN] = down;
        Parts[LEFT] = left;
        Parts[RIGHT] = right;
        Normalize = normalize;
    }

    public override object ReadValue(IInputHandler inputHandler)
    {
        var value = new Float2(
            (Parts[RIGHT].IsPressed(inputHandler) ? 1f : 0f) - (Parts[LEFT].IsPressed(inputHandler) ? 1f : 0f),
            (Parts[UP].IsPressed(inputHandler) ? 1f : 0f) - (Parts[DOWN].IsPressed(inputHandler) ? 1f : 0f));
        if (Normalize)
            value = NormalizeProcessor.ClampLength(value);
        return Process(value);
    }
}

/// <summary>
/// Combines two axes into a Vector2.
/// Commonly used for analog sticks or mouse delta.
/// </summary>
public class DualAxisCompositeBinding : InputCompositeBinding
{
    public const string X_AXIS = "x";
    public const string Y_AXIS = "y";

    public DualAxisCompositeBinding(InputBinding xAxis, InputBinding yAxis)
    {
        Parts[X_AXIS] = xAxis;
        Parts[Y_AXIS] = yAxis;
    }

    public override object ReadValue(IInputHandler inputHandler)
        => Process(new Float2(ReadAxis(inputHandler, Parts[X_AXIS]), ReadAxis(inputHandler, Parts[Y_AXIS])));

    private static float ReadAxis(IInputHandler inputHandler, InputBinding binding) => binding.BindingType switch
    {
        InputBindingType.GamepadTrigger => binding.ReadGamepadTrigger(inputHandler),
        InputBindingType.XRAxis => binding.ReadXRAxis(),
        InputBindingType.MouseAxis => binding.ReadMouseAxis(inputHandler),
        _ => InputBindingSource.For(binding.BindingType)?.ReadValue(binding) is float value ? value : 0.0f
    };
}

/// <summary>
/// Combines positive and negative buttons into a single axis value.
/// Example: A/D keys for horizontal movement (-1 to 1).
/// </summary>
public class AxisCompositeBinding : InputCompositeBinding
{
    public const string POSITIVE = "positive";
    public const string NEGATIVE = "negative";

    public AxisCompositeBinding(InputBinding positive, InputBinding negative)
    {
        Parts[POSITIVE] = positive;
        Parts[NEGATIVE] = negative;
    }

    public override object ReadValue(IInputHandler inputHandler)
        => Process((Parts[POSITIVE].IsPressed(inputHandler) ? 1f : 0f) - (Parts[NEGATIVE].IsPressed(inputHandler) ? 1f : 0f));
}
