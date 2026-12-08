using System;

using Prowl.Runtime;

namespace Prowl.Editor.GUI;

/// <summary>
/// Listens for the next key/mouse/gamepad input and reports it as an InputBinding.
/// Used by the Input Action Map editor for "Press any key" binding.
/// </summary>
public static class InputBindingListener
{
    private static bool s_listening;
    private static Action<InputBinding>? s_callback;

    public static bool IsListening => s_listening;

    /// <summary>Start listening for the next input. Calls callback with the detected binding.</summary>
    public static void Start(Action<InputBinding> onDetected)
    {
        s_listening = true;
        s_callback = onDetected;
    }

    public static void Cancel()
    {
        s_listening = false;
        s_callback = null;
    }

    /// <summary>Call each frame while listening. Returns true if input was captured.</summary>
    public static bool Update()
    {
        if (!s_listening) return false;

        // Escape cancels
        if (Input.GetKeyDown(KeyCode.Escape))
        {
            Cancel();
            return true;
        }

        // Check keyboard keys
        foreach (KeyCode key in Enum.GetValues<KeyCode>())
        {
            if (key == KeyCode.Unknown || key == KeyCode.Escape) continue;
            if (Input.GetKeyDown(key))
            {
                s_callback?.Invoke(InputBinding.CreateKeyBinding(key));
                s_listening = false;
                s_callback = null;
                return true;
            }
        }

        // Check mouse buttons (API uses int)
        for (int mb = 0; mb < 5; mb++)
        {
            if (Input.GetMouseButtonDown(mb))
            {
                s_callback?.Invoke(InputBinding.CreateMouseButtonBinding((MouseButton)mb));
                s_listening = false;
                s_callback = null;
                return true;
            }
        }

        // Check gamepad buttons
        // Slots, not connected count: a pad in slot 3 with 1 and 2 empty must still be reachable.
        for (int device = 0; device < Input.GetGamepadSlotCount(); device++)
        {
            if (!Input.IsGamepadConnected(device)) continue;
            foreach (GamepadButton gb in Enum.GetValues<GamepadButton>())
            {
                if (gb == GamepadButton.Unknown) continue;
                if (Input.GetGamepadButtonDown(gb, device))
                {
                    s_callback?.Invoke(InputBinding.CreateGamepadButtonBinding(gb, device));
                    s_listening = false;
                    s_callback = null;
                    return true;
                }
            }
        }

        return false;
    }
}
