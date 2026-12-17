// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

using Prowl.Graphite;
using Prowl.Graphite.ShaderDef;
using Prowl.Quill;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using GTexture = Prowl.Graphite.Texture;
using IndexFormat = Prowl.Graphite.IndexFormat;
using RenderTexture = Prowl.Runtime.Resources.RenderTexture;

namespace Prowl.Runtime.GUI;

/// <summary>
/// Draws Paper's canvas through Graphite. Each frame's geometry and draw calls are copied when Paper hands them over,
/// and drawn by a host pass after the frame's views, into <see cref="Target"/> or the window, so the UI can show
/// what the views drew. Backdrop blur captures what is under a frosted shape and blurs it with dual Kawase.
/// </summary>
public sealed class PaperRenderer : ICanvasRenderer
{
    // How far below the target the blur pyramid starts: 1 is half resolution, 2 a quarter
    private const int BlurBaseShift = 2;
    private const int MaxBlurLevels = 6;

    // Measured blur of the pipeline, as a standard deviation in screen pixels. Rows are 1 to 4 iterations, columns are
    // offsets 1 to 3 in steps of 0.25. Offset 3 on one row matches offset 1 on the next, so the table is one smooth range.
    private static readonly float[,] s_blurSigmaTable =
    {
        { 4.17f, 5.02f, 5.69f, 6.36f, 6.93f, 7.43f, 7.86f, 8.32f, 8.72f },
        { 8.72f, 11.07f, 12.64f, 14.04f, 15.15f, 16.09f, 16.93f, 17.89f, 18.80f },
        { 17.63f, 23.15f, 26.25f, 28.84f, 30.90f, 32.71f, 34.39f, 36.37f, 38.25f },
        { 35.35f, 47.56f, 53.39f, 58.16f, 62.10f, 65.67f, 69.04f, 73.03f, 76.81f },
    };
    private const float BlurOffsetMin = 1f;
    private const float BlurOffsetStep = 0.25f;
    private const float CaptureSigma = 0.866f;
    private const float SigmaPerRadius = 0.25f;

    private static readonly Keyword s_blurDown = new("MODE", "DOWN");
    private static readonly Keyword s_blurUp = new("MODE", "UP");
    private static readonly Keyword s_blurCopy = new("MODE", "COPY");

    private Texture2D _defaultTexture = null!;
    private int _fbWidth;
    private int _fbHeight;
    private readonly Dictionary<Framebuffer, UiPass> _passes = [];

    public bool SupportsBackdropBlur => true;

    /// <summary>Where the UI draws, null for the window.</summary>
    public RenderTexture? Target { get; set; }

    // A pass per target, since it keeps the blur chain built for that target's size
    private UiPass PassFor(Framebuffer target)
    {
        if (_passes.TryGetValue(target, out UiPass? existing))
            return existing;

        List<Framebuffer> stale = [];
        foreach (Framebuffer framebuffer in _passes.Keys)
            if (framebuffer.IsDisposed) stale.Add(framebuffer);
        foreach (Framebuffer framebuffer in stale)
        {
            Graphics.DeferDispose(_passes[framebuffer]);
            _passes.Remove(framebuffer);
        }

        UiPass created = new(new Graphite.RenderTexture(target));
        _passes[target] = created;
        return created;
    }

    public void Initialize(int width, int height)
    {
        _defaultTexture = new Texture2D(1, 1) { Name = "Paper White" };
        _defaultTexture.SetData(new Memory<byte>([255, 255, 255, 255]), 0, 0, 1, 1);
        UpdateProjection(width, height);
    }

    public void UpdateProjection(int width, int height)
    {
        _fbWidth = Math.Max(1, width);
        _fbHeight = Math.Max(1, height);
    }

    public object CreateTexture(uint width, uint height)
    {
        var texture = new Texture2D(width, height) { Name = "Paper Texture" };
        texture.SetWrap(WrapMode.Clamp);
        return texture;
    }

    public Int2 GetTextureSize(object texture)
    {
        if (texture is GTexture raw) return new Int2((int)raw.Width, (int)raw.Height);
        if (texture is not Texture2D tex) throw new ArgumentException("Invalid texture type");
        return new Int2((int)tex.Width, (int)tex.Height);
    }

