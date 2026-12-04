// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Threading;

using Prowl.Ember;
using Prowl.Vector;

using Silk.NET.SDL;

namespace Prowl.Runtime;

/// <summary>
/// Gamepads read straight from SDL's game controller API, each in a slot it keeps while connected.
/// </summary>
/// <remarks>
/// Silk's SDL gamepads are not used: they never forget a disconnected pad, so a stale one can report the
/// state of whichever pad took over its device index, and their rumble speeds are miscalculated.
/// <para>
/// SDL ignores pad input while the window is unfocused (SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS is left at its
/// default), which is what both games and the editor want.
/// </para>
/// </remarks>
internal sealed unsafe class SdlGamepads : IDisposable
{
    // SDL caps a single rumble request at about 65 seconds, so a held vibration is renewed well before then.
    private const uint RumbleDurationMs = 0xFFFF;
    private const long RumbleRenewMs = 30_000;

    private static readonly GameControllerButton[] s_buttonMap = BuildButtonMap();

    private sealed class Pad
    {
        [ReloadIgnore] public GameController* Controller;
        public int InstanceId;
        public readonly bool[] Now = new bool[s_buttonMap.Length];
        public readonly bool[] Was = new bool[s_buttonMap.Length];
        public ushort LowRumble, HighRumble;
        public long RumbleSentAt;
    }

    private readonly Sdl _sdl;

    // Index is the slot. A disconnected pad's slot is null until another pad takes it.
    private readonly List<Pad?> _slots = [];

    // Connections and disconnections seen by HandleEvent, applied by the next Update. Locked, since they are written
    // from SDL's event watch.
    private readonly Lock _pendingLock = new();
    private bool _pendingConnect = true;
    private readonly List<int> _pendingDisconnects = [];

    /// <summary>Creates an empty set of slots. The pads already connected are picked up by the first <see cref="Update"/>.</summary>
    /// <param name="sdl">The initialized SDL API.</param>
    public SdlGamepads(Sdl sdl)
    {
        _sdl = sdl;
    }

    /// <summary>Notes gamepads connecting and disconnecting, for the next <see cref="Update"/> to apply.</summary>
    /// <param name="sdlEvent">The event SDL is pushing. Events other than gamepad connections are ignored.</param>
    public void HandleEvent(Event* sdlEvent)
    {
        // Pads are opened and closed by Update, not here, since this runs while SDL is in the middle of pushing an event.
        if (sdlEvent->Type == (uint)EventType.Controllerdeviceadded)
        {
            // The event names the device by index, which shifts as devices come and go, so Update looks for new pads
            // by instance ID instead.
            lock (_pendingLock) _pendingConnect = true;
        }
        else if (sdlEvent->Type == (uint)EventType.Controllerdeviceremoved)
        {
            lock (_pendingLock) _pendingDisconnects.Add(sdlEvent->Cdevice.Which);
        }
    }

    /// <summary>Gets the number of slots, connected or not.</summary>
    public int SlotCount => _slots.Count;

    /// <summary>Gets the number of connected gamepads.</summary>
    public int ConnectedCount
    {
        get
        {
            int count = 0;
            foreach (Pad? pad in _slots)
                if (pad != null) count++;
            return count;
        }
    }

    /// <summary>Returns whether a gamepad is connected in the given slot.</summary>
    /// <param name="slot">The slot. Out-of-range values return <c>false</c>.</param>
    /// <returns><c>true</c> if a gamepad is connected in that slot; otherwise <c>false</c>.</returns>
    public bool IsConnected(int slot) => Get(slot) != null;

