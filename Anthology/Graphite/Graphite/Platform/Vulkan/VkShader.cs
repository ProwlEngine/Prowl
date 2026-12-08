using System;
using System.Collections.Generic;

using Silk.NET.Vulkan;

namespace Prowl.Graphite.Vk;

/// <summary>Shared per-variant shader: modules, set layouts, pipeline layout and descriptor cache. Refcounted by <see cref="VkShaderCache"/>.</summary>
internal sealed unsafe class VkShader
{
    private readonly VkGraphicsDevice _gd;
    private readonly Dictionary<ShaderStages, ShaderModule> _modules = [];
    private readonly Dictionary<ShaderStages, string> _entryPoints = [];
    private readonly DescriptorSetLayout _emptyDescriptorSetLayout;
    private readonly long _profiledShaderBytes;

    internal readonly VkShaderKey _key;
    internal readonly DescriptorSetLayout[] _descriptorSetLayouts;
    internal readonly DescriptorResourceCounts[] _perSetCounts;
    internal readonly PipelineLayout _pipelineLayout;
    internal readonly uint _resourceSetCount;
    internal readonly VkDescriptorSetCache _descriptorCache;

    internal int _refCount;

    internal IReadOnlyDictionary<ShaderStages, ShaderModule> Modules => _modules;

    internal VkShader(VkGraphicsDevice gd, VkShaderKey key, ShaderStageDescription[] stages, ResourceLayoutDescription[] layouts, PushConstantRange pushConstants)
    {
        _gd = gd;
        _key = key;

        long bytes = 0;
        try
        {
            for (int i = 0; i < stages.Length; i++)
            {
                ShaderStageDescription sd = stages[i];
                ShaderModuleCreateInfo shaderModuleCI = new() { SType = StructureType.ShaderModuleCreateInfo };
                fixed (byte* codePtr = sd.ShaderBytes)
                {
                    shaderModuleCI.CodeSize = (UIntPtr)sd.ShaderBytes.Length;
                    shaderModuleCI.PCode = (uint*)codePtr;
                    _gd._vk.CreateShaderModule(gd._device, in shaderModuleCI, null, out ShaderModule module).CheckResult();
                    _modules[sd.Stage] = module;
                    _entryPoints[sd.Stage] = sd.EntryPoint;
                }

                bytes += sd.ShaderBytes.Length;
            }

            (_descriptorSetLayouts, _perSetCounts, _pipelineLayout, _resourceSetCount, _emptyDescriptorSetLayout)
                = VkDescriptorLayoutBuilder.Build(_gd, layouts, pushConstants);
        }
        catch
        {
            foreach (ShaderModule m in _modules.Values)
                _gd._vk.DestroyShaderModule(_gd._device, m, null);
            throw;
        }

        _descriptorCache = new VkDescriptorSetCache(_gd);

        _profiledShaderBytes = bytes;
        _gd.Counters.Allocate(AllocBin.Shader, bytes);
    }

    internal ShaderModule GetModule(ShaderStages stage)
    {
        if (!_modules.TryGetValue(stage, out ShaderModule module))
            throw new RenderException($"GraphicsProgram does not contain a module for stage {stage}.");
        return module;
    }

    internal string GetEntryPoint(ShaderStages stage) => _entryPoints[stage];

    internal void Destroy()
    {
        _gd.Counters.Free(AllocBin.Shader, _profiledShaderBytes);

        _descriptorCache.Destroy();

        foreach (ShaderModule m in _modules.Values)
            _gd._vk.DestroyShaderModule(_gd._device, m, null);

        VkDescriptorLayoutBuilder.Destroy(_gd, _descriptorSetLayouts, _emptyDescriptorSetLayout, _pipelineLayout);
    }
}