    public void SetTextureData(object texture, IntRect bounds, byte[] data)
    {
        if (texture is not Texture2D tex) throw new ArgumentException("Invalid texture type");
        tex.SetData(new Memory<byte>(data), bounds.Min.X, bounds.Min.Y, (uint)bounds.Size.X, (uint)bounds.Size.Y);
    }

    public void DestroyTexture(object texture)
    {
        if (texture is Texture2D tex && tex.IsValid()) tex.Dispose();
    }

    /// <summary>
    /// Whether a texture Paper draws already holds premultiplied colour.
    /// </summary>
    /// <param name="texture">The texture a draw samples, or <c>null</c> for none.</param>
    /// <returns><c>true</c> if the texture contains premultiplied colour; otherwise <c>false</c>.</returns>
    public static bool IsPremultiplied(object? texture) => texture switch
    {
        Texture2D tex => tex.IsPremultiplied,
        GTexture raw => (raw.Usage & TextureUsage.RenderTarget) != 0,
        _ => false,
    };

    private static Float4 ToFloat4(Color32 color) => new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);

    /// <summary>One draw call's values, worked out on the main thread so the render thread reads nothing of Paper's.</summary>
    public struct Call
    {
        public int ElementCount;
        public GTexture? Texture, Font;
        public TextureView? TextureView;
        public Sampler? TextureSampler, FontSampler;
        public Float4 TextOutlineColor, TextShadowColor, TextEffect;
        public Float4 ScissorTransform; public Float2 ScissorTranslation, ScissorExtent;
        public Float4 BrushTransform; public Float2 BrushTranslation;
        public int BrushType;
        public Float4 BrushColor1, BrushColor2, BrushParams;
        public Float2 BrushParams2;
        public Float4 TextureTransform; public Float2 TextureTranslation;
        public bool TexturePremultiplied;
        public float Blur;
    }

    /// <summary>A frame of UI as copied from Paper, and the target it draws into.</summary>
    public sealed class UiView
    {
        public required Framebuffer? Framebuffer;
        public required uint Width, Height;
        public required byte[] Vertices;
        public required int VertexBytes;
        public required uint[] Indices;
        public required int IndexCount;
        public required Call[] Calls;
        public required int CallCount;
        public required GTexture[] Sampled;
        public required float SdfRange;
        public required float TextEffectReach;
        public required bool Clear;
        public required Sampler LinearClamp;
        public required GTexture White;
        public bool Pooled = true;

        private int _references = 1;

        /// <summary>Keeps the geometry from going back to the pool until a matching <see cref="Release"/>, for each view that draws it.</summary>
        public void Retain() => Interlocked.Increment(ref _references);

        // Returns the pooled geometry copies once every holder is done with them
        public void Release()
        {
            if (!Pooled || Interlocked.Decrement(ref _references) > 0) return;
            ArrayPool<byte>.Shared.Return(Vertices);
            ArrayPool<uint>.Shared.Return(Indices);
            ArrayPool<Call>.Shared.Return(Calls, clearArray: true);
        }
    }

    // Where one draw of a frame goes: the target, what frosted shapes blur (the target itself when null), whether it
    // stores linear colour, and whether it holds its top row first as a view's colour does
    private readonly record struct DrawTarget(Framebuffer Framebuffer, GTexture? Backdrop, bool Linear, bool TopRowFirst)
    {
        public GTexture Source => Backdrop ?? Framebuffer.ColorTargets[0].Target;
    }

    private readonly List<GTexture> _sampled = [];

    public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> drawCalls)
    {
        if (Graphics.Device == null) return;
        RenderTexture? target = Target.IsValid() ? Target : Graphics.WindowTarget;
        if (target.IsNotValid() || target.Framebuffer is not { } framebuffer) return;

        UiView frame = Capture(canvas, drawCalls, framebuffer, (uint)target.Width, (uint)target.Height, pooled: true);
        UiPass pass = PassFor(framebuffer);
        Graphics.AddHostPass(graph => pass.Add(graph, frame));
    }

    /// <summary>A frame of Paper's draw calls copied for a feature to draw into any number of views, sized to the canvas.</summary>
    public UiView? Capture(Canvas canvas, IReadOnlyList<DrawCall> drawCalls)
    {
        if (Graphics.Device == null) return null;
        uint width = (uint)Math.Max(1, (int)MathF.Round(canvas.Width * canvas.FramebufferScale));
        uint height = (uint)Math.Max(1, (int)MathF.Round(canvas.Height * canvas.FramebufferScale));
        return Capture(canvas, drawCalls, null, width, height, pooled: true);
    }

    private UiView Capture(Canvas canvas, IReadOnlyList<DrawCall> drawCalls, Framebuffer? framebuffer, uint width, uint height, bool pooled)
    {
        float fbScale = canvas.FramebufferScale;
        GTexture white = _defaultTexture.GpuTexture!;
        int callCount = drawCalls.Count;
        Call[] calls = pooled ? ArrayPool<Call>.Shared.Rent(callCount) : new Call[callCount];
        for (int i = 0; i < callCount; i++)
        {
            DrawCall drawCall = drawCalls[i];
            Texture2D? texture = drawCall.Texture as Texture2D;
            Texture2D? font = drawCall.FontAtlas as Texture2D;
            ref Call call = ref calls[i];
            call.ElementCount = drawCall.ElementCount;
            call.Texture = texture.IsValid() ? texture.GpuIfLoaded : drawCall.Texture as GTexture;
            call.TextureView = texture.IsValid() ? texture.DisplayViewIfLoaded : null;
            call.TextureSampler = texture.IsValid() ? Graphics.GetSampler(texture.SamplerUnchecked) : null;
            call.TexturePremultiplied = call.Texture != null && IsPremultiplied(texture.IsValid() ? texture : call.Texture);
            call.Font = font.IsValid() ? font.GpuIfLoaded : null;
            call.FontSampler = font.IsValid() ? Graphics.GetSampler(font.SamplerUnchecked) : null;
            drawCall.GetTextEffect(out call.TextOutlineColor, out call.TextShadowColor, out call.TextEffect);
            drawCall.GetScissor(fbScale, out call.ScissorTransform, out call.ScissorTranslation, out call.ScissorExtent);
            drawCall.GetBrushTransform(fbScale, out call.BrushTransform, out call.BrushTranslation);
            call.BrushType = (int)drawCall.Brush.Type;
            call.BrushColor1 = ToFloat4(drawCall.Brush.Color1);
            call.BrushColor2 = ToFloat4(drawCall.Brush.Color2);
            call.BrushParams = new Float4(drawCall.Brush.Point1.X, drawCall.Brush.Point1.Y, drawCall.Brush.Point2.X, drawCall.Brush.Point2.Y);
            call.BrushParams2 = new Float2(drawCall.Brush.CornerRadii, drawCall.Brush.Feather);
            drawCall.GetTextureTransform(fbScale, out call.TextureTransform, out call.TextureTranslation);
            call.Blur = (float)drawCall.Brush.BackdropBlur;
        }

        List<GTexture> sampled = _sampled;
        sampled.Clear();
        for (int i = 0; i < callCount; i++)
        {
            ref Call call = ref calls[i];
            if (call.Texture is { } gpu && (gpu.Usage & TextureUsage.RenderTarget) != 0 && !sampled.Contains(gpu))
                sampled.Add(gpu);
        }
        bool drawnUnder = framebuffer == null;
        if (framebuffer != null)
        {
            foreach (FramebufferAttachment attachment in framebuffer.ColorTargets)
                sampled.Remove(attachment.Target);
            foreach (Graphite.Rendering.RenderView view in Graphics.FrameViews)
                if (view.Target == framebuffer) drawnUnder = true;
        }

        ReadOnlySpan<byte> vertexBytes = MemoryMarshal.AsBytes(canvas.Vertices);
        byte[] vertices = pooled ? ArrayPool<byte>.Shared.Rent(vertexBytes.Length) : new byte[vertexBytes.Length];
        vertexBytes.CopyTo(vertices);
        uint[] indices = pooled ? ArrayPool<uint>.Shared.Rent(canvas.Indices.Length) : new uint[canvas.Indices.Length];
        canvas.Indices.CopyTo(indices);

        return new UiView
        {
            Framebuffer = framebuffer,
            Width = width,
            Height = height,
            Vertices = vertices,
            VertexBytes = vertexBytes.Length,
            Indices = indices,
            IndexCount = canvas.Indices.Length,
            Calls = calls,
            CallCount = callCount,
            Sampled = sampled.Count == 0 ? [] : sampled.ToArray(),
            SdfRange = canvas.Text.FontEngine.DistanceRange,
            TextEffectReach = canvas.TextEffectReach,
            Clear = !drawnUnder,
            LinearClamp = Graphics.GetSampler(SamplerDescription.Linear with { AddressModeU = SamplerAddressMode.Clamp, AddressModeV = SamplerAddressMode.Clamp, AddressModeW = SamplerAddressMode.Clamp }),
            White = white,
            Pooled = pooled,
        };
    }

    /// <summary>
    /// Maps a pixel blur radius onto dual Kawase iterations and a sample offset using the measured
    /// <see cref="s_blurSigmaTable"/>. <paramref name="blurMix"/> is how much of the blurred result to use over the sharp
    /// capture, below 1 only for radii weaker than the pyramid's lightest blur.
    /// </summary>
    private static void ComputeBlurParams(float radius, out int iterations, out float offset, out float blurMix)
    {
        float sigma = radius * SigmaPerRadius;
        float minSigma = s_blurSigmaTable[0, 0];
        iterations = 1;
        offset = BlurOffsetMin;
        blurMix = 1f;

        if (sigma <= minSigma)
        {
            float capture = CaptureSigma * CaptureSigma;
            blurMix = Math.Clamp((sigma * sigma - capture) / (minSigma * minSigma - capture), 0f, 1f);
            return;
        }

        int rows = s_blurSigmaTable.GetLength(0), cols = s_blurSigmaTable.GetLength(1);
        int row = 0;
        while (row < rows - 1 && sigma > s_blurSigmaTable[row, cols - 1]) row++;
        iterations = row + 1;

        int col = 1;
        while (col < cols - 1 && sigma > s_blurSigmaTable[row, col]) col++;
        float lo = s_blurSigmaTable[row, col - 1], hi = s_blurSigmaTable[row, col];
        float t = Math.Clamp((sigma - lo) / (hi - lo), 0f, 1f);
        offset = BlurOffsetMin + (col - 1 + t) * BlurOffsetStep;
    }

    /// <summary>Draws captured frames of UI into a target, keeping the blur chain frosted shapes need. Render thread only.</summary>
    public sealed class UiPass : IDisposable
    {
        // One compiled canvas program for every pass on the device. Render thread only.
        private static GraphicsDevice? s_device;
        private static ShaderPass? s_canvasPass;
        private static GraphicsProgram? s_canvas;
        private static ShaderPass? s_blur;
        private readonly Graphite.RenderTexture? _target;
        private readonly PropertySet _properties = new();
        private readonly PropertySet _blurProperties = new();
        private readonly List<TextureHandle> _reads = [];
        private readonly Func<PassBuilder, UiView> _setup;
        private readonly Action<PassContext, UiView> _render;
        private TextureHandle _targetHandle;
        private TargetLoadStoreOps _ops;
        private UiView? _pendingView;

        // Rebound to each frame's transient buffers; the recorded draws read it as they are issued
        private readonly VertexSource _source = new();

        private readonly GTexture?[] _blurTex = new GTexture?[MaxBlurLevels];
        private readonly Framebuffer?[] _blurFB = new Framebuffer?[MaxBlurLevels];
        private GTexture? _capture;
        private Framebuffer? _captureFB;
        private uint _builtW, _builtH;
        private PixelFormat _builtFormat;

        public UiPass(Graphite.RenderTexture? target)
        {
            _target = target;
            _setup = SetupPass;
            _render = RenderPass;
        }

        // Sampled as well so the backdrop blur may read what is already in the target
        public void Add(FrameGraph graph, UiView view)
        {
            ArgumentNullException.ThrowIfNull(graph);
            ArgumentNullException.ThrowIfNull(view);
            try
            {
                ArgumentNullException.ThrowIfNull(_target);
                _targetHandle = graph.Import(_target);
                _ops = new TargetLoadStoreOps(view.Clear ? AttachmentOps.Clear(new Color(0f, 0f, 0f, 1f)) : AttachmentOps.Loaded, AttachmentOps.Loaded);
                _reads.Clear();
                for (int i = 0; i < view.Sampled.Length; i++)
                    _reads.Add(graph.Import(view.Sampled[i]));
                _pendingView = view;
                graph.AddPass("Paper", _setup, _render);
            }
            catch
            {
                view.Release();
                throw;
            }
            finally
            {
                _pendingView = null;
                _reads.Clear();
            }
        }

        private UiView SetupPass(PassBuilder pass)
        {
            foreach (TextureHandle read in _reads)
                pass.Read(read);
            pass.Write(_targetHandle, TextureState.Attachment | TextureState.Sampled, firstWrite: _ops);
            return _pendingView ?? throw new InvalidOperationException("UiPass setup ran outside Add.");
        }

        private void RenderPass(PassContext context, UiView view)
        {
            try { Render(context, view, new DrawTarget(view.Framebuffer!, null, false, false)); }
            finally { view.Release(); }
        }

        private void EnsurePrograms(GraphicsDevice device)
        {
            if (s_canvas != null && ReferenceEquals(s_device, device)) return;
            ShaderDefinition definition = ShaderParser.Parse(EmbeddedResources.ReadAllText("Assets/Defaults/Shaders/PaperCanvas.shader"));
            definition.Create(device, Graphics.ShaderCompiler);
            ShaderPass canvasPass = definition.Passes![0];
            s_blur = definition.Passes[1];
            s_canvasPass = canvasPass;
            s_device = device;

            if (!canvasPass.GetVariant().TryGetDescription(device.BackendType, out ShaderDescription description))
                throw new InvalidOperationException("The Paper canvas shader did not compile.");
            description.VertexLayouts =
            [
                new VertexLayoutDescription(0, (uint)Vertex.SizeInBytes,
                    new VertexElementDescription("aPosition", VertexElementFormat.Float2, 0),
                    new VertexElementDescription("aTexCoord", VertexElementFormat.Float2, 8),
                    new VertexElementDescription("aColor", VertexElementFormat.Byte4_Norm, 16))
            ];
            description.BlendState = canvasPass.State.ToBlendState(BlendStateDescription.SingleDisabled);
            description.DepthStencilState = canvasPass.State.ToDepthStencilState(DepthStencilStateDescription.Disabled);
            description.RasterizerState = canvasPass.State.ToRasterizerState(new(FaceCullMode.None, FrontFace.Clockwise, true, false));
            s_canvas?.Dispose();
            s_canvas = device.ResourceFactory.CreateGraphicsProgram(description);
        }

        /// <summary>
        /// Draws a frame onto <paramref name="target"/>, already bound, frosted shapes blurring <paramref name="backdrop"/>.
        /// The frame stays as it was, so other views can draw it too.
        /// </summary>
        public void Draw(PassContext context, UiView view, Framebuffer target, GTexture? backdrop, bool linear)
            => Render(context, view, new DrawTarget(target, backdrop, linear, true));

        private void Render(PassContext context, UiView view, DrawTarget draw)
        {
            CommandBuffer cmd = context.Command;
            GraphicsDevice device = Graphics.Device!;
            EnsurePrograms(device);
            bool hasGeometry = view.CallCount > 0 && view.VertexBytes > 0 && view.IndexCount > 0;

            DeviceBuffer? vertices = null, indices = null;
            if (hasGeometry)
            {
                vertices = device.RentTransientBuffer(context.Task, new BufferDescription((uint)view.VertexBytes, BufferUsage.VertexBuffer));
                indices = device.RentTransientBuffer(context.Task, new BufferDescription((uint)(view.IndexCount * sizeof(uint)), BufferUsage.IndexBuffer));
                cmd.UpdateBuffer<byte>(vertices, 0, view.Vertices.AsSpan(0, view.VertexBytes));
                cmd.UpdateBuffer<uint>(indices, 0, view.Indices.AsSpan(0, view.IndexCount));
            }

            Framebuffer target = draw.Framebuffer;
            if (!hasGeometry) return;
            _source.SetBuffer("aPosition", vertices!).SetIndexBuffer(indices!, IndexFormat.UInt32, (uint)view.IndexCount);

            // Presented targets hold their bottom row first, a view's own colour its top row
            // A view of another shape than the canvas shows all of it, centred, with the spare room left clear
            Float2 origin = Float2.Zero, extent = new(view.Width, view.Height);
            if (draw.TopRowFirst && target.ColorTargets.Count > 0)
            {
                GTexture output = target.ColorTargets[0].Target;
                float fit = MathF.Min(output.Width / (float)view.Width, output.Height / (float)view.Height);
                extent = new Float2(output.Width / fit, output.Height / fit);
                origin = (new Float2(view.Width, view.Height) - extent) * 0.5f;
            }
            Float4x4 projection = draw.TopRowFirst
                ? Float4x4.CreateOrthoOffCenter(origin.X, origin.X + extent.X, origin.Y + extent.Y, origin.Y, -1, 1)
                : Float4x4.CreateOrthoOffCenter(0, view.Width, 0, view.Height, -1, 1);
            bool backdropDirty = true;
            float lastRadius = -1f;
            int indexOffset = 0;
            for (int c = 0; c < view.CallCount; c++)
            {
                ref Call call = ref view.Calls[c];
                float blurMix = 1f;
                GTexture? backdrop = null;
                if (call.Blur > 0f)
                {
                    backdrop = Backdrop(cmd, device, view, draw, call.Blur, ref backdropDirty, ref lastRadius, out blurMix);
                    cmd.SetFramebuffer(target, new TargetLoadStoreOps(AttachmentOps.Loaded, AttachmentOps.Loaded));
                }

                _properties.SetMatrix("projection", projection);
                // Paper composes in display space, so sRGB textures are read through their undecoded view
                if (call.TextureView != null) _properties.SetTexture("texture0", call.TextureView, call.TextureSampler ?? view.LinearClamp);
                else _properties.SetTexture("texture0", call.Texture ?? view.White, call.TextureSampler ?? view.LinearClamp);
                _properties.SetTexture("fontTexture", call.Font ?? view.White, call.FontSampler ?? view.LinearClamp);
                _properties.SetFloat("sdfPxRange", view.SdfRange);
                _properties.SetFloat4("textOutlineColor", call.TextOutlineColor);
                _properties.SetFloat4("textShadowColor", call.TextShadowColor);
                _properties.SetFloat4("textEffect", call.TextEffect);
                _properties.SetFloat("textEffectReach", view.TextEffectReach);
                _properties.SetFloat4("scissorTransform", call.ScissorTransform);
                _properties.SetFloat2("scissorTranslation", call.ScissorTranslation);
                _properties.SetFloat2("scissorExt", call.ScissorExtent);
                _properties.SetFloat4("brushTransform", call.BrushTransform);
                _properties.SetFloat2("brushTranslation", call.BrushTranslation);
                _properties.SetInt("brushType", call.BrushType);
                _properties.SetFloat4("brushColor1", call.BrushColor1);
                _properties.SetFloat4("brushColor2", call.BrushColor2);
                _properties.SetFloat4("brushParams", call.BrushParams);
                _properties.SetFloat2("brushParams2", call.BrushParams2);
                _properties.SetFloat4("textureTransform", call.TextureTransform);
                _properties.SetFloat2("textureTranslation", call.TextureTranslation);
                _properties.SetBool("texturePremultiplied", call.TexturePremultiplied);
                _properties.SetFloat2("viewportSize", extent);
                _properties.SetFloat2("viewportOrigin", origin);
                _properties.SetFloat("backdropBlurAmount", call.Blur);
                _properties.SetFloat("backdropMix", blurMix);
                _properties.SetBool("linearOutput", draw.Linear);
                _properties.SetBool("topRowFirst", draw.TopRowFirst);
                _properties.SetTexture("backdropTexture", backdrop ?? view.White, view.LinearClamp);
                _properties.SetTexture("backdropSharpTexture", backdrop != null ? _capture! : view.White, view.LinearClamp);

                if (call.ElementCount > 0)
                {
                    cmd.SetShader(s_canvas!);
                    cmd.SetVertexSource(_source);
                    cmd.SetProperties(_properties);
                    cmd.DrawIndexed((uint)call.ElementCount, 1, (uint)indexOffset, 0, 0);
                    backdropDirty = true;
                }
                indexOffset += call.ElementCount;
            }
        }

        // Copies what is in the target at half size, then dual Kawase blurs it into the pyramid's base level
        private GTexture Backdrop(CommandBuffer cmd, GraphicsDevice device, UiView view, DrawTarget draw, float radius, ref bool dirty, ref float lastRadius, out float blurMix)
        {
            EnsureTargets(device, view, draw.Source.Format);
            ComputeBlurParams(radius, out int iterations, out float offset, out blurMix);
            if (!dirty && radius == lastRadius)
                return _blurTex[0]!;
            dirty = false;
            lastRadius = radius;

            Blit(cmd, draw.Source, _captureFB!, s_blurCopy, 1f, view.LinearClamp);
            Blit(cmd, _capture!, _blurFB[0]!, s_blurDown, 1f, view.LinearClamp);
            for (int i = 0; i < iterations; i++)
                Blit(cmd, _blurTex[i]!, _blurFB[i + 1]!, s_blurDown, offset, view.LinearClamp);
            for (int i = iterations; i > 0; i--)
                Blit(cmd, _blurTex[i]!, _blurFB[i - 1]!, s_blurUp, offset, view.LinearClamp);
            return _blurTex[0]!;
        }

        private void Blit(CommandBuffer cmd, GTexture source, Framebuffer target, Keyword mode, float offset, Sampler sampler)
        {
            cmd.SetFramebuffer(target, new TargetLoadStoreOps(new AttachmentOps(LoadAction.DontCare, StoreAction.Store), AttachmentOps.Discard));
            _blurProperties.SetTexture("_MainTex", source, sampler);
            _blurProperties.SetFloat("_Offset", offset);
            cmd.SetShader(s_blur!, [mode]);
            cmd.SetVertexSource(VertexSource.None);
            cmd.SetProperties(_blurProperties);
            cmd.Draw(3);
        }

        private void EnsureTargets(GraphicsDevice device, UiView view, PixelFormat format)
        {
            if (_capture != null && _builtW == view.Width && _builtH == view.Height && _builtFormat == format) return;
            Release();
            _builtW = view.Width;
            _builtH = view.Height;
            _builtFormat = format;
            (_capture, _captureFB) = Make(device, Math.Max(1, view.Width >> 1), Math.Max(1, view.Height >> 1), format);
            for (int i = 0; i < MaxBlurLevels; i++)
                (_blurTex[i], _blurFB[i]) = Make(device, Math.Max(1, view.Width >> (i + BlurBaseShift)), Math.Max(1, view.Height >> (i + BlurBaseShift)), format);
        }

        private static (GTexture, Framebuffer) Make(GraphicsDevice device, uint width, uint height, PixelFormat format)
        {
            GTexture texture = device.ResourceFactory.CreateTexture(TextureDescription.Texture2D(width, height, 1, 1, format, TextureUsage.Sampled | TextureUsage.RenderTarget));
            texture.Name = "Paper Blur";
            return (texture, device.ResourceFactory.CreateFramebuffer(new FramebufferDescription(null, texture)));
        }

        public void Release()
        {
            _captureFB?.Dispose();
            _capture?.Dispose();
            (_capture, _captureFB) = (null, null);
            for (int i = 0; i < MaxBlurLevels; i++)
            {
                _blurFB[i]?.Dispose();
                _blurTex[i]?.Dispose();
                _blurFB[i] = null;
                _blurTex[i] = null;
            }
        }

        public void Dispose() => Release();
    }

    public void Cleanup()
    {
        Graphics.Renderer?.WaitForRenderThread();
        foreach (UiPass pass in _passes.Values)
            pass.Dispose();
        _passes.Clear();
        if (_defaultTexture.IsValid()) _defaultTexture.Dispose();
    }

    public void Dispose() => Cleanup();
}