    /// <summary>
    /// Drops disconnected pads, gives newly connected ones a slot, and samples every pad's buttons. Call once per
    /// frame, after events have been processed.
    /// </summary>
    public void Update()
    {
        bool connect;
        int[] disconnects;
        lock (_pendingLock)
        {
            connect = _pendingConnect;
            _pendingConnect = false;
            disconnects = _pendingDisconnects.Count == 0 ? [] : [.. _pendingDisconnects];
            _pendingDisconnects.Clear();
        }

        foreach (int instanceId in disconnects)
        {
            int slot = FindByInstance(instanceId);
            if (slot < 0) continue;
            _sdl.GameControllerClose(_slots[slot]!.Controller);
            _slots[slot] = null;
        }

        if (connect)
            OpenNewPads();

        long now = Environment.TickCount64;
        foreach (Pad? pad in _slots)
        {
            if (pad == null) continue;
            for (int i = 0; i < s_buttonMap.Length; i++)
            {
                pad.Was[i] = pad.Now[i];
                pad.Now[i] = s_buttonMap[i] != GameControllerButton.Invalid
                    && _sdl.GameControllerGetButton(pad.Controller, s_buttonMap[i]) != 0;
            }

            if ((pad.LowRumble != 0 || pad.HighRumble != 0) && now - pad.RumbleSentAt >= RumbleRenewMs)
                SendRumble(pad);
        }
    }

    /// <summary>Returns whether a button is held, as of the last <see cref="Update"/>.</summary>
    /// <param name="slot">The gamepad slot.</param>
    /// <param name="button">The button.</param>
    /// <returns><c>true</c> if the pad is connected and the button is held; otherwise <c>false</c>.</returns>
    public bool GetButton(int slot, GamepadButton button)
        => Get(slot) is { } pad && IsMapped(button) && pad.Now[(int)button];

    /// <summary>Returns whether a button went down in the last <see cref="Update"/>.</summary>
    /// <param name="slot">The gamepad slot.</param>
    /// <param name="button">The button.</param>
    /// <returns><c>true</c> if the pad is connected and the button was just pressed; otherwise <c>false</c>.</returns>
    public bool GetButtonDown(int slot, GamepadButton button)
        => Get(slot) is { } pad && IsMapped(button) && pad.Now[(int)button] && !pad.Was[(int)button];

    /// <summary>Returns whether a button was released in the last <see cref="Update"/>.</summary>
    /// <param name="slot">The gamepad slot.</param>
    /// <param name="button">The button.</param>
    /// <returns><c>true</c> if the pad is connected and the button was just released; otherwise <c>false</c>.</returns>
    public bool GetButtonUp(int slot, GamepadButton button)
        => Get(slot) is { } pad && IsMapped(button) && !pad.Now[(int)button] && pad.Was[(int)button];

    /// <summary>Returns a stick's position, each axis from -1 to 1, with positive X right and positive Y down.</summary>
    /// <param name="slot">The gamepad slot.</param>
    /// <param name="stick">0 for the left stick, 1 for the right.</param>
    /// <returns>The stick position, or zero if the pad is not connected or has no such stick.</returns>
    public Float2 GetStick(int slot, int stick)
    {
        if (Get(slot) is not { } pad || stick is < 0 or > 1) return Float2.Zero;
        GameControllerAxis x = stick == 0 ? GameControllerAxis.Leftx : GameControllerAxis.Rightx;
        GameControllerAxis y = stick == 0 ? GameControllerAxis.Lefty : GameControllerAxis.Righty;
        return new Float2(Normalize(_sdl.GameControllerGetAxis(pad.Controller, x)), Normalize(_sdl.GameControllerGetAxis(pad.Controller, y)));
    }

    /// <summary>Returns how far a trigger is pressed, from 0 (released) to 1 (fully pressed).</summary>
    /// <param name="slot">The gamepad slot.</param>
    /// <param name="trigger">0 for the left trigger, 1 for the right.</param>
    /// <returns>The trigger position, or zero if the pad is not connected or has no such trigger.</returns>
    public float GetTrigger(int slot, int trigger)
    {
        if (Get(slot) is not { } pad || trigger is < 0 or > 1) return 0f;
        GameControllerAxis axis = trigger == 0 ? GameControllerAxis.Triggerleft : GameControllerAxis.Triggerright;
        return Math.Max(0f, Normalize(_sdl.GameControllerGetAxis(pad.Controller, axis)));
    }

