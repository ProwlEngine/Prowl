using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Editor.GUI;

/// <summary>
/// Input handler for play mode that only forwards keyboard/mouse input
/// when the Game View panel is hovered AND gameplay code is executing.
/// Editor code (camera, gizmos, UI) always gets full input.
/// Gamepads always pass through.
/// Wraps the real DefaultInputHandler underneath.
/// </summary>
public class GameViewInputHandler : IInputHandler
{
    private readonly IInputHandler _real;

    // Static so a shortcut that enters play is suppressed before this wrapper exists. Hidden from everyone,
    // editor included, until released: the editor only cares about the next press, which needs a release first.
    private static readonly HashSet<KeyCode> s_suppressedKeys = [];
    private static readonly KeyCode[] s_keyCodes = [.. Enum.GetValues<KeyCode>().Distinct()];

    internal static void SuppressKeyUntilRelease(KeyCode key) => s_suppressedKeys.Add(key);

    // On leaving play, so nothing carries over into the next session.
    internal static void ClearSuppressedKeys() => s_suppressedKeys.Clear();

    // Called each frame from BeginGui, after the window samples input. Keeps the release edge hidden too,
    // since the next Update reads the same cached state.
    internal void UpdateSuppressedKeys()
        => s_suppressedKeys.RemoveWhere(key => !_real.GetKey(key) && !_real.GetKeyUp(key));

    /// <summary>
    /// Set to true each frame by GameViewPanel when it's hovered.
    /// Reset to false at the start of each frame.
    /// </summary>
    public static bool IsGameViewFocused { get; set; }

    /// <summary>
    /// The Game View's mapping from window space into the game render-target's pixel space, published each
    /// frame by GameViewPanel. While gameplay is executing in the editor, MousePosition/PrevMousePosition are
    /// reported in this render-target space (which matches Camera.PixelWidth/PixelHeight) instead of raw window
    /// space, so gameplay picking (Camera.ScreenPointToRay etc.) behaves like a standalone build. Null when
    /// there is no valid game viewport.
    /// </summary>
    public static GameViewport? Viewport { get; set; }

    /// <summary> Describes the mapping from window coordinates to the game render-target pixel space, published each frame by GameViewPanel. </summary>
    public readonly struct GameViewport
    {
        /// <summary> Top-left corner of the letterboxed display rectangle, in window coordinates. </summary>
        public readonly Float2 DisplayOrigin; // top-left of the letterboxed display rect, window coords
        /// <summary> Size of the display rectangle, in window coordinates. </summary>
        public readonly Float2 DisplaySize;   // size of the display rect, window coords
        /// <summary> Render-target pixel size, matching Camera.PixelWidth and Camera.PixelHeight. </summary>
        public readonly Int2 RenderSize;      // render-target pixel size (== Camera.PixelWidth/PixelHeight)

        public GameViewport(Float2 displayOrigin, Float2 displaySize, Int2 renderSize)
        {
            DisplayOrigin = displayOrigin;
            DisplaySize = displaySize;
            RenderSize = renderSize;
        }
    }

    private static bool ShouldFilter => Runtime.Application.IsGameplayExecuting && !IsGameViewFocused;

    private static bool TryGetViewport(out GameViewport vp)
    {
        if (Runtime.Application.IsGameplayExecuting && Viewport is { } v && v.DisplaySize.X > 0 && v.DisplaySize.Y > 0)
        {
            vp = v;
            return true;
        }
        vp = default;
        return false;
    }

    // Remap a window-space cursor position into the game render-target's pixel space while gameplay runs, so
    // scripts reading Input.MousePosition get coordinates consistent with Camera.PixelWidth/Height. Outside
    // gameplay execution (editor camera/gizmos/panels) the raw window position passes through unchanged.
    private static Int2 ToViewport(Int2 windowPos)
    {
        if (!TryGetViewport(out GameViewport vp)) return windowPos;
        Float2 mapped = ToViewport(new Float2(windowPos.X, windowPos.Y), vp);
        return new Int2((int)MathF.Round(mapped.X), (int)MathF.Round(mapped.Y));
    }

    private static Float2 ToViewport(Float2 windowPos, in GameViewport vp) => new(
        (windowPos.X - vp.DisplayOrigin.X) * (vp.RenderSize.X / vp.DisplaySize.X),
        (windowPos.Y - vp.DisplayOrigin.Y) * (vp.RenderSize.Y / vp.DisplaySize.Y));

