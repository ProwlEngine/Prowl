using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;

namespace Prowl.Graphite.Vk;

internal unsafe partial class VkGraphicsDevice
{
    internal KhrSurface _khrSurface = null!;
    internal KhrSwapchain _khrSwapchain = null!;
    internal ExtDebugUtils? _debugUtils;

    /// <summary>Set when GRAPHITE_SHADER_STATS is 1 and the driver reports pipeline statistics, which are then printed per pipeline.</summary>
    internal KhrPipelineExecutableProperties? _pipelineStatistics;

    private bool _memoryBudgetSupported;
    private bool _surfaceCapabilities2Enabled;
    internal bool _fullScreenExclusiveSupported;

    public ExtensionProperties[] GetDeviceExtensionProperties()
    {
        uint propertyCount = 0;
        _vk.EnumerateDeviceExtensionProperties(_physicalDevice, (byte*)null, &propertyCount, null).CheckResult();
        ExtensionProperties[] props = new ExtensionProperties[(int)propertyCount];
        fixed (ExtensionProperties* properties = props)
        {
            _vk.EnumerateDeviceExtensionProperties(_physicalDevice, (byte*)null, &propertyCount, properties).CheckResult();
        }
        return props;
    }
}
