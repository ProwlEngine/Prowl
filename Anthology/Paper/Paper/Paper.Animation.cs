// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Globalization;
using System.Runtime.CompilerServices;

using Prowl.Vector;

namespace Prowl.PaperUI;

public partial class Paper
{
    #region Animation Primitives

    // How close an Animate helper has to get before it lands on its target, so a settled value stops changing.
    private const float SettledEpsilon = 1e-3f;

    // Storage key prefixes are short on purpose > one hashtable lookup per call adds up.
    private const string AnimateBoolKey = "_pp_ab_";
    private const string AnimateFloatKey = "_pp_af_";
    private const string AnimateSpringKey = "_pp_as_";
    private const string OneShotKey = "_pp_os_";
    private const string AnimateColorKey = "_pp_ac_";
    private const string AnimateVec2Key = "_pp_av2_";
    private const string AnimateAngleKey = "_pp_an_";
    private const string StableForKey = "_pp_sf_";
    private const string ShakeKey = "_pp_sh_";

    // Composed animation keys are the same string every frame for a given call site, so memoize them
    // instead of rebuilding "prefix + callerLine.ToString()" (two string allocations) every call.
    private readonly System.Collections.Generic.Dictionary<(string prefix, int line), string> _animKeyCache = [];

    private string AnimKey(string prefix, string? id, int callerLine)
    {
        if (id != null) return prefix + id; // explicit id (loops/wrappers) - not cacheable by line
        (string prefix, int callerLine) k = (prefix, callerLine);
        if (!_animKeyCache.TryGetValue(k, out string? key))
        {
            key = prefix + callerLine.ToString(CultureInfo.InvariantCulture);
            _animKeyCache[k] = key;
        }
        return key;
    }

    /// <summary>
    /// Smoothly animates a 0..1 progress value toward 1 when <paramref name="target"/> is true and
    /// toward 0 when it is false, returning the eased value. State is stored on
    /// <see cref="CurrentParent"/>; if that element isn't recreated next frame, the storage is wiped
    /// automatically (so the animation resets when the element reappears).
    /// <para>
    /// Each call site gets its own slot via <see cref="CallerLineNumberAttribute"/>, so you can stack
    /// independent animations on a single element:
    /// <code>
    /// float hoverT   = gui.AnimateBool(IsHovered, 0.12f, Easing.SineInOut);
    /// float pressedT = gui.AnimateBool(IsActive,  0.06f);
    /// </code>
    /// If you call <c>AnimateBool</c> from inside a loop or a wrapper method that hides the call site,
    /// pass an explicit <paramref name="id"/> to keep slots distinct.
    /// </para>
    /// </summary>
    /// <param name="target">Direction to animate toward (true -> 1, false -> 0).</param>
    /// <param name="duration">Seconds to traverse 0 -> 1 (or 1 -> 0). 0 snaps instantly.</param>
    /// <param name="easing">Optional easing applied on read; null = linear. The underlying progress is
    /// stored linear, so reversing target produces a smooth reversal regardless of easing shape.</param>
    /// <param name="id">Optional explicit slot id for use inside loops or wrapper helpers.</param>
    /// <param name="callerLine">Call site line number, filled in by the compiler.</param>
    /// <returns>Eased 0..1 progress.</returns>
    public float AnimateBool(
        bool target,
        float duration = 0.2f,
        Func<float, float>? easing = null,
        string? id = null,
        [CallerLineNumber] int callerLine = 0)
    {
        string key = AnimKey(AnimateBoolKey, id, callerLine);
        float dir = target ? 1f : 0f;
        float stored = GetElementStorage<float>(key, float.NaN);
        float progress = float.IsNaN(stored) ? dir : stored;

        if (duration <= 0f)
        {
            progress = dir;
        }
        else if (DeltaTime > 0f)
        {
            float step = DeltaTime / duration;
            if (progress < dir) progress = Maths.Min(dir, progress + step);
            else if (progress > dir) progress = Maths.Max(dir, progress - step);
        }

        // A settled animation is left alone, saving the store.
        if (progress != stored) SetElementStorage(key, progress);
        return easing?.Invoke(progress) ?? progress;
    }

    /// <summary>
    /// Smoothly chases a continuously-changing numeric <paramref name="target"/> using frame-rate-
    /// independent exponential smoothing. Returns the current interpolated value. Higher
    /// <paramref name="speed"/> = faster catch-up (8 = ~99% within 0.5s).
    /// State is stored on <see cref="CurrentParent"/>.
    /// </summary>
    /// <remarks>
    /// Use for values that change every frame (cursor position, scroll offset, animated number readouts).
    /// For binary on/off transitions prefer <see cref="AnimateBool"/>.
    /// </remarks>
    public float AnimateFloat(
        float target,
        float speed = 8f,
        string? id = null,
        [CallerLineNumber] int callerLine = 0)
    {
        string key = AnimKey(AnimateFloatKey, id, callerLine);
        float stored = GetElementStorage<float>(key, float.NaN);
        float current = float.IsNaN(stored) ? target : stored;
        if (DeltaTime > 0f && speed > 0f)
        {
            float t = 1f - Maths.Exp(-speed * DeltaTime);
            current += (target - current) * t;
            if (MathF.Abs(target - current) <= SettledEpsilon) current = target;
        }
        if (current != stored) SetElementStorage(key, current);
        return current;
    }

