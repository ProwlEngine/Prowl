using System;

using Silk.NET.Core;
using Silk.NET.Vulkan;

using VkApi = Silk.NET.Vulkan.Vk;

namespace Prowl.Graphite.Vk;

internal unsafe partial class VkGraphicsDevice
{
    internal readonly VkApi _vk = VkApi.GetApi();

    internal Instance _instance;
    internal PhysicalDevice _physicalDevice;
    internal Device _device;
    internal Queue _graphicsQueue;
    internal uint _graphicsQueueIndex;
    internal uint _presentQueueIndex;
    internal PhysicalDeviceMemoryProperties _physicalDeviceMemProperties;
    internal string _driverName = "";
    internal string _driverInfo = "";
    internal VkDeviceMemoryManager _memoryManager;

    /// <summary>
    /// VkPipelineCache handle passed to every pipeline create call, speeds up compiles.
    /// </summary>
    internal PipelineCache _driverPipelineCache;

    private readonly object _graphicsQueueLock = new();

    internal object GraphicsQueueLock => _graphicsQueueLock;
    private PhysicalDeviceProperties _physicalDeviceProperties;
    private PhysicalDeviceFeatures _physicalDeviceFeatures;
    private PhysicalDeviceVulkan11Features _enabledVulkan11Features;
    private PhysicalDeviceVulkan12Features _enabledVulkan12Features;
    private PhysicalDeviceVulkan12Properties _vulkan12Properties;
    private bool _timelineSupported;
    private uint _timestampValidBits;
    private string _deviceName = "";
    private string _vendorName = "";
    private GraphicsApiVersion _apiVersion;

    public override string DeviceName => _deviceName;

    internal uint PhysicalDeviceApiVersion => _physicalDeviceProperties.ApiVersion;

    public override string VendorName => _vendorName;

    public override GraphicsApiVersion ApiVersion => _apiVersion;

    public override GraphicsBackend BackendType => GraphicsBackend.Vulkan;

    public override bool IsUvOriginTopLeft => true;

    public override bool IsDepthRangeZeroToOne => true;

    public override Swapchain? MainSwapchain => _mainSwapchain;

    public override GraphicsDeviceFeatures Features { get; }

    public override GraphicsDeviceLimits Limits { get; }

    /// <summary>Whether storage images in a descriptor table can be written while the table is bound.</summary>
    internal bool StorageImageUpdateAfterBind => _enabledVulkan12Features.DescriptorBindingStorageImageUpdateAfterBind;

    private const uint IntelVendorId = 0x8086;

    /// <summary>Whether the driver pipeline cache can be saved on exit and reloaded on the next launch.</summary>
    private bool UsePipelineCache
    {
        get
        {
            // Intel UHD 630 driver version 26.20.100.7642 crashes when reloading from a saved pipeline (in vkCreateGraphicsPipelines).
            if (OperatingSystem.IsWindows() && _physicalDeviceProperties.VendorID == IntelVendorId && _physicalDeviceProperties.ApiVersion < new Version32(1, 2, 0))
                return false;
            return true;
        }
    }

    // The cache can grow between the size query and the copy when another thread builds a pipeline, so retry.
    public override byte[] GetPipelineCacheData()
    {
        if (!UsePipelineCache)
            return [];

        while (true)
        {
            nuint size = 0;
            _vk.GetPipelineCacheData(_device, _driverPipelineCache, ref size, null).CheckResult();
            byte[] data = new byte[size];
            Result result;
            fixed (byte* destination = data)
                result = _vk.GetPipelineCacheData(_device, _driverPipelineCache, ref size, destination);

            if (result == Result.Incomplete)
                continue;

            result.CheckResult();
            return size == (nuint)data.Length ? data : data[..(int)size];
        }
    }

    public override bool GetVulkanInfo(out BackendInfoVulkan info)
    {
        info = _vulkanInfo;
        return true;
    }

    internal override uint GetUniformBufferMinOffsetAlignmentCore()
        => (uint)_physicalDeviceProperties.Limits.MinUniformBufferOffsetAlignment;

    internal override uint GetStructuredBufferMinOffsetAlignmentCore()
        => (uint)_physicalDeviceProperties.Limits.MinStorageBufferOffsetAlignment;
}
