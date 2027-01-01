using System;

namespace Prowl.Graphite;

/// <summary>
/// Vulkan-specific device creation options.
/// </summary>
public struct VulkanDeviceOptions
{
    /// <summary>
    /// Required instance extensions, enabled on the created VkInstance.
    /// </summary>
    public string[] InstanceExtensions;
    /// <summary>
    /// Required device extensions, enabled on the created VkDevice.
    /// </summary>
    public string[] DeviceExtensions;
    /// <summary>
    /// Given the created VkInstance, returns the VkPhysicalDevice to use, for runtimes such as OpenXR that name the
    /// device. Null picks the best GPU.
    /// </summary>
    public Func<IntPtr, IntPtr>? PickPhysicalDevice;

    /// <summary>
    /// Whether a device created without a swapchain can still present, through a main swapchain created later with
    /// <see cref="GraphicsDevice.CreateMainSwapchain"/>. This lets the device be created before the window exists.
    /// With no surface to ask, it enables every window system's surface extension the Vulkan loader offers, and
    /// presenting needs the graphics queue to present to the window's surface, as it does on desktop GPUs.
    /// </summary>
    public bool Presentable;

    /// <summary>
    /// Makes a VulkanDeviceOptions.
    /// </summary>
    /// <param name="instanceExtensions">Required instance extensions, enabled on the VkInstance.</param>
    /// <param name="deviceExtensions">Required device extensions, enabled on the VkDevice.</param>
    public VulkanDeviceOptions(string[] instanceExtensions, string[] deviceExtensions)
    {
        InstanceExtensions = instanceExtensions;
        DeviceExtensions = deviceExtensions;
    }
}
