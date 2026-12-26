using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Prowl.Graphite.ShaderDef;
using Prowl.Vector;

using Xunit;

namespace Prowl.Graphite.Rendering.Tests;

[Collection("GPU Tests")]
public sealed class GpuCullTests
{
    private const int Size = RendererHarness.Size;

    // A two unit square of one colour at a depth of its own, so each level's surface is told apart
    private static GpuMesh Quad(RendererHarness harness, Float4 color, float z, int split = 1, params SubMesh[] subMeshes)
    {
        List<Float3> positions = new();
        List<Float4> colors = new();
        List<uint> indices = new();
        for (int y = 0; y < split; y++)
        {
            for (int x = 0; x < split; x++)
            {
                float x0 = -1 + 2f * x / split, y0 = -1 + 2f * y / split, step = 2f / split;
                uint first = (uint)positions.Count;
                positions.AddRange([new(x0, y0, z), new(x0 + step, y0, z), new(x0 + step, y0 + step, z), new(x0, y0 + step, z)]);
                colors.AddRange([color, color, color, color]);
                indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
            }
        }
        return harness.Renderer.CreateMesh(new MeshData
        {
            VertexCount = (uint)positions.Count,
            Streams =
            [
                new VertexStream { Semantic = VertexSemantic.Position, Format = VertexElementFormat.Float3, Data = MemoryMarshal.AsBytes(positions.ToArray().AsSpan()).ToArray() },
                new VertexStream { Semantic = VertexSemantic.Color, Format = VertexElementFormat.Float4, Data = MemoryMarshal.AsBytes(colors.ToArray().AsSpan()).ToArray() },
            ],
            Indices = indices.ToArray(),
            SubMeshes = subMeshes,
        });
    }

    private static Material Unlit(RendererHarness harness, Float4 color)
    {
        Material material = harness.Renderer.CreateMaterial(harness.Renderer.Standard.Unlit);
        material.Surface = new SurfaceSettings(Cull: SurfaceCull.Off);
        material.SetColor("base_color", color);
        material.SetFloat("emission_luminance", 1f / RenderView.ExposureOf(0));
        return material;
    }

    // Renders a scene of renderables at every level, culled every way the CPU culls, over frames that cross fade
    private static List<Float4[]> Render(bool gpu)
    {
        using RendererHarness harness = new(gpuCulling: gpu);
        GpuMesh red = Quad(harness, new Float4(1, 0, 0, 1), 0), green = Quad(harness, new Float4(0, 1, 0, 1), -0.25f), blue = Quad(harness, new Float4(0, 0, 1, 1), -0.5f);
        GpuMesh chunked = Quad(harness, new Float4(1, 1, 0, 1), 0, split: 40);
        LodSet lods = new([new LodLevel(green, 0.2f), new LodLevel(blue, 0.1f)], 0.03f);
        Material material = harness.Renderer.CreateMaterial(harness.Renderer.Standard.Unlit);
        material.Surface = new SurfaceSettings(Cull: SurfaceCull.Off);
        material.SetColor("base_color", new Float4(1, 1, 1, 1));
        material.SetFloat("emission_luminance", 1f / RenderView.ExposureOf(0));
        harness.World.Lod.FadeSeconds = 1;

        RenderableHandle Add(GpuMesh mesh, double x, double y, float bias = 1, uint layer = 1, RenderableFlags flags = RenderableFlags.None)
            => harness.World.Add(new RenderableDesc
            {
                Mesh = mesh,
                Lods = mesh == red ? lods : null,
                LodBias = bias,
                LayerMask = layer,
                Flags = flags,
                Transform = Double4x4.CreateTranslation(new Double3(x, y, 10)) * Double4x4.CreateScale(0.8),
            }, [material]);

        RenderableHandle near = Add(red, -3, 3, 1), middle = Add(red, -1, 3, 0.5f), far = Add(red, 1, 3, 0.25f);
        Add(red, 3, 3, 0.05f);
        RenderableHandle forced = Add(red, -3, 1);
        harness.World.ForceLod(forced, 2);
        Add(red, -1, 1, layer: 2);
        Add(red, 1, 1, flags: RenderableFlags.Hidden);
        Add(red, 100, 1);
        Add(chunked, 3.5, -3);

        RenderView view = harness.View();
        view.CullingMask = 1;
        List<Float4[]> frames = new();
        Float4[] Frame(double time) => harness.Frame(new FrameDesc { Views = new[] { view }, Time = new FrameTime { Time = time } });
        frames.Add(Frame(0));
        harness.World.SetLodBias(near, 0.5f);
        harness.World.SetLodBias(middle, 1);
        harness.World.SetLodBias(far, 0.02f);
        frames.Add(Frame(0));
        frames.Add(Frame(0.5));
        frames.Add(Frame(2));
        return frames;
    }