    // Inverse of ToViewport, so warping the cursor takes coordinates in the same space reads report.
    private static Int2 FromViewport(Int2 viewportPos)
    {
        if (!TryGetViewport(out GameViewport vp)) return viewportPos;
        float x = viewportPos.X * (vp.DisplaySize.X / vp.RenderSize.X) + vp.DisplayOrigin.X;
        float y = viewportPos.Y * (vp.DisplaySize.Y / vp.RenderSize.Y) + vp.DisplayOrigin.Y;
        return new Int2((int)MathF.Round(x), (int)MathF.Round(y));
    }

    public GameViewInputHandler(IInputHandler realHandler)
    {
        _real = realHandler;
    }

    // Clipboard always works
    public string Clipboard
    {
        get => _real.Clipboard;
        set => _real.Clipboard = value;
    }

    // Keyboard filtered only during gameplay execution outside game view. Simulated input reaches gameplay either way.
    public bool IsAnyKeyDown => (!ShouldFilter && HasPhysicalKey) || SimulatedInput.AnyKey;
    private bool HasPhysicalKey => s_suppressedKeys.Count > 0
        ? s_keyCodes.Any(key => !s_suppressedKeys.Contains(key) && _real.GetKey(key))
        : _real.IsAnyKeyDown;
    // Typed characters don't say which key made them, so drop them all while a shortcut key is held. Otherwise a
    // shortcut rebound to a key that types (Space, a letter) still types into gameplay UI, key repeats included.
    public char? GetPressedChar() => ShouldFilter || s_suppressedKeys.Count > 0 ? null : _real.GetPressedChar();
    public string InputString => ShouldFilter || s_suppressedKeys.Count > 0 ? string.Empty : _real.InputString;
    public bool GetKey(KeyCode key) => (!ShouldFilter && !s_suppressedKeys.Contains(key) && _real.GetKey(key)) || SimulatedInput.GetKey(key);
    public bool GetKeyDown(KeyCode key) => (!ShouldFilter && !s_suppressedKeys.Contains(key) && _real.GetKeyDown(key)) || SimulatedInput.GetKeyDown(key);
    public bool GetKeyUp(KeyCode key) => (!ShouldFilter && !s_suppressedKeys.Contains(key) && _real.GetKeyUp(key)) || SimulatedInput.GetKeyUp(key);

    public Int2 MapWindowPosition(Int2 windowPos) => ToViewport(windowPos);

    // Mouse filtered only during gameplay execution outside game view
    public Int2 PrevMousePosition => SimulatedInput.Pointer ?? ToViewport(_real.PrevMousePosition);
    public Int2 MousePosition
    {
        get => SimulatedInput.Pointer ?? ToViewport(_real.MousePosition);
        set => _real.MousePosition = FromViewport(value);
    }
    public Float2 MouseDelta
    {
        get
        {
            Float2 simulated = SimulatedInput.MouseDelta;
            if (ShouldFilter) return simulated;
            Float2 delta = _real.MouseDelta;
            if (TryGetViewport(out GameViewport vp))
                delta = new Float2(delta.X * (vp.RenderSize.X / vp.DisplaySize.X), delta.Y * (vp.RenderSize.Y / vp.DisplaySize.Y));
            return delta + simulated;
        }
    }
    public float MouseWheelDelta => (ShouldFilter ? 0f : _real.MouseWheelDelta) + SimulatedInput.WheelDelta.Y;
    public float MouseWheelDeltaX => (ShouldFilter ? 0f : _real.MouseWheelDeltaX) + SimulatedInput.WheelDelta.X;
    public bool GetMouseButton(int button) => (!ShouldFilter && _real.GetMouseButton(button)) || SimulatedInput.GetMouseButton(button);
    public bool GetMouseButtonDown(int button) => (!ShouldFilter && _real.GetMouseButtonDown(button)) || SimulatedInput.GetMouseButtonDown(button);
    public bool GetMouseButtonUp(int button) => (!ShouldFilter && _real.GetMouseButtonUp(button)) || SimulatedInput.GetMouseButtonUp(button);

    // The Game View only counts as hovered a few frames after a finger lands on it, as there is no hover before a touch.
    // Until then the finger waits here.
    private const int MaxTouchWait = 4;
    private record struct WaitingTouch(Touch Touch, int Frames);
    private readonly List<WaitingTouch> _waitingTouches = [];
    private readonly TouchStates _gameTouches = new();

