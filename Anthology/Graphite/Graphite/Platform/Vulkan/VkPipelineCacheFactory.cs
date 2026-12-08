using System;
using System.Collections.Generic;

using Prowl.Vector;

using Silk.NET.Vulkan;

namespace Prowl.Graphite.Vk;

/// <summary>
/// Builds a Vulkan pipeline cache entry for a given program/framebuffer/topology key. Called lazily from the program's per-program cache at draw time.
/// </summary>
internal static unsafe class VkPipelineCacheFactory
{
    public static VkPipelineCacheEntry Build(VkGraphicsDevice gd, VkGraphicsProgram program, in VkPipelineCacheKey key)
    {
        OutputDescription outputDesc = key.Outputs;

        GraphicsPipelineCreateInfo pipelineCI = new() { SType = StructureType.GraphicsPipelineCreateInfo };

        // Blend State
        PipelineColorBlendStateCreateInfo blendStateCI = new() { SType = StructureType.PipelineColorBlendStateCreateInfo };
        BlendStateDescription programBlendState = program.BlendState;
        int declaredCount = programBlendState.AttachmentStates.Length;
        int attachmentsCount = outputDesc.ColorFormats.Length;
        PipelineColorBlendAttachmentState* attachmentsPtr
            = stackalloc PipelineColorBlendAttachmentState[attachmentsCount];
        for (int i = 0; i < attachmentsCount; i++)
        {
            BlendAttachmentDescription vdDesc = declaredCount == 0
                ? BlendAttachmentDescription.Disabled
                : programBlendState.AttachmentStates[Math.Min(i, declaredCount - 1)];
            PipelineColorBlendAttachmentState attachmentState = new()
            {
                SrcColorBlendFactor = VkFormats.ToVkBlendFactor(vdDesc.SourceColorFactor),
                DstColorBlendFactor = VkFormats.ToVkBlendFactor(vdDesc.DestinationColorFactor),
                ColorBlendOp = VkFormats.ToVkBlendOp(vdDesc.ColorFunction),
                SrcAlphaBlendFactor = VkFormats.ToVkBlendFactor(vdDesc.SourceAlphaFactor),
                DstAlphaBlendFactor = VkFormats.ToVkBlendFactor(vdDesc.DestinationAlphaFactor),
                AlphaBlendOp = VkFormats.ToVkBlendOp(vdDesc.AlphaFunction),
                ColorWriteMask = VkFormats.ToVkColorWriteMask(vdDesc.ColorWriteMask),
                BlendEnable = vdDesc.BlendEnabled
            };
            attachmentsPtr[i] = attachmentState;
        }

        blendStateCI.AttachmentCount = (uint)attachmentsCount;
        blendStateCI.PAttachments = attachmentsPtr;

        pipelineCI.PColorBlendState = &blendStateCI;

        // Rasterizer State
        RasterizerStateDescription rsDesc = program.RasterizerState;
        PipelineRasterizationStateCreateInfo rsCI = new()
        {
            SType = StructureType.PipelineRasterizationStateCreateInfo,
            CullMode = VkFormats.ToVkCullMode(rsDesc.CullMode),
            PolygonMode = PolygonMode.Fill,
            DepthClampEnable = !rsDesc.DepthClipEnabled,
            FrontFace = rsDesc.FrontFace == FrontFace.Clockwise ? Silk.NET.Vulkan.FrontFace.Clockwise : Silk.NET.Vulkan.FrontFace.CounterClockwise,
            DepthBiasEnable = rsDesc.DepthBiasEnabled,
            DepthBiasConstantFactor = rsDesc.DepthBiasConstantFactor,
            DepthBiasSlopeFactor = rsDesc.DepthBiasSlopeFactor,
            DepthBiasClamp = rsDesc.DepthBiasClamp,
            LineWidth = 1f
        };

        pipelineCI.PRasterizationState = &rsCI;

        // Dynamic State
        PipelineDynamicStateCreateInfo dynamicStateCI = new() { SType = StructureType.PipelineDynamicStateCreateInfo };
        DynamicState* dynamicStates = stackalloc DynamicState[4];
        dynamicStates[0] = DynamicState.Viewport;
        dynamicStates[1] = DynamicState.Scissor;
        dynamicStates[2] = DynamicState.StencilReference;
        dynamicStates[3] = DynamicState.BlendConstants;
        dynamicStateCI.DynamicStateCount = 4;
        dynamicStateCI.PDynamicStates = dynamicStates;

        pipelineCI.PDynamicState = &dynamicStateCI;

        // Depth Stencil State
        DepthStencilStateDescription vdDssDesc = program.DepthStencilState;
        PipelineDepthStencilStateCreateInfo dssCI = new()
        {
            SType = StructureType.PipelineDepthStencilStateCreateInfo,
            DepthWriteEnable = vdDssDesc.DepthWriteEnabled,
            DepthTestEnable = vdDssDesc.DepthTestEnabled,
            DepthCompareOp = VkFormats.ToVkCompareOp(vdDssDesc.DepthComparison),
            StencilTestEnable = vdDssDesc.StencilTestEnabled
        };

        dssCI.Front.FailOp = VkFormats.ToVkStencilOp(vdDssDesc.StencilFront.Fail);
        dssCI.Front.PassOp = VkFormats.ToVkStencilOp(vdDssDesc.StencilFront.Pass);
        dssCI.Front.DepthFailOp = VkFormats.ToVkStencilOp(vdDssDesc.StencilFront.DepthFail);
        dssCI.Front.CompareOp = VkFormats.ToVkCompareOp(vdDssDesc.StencilFront.Comparison);
        dssCI.Front.CompareMask = vdDssDesc.StencilReadMask;
        dssCI.Front.WriteMask = vdDssDesc.StencilWriteMask;

        dssCI.Back.FailOp = VkFormats.ToVkStencilOp(vdDssDesc.StencilBack.Fail);
        dssCI.Back.PassOp = VkFormats.ToVkStencilOp(vdDssDesc.StencilBack.Pass);
        dssCI.Back.DepthFailOp = VkFormats.ToVkStencilOp(vdDssDesc.StencilBack.DepthFail);
        dssCI.Back.CompareOp = VkFormats.ToVkCompareOp(vdDssDesc.StencilBack.Comparison);
        dssCI.Back.CompareMask = vdDssDesc.StencilReadMask;
        dssCI.Back.WriteMask = vdDssDesc.StencilWriteMask;

        pipelineCI.PDepthStencilState = &dssCI;

        // Multisample
        PipelineMultisampleStateCreateInfo multisampleCI = new() { SType = StructureType.PipelineMultisampleStateCreateInfo };
        SampleCountFlags vkSampleCount = VkFormats.ToVkSampleCount(outputDesc.SampleCount);
        multisampleCI.RasterizationSamples = vkSampleCount;
        multisampleCI.AlphaToCoverageEnable = programBlendState.AlphaToCoverageEnabled;

        pipelineCI.PMultisampleState = &multisampleCI;

        // Input Assembly
        PipelineInputAssemblyStateCreateInfo inputAssemblyCI = new()
        {
            SType = StructureType.PipelineInputAssemblyStateCreateInfo,
            Topology = VkFormats.ToVkPrimitiveTopology(key.Topology)
        };

        pipelineCI.PInputAssemblyState = &inputAssemblyCI;

        // Vertex Input State
        PipelineVertexInputStateCreateInfo vertexInputCI = new() { SType = StructureType.PipelineVertexInputStateCreateInfo };

        VertexLayoutDescription[] inputDescriptions = program.VertexLayoutsArray;
        uint bindingCount = (uint)inputDescriptions.Length;
        uint attributeCount = 0;
        for (int i = 0; i < inputDescriptions.Length; i++)
        {
            attributeCount += (uint)inputDescriptions[i].Elements.Length;
        }
        VertexInputBindingDescription* bindingDescs = stackalloc VertexInputBindingDescription[(int)bindingCount];
        VertexInputAttributeDescription* attributeDescs = stackalloc VertexInputAttributeDescription[(int)attributeCount];

        int targetIndex = 0;
        for (int binding = 0; binding < inputDescriptions.Length; binding++)
        {
            VertexLayoutDescription inputDesc = inputDescriptions[binding];
            bindingDescs[binding] = new VertexInputBindingDescription()
            {
                Binding = (uint)binding,
                InputRate = (inputDesc.StepRate == VertexStepRate.PerInstance) ? VertexInputRate.Instance : VertexInputRate.Vertex,
                Stride = inputDesc.Stride
            };

            uint currentOffset = 0;
            for (int location = 0; location < inputDesc.Elements.Length; location++)
            {
                VertexElementDescription inputElement = inputDesc.Elements[location];

                attributeDescs[targetIndex] = new VertexInputAttributeDescription()
                {
                    Format = VkFormats.ToVkVertexElementFormat(inputElement.Format),
                    Binding = (uint)binding,
                    Location = inputDesc.Location + (uint)location,
                    Offset = inputElement.Offset != 0 ? inputElement.Offset : currentOffset
                };

                targetIndex += 1;
                currentOffset += inputElement.Format.GetSizeInBytes();
            }
        }

        vertexInputCI.VertexBindingDescriptionCount = bindingCount;
        vertexInputCI.PVertexBindingDescriptions = bindingDescs;
        vertexInputCI.VertexAttributeDescriptionCount = attributeCount;
        vertexInputCI.PVertexAttributeDescriptions = attributeDescs;

        pipelineCI.PVertexInputState = &vertexInputCI;

        // Shader Stage
        PipelineShaderStageCreateInfo* stages = stackalloc PipelineShaderStageCreateInfo[program.Modules.Count];
        uint stageCount = 0;

        int entryPointBytes = 0;
        foreach (KeyValuePair<ShaderStages, ShaderModule> kvp in program.Modules)
            entryPointBytes += Utf8Stack.ByteCount(program.GetEntryPoint(kvp.Key));

        byte* entryPointBuffer = stackalloc byte[entryPointBytes];
        int entryPointOffset = 0;

        SpecializationConstant[] constants = program.SpecializationsArray;
        SpecializationMapEntry* entries = stackalloc SpecializationMapEntry[constants.Length];
        uint* values = stackalloc uint[constants.Length];
        for (int i = 0; i < constants.Length; i++)
        {
            entries[i] = new SpecializationMapEntry(constants[i].Id, (uint)(i * sizeof(uint)), sizeof(uint));
            values[i] = constants[i].Value;
        }
        SpecializationInfo specialization = new((uint)constants.Length, entries, (nuint)(constants.Length * sizeof(uint)), values);

        foreach (KeyValuePair<ShaderStages, ShaderModule> kvp in program.Modules)
        {
            PipelineShaderStageCreateInfo stageCI = new()
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Module = kvp.Value,
                Stage = VkFormats.ToVkShaderStages(kvp.Key)
            };
            if (constants.Length > 0)
                stageCI.PSpecializationInfo = &specialization;

            string entryPoint = program.GetEntryPoint(kvp.Key);
            byte* entryPointPtr = entryPointBuffer + entryPointOffset;
            Utf8Stack.Write(entryPoint, entryPointPtr);
            stageCI.PName = entryPointPtr;
            entryPointOffset += Utf8Stack.ByteCount(entryPoint);

            stages[stageCount++] = stageCI;
        }

