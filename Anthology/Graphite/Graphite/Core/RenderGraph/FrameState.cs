using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Prowl.Graphite;

internal sealed class FrameResource
{
    public readonly List<int> Writers = [];
    public RenderResourceID Id;
    public int Scope;
    public bool IsTexture;
    public Lifetime Lifetime;
    public bool Imported;
    public bool KeepsWrites;
    public bool IsTarget;
    public GraphTextureDesc Texture;
    public GraphBufferDesc Buffer;
    public RenderTexture? ImportedTexture;
    public DeviceBuffer? ImportedBuffer;
    public Framebuffer? TargetFramebuffer;
    public PixelFormat? TargetDepth;
    public bool Storage;
    public int Version;
    public bool Written;
    public int FirstWriter;
    public int LastAccess;
    public TextureRings? TextureRings;
    public BufferRings? BufferRings;

    public bool IsTransient => !Imported && Lifetime.IsTransient;

    public bool IsRetained => !Imported && Lifetime.IsRetained;

    public GraphResourceKind Kind => IsTexture ? GraphResourceKind.Texture : GraphResourceKind.Buffer;

    public string Name => RenderResourceID.ToString(Id) ?? Id.ToString();

    public void Reset()
    {
        Writers.Clear();
        Id = default;
        Scope = 0;
        IsTexture = false;
        Lifetime = default;
        Imported = false;
        KeepsWrites = false;
        IsTarget = false;
        Texture = default;
        Buffer = default;
        ImportedTexture = null;
        ImportedBuffer = null;
        TargetFramebuffer = null;
        TargetDepth = null;
        Storage = false;
        Version = 0;
        Written = false;
        FirstWriter = -1;
        LastAccess = -1;
        TextureRings = null;
        BufferRings = null;
    }
}

internal abstract class PassRenderer
{
    internal abstract void Clear();
}

internal sealed class DataRenderer<T> : PassRenderer
{
    [AllowNull] private T _data;
    private Action<PassContext, T>? _render;

    public DataRenderer() => Run = Invoke;

    /// <summary>Calls the render with this frame's data, made once so a reused pass allocates no delegate.</summary>
    public Action<PassContext> Run { get; }

    public void Set(T data, Action<PassContext, T> render)
    {
        _data = data;
        _render = render;
    }

    private void Invoke(PassContext context) => _render?.Invoke(context, _data);

    internal override void Clear()
    {
        _data = default;
        _render = null;
    }
}

internal sealed class FramePass
{
    public readonly List<ResourceAccess> Accesses = [];
    public string Name = "";
    public int Group;
    public Action<PassContext>? Render;
    private PassRenderer? _cachedRenderer;
    public GpuTimer? Timer;
    public bool SideEffects;
    public bool Culled;

    public bool Declares(int resource)
    {
        foreach (ResourceAccess access in Accesses)
        {
            if (access.Resource == resource)
                return true;
        }
        return false;
    }

    internal void RentDataRenderer<T>(T data, Action<PassContext, T> render)
    {
        if (_cachedRenderer is not DataRenderer<T> cached)
        {
            cached = new DataRenderer<T>();
            _cachedRenderer = cached;
        }
        cached.Set(data, render);
        Render = cached.Run;
    }

    internal void ReleaseCallbacks()
    {
        Render = null;
        _cachedRenderer?.Clear();
    }

    public void Reset(string name, int group)
    {
        Accesses.Clear();
        Name = name;
        Group = group;
        ReleaseCallbacks();
        Timer = null;
        SideEffects = false;
        Culled = false;
    }
}
