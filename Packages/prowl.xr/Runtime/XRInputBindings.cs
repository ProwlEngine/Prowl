// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>Headset controller bindings for input actions.</summary>
public static class XRInputBindings
{
    // Saved in input maps, so these stay as they are.
    private const int Button = 7, Axis = 8, Stick = 9, Touch = 10;

    extension(InputBindingType)
    {
        /// <summary>A button on a headset controller, read through <see cref="XRInput"/>.</summary>
        public static InputBindingType XRButton => (InputBindingType)Button;

        /// <summary>A headset controller's trigger or grip, from 0 to 1.</summary>
        public static InputBindingType XRAxis => (InputBindingType)Axis;

        /// <summary>A headset controller's thumbstick, or touchpad on controllers without one.</summary>
        public static InputBindingType XRStick => (InputBindingType)Stick;

        /// <summary>A finger resting on a headset controller's control, read through <see cref="XRInput.GetTouch"/>.</summary>
        public static InputBindingType XRTouch => (InputBindingType)Touch;
    }

    extension(InputBinding binding)
    {
        /// <summary>The controller hand for an XR binding.</summary>
        public XRHand? XRHand { get => (XRHand?)Get(binding, "xrHand"); set => Set(binding, "xrHand", (int?)value); }

        /// <summary>The controller button for an XR button binding.</summary>
        public XRButton? XRButton { get => (XRButton?)Get(binding, "xrButton"); set => Set(binding, "xrButton", (int?)value); }

        /// <summary>The controller axis for an XR axis binding.</summary>
        public XRAxis? XRAxis { get => (XRAxis?)Get(binding, "xrAxis"); set => Set(binding, "xrAxis", (int?)value); }

        /// <summary>The control a finger rests on for an XR touch binding.</summary>
        public XRTouch? XRTouch { get => (XRTouch?)Get(binding, "xrTouch"); set => Set(binding, "xrTouch", (int?)value); }

        public static InputBinding CreateXRButtonBinding(XRHand hand, XRButton button, InputInteractionType interaction = InputInteractionType.Default)
            => Create(Button, hand, interaction, "xrButton", (int)button);

        public static InputBinding CreateXRAxisBinding(XRHand hand, XRAxis axis)
            => Create(Axis, hand, InputInteractionType.Default, "xrAxis", (int)axis);

        public static InputBinding CreateXRTouchBinding(XRHand hand, XRTouch touch, InputInteractionType interaction = InputInteractionType.Default)
            => Create(Touch, hand, interaction, "xrTouch", (int)touch);

        public static InputBinding CreateXRStickBinding(XRHand hand)
            => Create(Stick, hand, InputInteractionType.Default, null, 0);
    }

    /// <summary>Adds a headset controller button binding.</summary>
    public static InputAction AddBinding(this InputAction action, XRHand hand, XRButton button, InputInteractionType interaction = InputInteractionType.Default)
        => action.AddBinding(Create(Button, hand, interaction, "xrButton", (int)button));

    private static InputBinding Create(int type, XRHand hand, InputInteractionType interaction, string? control, int value)
    {
        var binding = new InputBinding { BindingType = (InputBindingType)type, Interaction = interaction };
        binding.Values["xrHand"] = (int)hand;
        if (control != null) binding.Values[control] = value;
        return binding;
    }

    private static int? Get(InputBinding binding, string name) => binding.Values.TryGetValue(name, out int value) ? value : null;

    private static void Set(InputBinding binding, string name, int? value)
    {
        if (value.HasValue) binding.Values[name] = value.Value;
        else binding.Values.Remove(name);
    }
}

internal sealed class XRInputSource : InputBindingSource
{
    private static InputBindingType[] Types => [InputBindingType.XRButton, InputBindingType.XRAxis, InputBindingType.XRStick, InputBindingType.XRTouch];

    public static void Register()
    {
        var source = new XRInputSource();
        foreach (InputBindingType type in Types) Register(type, source);
    }

    public static void Unregister()
    {
        foreach (InputBindingType type in Types) Unregister(type);
    }

    public override bool IsPressed(InputBinding binding)
    {
        XRHand hand = binding.XRHand ?? XRHand.Right;
        if (binding.BindingType == InputBindingType.XRButton) return binding.XRButton is { } button && XRInput.GetButton(hand, button);
        if (binding.BindingType == InputBindingType.XRTouch) return binding.XRTouch is { } touch && XRInput.GetTouch(hand, touch);
        return binding.BindingType == InputBindingType.XRAxis && ReadAxis(binding) >= binding.PressPoint;
    }

    public override object ReadValue(InputBinding binding)
    {
        if (binding.BindingType == InputBindingType.XRStick) return XRInput.GetThumbstick(binding.XRHand ?? XRHand.Right);
        if (binding.BindingType == InputBindingType.XRAxis) return ReadAxis(binding);
        return IsPressed(binding) ? 1f : 0f;
    }

    private static float ReadAxis(InputBinding binding) => XRInput.GetAxis(binding.XRHand ?? XRHand.Right, binding.XRAxis ?? XRAxis.Trigger);
}