    // Called each frame from BeginGui, after the window samples input.
    internal void UpdateTouches()
    {
        for (int i = 0; i < _real.TouchCount; i++)
        {
            Touch touch = _real.GetTouch(i);
            if (touch.Phase == TouchPhase.Began) _waitingTouches.Add(new WaitingTouch(touch, 0));
            else if (touch.Phase == TouchPhase.Ended) _gameTouches.Up(touch.Id, touch.Position);
            else _gameTouches.Move(touch.Id, touch.Position);
        }

        for (int i = _waitingTouches.Count - 1; i >= 0; i--)
        {
            (Touch touch, int frames) = _waitingTouches[i];
            for (int real = 0; real < _real.TouchCount; real++)
                if (_real.GetTouch(real).Id == touch.Id) touch = _real.GetTouch(real);

            if (IsGameViewFocused)
            {
                _gameTouches.Down(touch.Id, touch.StartPosition);
                if (touch.Phase == TouchPhase.Ended) _gameTouches.Up(touch.Id, touch.Position);
                _waitingTouches.RemoveAt(i);
            }
            else if (frames >= MaxTouchWait) _waitingTouches.RemoveAt(i);
            else _waitingTouches[i] = new WaitingTouch(touch, frames + 1);
        }

        _gameTouches.Update();
    }

    // Gameplay sees the fingers that landed on the game view, wherever they go after, in its own space.
    public int TouchCount => Runtime.Application.IsGameplayExecuting ? _gameTouches.Count : _real.TouchCount;
    public Touch GetTouch(int index)
    {
        Touch touch = Runtime.Application.IsGameplayExecuting ? _gameTouches[index] : _real.GetTouch(index);
        if (!TryGetViewport(out GameViewport vp)) return touch;
        return touch with
        {
            Position = ToViewport(touch.Position, vp),
            PreviousPosition = ToViewport(touch.PreviousPosition, vp),
            StartPosition = ToViewport(touch.StartPosition, vp),
        };
    }
    public bool IsMouseFromTouch => _real.IsMouseFromTouch && SimulatedInput.Pointer == null;

    public void ApplyCursorState(bool visible, CursorLockMode mode)
    {
        _real.ApplyCursorState(visible, mode);
    }

    public void SetCursorShape(PaperCursor shape, int miceIndex = 0)
    {
        _real.SetCursorShape(shape, miceIndex);
    }

    // Events always forward (editor needs these for its own input processing)
    public event Action<KeyCode, bool> OnKeyEvent
    {
        add => _real.OnKeyEvent += value;
        remove => _real.OnKeyEvent -= value;
    }
    public event Action<MouseButton, float, float, bool, bool> OnMouseEvent
    {
        add => _real.OnMouseEvent += value;
        remove => _real.OnMouseEvent -= value;
    }

    // Gamepads always pass through (physical controllers work regardless of focus)
    public int GetGamepadCount() => _real.GetGamepadCount();
    public int GetGamepadSlotCount() => _real.GetGamepadSlotCount();
    public bool IsGamepadConnected(int gamepadIndex) => _real.IsGamepadConnected(gamepadIndex);
    public bool GetGamepadButton(int gamepadIndex, GamepadButton button) => _real.GetGamepadButton(gamepadIndex, button);
    public bool GetGamepadButtonDown(int gamepadIndex, GamepadButton button) => _real.GetGamepadButtonDown(gamepadIndex, button);
    public bool GetGamepadButtonUp(int gamepadIndex, GamepadButton button) => _real.GetGamepadButtonUp(gamepadIndex, button);
    public Float2 GetGamepadAxis(int gamepadIndex, int axisIndex) => _real.GetGamepadAxis(gamepadIndex, axisIndex);
    public float GetGamepadTrigger(int gamepadIndex, int triggerIndex) => _real.GetGamepadTrigger(gamepadIndex, triggerIndex);
    public void SetGamepadVibration(int gamepadIndex, float leftMotor, float rightMotor) => _real.SetGamepadVibration(gamepadIndex, leftMotor, rightMotor);
}

/// <summary>
/// Input pressed on the player's behalf, such as by the CLI, merged into what gameplay reads in play mode. A key or
/// button is held for a time, reading down on the first frame gameplay sees it and up on the first frame after release.
/// </summary>
public static class SimulatedInput
{
    /// <summary> One simulated press, wheel turn or look, for whoever asked for it to follow. </summary>
    public sealed class Hold
    {
        internal TimeSpan ReleaseAt { get; init; }
        internal long StartFrame { get; set; }
        internal long DownFrame { get; set; } = -1;
        internal long UpFrame { get; set; } = -1;
        internal bool Released { get; set; }
        internal bool DownReachedUI { get; set; }
        internal Float2 Delta { get; set; }

        /// <summary> Whether it is over, be it played out, given up on, cleared or replaced by a newer one. </summary>
        public bool Finished { get; internal set; }