        pipelineCI.StageCount = stageCount;
        pipelineCI.PStages = stages;

        // ViewportState
        PipelineViewportStateCreateInfo viewportStateCI = new()
        {
            SType = StructureType.PipelineViewportStateCreateInfo,
            ViewportCount = 1,
            ScissorCount = 1
        };

        pipelineCI.PViewportState = &viewportStateCI;

        // Pipeline Layout: reuse program's pre-built pipeline layout.
        PipelineLayout pipelineLayout = program.PipelineLayout;
        pipelineCI.Layout = pipelineLayout;

        // Compatibility RenderPass
        RenderPassCreateInfo renderPassCI = new() { SType = StructureType.RenderPassCreateInfo };
        AttachmentDescription* attachments = stackalloc AttachmentDescription[outputDesc.ColorFormats.Length + 1];
        uint attachmentCount = 0;

        AttachmentDescription* colorAttachmentDescs = stackalloc AttachmentDescription[outputDesc.ColorFormats.Length];
        AttachmentReference* colorAttachmentRefs = stackalloc AttachmentReference[outputDesc.ColorFormats.Length];
        for (uint i = 0; i < outputDesc.ColorFormats.Length; i++)
        {
            colorAttachmentDescs[i].Format = VkFormats.ToVkPixelFormat(outputDesc.ColorFormats[i]);
            colorAttachmentDescs[i].Samples = vkSampleCount;
            colorAttachmentDescs[i].LoadOp = AttachmentLoadOp.DontCare;
            colorAttachmentDescs[i].StoreOp = AttachmentStoreOp.Store;
            colorAttachmentDescs[i].StencilLoadOp = AttachmentLoadOp.DontCare;
            colorAttachmentDescs[i].StencilStoreOp = AttachmentStoreOp.DontCare;
            colorAttachmentDescs[i].InitialLayout = ImageLayout.Undefined;
            colorAttachmentDescs[i].FinalLayout = ImageLayout.ShaderReadOnlyOptimal;
            attachments[attachmentCount++] = colorAttachmentDescs[i];

            colorAttachmentRefs[i].Attachment = i;
            colorAttachmentRefs[i].Layout = ImageLayout.ColorAttachmentOptimal;
        }

