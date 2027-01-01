using System;
using System.Collections.Generic;

using Prowl.Editor.GUI;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;

using Color = System.Drawing.Color;

namespace Prowl.Editor.XREditor;

/// <summary>Headset controllers in the input action editor.</summary>
internal sealed class XRBindingDevice : InputBindingDevice
{
    public override string Name => "XR";
    public override string Icon => EditorIcons.VrCardboard;
    public override Color Color => EditorTheme.Red600;

    public override bool Owns(InputBinding binding) => binding.BindingType == InputBindingType.XRButton || binding.BindingType == InputBindingType.XRAxis
        || binding.BindingType == InputBindingType.XRStick || binding.BindingType == InputBindingType.XRTouch;

    public override bool GivesVector(InputBinding binding) => binding.BindingType == InputBindingType.XRStick;

    public override bool IsAnalog(InputBinding binding) => binding.BindingType == InputBindingType.XRAxis || binding.BindingType == InputBindingType.XRStick;

    public override string ControlName(InputBinding binding)
    {
        XRHand hand = binding.XRHand ?? XRHand.Right;
        if (binding.BindingType == InputBindingType.XRButton) return $"{hand} {binding.XRButton}";
        if (binding.BindingType == InputBindingType.XRAxis) return $"{hand} {binding.XRAxis} Axis";
        if (binding.BindingType == InputBindingType.XRTouch) return $"{hand} Touch {binding.XRTouch}";
        return $"{hand} Stick";
    }

    public override InputBinding CreateDefault(bool wantsVector)
        => wantsVector ? InputBinding.CreateXRStickBinding(XRHand.Right) : InputBinding.CreateXRButtonBinding(XRHand.Right, XRButton.Primary);

    public override IEnumerable<InputControlOption> Options()
    {
        foreach (XRButton button in Enum.GetValues<XRButton>())
            yield return new(button.ToString(), false,
                b => { SetType(b, InputBindingType.XRButton); b.XRButton = button; },
                b => b.BindingType == InputBindingType.XRButton && b.XRButton == button);
        foreach (XRAxis axis in Enum.GetValues<XRAxis>())
            yield return new($"{axis} Axis", false,
                b => { SetType(b, InputBindingType.XRAxis); b.XRAxis = axis; },
                b => b.BindingType == InputBindingType.XRAxis && b.XRAxis == axis);
        yield return new("Stick", true, b => SetType(b, InputBindingType.XRStick), b => b.BindingType == InputBindingType.XRStick);
        foreach (XRTouch touch in Enum.GetValues<XRTouch>())
            yield return new($"Touch {touch}", false,
                b => { SetType(b, InputBindingType.XRTouch); b.XRTouch = touch; },
                b => b.BindingType == InputBindingType.XRTouch && b.XRTouch == touch);
    }

    public override void OnGUI(Paper paper, string id, InputBinding? binding)
    {
        if (binding == null)
        {
            Origami.Label(paper, $"{id}_hint", "No headset needed. It is added for the right hand, change the hand on the binding after.").Show();
            return;
        }
        EditorGUI.SettingsEnumDropdown(paper, $"{id}_hand", "Hand", binding.XRHand ?? XRHand.Right, hand => binding.XRHand = hand);
        Origami.Label(paper, $"{id}_hint", "No headset needed. Pick the hand and the control.").Show();
    }

    private static void SetType(InputBinding binding, InputBindingType type)
    {
        XRHand hand = binding.XRHand ?? XRHand.Right;
        binding.ClearControl();
        binding.RequiredDeviceIndex = null;
        binding.BindingType = type;
        binding.XRHand = hand;
    }
}
