// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Numerics;
using System.Runtime.InteropServices;

namespace Prowl.Aperture.Processing;

/// <summary>
/// Limits every channel to <see cref="MaxMagnitude"/> either side of zero, infinities included, and turns NaNs into
/// zero. Floating point images can hold all of these, and a single one spreads to every pixel that resizing or a mip
/// chain blends it into, so this belongs before them. Colour is limited as linear light. An image whose values cannot
/// pass the limit, such as one in an integer format, skips it.
/// </summary>
public sealed record ClampOperation : ImageOperation, IInPlaceOperation
{
    /// <summary>
    /// The largest value that is unmodified, and the negative of the smallest. Must be finite and non-negative.
    /// Defaults to <see cref="Half.MaxValue"/>.
    /// </summary>
    public float MaxMagnitude { get; init; } = (float)Half.MaxValue;

    /// <summary>The same size and meaning.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        if (!float.IsFinite(MaxMagnitude) || MaxMagnitude < 0f)
            throw new ArgumentOutOfRangeException(nameof(MaxMagnitude), MaxMagnitude, "The largest magnitude must be a finite number, zero or more.");
        return input;
    }

    /// <summary>Whether every value is already known to be within the limit.</summary>
    internal override bool CanSkip(WorkingSurfaceInfo input) => !input.Unbounded && MaxMagnitude >= 1f;

    /// <summary>Clamps every value.</summary>
    void IInPlaceOperation.Execute(WorkingSurface surface) =>
        WorkingSurface.ForEachRow(surface.Height, surface.IsLarge, y => Clamp(surface.GetRow(y), MaxMagnitude));

    private static void Clamp(Span<float> values, float limit)
    {
        // Values past the limit are rare, so whole vectors are tested and only one holding any is looked at value by value.
        Vector<float> limits = new(limit);
        Span<Vector<float>> vectors = MemoryMarshal.Cast<float, Vector<float>>(values);
        for (int i = 0; i < vectors.Length; i++)
        {
            // NaN fails every comparison, so it is caught too.
            if (!Vector.LessThanOrEqualAll(Vector.Abs(vectors[i]), limits))
                ClampEach(values.Slice(i * Vector<float>.Count, Vector<float>.Count), limit);
        }

        ClampEach(values[(vectors.Length * Vector<float>.Count)..], limit);
    }

    private static void ClampEach(Span<float> values, float limit)
    {
        foreach (ref float value in values)
            value = float.IsNaN(value) ? 0f : Math.Clamp(value, -limit, limit);
    }
}