        /// <summary> Whether the game's UI was fed all of it: a press and its release, or a wheel turn. Scripts reading it do not count. </summary>
        public bool ReachedUI { get; internal set; }
    }

    // How long past its time something waits for gameplay to read it, which a paused game never does.
    private static readonly TimeSpan s_unreadTimeout = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<KeyCode, Hold> s_keys = [];
    private static readonly Dictionary<int, Hold> s_buttons = [];
    private static readonly Stopwatch s_clock = Stopwatch.StartNew();
    private static readonly Lock s_lock = new();
    private static Hold? s_look;
    private static Hold? s_wheel;
    private static Int2 s_pointer;

    public static Hold Press(KeyCode key, double seconds)
    {
        lock (s_lock)
        {
            if (s_keys.TryGetValue(key, out Hold? replaced)) replaced.Finished = true;
            return s_keys[key] = NewHold(seconds);
        }
    }

    /// <summary>
    /// Presses a mouse button. With a position, in game render pixels, the pointer moves there first and the button
    /// goes down two frames later, so UI sees the hover before the press as it would from a real mouse.
    /// </summary>
    public static Hold PressButton(int button, double seconds, Int2? position = null)
    {
        lock (s_lock)
        {
            if (s_buttons.TryGetValue(button, out Hold? replaced)) replaced.Finished = true;
            Hold hold = s_buttons[button] = NewHold(seconds);
            if (position is { } at) MovePointer(hold, at);
            return hold;
        }
    }

    /// <summary>
    /// Turns the wheel for one frame with the pointer at a position, in game render pixels. As with a click, the
    /// pointer moves there two frames ahead.
    /// </summary>
    /// <param name="delta">Wheel clicks, sideways and vertical. Positive scrolls toward the start of the content.</param>
    /// <param name="position">Where the pointer is while the wheel turns.</param>
    public static Hold Scroll(Float2 delta, Int2 position)
    {
        lock (s_lock)
        {
            if (s_wheel != null) s_wheel.Finished = true;
            s_wheel = NewHold(0);
            s_wheel.Delta = delta;
            MovePointer(s_wheel, position);
            return s_wheel;
        }
    }

    private static Hold NewHold(double seconds) => new() { ReleaseAt = s_clock.Elapsed + TimeSpan.FromSeconds(seconds) };

    // The hold starts once UI has seen the pointer hover there.
    private static void MovePointer(Hold hold, Int2 position)
    {
        s_pointer = position;
        hold.StartFrame = Time.FrameCount + 2;
    }

    /// <summary> How far the wheel turned this frame, sideways and vertical. </summary>
    public static Float2 WheelDelta
    {
        get
        {
            if (!Gameplay) return Float2.Zero;
            lock (s_lock) return s_wheel is { } wheel && IsDownFrame(wheel) ? wheel.Delta : Float2.Zero;
        }
    }

    /// <summary> Where a simulated click or scroll is, in game render pixels, while one is in progress and gameplay is reading. </summary>
    public static Int2? Pointer
    {
        get
        {
            if (!Gameplay) return null;
            lock (s_lock) return AimedInputPending ? s_pointer : null;
        }
    }

    /// <summary> Whether a click or scroll the pointer was moved for has yet to play out. Another one would move it away. </summary>
    public static bool AimedInputPending
    {
        get
        {
            lock (s_lock)
            {
                if (s_wheel != null) return true;
                foreach (Hold hold in s_buttons.Values)
                    if (hold.StartFrame > 0) return true;
                return false;
            }
        }
    }

    /// <summary> Notes that the game's UI has handled this frame's input. The game view calls it after each UI frame it fed. </summary>
    internal static void MarkReachedUI()
    {
        long frame = Time.FrameCount;
        lock (s_lock)
        {
            foreach (Hold hold in s_buttons.Values)
            {
                if (hold.DownFrame == frame) hold.DownReachedUI = true;
                if (hold.UpFrame == frame) hold.ReachedUI = hold.DownReachedUI;
            }
            if (s_wheel is { } wheel && wheel.DownFrame == frame) wheel.ReachedUI = true;
        }
    }

    /// <summary> Adds a mouse movement every frame until the time is up, as turning a camera would. </summary>
    public static Hold Look(Float2 deltaPerFrame, double seconds)
    {
        lock (s_lock)
        {
            if (s_look != null) s_look.Finished = true;
            s_look = NewHold(seconds);
            s_look.Delta = deltaPerFrame;
            return s_look;
        }
    }

