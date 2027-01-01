// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Graphite;
using Prowl.Graphite.ShaderDef;
using Prowl.Runtime.Resources;

using GTexture = Prowl.Graphite.Texture;

namespace Prowl.Runtime;

/// <summary>Copies the window target to the swapchain, last in the frame, which presents it.</summary>
internal sealed class WindowPresent
{
    private ShaderPass? _copy;
    private readonly PropertySet _properties = new();
    private static readonly Keyword s_present = new("MODE", "PRESENT");

    public void Add(FrameGraph graph, Framebuffer swapchain, GTexture source)
    {
        graph.AddPass("Present", (Present: this, Target: graph.ImportTarget(swapchain), Input: graph.Import(source), Source: source), static (pass, s) =>
        {
            pass.Write(s.Target, firstWrite: new TargetLoadStoreOps(new AttachmentOps(LoadAction.DontCare, StoreAction.Store), AttachmentOps.Discard));
            pass.Read(s.Input);
        }, static (context, s) => s.Present.Render(context.Command, s.Source));
    }

    private void Render(CommandBuffer cmd, GTexture source)
    {
        if (_copy == null)
        {
            ShaderDefinition definition = ShaderParser.Parse(EmbeddedResources.ReadAllText("Assets/Defaults/Shaders/PaperCanvas.shader"));
            definition.Create(Graphics.Device!, Graphics.ShaderCompiler);
            _copy = definition.Passes![1];
        }

        _properties.SetTexture("_MainTex", source, Graphics.GetSampler(SamplerDescription.Point));
        _properties.SetFloat("_Offset", 1f);
        cmd.SetShader(_copy, [s_present]);
        cmd.SetVertexSource(VertexSource.None);
        cmd.SetProperties(_properties);
        cmd.Draw(3);
    }
}
