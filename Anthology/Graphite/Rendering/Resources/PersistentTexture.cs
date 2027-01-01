using System;

namespace Prowl.Graphite.Rendering;

internal sealed class PersistentTexture(RenderResourceID id, GraphTextureDesc description, MaterialPropertyType type)
{
    public RenderResourceID Id { get; } = id;

    public RenderTexture? Texture { get; private set; }

    public uint Slot { get; private set; }

    public void Release(RenderStore store)
    {
        if (Texture != null)
            store.Retire(Texture);
        Texture = null;
    }

    public RenderTexture Resolve(GraphicsDevice device, IMaterialResources resources, out bool changed)
    {
        changed = Texture == null;
        if (changed)
            Slot = resources.TextureSlot(Create(device).ColorTextures[0], type, "black");
        return Texture!;
    }

    public RenderTexture Resolve(GraphicsDevice device, Func<RenderTexture, uint> slotOf, out bool changed)
    {
        changed = Texture == null;
        if (changed)
            Slot = slotOf(Create(device));
        return Texture!;
    }

    private RenderTexture Create(GraphicsDevice device)
        => Texture = new RenderTexture(device, Describe(description)) { Name = RenderResourceID.ToString(Id) ?? string.Empty };

    internal static RenderTextureDescription Describe(in GraphTextureDesc desc)
    {
        PixelFormat[] colors = desc.ColorFormats ?? Array.Empty<PixelFormat>();
        if (desc.EnableDepth && desc.DepthFormat is PixelFormat depthFormat)
            return new RenderTextureDescription((uint)desc.Width, (uint)desc.Height, colors, depthFormat, desc.SampleCount, false) { ArrayLayers = desc.ArrayLayers, MipLevels = desc.MipLevels, Cube = desc.Cube };
        return new RenderTextureDescription((uint)desc.Width, (uint)desc.Height, colors, desc.EnableDepth, desc.SampleCount, false) { ArrayLayers = desc.ArrayLayers, MipLevels = desc.MipLevels, Cube = desc.Cube };
    }
}
