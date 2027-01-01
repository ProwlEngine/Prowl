using Xunit;

namespace Prowl.Graphite.Rendering.Tests;

[Collection("GPU Tests")]
public sealed class TargetSetsTests
{
    [Fact]
    public void Framebuffers_AreKept_UntilATargetIsDisposed()
    {
        using GraphicsDevice device = GraphicsDevice.CreateVulkan(new GraphicsDeviceOptions(true));
        using TargetSets sets = new();
        TextureDescription desc = TextureDescription.Texture2D(4, 4, 1, 1, PixelFormat.R8_G8_B8_A8_UNorm, TextureUsage.RenderTarget);
        using Texture shared = device.ResourceFactory.CreateTexture(desc);
        using Texture kept = device.ResourceFactory.CreateTexture(desc);
        Texture gone = device.ResourceFactory.CreateTexture(TextureDescription.Texture2D(4, 4, 1, 1, PixelFormat.D32_Float, TextureUsage.DepthStencil));
        Framebuffer keptSet = sets.Get(device.ResourceFactory, 1, null, shared, kept);
        Framebuffer goneSet = sets.Get(device.ResourceFactory, 1, gone, shared);

        for (int i = 0; i < 20; i++)
            sets.Age();
        Assert.Same(keptSet, sets.Get(device.ResourceFactory, 1, null, shared, kept));
        Assert.Same(goneSet, sets.Get(device.ResourceFactory, 1, gone, shared));

        gone.Dispose();
        sets.Age();
        Assert.True(goneSet.IsDisposed);
        Assert.False(keptSet.IsDisposed);
    }
}
