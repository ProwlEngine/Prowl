using System;
using System.Collections.Generic;
using System.Globalization;

using Silk.NET.Vulkan;

namespace Prowl.Graphite.Vk;

internal unsafe partial class VkGraphicsProgram : GraphicsProgram, IVkDescriptorProgram
{
    DescriptorSetLayout[] IVkDescriptorProgram.DescriptorSetLayouts => DescriptorSetLayouts;
    DescriptorResourceCounts[] IVkDescriptorProgram.PerSetCounts => PerSetCounts;
    PipelineLayout IVkDescriptorProgram.PipelineLayout => PipelineLayout;
    uint IVkDescriptorProgram.ResourceSetCount => ResourceSetCount;
    VkDescriptorSetCache IVkDescriptorProgram.DescriptorCache => DescriptorCache;

    private readonly VkGraphicsDevice _gd;
    private readonly VkShader _shader;

    /// <summary>
    /// Cache of resolved pipelines keyed on (OutputDescription, PrimitiveTopology). Lock guards against
    /// double vkCreateGraphicsPipelines for the same key.
    /// </summary>
    private readonly Dictionary<VkPipelineCacheKey, VkPipelineCacheEntry> _pipelineCache = [];
    private readonly object _pipelineCacheLock = new();
    private readonly HashSet<VkPipelineCacheKey> _building = [];
    private bool _destroyed;

    internal DescriptorSetLayout[] DescriptorSetLayouts => _shader._descriptorSetLayouts;

    internal DescriptorResourceCounts[] PerSetCounts => _shader._perSetCounts;

    internal PipelineLayout PipelineLayout => _shader._pipelineLayout;

    /// <summary>Set slot count (max set index + 1).</summary>
    internal uint ResourceSetCount => _shader._resourceSetCount;

    /// <summary>
    /// Cross-frame descriptor set cache, shared by every program using the same shader.
    /// </summary>
    internal VkDescriptorSetCache DescriptorCache => _shader._descriptorCache;

    internal IReadOnlyDictionary<ShaderStages, ShaderModule> Modules => _shader.Modules;

    /// <summary>
    /// Gets the cached pipeline for key, building and inserting one if missing. Lives for the program's lifetime.
    /// </summary>
    internal VkPipelineCacheEntry GetOrAddPipeline(in VkPipelineCacheKey key)
    {
        lock (_pipelineCacheLock)
        {
            if (_pipelineCache.TryGetValue(key, out VkPipelineCacheEntry entry))
                return entry;
            ObjectDisposedException.ThrowIf(_destroyed, this);

            entry = VkPipelineCacheFactory.Build(_gd, this, in key);
            _pipelineCache.Add(key, entry);
            _gd.Counters.Allocate(AllocBin.Pipeline);
            return entry;
        }
    }

    /// <summary>The pipeline for key once built, without waiting on one being built.</summary>
    internal bool TryGetPipeline(in VkPipelineCacheKey key, out VkPipelineCacheEntry entry)
    {
        entry = default;
        if (!System.Threading.Monitor.TryEnter(_pipelineCacheLock))
            return false;
        try
        {
            return _pipelineCache.TryGetValue(key, out entry);
        }
        finally
        {
            System.Threading.Monitor.Exit(_pipelineCacheLock);
        }
    }

    /// <summary>Builds the pipeline for key on a worker, once, for draws to take up when it is ready.</summary>
    internal void BuildInBackground(VkPipelineCacheKey key)
    {
        lock (_building)
        {
            if (!_building.Add(key))
                return;
        }
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                if (!IsDisposed)
                    GetOrAddPipeline(key);
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                lock (_building)
                    _building.Remove(key);
            }
        });
    }

    private protected override void BuildPipelineCore(in OutputDescription outputs, PrimitiveTopology topology)
        => GetOrAddPipeline(new VkPipelineCacheKey(outputs, topology));

    internal ShaderModule GetModule(ShaderStages stage) => _shader.GetModule(stage);

    internal string GetEntryPoint(ShaderStages stage) => _shader.GetEntryPoint(stage);

    public VkGraphicsProgram(VkGraphicsDevice gd, in ShaderDescription description)
        : base(description)
    {
        _gd = gd;
        _shader = gd.ShaderCache.Acquire(Key, description.Stages, ResourceLayoutsArray, PushConstants);
    }

    internal string Describe()
    {
        System.Text.StringBuilder text = new();
        text.Append("  stages: ").AppendJoin(", ", _shader.Modules.Keys).AppendLine();
        foreach (ResourceLayoutDescription layout in ResourceLayoutsArray)
        {
            text.Append(CultureInfo.InvariantCulture, $"  set {layout.Set}{(layout.Table ? " (descriptor table, update-after-bind)" : "")}:").AppendLine();
            foreach (ResourceLayoutElementDescription element in layout.Elements ?? [])
                text.Append(CultureInfo.InvariantCulture, $"    binding {element.BindingIndex} {PropertyID.ToString(element.Name)} {element.Kind} x{Math.Max(element.ArrayCount, 1u)} {element.Stages}").AppendLine();
        }
        text.Append(CultureInfo.InvariantCulture, $"  push constants: {PushConstants.SizeInBytes} bytes, {PushConstants.Stages}");
        return text.ToString();
    }

    private protected override void NameChanged(string name) => _gd.SetResourceName(this, name);

    private protected override void DisposeCore() => _gd.DisposeWhenRetired(DestroyNative);

    private void DestroyNative()
    {
        System.Threading.Monitor.Enter(_pipelineCacheLock);
        _destroyed = true;
        System.Threading.Monitor.Exit(_pipelineCacheLock);
        int pipelineCount = _pipelineCache.Count;
        foreach (VkPipelineCacheEntry entry in _pipelineCache.Values)
        {
            _gd._vk.DestroyPipeline(_gd._device, entry.Pipeline, null);
            _gd._vk.DestroyRenderPass(_gd._device, entry.CompatRenderPass, null);
        }
        _pipelineCache.Clear();
        DisposeCore_RecordFrees(pipelineCount);

        _gd.ShaderCache.Release(_shader);
    }
}