    /// <summary>
    /// Spring-based chase toward <paramref name="target"/>. Maintains both position and velocity, so
    /// rapid target changes produce natural overshoot and settling. Returns the current position.
    /// </summary>
    /// <param name="target">Value to converge toward.</param>
    /// <param name="frequency">Oscillation frequency in Hz (higher = stiffer / faster response).</param>
    /// <param name="damping">0 = undamped (rings forever), 1 = critically damped (no overshoot),
    /// values in between produce decaying oscillation.</param>
    /// <param name="id">Optional explicit slot id for use inside loops or wrapper helpers.</param>
    /// <param name="callerLine">Call site line number, filled in by the compiler.</param>
    public float AnimateSpring(
        float target,
        float frequency = 6f,
        float damping = 0.7f,
        string? id = null,
        [CallerLineNumber] int callerLine = 0)
    {
        string key = AnimKey(AnimateSpringKey, id, callerLine);
        (float pos, float vel) state = GetElementStorage<(float pos, float vel)>(key, (target, 0f));

        if (DeltaTime > 0f && frequency > 0f)
        {
            float omega = frequency * Maths.PI * 2f;
            state = StepSpring(state.pos - target, state.vel, omega, damping, DeltaTime);
            state.pos += target;
            if (MathF.Abs(state.pos - target) <= SettledEpsilon && MathF.Abs(state.vel) <= SettledEpsilon)
                state = (target, 0f);
        }

        SetElementStorage(key, state);
        return state.pos;
    }

    // Exact solution of a damped spring after dt, so no step is long enough to make it unstable.
    private static (float offset, float vel) StepSpring(float offset, float vel, float omega, float damping, float dt)
    {
        float decay = damping * omega;
        float spread = 1f - damping * damping;
        float c, s;
        if (MathF.Abs(spread) < 1e-4f)
        {
            c = MathF.Exp(-decay * dt);
            s = c * dt;
        }
        else if (spread > 0f)
        {
            float rate = omega * MathF.Sqrt(spread);
            float envelope = MathF.Exp(-decay * dt);
            c = envelope * MathF.Cos(rate * dt);
            s = envelope * MathF.Sin(rate * dt) / rate;
        }
        else
        {
            float rate = omega * MathF.Sqrt(-spread);
            float slow = MathF.Exp((rate - decay) * dt), fast = MathF.Exp((-rate - decay) * dt);
            c = (slow + fast) * 0.5f;
            s = (slow - fast) * 0.5f / rate;
        }

        return (offset * c + (vel + decay * offset) * s, vel * c - (decay * vel + omega * omega * offset) * s);
    }

    /// <summary>
    /// One-shot 0..1 ramp: when <paramref name="trigger"/> goes from false to true, ramps from 0 to 1
    /// over <paramref name="duration"/> seconds and stays at 1 until released. Going false resets to 0.
    /// Useful for fire-once flash / pulse / shake effects.
    /// </summary>
    public float OneShot(
        bool trigger,
        float duration = 0.4f,
        Func<float, float>? easing = null,
        string? id = null,
        [CallerLineNumber] int callerLine = 0)
    {
        string key = AnimKey(OneShotKey, id, callerLine);
        (bool prev, float t) state = GetElementStorage<(bool prev, float t)>(key, (false, 0f));

        if (trigger && !state.prev) state.t = 0f;          // (re)start on rising edge
        if (!trigger) state.t = 0f;                        // reset on release
        else if (duration > 0f && state.t < 1f)
            state.t = Maths.Min(1f, state.t + DeltaTime / duration);

        state.prev = trigger;
        SetElementStorage(key, state);
        return easing?.Invoke(state.t) ?? state.t;
    }

    /// <summary> A continuously-cycling oscillator driven by Time that returns a smooth cosine pulse between 0 and 1 for the given period in seconds. </summary>
    public float Pulse(float period = 1.5f)
    {
        if (period <= 0f) return 0f;
        float phase = (float)(_time % period) / period;
        return 0.5f - 0.5f * Maths.Cos(phase * Maths.PI * 2f);
    }

