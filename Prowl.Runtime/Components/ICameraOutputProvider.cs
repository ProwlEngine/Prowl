// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Graphite.Rendering;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>Draws cameras into a target of its own rather than the screen, such as a headset's eyes. See <see cref="Camera.OutputProvider"/>.</summary>
public interface ICameraOutputProvider
{
    /// <summary>
    /// Takes over a camera's game view, or returns false to leave it alone. <paramref name="target"/> is where the
    /// camera draws, or null when it already has its view this frame.
    /// </summary>
    bool TryGetTarget(Camera camera, out Graphite.Framebuffer? target);

    /// <summary>Shows something where a camera that was taken over would have drawn.</summary>
    void Present(Camera camera, Graphite.Framebuffer screen);

    /// <summary>A camera that wasn't taken over is about to draw to the screen.</summary>
    void ScreenViewAdded(Graphite.Framebuffer screen, Float4 viewport);

    /// <summary>How a camera is seen in one layer of a two layer target.</summary>
    ViewLayer GetLayer(Camera camera, int layer);
}
