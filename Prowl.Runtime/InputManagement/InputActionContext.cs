// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Runtime;

/// <summary>
/// Contains contextual information about an input action callback.
/// Passed to action callbacks to provide information about what triggered the action.
/// </summary>
public readonly struct InputActionContext(InputAction action, InputActionPhase phase, InputBinding? binding, object value, float time, float duration)
{
    /// <summary>The action that was triggered.</summary>
    public InputAction Action { get; } = action;

    /// <summary>The current phase of the action.</summary>
    public InputActionPhase Phase { get; } = phase;

    /// <summary>The binding that triggered this action. Null when a composite triggered it.</summary>
    public InputBinding? Binding { get; } = binding;

    /// <summary>The time when the action was triggered.</summary>
    public float Time { get; } = time;

    /// <summary>The time since the action was started.</summary>
    public float Duration { get; } = duration;

    /// <summary>Reads the value as the specified type.</summary>
    public T ReadValue<T>() where T : struct => InputAction.ConvertValue<T>(value);

    /// <summary>Gets the value as an object.</summary>
    public object ReadValueAsObject() => value;

    /// <summary>Checks if the action is in the performed phase.</summary>
    public bool IsPerformed => Phase == InputActionPhase.Performed;

    /// <summary>Checks if the action is in the started phase.</summary>
    public bool IsStarted => Phase == InputActionPhase.Started;

    /// <summary>Checks if the action is in the canceled phase.</summary>
    public bool IsCanceled => Phase == InputActionPhase.Canceled;
}