    private static void AssertSame(List<Float4[]> expected, List<Float4[]> actual)
    {
        for (int f = 0; f < expected.Count; f++)
        {
            for (int i = 0; i < Size * Size; i++)
                Assert.True(expected[f][i] == actual[f][i], $"frame {f} pixel {i % Size},{i / Size}: expected {expected[f][i]} actual {actual[f][i]}");
        }
    }

    [Fact]
    public void TheGpuCull_DrawsWhatTheCpuCullDraws_FadesIncluded()
    {
        List<Float4[]> cpu = Render(gpu: false), gpu = Render(gpu: true);
        AssertSame(cpu, gpu);

        // The scene is not empty and differs between the frames, so the comparison means something
        Assert.Contains(cpu[0], p => p.X > 0.5f && p.Y < 0.5f);
        Assert.NotEqual(cpu[0], cpu[3]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ARenderableWhoseLevelSharesItsMesh_CanBeRemovedOrChanged(bool gpu, bool remove)
    {
        using RendererHarness harness = new(gpuCulling: gpu);
        Shader unlit = harness.Renderer.LoadShader(ShaderParser.Parse(RendererHarness.UnlitSource(exposed: false)));
        Material red = harness.Renderer.CreateMaterial(unlit), green = harness.Renderer.CreateMaterial(unlit);
        red.SetColor("_Color", new Float4(1, 0, 0, 1));
        green.SetColor("_Color", new Float4(0, 1, 0, 1));
        GpuMesh quad = harness.CreateQuad();
        RenderableHandle Add(double x, LodSet? lods)
            => harness.World.Add(new RenderableDesc { Mesh = quad, Lods = lods, Transform = Double4x4.CreateTranslation(new Double3(x, 0, 10)) * Double4x4.CreateScale(0.5) }, [red]);
        Add(-2, null);
        RenderableHandle shared = Add(2, new LodSet([new LodLevel(quad, 0.1f)]));
        static bool Left(int pixel) => pixel % Size < Size / 2 && pixel / Size is > 4 and < 11;
        static bool Right(int pixel) => pixel % Size >= Size / 2 && pixel / Size is > 4 and < 11;

        RenderView view = harness.View();
        RendererHarness.AssertAll(new Float3(1, 0, 0), harness.Frame(view), Right);

        if (remove)
            harness.World.Remove(shared);
        else
            harness.World.SetMaterials(shared, [green]);
        Float4[] after = harness.Frame(view);
        RendererHarness.AssertAll(new Float3(1, 0, 0), after, Left);
        RendererHarness.AssertAll(remove ? default : new Float3(0, 1, 0), after, Right);
    }

    // Adds its colour to what is drawn, so a surface drawn twice is twice as bright
    private const string Additive = """
        Shader "Test/Additive"
        {
            Pass
            {
                Tags { "LightMode" = "Extra" }
                Cull Off
                ZWrite Off
                Blend One One
                GLSLPROGRAM
                Vertex
                {
                    #include "Graphite/Vertex.glsl"
                    void main() { gl_Position = Graphite_ObjectToClip(vertexPosition); }
                }
                Fragment
                {
                    layout(location = 0) out vec4 outColor;
                    void main() { outColor = vec4(0.0, 0.0, 0.25, 0.0); }
                }
                ENDGLSL
            }
        }
        """;

    // A quad on the left with the extra pass alone, and one on the right whose first submesh is opaque red and whose
    // second is transparent with the extra pass alone
    private static void AddExtraPassQuads(RendererHarness harness)
    {
        Shader additive = harness.Renderer.LoadShader(ShaderParser.Parse(Additive));
        Material extra = harness.Renderer.CreateMaterial(additive), transparentExtra = harness.Renderer.CreateMaterial(additive);
        transparentExtra.RenderQueue = Shader.TransparentQueue;
        Material red = harness.Renderer.CreateMaterial(harness.Renderer.LoadShader(ShaderParser.Parse(RendererHarness.UnlitSource(exposed: false))));
        red.SetColor("_Color", new Float4(1, 0, 0, 1));
        SubMesh whole = new() { IndexStart = 0, IndexCount = 6, Topology = PrimitiveTopology.TriangleList };
        harness.World.Add(new RenderableDesc { Mesh = Quad(harness, default, 0), Transform = Double4x4.CreateTranslation(new Double3(-2, 0, 10)) }, [extra]);
        harness.World.Add(new RenderableDesc { Mesh = Quad(harness, default, 0, 1, whole, whole), Transform = Double4x4.CreateTranslation(new Double3(2, 0, 10)) }, [red, transparentExtra]);
    }

    private static DrawPassFeature ExtraPass() => new(new PassType("Extra"), RenderSlot.AfterOpaques);

    // The first frame draws without the extra pass, the others with it. An earlier view never draws it, in a half of the
    // picture of its own.
    private static List<Float4[]> RenderExtraPass(bool gpu, bool earlierView)
    {
        using RendererHarness harness = new(gpuCulling: gpu);
        AddExtraPassQuads(harness);
        RenderView view = harness.View(1);
        RenderView[] views = [view];
        if (earlierView)
        {
            RenderView earlier = harness.View(2);
            earlier.Order = -1;
            earlier.Viewport = new Float4(0, 0, 1, 0.5f);
            view.Viewport = new Float4(0, 0.5f, 1, 0.5f);
            views = [earlier, view];
        }
        List<Float4[]> frames = [harness.Frame(views)];
        view.Features = new ExtensionSet<RenderFeature> { ExtraPass() };
        frames.Add(harness.Frame(views));
        frames.Add(harness.Frame(views));
        return frames;
    }

    [Theory, InlineData(false), InlineData(true)]
    public void APassFirstDrawnAfterItsRenderablesWereAdded_DrawsEachOnce(bool earlierView)
    {
        List<Float4[]> cpu = RenderExtraPass(gpu: false, earlierView), gpu = RenderExtraPass(gpu: true, earlierView);
        AssertSame(cpu, gpu);

        // Both quads are there and take the extra pass, so the comparison means something
        Assert.Contains(cpu[1], p => p.X == 0 && p.Z > 0);
        Assert.Contains(cpu[1], p => p.X > 0.5f && p.Z > 0);
        Assert.DoesNotContain(cpu[0], p => p.Z > 0);
    }

    // Would draw the extra pass, but is never active
    private sealed class InactiveExtraPass() : RenderFeature(RenderSlot.AfterOpaques, passes: [new PassType("Extra")])
    {
        public override bool IsActive(in FeatureView view) => false;
        public override void Setup(FeatureBuilder builder, in FeatureView view) { }
        public override void Render(FeatureContext context) { }
    }

    [Theory, InlineData(false), InlineData(true)]
    public void APassNoViewSelects_IsNotBucketed_AndLeavesItsRenderablesOnTheGpu(bool worldFeature)
    {
        using RendererHarness harness = new();
        AddExtraPassQuads(harness);
        RenderView view = harness.View();
        view.Features = new ExtensionSet<RenderFeature>();
        ExtensionSet<RenderFeature> features = worldFeature ? harness.World.Features : view.Features;

        // The buckets, the transparent items, and the renderables the CPU culled for the opaque pass
        (int Buckets, int Transparent, int OnCpu) Counts()
        {
            harness.Frame(view);
            CameraFrame camera = harness.Renderer.Frame.Camera(view)!;
            Assert.NotNull(camera.Forward.Gpu);
            return (camera.World.Buckets.BucketCount, camera.World.Buckets.TransparentCount, camera.Forward.InstanceCount);
        }

        (int Buckets, int Transparent, int OnCpu) unselected = Counts();
        Assert.Equal((0, 0), (unselected.Transparent, unselected.OnCpu));

        features.Add(new DrawPassFeature(new PassType("Extra"), RenderSlot.AfterOpaques, runsOn: ViewKinds.SceneView));
        Assert.Equal(unselected, Counts());
        features.Add(new InactiveExtraPass());
        Assert.Equal(unselected, Counts());

        // Once the view selects the pass every count rises, so the comparison means something
        features.Add(ExtraPass());
        (int Buckets, int Transparent, int OnCpu) selected = Counts();
        Assert.True(selected.Buckets > unselected.Buckets);
        Assert.Equal((1, 1), (selected.Transparent, selected.OnCpu));
    }

    // Bakes a probe, which is captured before the views and draws no extra pass, in the frame the pass first draws
    private static byte[][] BakeExtraPass(bool gpu, bool worldFeature)
    {
        using RendererHarness harness = new(gpuCulling: gpu);
        AddExtraPassQuads(harness);
        RenderView view = harness.View();
        view.Features = new ExtensionSet<RenderFeature>();
        (worldFeature ? harness.World.Features : view.Features).Add(ExtraPass());
        BakedReflectionProbe? baked = null;
        harness.World.BakeReflectionProbe(harness.World.AddReflectionProbe(new ReflectionProbeDesc { Resolution = 16 }), result => baked = result);
        for (int i = 0; i < 12 && baked == null; i++)
            harness.Frame(view);
        Assert.NotNull(baked);
        return baked.Faces;
    }

    [Theory, InlineData(false), InlineData(true)]
    public void AProbeBakedAsAPassFirstDraws_HasWhatTheCpuCullDraws(bool worldFeature)
    {
        byte[][] cpu = BakeExtraPass(gpu: false, worldFeature), gpu = BakeExtraPass(gpu: true, worldFeature);
        Assert.Equal(cpu, gpu);

        // A half float texel with red and no green is the opaque submesh, not the sky, so the comparison means something
        Assert.Contains(cpu, face => Array.Exists(MemoryMarshal.Cast<byte, ulong>(face).ToArray(), texel => (texel & 0xFFFF) != 0 && (texel >> 16 & 0xFFFF) == 0));
    }

    // A red quad behind a white wall that covers the view, then the wall moved out of view. Returns each frame's picture
    // and whether the red quad counted as in view after it.
    private static List<(Float4[] Picture, bool RedInView)> RenderBehindWall(bool occlusion)
    {
        using RendererHarness harness = new();
        harness.Renderer.OcclusionCulling = occlusion;
        GpuMesh quad = harness.CreateQuad();
        RenderableHandle wall = harness.World.Add(new RenderableDesc { Mesh = quad, Transform = Double4x4.CreateTranslation(new Double3(0, 0, 5)) * Double4x4.CreateScale(1.5) }, [Unlit(harness, new Float4(1, 1, 1, 1))]);
        RenderableHandle red = harness.World.Add(new RenderableDesc { Mesh = quad, Transform = Double4x4.CreateTranslation(new Double3(0, 0, 10)) * Double4x4.CreateScale(0.25) }, [Unlit(harness, new Float4(1, 0, 0, 1))]);

        RenderView view = harness.View();
        List<(Float4[], bool)> frames = new();
        void Frame()
        {
            Float4[] picture = harness.Frame(view);
            bool inView = true;
            if (harness.Renderer.Frame.Camera(view)?.Occlusion is { } occlusion)
            {
                DeviceBuffer staging = harness.Device.ResourceFactory.CreateBuffer(new BufferDescription(occlusion.SizeInBytes, BufferUsage.Staging));
                harness.Device.Record(cmd => cmd.CopyBuffer(occlusion, 0, staging, 0, occlusion.SizeInBytes)).Wait();
                inView = (harness.Device.Map<uint>(staging).ToArray()[red.Index] & 0x80000000u) != 0;
                staging.Dispose();
            }
            frames.Add((picture, inView));
        }
        Frame();
        Frame();
        Frame();
        harness.World.SetTransform(wall, Double4x4.CreateTranslation(new Double3(100, 0, 5)) * Double4x4.CreateScale(1.5));
        Frame();
        return frames;
    }

    [Fact]
    public void OcclusionCulling_SkipsWhatIsHidden_AndDrawsItTheFrameItShows()
    {
        List<(Float4[] Picture, bool RedInView)> culled = RenderBehindWall(occlusion: true), all = RenderBehindWall(occlusion: false);
        AssertSame(all.ConvertAll(frame => frame.Picture), culled.ConvertAll(frame => frame.Picture));

        // Hidden once the wall's depth is known, back in view the frame the wall leaves
        Assert.False(culled[1].RedInView);
        Assert.False(culled[2].RedInView);
        Assert.True(culled[3].RedInView);
        Assert.Contains(culled[3].Picture, p => p.X > 0.5f && p.Y < 0.5f);
        Assert.DoesNotContain(culled[2].Picture, p => p.X > 0.5f && p.Y < 0.5f);
    }

    // A red quad of two chunks across the view, the lower one behind a white wall, then the wall moved out of view
    private static List<Float4[]> RenderChunkBehindWall(bool occlusion)
    {
        using RendererHarness harness = new();
        harness.Renderer.OcclusionCulling = occlusion;
        GpuMesh chunked = Quad(harness, new Float4(1, 0, 0, 1), 0, split: 40);
        Material Unlit()
        {
            Material material = harness.Renderer.CreateMaterial(harness.Renderer.Standard.Unlit);
            material.Surface = new SurfaceSettings(Cull: SurfaceCull.Off);
            material.SetColor("base_color", new Float4(1, 1, 1, 1));
            material.SetFloat("emission_luminance", 1f / RenderView.ExposureOf(0));
            return material;
        }
        RenderableHandle wall = harness.World.Add(new RenderableDesc { Mesh = harness.CreateQuad(), Transform = Double4x4.CreateTranslation(new Double3(0, -2.5, 5)) }, [Unlit()]);
        harness.World.Add(new RenderableDesc { Mesh = chunked, Transform = Double4x4.CreateTranslation(new Double3(0, 0, 10)) * Double4x4.CreateScale(4) }, [Unlit()]);

        RenderView view = harness.View();
        List<Float4[]> frames = [harness.Frame(view), harness.Frame(view), harness.Frame(view)];
        harness.World.SetTransform(wall, Double4x4.CreateTranslation(new Double3(100, 0, 5)));
        frames.Add(harness.Frame(view));
        frames.Add(harness.Frame(view));
        return frames;
    }

    [Fact]
    public void OcclusionCulling_OfAMeshOfSeveralChunks_DrawsWhatTheUnculledViewDraws()
    {
        List<Float4[]> culled = RenderChunkBehindWall(occlusion: true), all = RenderChunkBehindWall(occlusion: false);
        AssertSame(all, culled);

        // The wall hides the lower part, which shows the frame the wall leaves
        Assert.Contains(culled[2], p => p.X > 0.5f && p.Y > 0.5f);
        Assert.NotEqual(culled[2], culled[3]);
        Assert.DoesNotContain(culled[3], p => p.X > 0.5f && p.Y > 0.5f);
    }

    // Adds the same square to a world at a LOD bias, red from half the view's height up and green under it
    private static Func<RenderWorld, float, RenderableHandle> RedOverGreen(RendererHarness harness)
    {
        GpuMesh red = Quad(harness, new Float4(1, 0, 0, 1), 0), green = Quad(harness, new Float4(0, 1, 0, 1), -0.25f);
        LodSet lods = new([new LodLevel(green, 0.5f)]);
        Material material = Unlit(harness, new Float4(1, 1, 1, 1));
        return (world, lodBias) => world.Add(new RenderableDesc { Mesh = red, Lods = lods, LodBias = lodBias, Transform = Double4x4.CreateTranslation(new Double3(0, 0, 10)) * Double4x4.CreateScale(2) }, [material]);
    }

    // Which of the square's levels a frame of the view shows, both while they cross fade
    private static (bool Red, bool Green) LevelsDrawn(RendererHarness harness, RenderView view, double time)
    {
        Float4[] picture = harness.Frame(new FrameDesc { Views = new[] { view }, Time = new FrameTime { Time = time } });
        return (Array.Exists(picture, p => p.X > 0.5f), Array.Exists(picture, p => p.Y > 0.5f));
    }

    // The removed renderable's red level is held under hysteresis, so the green one would hold it too or fade out of it
    [Theory]
    [InlineData(false, 0.68f, 0f, false)]
    [InlineData(true, 0.68f, 0f, false)]
    [InlineData(false, 0.3f, 0.25f, false)]
    [InlineData(true, 0.3f, 0.25f, false)]
    [InlineData(false, 0.68f, 0f, true)]
    [InlineData(true, 0.68f, 0f, true)]
    [InlineData(false, 0.3f, 0.25f, true)]
    [InlineData(true, 0.3f, 0.25f, true)]
    public void ARenderableInARemovedOnesSlot_StartsAtItsOwnLevel(bool gpu, float bias, float fadeSeconds, bool viewSkipsTheRemoval)
    {
        using RendererHarness harness = new(gpuCulling: gpu);
        harness.World.Lod.FadeSeconds = fadeSeconds;
        Func<RenderWorld, float, RenderableHandle> add = RedOverGreen(harness);
        RenderView view = harness.View(), other = harness.View(2);
        (bool Red, bool Green) Drawn(double time) => LevelsDrawn(harness, view, time);

        RenderableHandle removed = add(harness.World, 1);
        Assert.Equal((true, false), Drawn(0));
        harness.World.SetLodBias(removed, 0.68f);
        Assert.Equal((true, false), Drawn(0.1));

        harness.World.Remove(removed);
        if (viewSkipsTheRemoval)
            harness.Frame(other);
        RenderableHandle added = add(harness.World, bias);
        Assert.Equal(removed.Index, added.Index);
        Assert.Equal((false, true), Drawn(0.2));
        Assert.Equal((false, true), Drawn(0.3));

        // It holds its own levels from then on
        harness.World.SetLodBias(added, 1);
        Drawn(1);
        Assert.Equal((true, false), Drawn(2));
        harness.World.SetLodBias(added, 0.68f);
        Assert.Equal((true, false), Drawn(2.1));
    }

    // Each world's square has the same slot and generation, so only the switch says the first one's red level is not the second's
    [Theory]
    [InlineData(false, 0.68f, 0f)]
    [InlineData(true, 0.68f, 0f)]
    [InlineData(false, 0.3f, 0.25f)]
    [InlineData(true, 0.3f, 0.25f)]
    public void AViewSwitchedToAnotherWorld_StartsAtItsRenderablesOwnLevels(bool gpu, float bias, float fadeSeconds)
    {
        using RendererHarness harness = new(gpuCulling: gpu);
        RenderWorld first = harness.World, second = harness.Renderer.CreateWorld();
        second.Environment = first.Environment;
        first.Lod.FadeSeconds = second.Lod.FadeSeconds = fadeSeconds;
        Func<RenderWorld, float, RenderableHandle> add = RedOverGreen(harness);
        RenderableHandle inFirst = add(first, 1);
        Assert.Equal(inFirst, add(second, bias));
        RenderView view = harness.View();
        (bool Red, bool Green) Drawn(double time) => LevelsDrawn(harness, view, time);

        Assert.Equal((true, false), Drawn(0));
        first.SetLodBias(inFirst, 0.68f);
        Assert.Equal((true, false), Drawn(0.1));

        view.World = second;
        Assert.Equal((false, true), Drawn(0.2));
        Assert.Equal((false, true), Drawn(0.3));
    }

    [Fact]
    public void AViewThatTurnsOcclusionCullingOff_DoesNotCullWhatIsHidden()
    {
        using RendererHarness harness = new();
        harness.World.Add(new RenderableDesc { Mesh = harness.CreateQuad(), Transform = Double4x4.CreateTranslation(new Double3(0, 0, 10)) },
            [harness.Renderer.CreateMaterial(harness.Renderer.Standard.Unlit)]);
        RenderView view = harness.View();
        harness.Frame(view);
        Assert.NotNull(harness.Renderer.Frame.Camera(view)!.Occlusion);

        view.OcclusionCulling = false;
        harness.Frame(view);
        Assert.Null(harness.Renderer.Frame.Camera(view)!.Occlusion);
    }

    [Fact]
    public void AViewWithAFeatureDrawingBeforeTheLatePrepass_DoesNotCullWhatIsHidden()
    {
        using RendererHarness harness = new();
        harness.World.Add(new RenderableDesc { Mesh = harness.CreateQuad(), Transform = Double4x4.CreateTranslation(new Double3(0, 0, 10)) },
            [harness.Renderer.CreateMaterial(harness.Renderer.Standard.Unlit)]);
        RenderView view = harness.View();
        view.Features = new ExtensionSet<RenderFeature> { new DrawPassFeature(PassType.Forward, RenderSlot.Culling) };
        harness.Frame(view);
        Assert.Null(harness.Renderer.Frame.Camera(view)!.Occlusion);
    }

    [Fact]
    public void FreezeCulling_TurnedOnWithOcclusionCulling_DrawsWhatIsInView()
    {
        using RendererHarness harness = new();
        harness.Renderer.OcclusionCulling = false;
        Material material = harness.Renderer.CreateMaterial(harness.Renderer.Standard.Unlit);
        material.Surface = new SurfaceSettings(Cull: SurfaceCull.Off);
        material.SetColor("base_color", new Float4(1, 0, 0, 1));
        material.SetFloat("emission_luminance", 1f / RenderView.ExposureOf(0));
        harness.World.Add(new RenderableDesc { Mesh = harness.CreateQuad(), Transform = Double4x4.CreateTranslation(new Double3(0, 0, 10)) * Double4x4.CreateScale(0.25) }, [material]);
        RenderView view = harness.View();
        static bool Red(Float4[] picture) => Array.Exists(picture, p => p.X > 0.5f && p.Y < 0.5f);

        Assert.True(Red(harness.Frame(view)));
        harness.Renderer.OcclusionCulling = true;
        harness.Renderer.FreezeCulling = true;
        Assert.True(Red(harness.Frame(view)));
        Assert.True(Red(harness.Frame(view)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FreezeCulling_KeepsWhatWasInView_AsTheCameraMovesOn(bool occlusion)
    {
        using RendererHarness harness = new();
        harness.Renderer.OcclusionCulling = occlusion;
        GpuMesh quad = harness.CreateQuad();
        Material material = harness.Renderer.CreateMaterial(harness.Renderer.Standard.Unlit);
        material.Surface = new SurfaceSettings(Cull: SurfaceCull.Off);
        material.SetColor("base_color", new Float4(1, 0, 0, 1));
        material.SetFloat("emission_luminance", 1f / RenderView.ExposureOf(0));
        harness.World.Add(new RenderableDesc { Mesh = quad, Transform = Double4x4.CreateTranslation(new Double3(0, 0, 10)) * Double4x4.CreateScale(0.25) }, [material]);
        harness.World.Add(new RenderableDesc { Mesh = quad, Transform = Double4x4.CreateTranslation(new Double3(100, 0, 10)) * Double4x4.CreateScale(0.25) }, [material]);

        RenderView view = harness.View();
        Float4[] At(double x)
        {
            view.Camera = new ViewCamera(new ViewLayer { View = Float4x4.Identity, Projection = RendererHarness.Projection, Position = new Double3(x, 0, 0) });
            return harness.Frame(view);
        }
        static bool Red(Float4[] picture) => Array.Exists(picture, p => p.X > 0.5f && p.Y < 0.5f);

        Assert.True(Red(At(0)));
        Assert.True(Red(At(0)));
        harness.Renderer.FreezeCulling = true;
        Assert.True(Red(At(0)));
        Assert.False(Red(At(100)));
        Assert.False(Red(At(100)));
        harness.Renderer.FreezeCulling = false;
        Assert.True(Red(At(100)));
    }

    // An opaque quad on the left and a transparent one on the right, their shader swapped between one with no pass the
    // view draws and one with a Forward pass
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AShaderSwappedForOneTheViewDraws_ShowsItsRenderables(bool gpu)
    {
        using RendererHarness harness = new(gpuCulling: gpu);
        string source = RendererHarness.UnlitSource(exposed: false);
        Shader drawn = harness.Renderer.LoadShader(ShaderParser.Parse(source));
        Shader undrawn = harness.Renderer.LoadShader(ShaderParser.Parse(source.Replace("\"Forward\"", "\"Undrawn\"")));
        Material opaque = harness.Renderer.CreateMaterial(undrawn), transparent = harness.Renderer.CreateMaterial(undrawn);
        transparent.RenderQueue = Shader.TransparentQueue;
        GpuMesh quad = harness.CreateQuad();
        harness.World.Add(new RenderableDesc { Mesh = quad, Transform = Double4x4.CreateTranslation(new Double3(-4, 0, 10)) }, [opaque]);
        harness.World.Add(new RenderableDesc { Mesh = quad, Transform = Double4x4.CreateTranslation(new Double3(4, 0, 10)) }, [transparent]);

        RenderView view = harness.View();
        for (int swap = 0; swap < 2; swap++)
        {
            opaque.Shader = transparent.Shader = undrawn;
            RendererHarness.AssertAll(default, harness.Frame(view));
            opaque.Shader = transparent.Shader = drawn;
            RendererHarness.AssertAll(new Float3(1, 1, 1), harness.Frame(view));
        }
    }
}
