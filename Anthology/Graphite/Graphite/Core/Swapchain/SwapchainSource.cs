#if !EXCLUDE_VULKAN_BACKEND
using Silk.NET.Core.Contexts;
using Silk.NET.Vulkan;
#endif

namespace Prowl.Graphite;

/// <summary>
/// Platform-specific renderable surface.
/// </summary>
public sealed class SwapchainSource
{
#if !EXCLUDE_VULKAN_BACKEND
    internal IVkSurface VkSurface { get; }

    // A surface GraphicsDevice.CreateSurface made in advance, and the instance it belongs to, until a swapchain takes it.
    private Instance _advanceInstance;
    private SurfaceKHR _advanceSurface;

    /// <summary>
    /// Create Vulkan swapchain source from Silk.NET surface.
    /// </summary>
    public SwapchainSource(IVkSurface surface)
    {
        VkSurface = surface;
    }

    // A source whose next swapchain takes a surface already made on the instance.
    internal SwapchainSource(IVkSurface surface, Instance instance, SurfaceKHR advanceSurface)
    {
        VkSurface = surface;
        _advanceInstance = instance;
        _advanceSurface = advanceSurface;
    }

    /// <summary>
    /// Create Vulkan swapchain source from Silk.NET surface.
    /// </summary>
    public static SwapchainSource CreateVulkan(IVkSurface surface)
        => new(surface);

    /// <summary>
    /// Hands over the surface made in advance, the first time it is asked for on its instance, and otherwise makes a
    /// new one. The caller owns the surface it gets.
    /// </summary>
    internal unsafe SurfaceKHR GetSurface(Instance instance)
    {
        if (_advanceSurface.Handle != 0)
        {
            if (instance.Handle != _advanceInstance.Handle)
                throw new System.InvalidOperationException("The source's surface was created by another graphics device.");

            SurfaceKHR surface = _advanceSurface;
            _advanceSurface = default;
            return surface;
        }

        return VkSurface.Create<AllocationCallbacks>(instance.ToHandle(), null).ToSurface();
    }
#endif
}
