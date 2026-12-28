// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Threading;

using Prowl.Graphite;
using Prowl.Graphite.Rendering;
using Prowl.Graphite.ShaderDef;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using GTexture = Prowl.Graphite.Texture;

namespace Prowl.Runtime.Video;

/// <summary>
/// A texture showing frames as they were compressed. The planes are uploaded as they are, and a pass turns them into
/// colour on the GPU ahead of everything drawn in the same game frame.
/// </summary>
internal sealed class VideoTexture : IDisposable
{
    internal const string ShaderFile = "Shaders/VideoFrame.shader";

    // Everything one pass needs. The render thread reads it, so it is replaced rather than changed.
    private sealed record Source(GTexture Luma, GTexture U, GTexture V, GTexture? Alpha, VideoPlanes Planes)
    {
        public void Release()
        {
            foreach (GTexture? texture in (GTexture?[])[Luma, U, V, Alpha]) Graphics.DeferDispose(texture);
        }
    }

    private Source? _source;
    private Convert? _convert;
    private Renderer? _renderer;

    /// <summary>The frames in colour, with straight alpha.</summary>
    public Texture2D Texture { get; }

    public VideoTexture(int width, int height)
    {
        Texture = new Texture2D((uint)width, (uint)height, TextureFormat.RGBA8, srgb: true) { Name = "Video" };
        Texture.SetWrap(WrapMode.Clamp);
    }

    /// <summary>Shows a frame of the texture's size from the next time the game draws. Main thread.</summary>
    public void Set(byte[] pixels, in VideoPlanes planes)
    {
        if (Graphics.Device is not { } device || Graphics.Renderer is not { } renderer || Texture.GpuTexture is not { } target) return;

        Source? source = _source;
        if (source == null || source.Planes.ChromaWidth != planes.ChromaWidth || source.Planes.ChromaHeight != planes.ChromaHeight
            || source.Planes.HasAlpha != planes.HasAlpha)
        {
            source?.Release();
            source = new Source(Make(device, planes.Width, planes.Height), Make(device, planes.ChromaWidth, planes.ChromaHeight),
                Make(device, planes.ChromaWidth, planes.ChromaHeight), planes.HasAlpha ? Make(device, planes.Width, planes.Height) : null, planes);
        }
        else if (source.Planes != planes)
        {
            source = source with { Planes = planes };
        }
        _source = source;

        // Together, as the render thread may still be drawing the frame before and must not see half of this one.
        device.Record(cmd =>
        {
            int at = 0;
            foreach (GTexture? plane in (GTexture?[])[source.Luma, source.U, source.V, source.Alpha])
            {
                if (plane == null) continue;
                int size = checked((int)(plane.Width * plane.Height));
                cmd.UpdateTexture<byte>(plane, pixels.AsSpan(at, size), TextureRegion.Whole(plane));
                at += size;
            }
        }, "Video frame");

        if (!ReferenceEquals(_renderer, renderer))
        {
            Detach();
            _renderer = renderer;
            renderer.FrameFeatures.Add(_convert = new Convert(target));
        }
        _convert!.Show(source);
    }

    public void Dispose()
    {
        Detach();
        _source?.Release();
        _source = null;
        if (Texture.IsValid()) Texture.Dispose();
    }

    private void Detach()
    {
        if (_convert != null) _renderer?.FrameFeatures.Remove(_convert);
        _convert = null;
        _renderer = null;
    }

    private static GTexture Make(GraphicsDevice device, int width, int height)
    {
        GTexture texture = device.ResourceFactory.CreateTexture(TextureDescription.Texture2D((uint)width, (uint)height, 1, 1, PixelFormat.R8_UNorm, TextureUsage.Sampled));
        texture.Name = "Video Plane";
        return texture;
    }

    internal static ShaderDefinition LoadShader()
    {
        using var reader = new StreamReader(typeof(VideoTexture).Assembly.GetManifestResourceStream(ShaderFile)!);
        return ShaderParser.Parse(reader.ReadToEnd());
    }

    /// <summary>Converts the last frame shown, once, before any view is drawn.</summary>
    private sealed class Convert(GTexture target) : FrameFeature(FrameSlot.BeforeViews)
    {
        // Made once for every video. Render thread.
        private static ShaderPass? s_shader;
        private static GraphicsDevice? s_device;

        private static int s_count;

        // The graph knows what a pass makes by name.
        private readonly RenderResourceID _name = $"VideoColour{Interlocked.Increment(ref s_count)}";
        private readonly PropertySet _properties = new();
        private TextureHandle _colour;
        private Source? _next, _current;

        public void Show(Source source) => Volatile.Write(ref _next, source);

        public override bool IsActive() => (_current = Interlocked.Exchange(ref _next, null)) != null;

        public override void Setup(FrameBuilder builder)
        {
            Source source = _current!;
            foreach (GTexture? plane in (GTexture?[])[source.Luma, source.U, source.V, source.Alpha])
                if (plane != null) builder.Read(plane);

            // The graph only draws into its own textures, so it lends one to copy from.
            _colour = builder.Texture(_name, GraphTextureDesc.Sized((int)target.Width, (int)target.Height, target.Format), usage: TextureState.Attachment | TextureState.TransferSrc);
            builder.ExportToDraws(builder.Write(target, TextureState.TransferDst));
        }

        public override void Render(FrameContext context)
        {
            Source source = _current!;
            Sampler sampler = Graphics.GetSampler(SamplerDescription.Linear with
            {
                AddressModeU = SamplerAddressMode.Clamp,
                AddressModeV = SamplerAddressMode.Clamp,
                AddressModeW = SamplerAddressMode.Clamp,
            });
            _properties.SetTexture("_Luma", source.Luma, sampler);
            _properties.SetTexture("_ChromaU", source.U, sampler);
            _properties.SetTexture("_ChromaV", source.V, sampler);
            _properties.SetTexture("_Alpha", source.Alpha ?? source.Luma, sampler);
            _properties.SetFloat("_HasAlpha", source.Alpha != null ? 1 : 0);
            _properties.SetFloat4("_Red", source.Planes.Red);
            _properties.SetFloat4("_Green", source.Planes.Green);
            _properties.SetFloat4("_Blue", source.Planes.Blue);

            CommandBuffer cmd = context.Command;
            Graphite.RenderTexture colour = context.Get(_colour);
            // Stored for the copy, which the graph would not do for a texture no later pass reads.
            cmd.SetFramebuffer(colour, new TargetLoadStoreOps(new AttachmentOps(LoadAction.DontCare, StoreAction.Store), AttachmentOps.Discard));
            cmd.SetShader(Shader());
            cmd.SetVertexSource(VertexSource.None);
            cmd.SetProperties(_properties);
            cmd.Draw(3);
            cmd.CopyTexture(colour.ColorTextures[0], target);
        }

        private static ShaderPass Shader()
        {
            GraphicsDevice device = Graphics.Device!;
            if (s_shader != null && ReferenceEquals(s_device, device)) return s_shader;
            ShaderDefinition definition = LoadShader();
            definition.Create(device, Graphics.ShaderCompiler);
            s_device = device;
            return s_shader = definition.Passes![0];
        }
    }
}