    public static void Clear()
    {
        lock (s_lock)
        {
            foreach (Hold hold in s_keys.Values) hold.Finished = true;
            foreach (Hold hold in s_buttons.Values) hold.Finished = true;
            if (s_wheel != null) s_wheel.Finished = true;
            if (s_look != null) s_look.Finished = true;
            s_keys.Clear();
            s_buttons.Clear();
            s_wheel = null;
            s_look = null;
        }
    }

    /// <summary> Whether anything is still held or moving. </summary>
    public static bool Busy
    {
        get { lock (s_lock) return s_keys.Count > 0 || s_buttons.Count > 0 || s_wheel != null || s_look != null; }
    }

    /// <summary> Releases holds whose time is up and forgets finished ones and those nothing reads. Called once per editor frame. </summary>
    public static void Tick()
    {
        if (!Application.IsPlaying)
        {
            Clear();
            return;
        }

        lock (s_lock)
        {
            Tick(s_keys);
            Tick(s_buttons);
            if (s_wheel is { } wheel && TryEnd(wheel, wheel.DownFrame)) s_wheel = null;
            if (s_look is { } look && s_clock.Elapsed >= look.ReleaseAt)
            {
                look.Finished = true;
                s_look = null;
            }
        }
    }

    private static void Tick<T>(Dictionary<T, Hold> holds) where T : notnull
    {
        long frame = Time.FrameCount;
        var done = new List<T>();
        foreach ((T? key, Hold? hold) in holds)
        {
            if (!hold.Released && s_clock.Elapsed >= hold.ReleaseAt && hold.DownFrame >= 0 && frame > hold.DownFrame) hold.Released = true;
            if (TryEnd(hold, hold.UpFrame)) done.Add(key);
        }
        foreach (T key in done) holds.Remove(key);
    }

    // Ends a hold once the frame gameplay saw the last of it has passed, or once it has gone unread for too long.
    private static bool TryEnd(Hold hold, long lastFrame)
    {
        hold.Finished = (lastFrame >= 0 && Time.FrameCount > lastFrame) || s_clock.Elapsed > hold.ReleaseAt + s_unreadTimeout;
        return hold.Finished;
    }

    private static bool Gameplay => Application.IsPlaying && Application.IsGameplayExecuting;

    public static bool AnyKey
    {
        get
        {
            if (!Gameplay) return false;
            lock (s_lock) return s_keys.Values.Any(h => !h.Released);
        }
    }

    public static bool GetKey(KeyCode key) => Held(s_keys, key);
    public static bool GetKeyDown(KeyCode key) => Down(s_keys, key);
    public static bool GetKeyUp(KeyCode key) => Up(s_keys, key);
    public static bool GetMouseButton(int button) => Held(s_buttons, button);
    public static bool GetMouseButtonDown(int button) => Down(s_buttons, button);
    public static bool GetMouseButtonUp(int button) => Up(s_buttons, button);

    public static Float2 MouseDelta
    {
        get
        {
            if (!Gameplay) return Float2.Zero;
            lock (s_lock) return s_look is { } look && s_clock.Elapsed < look.ReleaseAt ? look.Delta : Float2.Zero;
        }
    }

    private static bool Held<T>(Dictionary<T, Hold> holds, T key) where T : notnull
    {
        if (!Gameplay) return false;
        lock (s_lock)
        {
            if (!holds.TryGetValue(key, out Hold? hold) || Time.FrameCount < hold.StartFrame) return false;
            if (hold.DownFrame < 0) hold.DownFrame = Time.FrameCount;
            if (hold.Released && hold.UpFrame < 0) hold.UpFrame = Time.FrameCount;
            return !hold.Released;
        }
    }

    private static bool Down<T>(Dictionary<T, Hold> holds, T key) where T : notnull
    {
        if (!Gameplay) return false;
        lock (s_lock) return holds.TryGetValue(key, out Hold? hold) && IsDownFrame(hold);
    }

    // Whether this is the first frame gameplay sees the hold, which the first read of it decides.
    private static bool IsDownFrame(Hold hold)
    {
        if (Time.FrameCount < hold.StartFrame) return false;
        if (hold.DownFrame < 0) hold.DownFrame = Time.FrameCount;
        return hold.DownFrame == Time.FrameCount;
    }

    private static bool Up<T>(Dictionary<T, Hold> holds, T key) where T : notnull
    {
        if (!Gameplay) return false;
        lock (s_lock)
        {
            if (!holds.TryGetValue(key, out Hold? hold) || !hold.Released) return false;
            if (hold.UpFrame < 0) hold.UpFrame = Time.FrameCount;
            return hold.UpFrame == Time.FrameCount;
        }
    }
}
