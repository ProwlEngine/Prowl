// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using Prowl.Vector;

namespace Prowl.Runtime.Windowing.Win32;

/// <summary>
/// XInput controllers in GLFW's 16 joystick slots, read the way GLFW reads them: a controller takes the first free
/// slot when it connects, axes and buttons follow GLFW's XInput gamepad mapping, and controllers are looked for at
/// start-up and when Windows reports a new HID device.
/// </summary>
/// <remarks>
/// GLFW also reads DirectInput controllers (most non-Xbox pads) through SDL's mapping database. Those are not
/// supported here.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed unsafe class XInputGamepads
{
    public const int SlotCount = 16; // GLFW_JOYSTICK_LAST + 1
    private const int XUserMaxCount = 4;
    private const uint ErrorSuccess = 0;
    private const uint ErrorDeviceNotConnected = 1167;

    private const ushort DPadUp = 0x0001, DPadDown = 0x0002, DPadLeft = 0x0004, DPadRight = 0x0008;
    private const ushort StartButton = 0x0010, BackButton = 0x0020, LeftThumb = 0x0040, RightThumb = 0x0080;
    private const ushort LeftShoulder = 0x0100, RightShoulder = 0x0200, AButton = 0x1000, BButton = 0x2000, XButton = 0x4000, YButton = 0x8000;

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX, ThumbLY, ThumbRX, ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputCapabilities
    {
        public byte Type;
        public byte SubType;
        public ushort Flags;
        public XInputGamepad Gamepad;
        public ushort LeftMotorSpeed, RightMotorSpeed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputVibration
    {
        public ushort LeftMotorSpeed, RightMotorSpeed;
    }

    private static readonly delegate* unmanaged<uint, XInputState*, uint> s_getState;
    private static readonly delegate* unmanaged<uint, uint, XInputCapabilities*, uint> s_getCapabilities;
    private static readonly delegate* unmanaged<uint, XInputVibration*, uint> s_setState;

    private readonly Slot[] _slots = new Slot[SlotCount];

    static XInputGamepads()
    {
        // The same search order as GLFW
        foreach (string name in new[] { "xinput1_4.dll", "xinput1_3.dll", "xinput9_1_0.dll", "xinput1_2.dll", "xinput1_1.dll" })
        {
            if (!NativeLibrary.TryLoad(name, out nint library)) continue;
            s_getState = (delegate* unmanaged<uint, XInputState*, uint>)NativeLibrary.GetExport(library, "XInputGetState");
            s_getCapabilities = (delegate* unmanaged<uint, uint, XInputCapabilities*, uint>)NativeLibrary.GetExport(library, "XInputGetCapabilities");
            s_setState = (delegate* unmanaged<uint, XInputVibration*, uint>)NativeLibrary.GetExport(library, "XInputSetState");
            break;
        }
    }

    /// <summary>Creates the slots and looks for connected controllers.</summary>
    public XInputGamepads()
    {
        for (int i = 0; i < SlotCount; i++)
            _slots[i] = new Slot();
        DetectConnections();
    }

    /// <summary>Gets a slot.</summary>
    /// <param name="index">The slot index, below <see cref="SlotCount"/>.</param>
    /// <returns>The slot, connected or not.</returns>
    public IPlatformGamepad this[int index] => _slots[index];

    /// <summary>Gives each newly connected XInput controller the first free slot.</summary>
    public void DetectConnections()
    {
        if (s_getCapabilities == null) return;

        for (uint user = 0; user < XUserMaxCount; user++)
        {
            bool taken = false;
            foreach (Slot slot in _slots)
                if (slot.IsConnected && slot.User == user) { taken = true; break; }
            if (taken) continue;

            XInputCapabilities capabilities;
            if (s_getCapabilities(user, 0, &capabilities) != ErrorSuccess) continue;

            foreach (Slot slot in _slots)
            {
                if (slot.IsConnected) continue;
                slot.Connect(user);
                break;
            }
        }
    }

    /// <summary>Reads every connected controller, freeing the slots of those that have gone.</summary>
    public void Poll()
    {
        foreach (Slot slot in _slots)
            if (slot.IsConnected)
                slot.Poll();
    }

    /// <summary>One joystick slot, empty or holding an XInput controller.</summary>
    private sealed class Slot : IPlatformGamepad
    {
        private readonly bool[] _buttons = new bool[15];
        private readonly float[] _axes = new float[6];

        /// <inheritdoc />
        public uint User { get; private set; }

        /// <inheritdoc />
        public bool IsConnected { get; private set; }

        /// <inheritdoc />
        public int ThumbstickCount => 2;

        /// <inheritdoc />
        public int TriggerCount => 2;

        /// <inheritdoc />
        public int VibrationMotorCount => IsConnected && s_setState != null ? 2 : 0;

        /// <summary>Claims the slot for an XInput user index and reads its first state.</summary>
        public void Connect(uint user)
        {
            User = user;
            IsConnected = true;
            Array.Clear(_buttons);
            Array.Clear(_axes);
            Poll();
        }

        /// <summary>Reads the controller's state, converting it as GLFW and its XInput mapping do.</summary>
        public void Poll()
        {
            XInputState state;
            uint result = s_getState(User, &state);
            if (result != ErrorSuccess)
            {
                if (result == ErrorDeviceNotConnected)
                {
                    IsConnected = false;
                    Array.Clear(_buttons);
                    Array.Clear(_axes);
                }
                return;
            }

            ref XInputGamepad pad = ref state.Gamepad;
            _axes[0] = (pad.ThumbLX + 0.5f) / 32767.5f;
            _axes[1] = -(pad.ThumbLY + 0.5f) / 32767.5f;
            _axes[2] = (pad.ThumbRX + 0.5f) / 32767.5f;
            _axes[3] = -(pad.ThumbRY + 0.5f) / 32767.5f;
            // Triggers rest at -1, as GLFW's gamepad mapping reports them.
            _axes[4] = Math.Clamp(pad.LeftTrigger / 127.5f - 1f, -1f, 1f);
            _axes[5] = Math.Clamp(pad.RightTrigger / 127.5f - 1f, -1f, 1f);

            ushort b = pad.Buttons;
            _buttons[(int)GamepadButton.A] = (b & AButton) != 0;
            _buttons[(int)GamepadButton.B] = (b & BButton) != 0;
            _buttons[(int)GamepadButton.X] = (b & XButton) != 0;
            _buttons[(int)GamepadButton.Y] = (b & YButton) != 0;
            _buttons[(int)GamepadButton.LeftBumper] = (b & LeftShoulder) != 0;
            _buttons[(int)GamepadButton.RightBumper] = (b & RightShoulder) != 0;
            _buttons[(int)GamepadButton.Back] = (b & BackButton) != 0;
            _buttons[(int)GamepadButton.Start] = (b & StartButton) != 0;
            _buttons[(int)GamepadButton.Home] = false; // XInput does not report the guide button
            _buttons[(int)GamepadButton.LeftStick] = (b & LeftThumb) != 0;
            _buttons[(int)GamepadButton.RightStick] = (b & RightThumb) != 0;

            // GLFW reports the d-pad as a hat, dropping opposite directions pressed together.
            bool up = (b & DPadUp) != 0, down = (b & DPadDown) != 0, left = (b & DPadLeft) != 0, right = (b & DPadRight) != 0;
            if (left && right) left = right = false;
            if (up && down) up = down = false;
            _buttons[(int)GamepadButton.DPadUp] = up;
            _buttons[(int)GamepadButton.DPadRight] = right;
            _buttons[(int)GamepadButton.DPadDown] = down;
            _buttons[(int)GamepadButton.DPadLeft] = left;
        }

        /// <inheritdoc />
        public bool IsButtonPressed(GamepadButton button)
        {
            int index = (int)button;
            return IsConnected && index >= 0 && index < _buttons.Length && _buttons[index];
        }

        /// <inheritdoc />
        public Float2 GetThumbstick(int index) => index is 0 or 1 && IsConnected
            ? new Float2(_axes[index * 2], _axes[index * 2 + 1])
            : Float2.Zero;

        /// <inheritdoc />
        public float GetTrigger(int index) => index is 0 or 1 && IsConnected ? _axes[4 + index] : 0f;

        /// <inheritdoc />
        public void SetVibration(float left, float right)
        {
            if (!IsConnected || s_setState == null) return;
            XInputVibration vibration = new()
            {
                LeftMotorSpeed = (ushort)(Math.Clamp(left, 0f, 1f) * ushort.MaxValue),
                RightMotorSpeed = (ushort)(Math.Clamp(right, 0f, 1f) * ushort.MaxValue),
            };
            s_setState(User, &vibration);
        }
    }
}
