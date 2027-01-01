using System;

using Silk.NET.Vulkan;

using VkPipelineHandle = Silk.NET.Vulkan.Pipeline;

namespace Prowl.Graphite.Vk;

internal unsafe partial class VkComputeProgram : ComputeProgram, IVkDescriptorProgram
{
    DescriptorSetLayout[] IVkDescriptorProgram.DescriptorSetLayouts => _descriptorSetLayouts;
    DescriptorResourceCounts[] IVkDescriptorProgram.PerSetCounts => _perSetCounts;
    PipelineLayout IVkDescriptorProgram.PipelineLayout => _pipelineLayout;
    uint IVkDescriptorProgram.ResourceSetCount => _resourceSetCount;
    VkDescriptorSetCache IVkDescriptorProgram.DescriptorCache => _descriptorCache;

    private readonly VkGraphicsDevice _gd;
    private readonly ShaderModule _module;

    /// <summary>DSLs by set index. Empty DSL for gaps.</summary>
    internal readonly DescriptorSetLayout[] _descriptorSetLayouts;

    /// <summary>Per-set resource counts, parallel to DescriptorSetLayouts.</summary>
    internal readonly DescriptorResourceCounts[] _perSetCounts;

    internal readonly PipelineLayout _pipelineLayout;
    internal readonly VkPipelineHandle _devicePipeline;
    internal readonly ulong _pipelineId;
    internal readonly uint _resourceSetCount;

    /// <summary>
    /// Cross-frame descriptor set cache for this program, keyed by bound resources.
    /// </summary>
    internal readonly VkDescriptorSetCache _descriptorCache;

    private readonly DescriptorSetLayout _emptyDescriptorSetLayout;

    public VkComputeProgram(VkGraphicsDevice gd, in ComputeDescription description)
        : base(description)
    {
        _gd = gd;

        ShaderStageDescription stage = description.Stage;
        ShaderModuleCreateInfo shaderModuleCI = new() { SType = StructureType.ShaderModuleCreateInfo };
        fixed (byte* codePtr = stage.ShaderBytes)
        {
            shaderModuleCI.CodeSize = (UIntPtr)stage.ShaderBytes.Length;
            shaderModuleCI.PCode = (uint*)codePtr;
            _gd._vk.CreateShaderModule(gd._device, in shaderModuleCI, null, out _module).CheckResult();
        }

        (_descriptorSetLayouts, _perSetCounts, _pipelineLayout, _resourceSetCount, _emptyDescriptorSetLayout)
            = VkDescriptorLayoutBuilder.Build(_gd, ResourceLayoutsArray, PushConstants);

        ComputePipelineCreateInfo pipelineCI = new()
        {
            SType = StructureType.ComputePipelineCreateInfo,
            Layout = _pipelineLayout
        };

        PipelineShaderStageCreateInfo stageCI = new()
        {
            SType = StructureType.PipelineShaderStageCreateInfo,
            Module = _module,
            Stage = VkFormats.ToVkShaderStages(ShaderStages.Compute)
        };
        byte* entryPointPtr = stackalloc byte[Utf8Stack.ByteCount(stage.EntryPoint)];
        Utf8Stack.Write(stage.EntryPoint, entryPointPtr);
        stageCI.PName = entryPointPtr;
        pipelineCI.Stage = stageCI;

        _gd._vk.CreateComputePipelines(_gd._device, _gd._driverPipelineCache, 1, in pipelineCI, null, out VkPipelineHandle pipeline).CheckResult();
        _devicePipeline = pipeline;
        _pipelineId = gd.NextPipelineId();

        _descriptorCache = new VkDescriptorSetCache(_gd);

        Constructor_RecordAllocations(stage);
    }

    private protected override void NameChanged(string name) => _gd.SetResourceName(this, name);

    private protected override void DisposeCore() => _gd.DisposeWhenRetired(DestroyNative);

    private void DestroyNative()
    {
        _gd._vk.DestroyPipeline(_gd._device, _devicePipeline, null);
        _gd._vk.DestroyShaderModule(_gd._device, _module, null);
        VkDescriptorLayoutBuilder.Destroy(_gd, _descriptorSetLayouts, _emptyDescriptorSetLayout, _pipelineLayout);
        _descriptorCache.Destroy();
        DisposeCore_RecordFrees();
    }
}