    /// <summary> Per-channel exponential smoothing of R/G/B/A toward target, using the same frame-rate-independent algorithm as AnimateFloat. State is stored independently on CurrentParent for each call site. </summary>
    public Color AnimateColor(
        Color target,
        float speed = 8f,
        string? id = null,
        [CallerLineNumber] int callerLine = 0)
    {
        string key = AnimKey(AnimateColorKey, id, callerLine);
        Color current = GetElementStorage<Color>(key, target);
        if (DeltaTime > 0f && speed > 0f)
        {
            float t = 1f - Maths.Exp(-speed * DeltaTime);
            current = new Color(
                current.R + (target.R - current.R) * t,
                current.G + (target.G - current.G) * t,
                current.B + (target.B - current.B) * t,
                current.A + (target.A - current.A) * t);
            if (MathF.Abs(target.R - current.R) <= SettledEpsilon && MathF.Abs(target.G - current.G) <= SettledEpsilon
                && MathF.Abs(target.B - current.B) <= SettledEpsilon && MathF.Abs(target.A - current.A) <= SettledEpsilon)
                current = target;
        }
        SetElementStorage(key, current);
        return current;
    }

    /// <summary>
    /// 2-D variant of <see cref="AnimateFloat"/>. Useful for chasing positions, sizes, and other
    /// vector quantities.
    /// </summary>
    public Float2 AnimateVec2(
        Float2 target,
        float speed = 8f,
        string? id = null,
        [CallerLineNumber] int callerLine = 0)
    {
        string key = AnimKey(AnimateVec2Key, id, callerLine);
        Float2 current = GetElementStorage<Float2>(key, target);
        if (DeltaTime > 0f && speed > 0f)
        {
            float t = 1f - Maths.Exp(-speed * DeltaTime);
            current += (target - current) * t;
            if (MathF.Abs(target.X - current.X) <= SettledEpsilon && MathF.Abs(target.Y - current.Y) <= SettledEpsilon)
                current = target;
        }
        SetElementStorage(key, current);
        return current;
    }

    /// <summary> Angle (in degrees) variant of <see cref="AnimateFloat"/>, taking the shortest path around the circle so animating from 350° to 10° goes the short way (through 360°), not the long way. The returned value is the running angle and may drift outside [0, 360); apply <c>% 360f</c> if you need a normalized output. </summary>
    public float AnimateAngle(
        float targetDegrees,
        float speed = 8f,
        string? id = null,
        [CallerLineNumber] int callerLine = 0)
    {
        string key = AnimKey(AnimateAngleKey, id, callerLine);
        float current = GetElementStorage<float>(key, targetDegrees);
        if (DeltaTime > 0f && speed > 0f)
        {
            // Shortest angular distance: wrap diff into [-180, 180].
            float diff = ((targetDegrees - current) % 360f + 540f) % 360f - 180f;
            float t = 1f - Maths.Exp(-speed * DeltaTime);
            if (MathF.Abs(diff) > SettledEpsilon)
                current += diff * t;
        }
        SetElementStorage(key, current);
        return current;
    }

    /// Returns the number of seconds <paramref name="current"/> has held its current value. Resets to 0 the frame the value changes. Each call site gets its own independent timer, keyed by <paramref name="id"/> or caller line number.
    public float StableFor(
        bool current,
        string? id = null,
        [CallerLineNumber] int callerLine = 0)
    {
        string key = AnimKey(StableForKey, id, callerLine);
        (bool last, float t) state = GetElementStorage<(bool last, float t)>(key, (current, 0f));
        if (state.last == current)
            state.t += DeltaTime;
        else
            state.t = 0f;
        state.last = current;
        SetElementStorage(key, state);
        return state.t;
    }

    /// <summary>
    /// Rising-edge shake: when <paramref name="trigger"/> goes from false to true, kicks an internal
    /// amplitude to 1 which then decays exponentially. Returns a 2-D offset suitable for adding to a
    /// translate / position. Apply repeatedly each frame on the same element to drive the shake.
    /// </summary>
    /// <param name="trigger">Rising edge fires the shake.</param>
    /// <param name="intensity">Peak displacement in pixels.</param>
    /// <param name="decay">Higher = shake fades faster (units of 1/sec; 6 ≈ ~0.5s tail).</param>
    /// <param name="frequency">How fast the shake oscillates (Hz-ish; 30 = quick chatter).</param>
    /// <param name="id">Optional explicit slot id for use inside loops or wrapper helpers.</param>
    /// <param name="callerLine">Call site line number, filled in by the compiler.</param>
    public Float2 Shake(
        bool trigger,
        float intensity = 4f,
        float decay = 6f,
        float frequency = 30f,
        string? id = null,
        [CallerLineNumber] int callerLine = 0)
    {
        string key = AnimKey(ShakeKey, id, callerLine);
        (bool prev, float amp) state = GetElementStorage<(bool prev, float amp)>(key, (false, 0f));

        if (trigger && !state.prev) state.amp = 1f;
        if (DeltaTime > 0f) state.amp *= Maths.Exp(-decay * DeltaTime);
        state.prev = trigger;
        SetElementStorage(key, state);

        if (state.amp < 0.001f) return Float2.Zero;
        double phase = _time * frequency;
        return new Float2(
            (float)Math.Sin(phase * 1.13) * state.amp * intensity,
            (float)Math.Cos(phase * 0.97) * state.amp * intensity);
    }

    #endregion
}
