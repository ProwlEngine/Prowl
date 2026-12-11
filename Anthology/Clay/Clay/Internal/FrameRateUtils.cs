// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Clay.Intermediate;

namespace Prowl.Clay;

/// <summary>Helpers for working out the frame rate an animation was authored at.</summary>
internal static class FrameRateUtils
{
    // In order of preference: keys that sit on whole seconds lie on every one of these grids, and
    // the first that fits wins. The NTSC rates come last, so a short clip that fits both 30 and
    // 29.97 reads as the rounder one.
    private static readonly float[] s_standard =
    [
        30f, 24f, 25f, 60f, 50f, 48f, 120f, 100f, 72f, 96f, 90f, 144f, 240f,
        30000f / 1001f, 24000f / 1001f, 60000f / 1001f, 120000f / 1001f,
    ];

    // How far a key may sit from a frame, in frames, and still count as on it. Covers the rounding
    // of key times stored as 32-bit floats in clips several minutes long.
    private const float FrameTolerance = 0.02f;

    // How far a rate written in the file may be from a standard one, relative to it, and still be
    // read as that rate. BVH stores a frame time like 0.033333, which is 30 rounded.
    private const float SnapTolerance = 0.0005f;

    /// <summary>Rounds a rate derived from the file to the standard rate it is within rounding of, if any.</summary>
    /// <param name="rate">The rate the file states, in frames per second.</param>
    /// <returns>The standard rate within <see cref="SnapTolerance"/> of <paramref name="rate"/>, or <paramref name="rate"/> itself if there is none.</returns>
    public static float Snap(float rate)
    {
        foreach (float standard in s_standard)
        {
            if (MathF.Abs(rate - standard) <= standard * SnapTolerance)
                return standard;
        }
        return rate;
    }

    /// <summary>
    /// Finds a standard frame rate whose frame grid, measured from the clip's first key, every key
    /// lies on. Returns <c>null</c> when the keys fit none of them, or the clip has fewer than two
    /// distinct key times, which leaves nothing to measure.
    /// </summary>
    /// <param name="anim">The clip whose key times are measured.</param>
    /// <returns>The first standard rate every key fits, in order of preference, or <c>null</c> if none fits.</returns>
    public static float? Infer(IntermediateAnimation anim)
    {
        // Key times run in increasing order, so each binding's first key is its earliest and its
        // last its latest.
        float start = float.PositiveInfinity;
        float end = float.NegativeInfinity;
        foreach (IntermediateAnimationBinding binding in anim.Bindings)
        {
            if (binding.Times.Count == 0) continue;
            if (float.IsFinite(binding.Times[0])) start = MathF.Min(start, binding.Times[0]);
            if (float.IsFinite(binding.Times[^1])) end = MathF.Max(end, binding.Times[^1]);
        }
        if (!float.IsFinite(start) || !(end > start)) return null;

        // A rate that doesn't fit usually fails within a few keys, so this costs about one pass
        // over the keys, for the rate that does.
        foreach (float rate in s_standard)
        {
            if (FitsGrid(anim, start, rate))
                return rate;
        }
        return null;
    }

    /// <summary>Whether every key of the clip lies on a frame of the given rate, counted from <paramref name="start"/>.</summary>
    private static bool FitsGrid(IntermediateAnimation anim, float start, float rate)
    {
        foreach (IntermediateAnimationBinding binding in anim.Bindings)
        {
            foreach (float time in binding.Times)
            {
                if (!float.IsFinite(time)) continue;
                double frame = (time - (double)start) * rate;
                if (Math.Abs(frame - Math.Round(frame)) > FrameTolerance)
                    return false;
            }
        }
        return true;
    }
}