        AttachmentDescription depthAttachmentDesc = new();
        AttachmentReference depthAttachmentRef = new();
        if (outputDesc.DepthFormat != null)
        {
            PixelFormat depthFormat = outputDesc.DepthFormat.Value;
            bool hasStencil = FormatHelpers.IsStencilFormat(depthFormat);
            depthAttachmentDesc.Format = VkFormats.ToVkPixelFormat(outputDesc.DepthFormat.Value, toDepthFormat: true);
            depthAttachmentDesc.Samples = vkSampleCount;
            depthAttachmentDesc.LoadOp = AttachmentLoadOp.DontCare;
            depthAttachmentDesc.StoreOp = AttachmentStoreOp.Store;
            depthAttachmentDesc.StencilLoadOp = AttachmentLoadOp.DontCare;
            depthAttachmentDesc.StencilStoreOp = hasStencil ? AttachmentStoreOp.Store : AttachmentStoreOp.DontCare;
            depthAttachmentDesc.InitialLayout = ImageLayout.Undefined;
            depthAttachmentDesc.FinalLayout = ImageLayout.DepthStencilAttachmentOptimal;

            depthAttachmentRef.Attachment = (uint)outputDesc.ColorFormats.Length;
            depthAttachmentRef.Layout = ImageLayout.DepthStencilAttachmentOptimal;
        }

