using System;
using System.Collections.Generic;

using Silk.NET.Windowing;

using Xunit;

namespace Prowl.Graphite.Tests;

// A device made presentable is created before its window, as Prowl does to open the device while the window is still
// being made, and gets its main swapchain once the window exists.
public class PresentableDeviceTests
{
    private static GraphicsDevice CreatePresentableDevice()
        => GraphicsDevice.CreateVulkan(new GraphicsDeviceOptions(true), null, new VulkanDeviceOptions { Presentable = true });

    private static SwapchainDescription DescribeSwapchain(IWindow window) => new()
    {
        Source = SwapchainSource.CreateVulkan(window.VkSurface!),
        Width = (uint)window.Size.X,
        Height = (uint)window.Size.Y,
    };

    [Fact]
    public void CreateMainSwapchain_OnAPresentableDevice_ClearsAndPresents()
    {
        using GraphicsDevice gd = CreatePresentableDevice();
        Assert.Null(gd.MainSwapchain);

        using IWindow window = TestUtils.CreateWindow(GraphicsBackend.Vulkan);
        try
        {
            Swapchain swapchain = gd.CreateMainSwapchain(DescribeSwapchain(window));
            Assert.Same(swapchain, gd.MainSwapchain);

            // As Prowl's warm-up present does: a graph that writes the swapchain presents it.
            using (FrameGraph graph = new(gd, "Present"))
            {
                TextureHandle target = graph.ImportTarget(swapchain.Framebuffer);
                graph.AddPass("Clear", pass => pass.Write(target, firstWrite: new TargetLoadStoreOps(AttachmentOps.Clear(new Prowl.Vector.Color(0f, 0f, 0f, 1f)), AttachmentOps.Discard)), _ => { });
                graph.Execute();
            }
            gd.WaitForIdle();
        }
        finally
        {
            // The swapchain's surface belongs to the window, so it goes first.
            gd.WaitForIdle();
            gd.MainSwapchain?.DetachSurface();
        }
    }

    [Fact]
    public void CreateMainSwapchain_Twice_Throws()
    {
        using GraphicsDevice gd = CreatePresentableDevice();
        using IWindow window = TestUtils.CreateWindow(GraphicsBackend.Vulkan);
        try
        {
            gd.CreateMainSwapchain(DescribeSwapchain(window));
            Assert.Throws<InvalidOperationException>(() => gd.CreateMainSwapchain(DescribeSwapchain(window)));
        }
        finally
        {
            gd.MainSwapchain?.DetachSurface();
        }
    }

    [Fact]
    public void CreateSurface_ThenCreateMainSwapchainOnAWorker_Presents()
    {
        using GraphicsDevice gd = CreatePresentableDevice();
        using IWindow window = TestUtils.CreateWindow(GraphicsBackend.Vulkan);
        try
        {
            // As Prowl does: the surface on the thread that owns the window, the swapchain and first present on a worker.
            SwapchainDescription description = DescribeSwapchain(window);
            description.Source = gd.CreateSurface(description.Source);
            System.Threading.Tasks.Task.Run(() =>
            {
                Swapchain swapchain = gd.CreateMainSwapchain(description);
                using FrameGraph graph = new(gd, "Present");
                TextureHandle target = graph.ImportTarget(swapchain.Framebuffer);
                graph.AddPass("Clear", pass => pass.Write(target, firstWrite: new TargetLoadStoreOps(AttachmentOps.Clear(new Prowl.Vector.Color(0f, 0f, 0f, 1f)), AttachmentOps.Discard)), _ => { });
                graph.Execute();
            }).GetAwaiter().GetResult();
            gd.WaitForIdle();
        }
        finally
        {
            gd.WaitForIdle();
            gd.MainSwapchain?.DetachSurface();
        }
    }

    [Fact]
    public void CreateSurface_OnADeviceNotMadePresentable_Throws()
    {
        using GraphicsDevice gd = GraphicsDevice.CreateVulkan(new GraphicsDeviceOptions(true));
        using IWindow window = TestUtils.CreateWindow(GraphicsBackend.Vulkan);

        Assert.Throws<InvalidOperationException>(() => gd.CreateSurface(SwapchainSource.CreateVulkan(window.VkSurface!)));
    }

    [Fact]
    public void CreateMainSwapchain_OnADeviceNotMadePresentable_Throws()
    {
        using GraphicsDevice gd = GraphicsDevice.CreateVulkan(new GraphicsDeviceOptions(true));
        using IWindow window = TestUtils.CreateWindow(GraphicsBackend.Vulkan);

        Assert.Throws<InvalidOperationException>(() => gd.CreateMainSwapchain(DescribeSwapchain(window)));
        Assert.Null(gd.MainSwapchain);
    }

    [Fact]
    public void ImportTarget_OnSwapchain_WrapsEachAcquiredImage_OnceAcrossFrames()
    {
        using GraphicsDevice gd = CreatePresentableDevice();
        using IWindow window = TestUtils.CreateWindow(GraphicsBackend.Vulkan);
        try
        {
            Swapchain swapchain = gd.CreateMainSwapchain(DescribeSwapchain(window));
            Dictionary<Texture, RenderTexture> wrappers = [];
            int reused = 0;
            for (int frame = 0; frame < 8; frame++)
            {
                Texture current = swapchain.Framebuffer.ColorTargets[0].Target;
                RenderTexture? resolved = null;
                using FrameGraph graph = new(gd, $"Present{frame}");
                TextureHandle target = graph.ImportTarget(swapchain.Framebuffer);
                graph.AddPass("Draw",
                    pass => pass.Write(target, firstWrite: new TargetLoadStoreOps(AttachmentOps.Clear(new Prowl.Vector.Color(0f, 0f, 0f, 1f)), AttachmentOps.Discard)),
                    context => resolved = context.Get(target));
                graph.Execute();
                Assert.NotNull(resolved);
                Assert.Same(current, resolved.ColorTextures[0]);
                if (wrappers.TryGetValue(current, out RenderTexture? earlier))
                {
                    Assert.Same(earlier, resolved);
                    reused++;
                }
                else
                {
                    wrappers.Add(current, resolved);
                }
            }
            gd.WaitForIdle();
            Assert.True(wrappers.Count >= 2, $"Expected rotating swapchain images, saw {wrappers.Count}.");
            Assert.True(reused > 0, "Expected an image to come round again within 8 frames.");
        }
        finally
        {
            gd.WaitForIdle();
            gd.MainSwapchain?.DetachSurface();
        }
    }
}
