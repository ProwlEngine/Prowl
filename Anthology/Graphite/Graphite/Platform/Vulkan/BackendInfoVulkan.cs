#if !EXCLUDE_VULKAN_BACKEND
using System;
using System.Collections.ObjectModel;

using Prowl.Graphite.Vk;

using Silk.NET.Vulkan;


namespace Prowl.Graphite;

/// <summary>
/// Vulkan-specific stuff, for interop with native code that touches Vulkan directly. Vulkan backend only.
/// </summary>
public class BackendInfoVulkan
{
    private readonly VkGraphicsDevice _gd;
    private readonly Lazy<ReadOnlyCollection<string>> _instanceLayers;
    private readonly ReadOnlyCollection<string> _instanceExtensions;
    private readonly Lazy<ReadOnlyCollection<ExtensionProperties>> _deviceExtensions;

    internal unsafe BackendInfoVulkan(VkGraphicsDevice gd)
    {
        _gd = gd;
        _instanceLayers = new Lazy<ReadOnlyCollection<string>>(() => new ReadOnlyCollection<string>(_gd._vk.EnumerateInstanceLayers((LayerProperties*)0)));
        _instanceExtensions = new ReadOnlyCollection<string>(_gd._vk.EnumerateInstanceExtensionProperties((byte*)0));
        _deviceExtensions = new Lazy<ReadOnlyCollection<ExtensionProperties>>(EnumerateDeviceExtensions);
    }

    /// <summary>The VkInstance handle.</summary>
    public IntPtr Instance => _gd._instance.Handle;

    /// <summary>The VkDevice handle.</summary>
    public IntPtr Device => _gd._device.Handle;

    /// <summary>The VkPhysicalDevice handle.</summary>
    public IntPtr PhysicalDevice => _gd._physicalDevice.Handle;

    /// <summary>The graphics VkQueue handle.</summary>
    public IntPtr GraphicsQueue => _gd._graphicsQueue.Handle;

    /// <summary>Queue family index of the graphics queue.</summary>
    public uint GraphicsQueueFamilyIndex => _gd._graphicsQueueIndex;

    /// <summary>Index of the graphics queue within its family.</summary>
    public static uint GraphicsQueueIndex => 0;

    /// <summary>
    /// Held around every use of the graphics queue. Native code sharing the queue, such as an OpenXR runtime, must hold it
    /// while it may submit to the queue.
    /// </summary>
    public object GraphicsQueueLock => _gd.GraphicsQueueLock;

    /// <summary>The VkPhysicalDevice API version, packed as VK_MAKE_API_VERSION.</summary>
    public uint DeviceApiVersion => _gd.PhysicalDeviceApiVersion;

    /// <summary>Driver name. Can be null.</summary>
    public string DriverName => _gd._driverName;

    /// <summary>Driver info string. Can be null.</summary>
    public string DriverInfo => _gd._driverInfo;

    /// <summary>Available Vulkan instance layers (validation/debug layers etc).</summary>
    public ReadOnlyCollection<string> AvailableInstanceLayers => _instanceLayers.Value;

    /// <summary>Available Vulkan instance extensions (platform surface extensions etc).</summary>
    public ReadOnlyCollection<string> AvailableInstanceExtensions => _instanceExtensions;

    /// <summary>Available Vulkan device extensions.</summary>
    public ReadOnlyCollection<ExtensionProperties> AvailableDeviceExtensions => _deviceExtensions.Value;

    /// <summary>Gets the VkImage behind a Texture.</summary>
    /// <param name="texture">Texture to get the VkImage for.</param>
    /// <returns>The VkImage handle.</returns>
    public static ulong GetVkImage(Texture texture)
    {
        VkTexture vkTexture = Util.AssertSubtype<Texture, VkTexture>(texture);
        return vkTexture.OptimalDeviceImage.Handle;
    }

    private unsafe ReadOnlyCollection<ExtensionProperties> EnumerateDeviceExtensions()
    {
        Silk.NET.Vulkan.ExtensionProperties[] vkProps = _gd.GetDeviceExtensionProperties();
        ExtensionProperties[] graphiteProps = new ExtensionProperties[vkProps.Length];

        for (int i = 0; i < vkProps.Length; i++)
        {
            Silk.NET.Vulkan.ExtensionProperties prop = vkProps[i];
            graphiteProps[i] = new ExtensionProperties(Util.GetString(prop.ExtensionName), prop.SpecVersion);
        }

        return new ReadOnlyCollection<ExtensionProperties>(graphiteProps);
    }

    /// <summary>Describes a device extension, e.g. raytracing or mesh shaders.</summary>
    public readonly struct ExtensionProperties
    {
        /// <summary>Extension name, e.g. VK_KHR_swapchain.</summary>
        public readonly string Name;

        /// <summary>Spec version implemented.</summary>
        public readonly uint SpecVersion;


        internal ExtensionProperties(string name, uint specVersion)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            SpecVersion = specVersion;
        }


        /// <inheritdoc/>
        public override string ToString()
        {
            return Name;
        }
    }
}
#endif