        SubpassDescription subpass = new()
        {
            PipelineBindPoint = PipelineBindPoint.Graphics,
            ColorAttachmentCount = (uint)outputDesc.ColorFormats.Length,
            PColorAttachments = colorAttachmentRefs
        };

        if (outputDesc.DepthFormat != null)
        {
            subpass.PDepthStencilAttachment = &depthAttachmentRef;
            attachments[attachmentCount++] = depthAttachmentDesc;
        }

        SubpassDependency* dependencies = stackalloc SubpassDependency[2];
        dependencies[0] = VkBarriers.ExternalToPass(gd);
        dependencies[1] = VkBarriers.PassToExternal(gd);

        uint viewMask = VkFramebuffer.ViewMask(outputDesc.ViewCount);
        RenderPassMultiviewCreateInfo multiview = new()
        {
            SType = StructureType.RenderPassMultiviewCreateInfo,
            SubpassCount = 1,
            PViewMasks = &viewMask,
            CorrelationMaskCount = 1,
            PCorrelationMasks = &viewMask,
        };
        if (viewMask != 0)
            renderPassCI.PNext = &multiview;

        renderPassCI.AttachmentCount = attachmentCount;
        renderPassCI.PAttachments = attachments;
        renderPassCI.SubpassCount = 1;
        renderPassCI.PSubpasses = &subpass;
        renderPassCI.DependencyCount = 2;
        renderPassCI.PDependencies = dependencies;

        gd._vk.CreateRenderPass(gd._device, in renderPassCI, null, out RenderPass renderPass).CheckResult();

        pipelineCI.RenderPass = renderPass;

        if (gd._pipelineStatistics != null)
            pipelineCI.Flags |= PipelineCreateFlags.CreateCaptureStatisticsBitKhr;
        Result created = gd._vk.CreateGraphicsPipelines(gd._device, gd._driverPipelineCache, 1, in pipelineCI, null, out Silk.NET.Vulkan.Pipeline pipeline);

        if (created != Result.Success || pipeline.Handle == 0)
            throw new RenderException($"The driver could not create a pipeline ({created}) for program '{program.Name ?? "(unnamed)"}'.\n{program.Describe()}");
        gd.PrintPipelineStatistics(pipeline, program.Name ?? "");

        return new VkPipelineCacheEntry(
            pipeline,
            renderPass,
            gd.NextPipelineId());
    }
}
