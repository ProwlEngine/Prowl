using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Graphite.ShaderDef;
using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>A copy to the host the renderer records after a frame's views.</summary>
internal sealed class ReadbackRequest
{
    public Texture? Texture;
    public TextureRegion Region;
    public DeviceBuffer? Buffer;
    public uint Offset, Size;
    public Action<TextureReadback>? TextureDone;
    public Action<BufferReadback>? BufferDone;
    public DeviceBuffer? Staging;
    public ulong Execution;
    public int Attempts;
    public string? Error;
    public string? Name;
}

/// <summary>Makes the staging buffers of a frame's readbacks and drops the requests whose source was disposed.</summary>
internal sealed class ReadbackStaging(GraphicsDevice device, Action<RendererError> report)
{
    public readonly List<ReadbackRequest> Requests = [];

    public void Prepare(List<ReadbackRequest> requests)
    {
        Requests.Clear();
        for (int i = requests.Count - 1; i >= 0; i--)
        {
            ReadbackRequest request = requests[i];
            if (request.Texture?.IsDisposed == true || request.Buffer?.IsDisposed == true)
            {
                request.Error = "The texture or buffer was disposed before it was copied.";
                report(new RendererError("readback.disposed", "A readback's texture or buffer was disposed before it was copied.", RendererErrorSeverity.Warning, (object?)request.Texture ?? request.Buffer));
                continue;
            }
            uint bytes = request.Texture is { } texture ? request.Region.Width * request.Region.Height * request.Region.Depth * texture.Format.GetSizeInBytes() : request.Size;
            request.Staging ??= device.ResourceFactory.CreateBuffer(new BufferDescription(bytes, BufferUsage.Staging));
            Requests.Add(request);
        }
    }
}

/// <summary>Copies a readback's texture or buffer into its staging buffer.</summary>
internal static class ReadbackPasses
{
    public static void Add(FrameGraph graph, ReadbackRequest request)
    {
        if (request.Texture is { } texture)
        {
            graph.AddPass("Graphite.ReadbackTexture", (Request: request, Source: graph.Import(texture)), static (builder, s) => builder.Read(s.Source, TextureState.TransferSrc),
                static (context, s) => context.Command.CopyTextureToBuffer(context.Get(s.Source).ColorTextures[0], s.Request.Staging!, 0, s.Request.Region));
        }
        else
        {
            graph.AddPass("Graphite.ReadbackBuffer", (Request: request, Source: graph.Import(request.Buffer!)), static (builder, s) => builder.Read(s.Source, BufferAccess.TransferRead),
                static (context, s) => context.Command.CopyBuffer(context.Get(s.Source), s.Request.Offset, s.Request.Staging!, 0, s.Request.Size));
        }
    }
}