    /// <summary>Sets a pad's motor speeds, which last until changed. Does nothing for an empty slot.</summary>
    /// <param name="slot">The gamepad slot.</param>
    /// <param name="lowFrequency">The left, low-frequency motor's speed, from 0 to 1.</param>
    /// <param name="highFrequency">The right, high-frequency motor's speed, from 0 to 1.</param>
    public void SetVibration(int slot, float lowFrequency, float highFrequency)
    {
        if (Get(slot) is not { } pad) return;
        pad.LowRumble = ToMotorSpeed(lowFrequency);
        pad.HighRumble = ToMotorSpeed(highFrequency);
        SendRumble(pad);
    }

    /// <summary>Closes every open gamepad.</summary>
    public void Dispose()
    {
        foreach (Pad? pad in _slots)
            if (pad != null) _sdl.GameControllerClose(pad.Controller);
        _slots.Clear();
    }

    /// <summary>Opens every connected gamepad that doesn't have a slot yet, and gives it one.</summary>
    private void OpenNewPads()
    {
        int devices = _sdl.NumJoysticks();
        for (int device = 0; device < devices; device++)
        {
            if (_sdl.IsGameController(device) != SdlBool.True) continue;
            int instanceId = _sdl.JoystickGetDeviceInstanceID(device);
            if (instanceId < 0 || FindByInstance(instanceId) >= 0) continue;

            GameController* controller = _sdl.GameControllerOpen(device);
            if (controller == null) continue;
            Claim(new Pad { Controller = controller, InstanceId = instanceId });
        }
    }

    private Pad? Get(int slot) => slot >= 0 && slot < _slots.Count ? _slots[slot] : null;

    private static bool IsMapped(GamepadButton button) => button >= 0 && (int)button < s_buttonMap.Length;

    /// <summary>Puts a pad in the lowest free slot, adding a slot if none is free.</summary>
    private void Claim(Pad pad)
    {
        int free = _slots.IndexOf(null);
        if (free >= 0) _slots[free] = pad;
        else _slots.Add(pad);
    }

    private int FindByInstance(int instanceId)
    {
        for (int slot = 0; slot < _slots.Count; slot++)
            if (_slots[slot]?.InstanceId == instanceId) return slot;
        return -1;
    }

    private void SendRumble(Pad pad)
    {
        _sdl.GameControllerRumble(pad.Controller, pad.LowRumble, pad.HighRumble, RumbleDurationMs);
        pad.RumbleSentAt = Environment.TickCount64;
    }

    // SDL axes run from -32768 to 32767, so the far negative end is clamped to keep the range symmetric.
    private static float Normalize(short value) => Math.Max(-1f, value / 32767f);

    private static ushort ToMotorSpeed(float speed) => (ushort)(Math.Clamp(speed, 0f, 1f) * ushort.MaxValue);

    /// <summary>Maps each <see cref="GamepadButton"/>, by value, to SDL's button in the same position.</summary>
    private static GameControllerButton[] BuildButtonMap()
    {
        var map = new GameControllerButton[(int)GamepadButton.DPadLeft + 1];
        Array.Fill(map, GameControllerButton.Invalid);
        map[(int)GamepadButton.A] = GameControllerButton.A;
        map[(int)GamepadButton.B] = GameControllerButton.B;
        map[(int)GamepadButton.X] = GameControllerButton.X;
        map[(int)GamepadButton.Y] = GameControllerButton.Y;
        map[(int)GamepadButton.LeftBumper] = GameControllerButton.Leftshoulder;
        map[(int)GamepadButton.RightBumper] = GameControllerButton.Rightshoulder;
        map[(int)GamepadButton.Back] = GameControllerButton.Back;
        map[(int)GamepadButton.Start] = GameControllerButton.Start;
        map[(int)GamepadButton.Home] = GameControllerButton.Guide;
        map[(int)GamepadButton.LeftStick] = GameControllerButton.Leftstick;
        map[(int)GamepadButton.RightStick] = GameControllerButton.Rightstick;
        map[(int)GamepadButton.DPadUp] = GameControllerButton.DpadUp;
        map[(int)GamepadButton.DPadRight] = GameControllerButton.DpadRight;
        map[(int)GamepadButton.DPadDown] = GameControllerButton.DpadDown;
        map[(int)GamepadButton.DPadLeft] = GameControllerButton.DpadLeft;
        return map;
    }
}
