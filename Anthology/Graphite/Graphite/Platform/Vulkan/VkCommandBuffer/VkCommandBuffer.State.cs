using System;
using System.Collections.Generic;

using Prowl.Vector;

using Silk.NET.Vulkan;

namespace Prowl.Graphite.Vk;

internal unsafe partial class VkCommandBuffer
{
    private VkFramebufferBase _currentFramebuffer = null!;
    private readonly List<VkSwapchain> _usedSwapchains = [];
    private bool _currentFramebufferEverActive;
    private RenderPass _activeRenderPass;
    private FramebufferMode _currentFramebufferMode;

    private VkGraphicsProgram _currentShaderProgram = null!;
    private VkComputeProgram _currentComputeProgram = null!;
    private ShaderProgram? _pushedGraphics;
    private ShaderProgram? _pushedCompute;
    private uint _pushedGraphicsVersion;
    private uint _pushedComputeVersion;
    private VkPipelineCacheEntry _currentResolvedPipeline;
    private bool _hasResolvedPipeline;
    private PrimitiveTopology _resolvedTopology;

    private Rect2D _scissor;
    private Viewport _viewport;
    private uint _stencilReference;
    private Color _blendConstants;
    private bool _stencilReferenceValid;
    private bool _blendConstantsValid;

    private readonly List<VkTexture> _temporaryStorageImages = [];

    internal PropertySet ActiveProperties => _activeProperties;

    internal bool IsTemporaryStorage(VkTexture tex) => _temporaryStorageImages.Contains(tex);

    internal void BeginTemporaryStorage(VkTexture tex)
    {
        VkBarriers.Transition(_gd, _cb, tex, VkBarriers.RestingLayout(tex), ImageLayout.General);
        _temporaryStorageImages.Add(tex);
    }

    private void EndTemporaryStorage()
    {
        foreach (VkTexture tex in _temporaryStorageImages)
            VkBarriers.Transition(_gd, _cb, tex, ImageLayout.General, VkBarriers.RestingLayout(tex));

        _temporaryStorageImages.Clear();
    }

    private void ClearGraphicsState()
    {
        _currentFramebuffer = null!;
        _temporaryStorageImages.Clear();
        _currentShaderProgram = null!;
        _currentComputeProgram = null!;
        _pushedGraphics = null;
        _pushedCompute = null;
        _currentResolvedPipeline = default;
        _hasResolvedPipeline = false;
        _resolvedTopology = default;
        _scissor = default;
        _viewport = default;
        _stencilReference = default;
        _blendConstants = default;
        _stencilReferenceValid = false;
        _blendConstantsValid = false;
        _vbCacheSource = null;
        _vbCacheProgram = null;
        _vbCacheCount = 0;
        _ibCacheBuffer = default;
        _ibCacheFormat = default;
        _ibCacheValid = false;
    }

    private protected override void SetShaderCore(GraphicsProgram program)
    {
        VkGraphicsProgram sp = Util.AssertSubtype<GraphicsProgram, VkGraphicsProgram>(program);
        if (_currentShaderProgram == sp) return;

        _currentShaderProgram = sp;
        _hasResolvedPipeline = false;

        SetStencilReference(sp.DepthStencilState.StencilReference);
        SetBlendConstants(sp.BlendState.BlendFactor);
    }

    private protected override void SetComputeShaderCore(ComputeProgram program)
    {
        VkComputeProgram cp = Util.AssertSubtype<ComputeProgram, VkComputeProgram>(program);
        if (_currentComputeProgram == cp) return;

        _currentComputeProgram = cp;
        _gd._vk.CmdBindPipeline(_cb, PipelineBindPoint.Compute, cp._devicePipeline);
        ReportPipelineBind(cp, cp._pipelineId, isCompute: true, outputs: null, topology: null);
    }

    private protected override void SetPropertiesCore(PropertySet properties) { }

    // Sets are content-addressed in the cache, so clearing needs no invalidation here.
    private protected override void ClearPropertiesCore() { }

    private protected override void SetScissorCore(uint x, uint y, uint width, uint height)
    {
        // Field compare: Silk's Rect2D has no Equals of its own, so Equals boxes and reflects
        if (_scissor.Offset.X == (int)x && _scissor.Offset.Y == (int)y && _scissor.Extent.Width == width && _scissor.Extent.Height == height) return;

        Rect2D scissor = new(new Offset2D((int)x, (int)y), new Extent2D(width, height));
        _scissor = scissor;
        _gd._vk.CmdSetScissor(_cb, 0, 1, in scissor);
    }

    private protected override void SetViewportCore(Viewport viewport)
    {
        if (viewport.Equals(_viewport)) return;
        _viewport = viewport;

        Silk.NET.Vulkan.Viewport vkViewport = new()
        {
            X = viewport.X,
            Y = viewport.Height + viewport.Y,
            Width = viewport.Width,
            Height = -viewport.Height,
            MinDepth = viewport.MinDepth,
            MaxDepth = viewport.MaxDepth
        };

        _gd._vk.CmdSetViewport(_cb, 0, 1, in vkViewport);
    }

    private protected override void SetStencilReferenceCore(uint reference)
    {
        if (_stencilReferenceValid && reference == _stencilReference) return;

        _stencilReferenceValid = true;
        _stencilReference = reference;
        _gd._vk.CmdSetStencilReference(_cb, StencilFaceFlags.FaceFrontAndBack, reference);
    }

    private protected override void SetBlendConstantsCore(Color constants)
    {
        if (_blendConstantsValid && constants.Equals(_blendConstants)) return;

        _blendConstantsValid = true;
        _blendConstants = constants;
        float* values = stackalloc float[4] { constants.R, constants.G, constants.B, constants.A };
        _gd._vk.CmdSetBlendConstants(_cb, values);
    }
}
