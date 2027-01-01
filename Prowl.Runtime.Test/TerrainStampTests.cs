// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;

using Prowl.Echo;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

using Xunit;

using GTerrain = Prowl.Graphite.Rendering.TerrainData;
using TerrainBrush = Prowl.Graphite.Rendering.TerrainBrush;
using TerrainEdited = Prowl.Graphite.Rendering.TerrainEdited;
using TerrainExport = Prowl.Graphite.Rendering.TerrainExport;
using TerrainImporter = Prowl.Graphite.Rendering.TerrainImporter;
using TerrainPage = Prowl.Graphite.Rendering.TerrainPage;
using TerrainPageKey = Prowl.Graphite.Rendering.TerrainPageKey;

namespace Prowl.Runtime.Test;

/// <summary>Tests for non-destructive terrain stamps, blending, masks, hierarchy order, physics sync, and baking.</summary>
public class TerrainStampTests : RuntimeTestBase
{
    private (Scene Scene, TerrainComponent Terrain, TerrainData Data) CreateFlatTerrain(float size, float height, int resolution)
    {
        Scene scene = CreateScene(enable: true);
        var data = new TerrainData { Size = size, Height = height };
        data.ResizeHeightmap(resolution);
        GameObject go = CreateGameObject("Terrain");
        scene.Add(go);
        TerrainComponent terrain = go.AddComponent<TerrainComponent>();
        terrain.Data = data;
        return (scene, terrain, data);
    }

    private TerrainHeightStamp AddStamp(GameObject parent, string name, Float3 localPosition)
    {
        GameObject go = CreateGameObject(name);
        go.SetParent(parent, worldPositionStays: false);
        go.Transform.LocalPosition = localPosition;
        return go.AddComponent<TerrainHeightStamp>();
    }

    private static bool BakeAll(TerrainComponent terrain)
    {
        List<TerrainStampBase> stamps = [];
        terrain.GetStamps(stamps);
        return terrain.BakeStamps(stamps);
    }

    [Fact]
    public void HeightStamp_ModifiesEffectiveTerrain_AndToggleRevertsWithoutMutatingBase()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        GameObject folder = CreateGameObject("StampsFolder");
        folder.SetParent(terrain.GameObject, worldPositionStays: false);
        TerrainHeightStamp stamp = AddStamp(folder, "Hill", new Float3(32f, 0f, 32f));
        stamp.Shape = TerrainStampShape.Dome;
        stamp.BlendMode = TerrainStampBlendMode.Add;
        stamp.Size = new Float2(24f, 24f);
        stamp.Height = 20f;

        Update(scene);
        Assert.Equal(1, terrain.ActiveStampCount);
        Assert.Equal(20f, terrain.GetHeight(32, 32), 1);
        Assert.Equal(0f, data.GetHeight(32, 32), 3);

        using TerrainData? clone = Serializer.Deserialize<TerrainData>(Serializer.Serialize(data));
        Assert.NotNull(clone);
        Assert.Equal(0f, clone.GetHeight(32, 32), 3);

        stamp.Enabled = false;
        Update(scene);
        Assert.Equal(0f, terrain.GetHeight(32, 32), 2);
        Assert.Equal(0, terrain.ActiveStampCount);

        stamp.Enabled = true;
        Update(scene);
        Assert.Equal(20f, terrain.GetHeight(32, 32), 1);

        folder.Enabled = false;
        Update(scene);
        Assert.Equal(0f, terrain.GetHeight(32, 32), 2);
        Assert.Equal(0f, data.GetHeight(32, 32), 3);
    }

    [Fact]
    public void HeightStamp_BlendModes_ProduceExpectedHeights()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.Edit(TerrainBrush.Flatten, new Float2(32f, 32f), 20f, 1f, 30f);

        TerrainHeightStamp stamp = AddPlateau(terrain, new Float3(32f, 10f, 32f), 16f, 20f);

        stamp.BlendMode = TerrainStampBlendMode.Add;
        Update(scene);
        Assert.Equal(50f, terrain.GetHeight(32, 32), 1);

        stamp.BlendMode = TerrainStampBlendMode.Subtract;
        Update(scene);
        Assert.Equal(10f, terrain.GetHeight(32, 32), 1);

        // Set targets the object's height (25) plus the stamp's (20).
        stamp.BlendMode = TerrainStampBlendMode.Set;
        stamp.Transform.LocalPosition = new Float3(32f, 25f, 32f);
        Update(scene);
        Assert.Equal(45f, terrain.GetHeight(32, 32), 1);

        // Max with target 45 over base 30 raises to 45.
        stamp.BlendMode = TerrainStampBlendMode.Max;
        Update(scene);
        Assert.Equal(45f, terrain.GetHeight(32, 32), 1);

        // Min with target 10 over base 30 lowers to 10.
        stamp.BlendMode = TerrainStampBlendMode.Min;
        stamp.Transform.LocalPosition = new Float3(32f, 0f, 32f);
        stamp.Height = 10f;
        Update(scene);
        Assert.Equal(10f, terrain.GetHeight(32, 32), 1);

        // Multiply scales the base height (30) by the shape, 1 at a dome's middle and 0 there inverted, at half strength.
        stamp.BlendMode = TerrainStampBlendMode.Multiply;
        stamp.Shape = TerrainStampShape.Dome;
        stamp.Strength = 0.5f;
        Update(scene);
        Assert.Equal(30f, terrain.GetHeight(32, 32), 1);
        stamp.Invert = true;
        Update(scene);
        Assert.Equal(15f, terrain.GetHeight(32, 32), 1);
    }

    [Fact]
    public void HeightStamp_ProceduralShapes_AndInvert()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.Edit(TerrainBrush.Flatten, new Float2(32f, 32f), 28f, 1f, 30f);

        TerrainHeightStamp stamp = AddStamp(terrain.GameObject, "Shape", new Float3(32f, 0f, 32f));
        stamp.Size = new Float2(24f, 24f);
        stamp.Height = 15f;
        stamp.FalloffShape = TerrainStampFalloff.None;

        stamp.Shape = TerrainStampShape.Cone;
        Update(scene);
        Assert.Equal(45f, terrain.GetHeight(32, 32), 1);
        Assert.True(terrain.GetHeight(38, 32) < terrain.GetHeight(32, 32));

        stamp.Shape = TerrainStampShape.Crater;
        stamp.RimHeight = 0.4f;
        Update(scene);
        Assert.Equal(-15f, terrain.GetHeight(32, 32) - data.GetHeight(32, 32), 1);
        Assert.Equal(15f * 0.4f, terrain.GetHeight(41, 32) - data.GetHeight(41, 32), 0);

        stamp.Source = TerrainStampSource.Noise;
        stamp.Seed = 42;
        Update(scene);
        float a = terrain.GetHeight(30, 34);
        stamp.Seed = 99;
        Update(scene);
        float b = terrain.GetHeight(30, 34);
        stamp.Seed = 42;
        Update(scene);
        Assert.Equal(a, terrain.GetHeight(30, 34), 3);
        Assert.NotEqual(a, b);

        stamp.Source = TerrainStampSource.Shape;
        Update(scene);
        Assert.Equal(TerrainStampShape.Crater, stamp.Shape);
        Assert.Equal(-15f, terrain.GetHeight(32, 32) - data.GetHeight(32, 32), 1);

        // Straight-sided shapes and invert, measured in shares of the stamp's half size
        data.SetHeights(new float[65 * 65]);
        (stamp.Size, stamp.Height) = (new Float2(32f, 32f), 20f);
        foreach ((TerrainStampShape shape, float x, float z, float expected) in new[]
        {
            (TerrainStampShape.Pyramid, -0.5f, 0.5f, 0.5f), (TerrainStampShape.Pyramid, -1f, -1f, 0f),
            (TerrainStampShape.Ridge, 0.75f, -0.5f, 0.5f), (TerrainStampShape.Slope, 0.5f, 0f, 0.75f),
        })
        {
            int cellX = 32 + (int)(x * 16f), cellZ = 32 + (int)(z * 16f);
            (stamp.Shape, stamp.Invert) = (shape, false);
            Update(scene);
            Assert.Equal(20f * expected, terrain.GetHeight(cellX, cellZ), 0.01f);
            stamp.Invert = true;
            Update(scene);
            Assert.Equal(20f * (1f - expected), terrain.GetHeight(cellX, cellZ), 0.01f);
        }
    }

    [Fact]
    public void HeightStamp_FalloffShapes_RotationAndScale()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        TerrainHeightStamp stamp = AddStamp(terrain.GameObject, "Box", new Float3(32f, 0f, 32f));
        stamp.Shape = TerrainStampShape.Plateau;
        stamp.FalloffShape = TerrainStampFalloff.Box;
        stamp.Falloff = 0f;
        stamp.Size = new Float2(20f, 8f);
        stamp.Height = 10f;
        stamp.Transform.LocalRotation = Quaternion.AxisAngle(Float3.UnitY, Maths.PI * 0.5f);
        stamp.Transform.LocalScale = new Float3(1f, 2f, 1f);

        Update(scene);

        // Rotated 90 deg around Y: long axis runs along Z, height doubled by scale.Y.
        Assert.Equal(20f, terrain.GetHeight(32, 39), 1);
        Assert.Equal(0f, terrain.GetHeight(39, 32), 2);
    }

    /// <summary>A scale below 0 mirrors the stamp along that axis alone, whether it is a shape or a pattern across the footprint.</summary>
    [Theory]
    [InlineData(TerrainStampSource.Shape)]
    [InlineData(TerrainStampSource.Noise)]
    public void HeightStamp_NegativeScale_MirrorsIt(TerrainStampSource source)
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainHeightStamp stamp = AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 20f);
        (stamp.Source, stamp.Shape) = (source, TerrainStampShape.Slope);
        Update(scene);
        float[] heights = HeightsOf(terrain, data);
        Assert.True(MathF.Abs(heights[32 * 65 + 27] - heights[32 * 65 + 37]) > 0.5f);

        foreach ((bool flipX, bool flipZ) in new[] { (true, false), (false, true) })
        {
            stamp.Transform.LocalScale = new Float3(flipX ? -1f : 1f, 1f, flipZ ? -1f : 1f);
            Update(scene);
            for (int z = 24; z <= 40; z++)
                for (int x = 24; x <= 40; x++)
                    Assert.Equal(heights[(flipZ ? 64 - z : z) * 65 + (flipX ? 64 - x : x)], terrain.GetHeight(x, z), 0.01f);
        }
    }

    /// <summary>A stamp that lies between the samples leaves the ground flat, and so does what is said to be beneath the next one.</summary>
    [Fact]
    public void TryGetHeightBeneath_OfAStampBetweenSamples_IsTheGroundAsItIsDrawn()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        AddPlateau(terrain, new Float3(32.5f, 0f, 32.5f), 0.4f, 10f);
        TerrainHeightStamp above = AddPlateau(terrain, new Float3(10f, 0f, 10f), 4f, 5f);
        Update(scene);
        Assert.Equal(0f, terrain.GetInterpolatedHeight(32.5f / 64f, 32.5f / 64f));
        Assert.True(terrain.TryGetHeightBeneath(above, new Float3(32.5f, 0f, 32.5f), out float height));
        Assert.Equal(0f, height);
    }

    // Four texels, black on the left and white on the right, in each layout a heightmap comes in, plus NaN/Infinity/invalid buffers
    [Fact]
    public void StampHeightmap_Decode_ReadsLayoutsClampsNonFiniteAndRejectsBadBuffers()
    {
        static byte[] Texels(int channels, byte[] black, byte[] white) =>
            Enumerable.Range(0, 4).SelectMany(t => (t % 2 == 0 ? black : white).Concat(new byte[(channels - 1) * black.Length])).ToArray();

        (TextureFormat Format, byte[] Raw)[] layouts =
        [
            (TextureFormat.RGBA8, Texels(4, [0], [255])),
            (TextureFormat.R16, Texels(1, BitConverter.GetBytes((ushort)0), BitConverter.GetBytes(ushort.MaxValue))),
            (TextureFormat.RGBA16, Texels(4, BitConverter.GetBytes((ushort)0), BitConverter.GetBytes(ushort.MaxValue))),
            (TextureFormat.R16Float, Texels(1, BitConverter.GetBytes((Half)0f), BitConverter.GetBytes((Half)1f))),
            (TextureFormat.RG32Float, Texels(2, BitConverter.GetBytes(-3f), BitConverter.GetBytes(5f))),
        ];
        foreach ((TextureFormat format, byte[] raw) in layouts)
        {
            StampHeightmap heights = TerrainStampTextures.Decode(format, raw, 2, 2, 0);
            Assert.True(heights.IsReadable, $"{format}");
            Assert.Equal(0f, heights.Sample(0f, 0.3f), 4);
            Assert.Equal(0.25f, heights.Sample(0.25f, 0.5f), 4);
            Assert.Equal(1f, heights.Sample(1f, 1f), 4);
        }

        byte[] f32 = [.. BitConverter.GetBytes(float.NaN), .. BitConverter.GetBytes(float.NegativeInfinity), .. BitConverter.GetBytes(float.PositiveInfinity), .. BitConverter.GetBytes(0.5f)];
        byte[] f16 = [.. BitConverter.GetBytes(Half.NaN), .. BitConverter.GetBytes(Half.NegativeInfinity), .. BitConverter.GetBytes(Half.PositiveInfinity), .. BitConverter.GetBytes((Half)0.5f)];
        foreach ((TextureFormat format, byte[] raw) in new[] { (TextureFormat.R32Float, f32), (TextureFormat.R16Float, f16) })
        {
            StampHeightmap heights = TerrainStampTextures.Decode(format, raw, 2, 2, 0);
            Assert.Equal((0f, 0f, 1f, 0.5f), (heights.Sample(0f, 0f), heights.Sample(1f, 0f), heights.Sample(0f, 1f), heights.Sample(1f, 1f)));
        }

        Assert.False(TerrainStampTextures.Decode(TextureFormat.R16, [], 2, 2, 0).IsReadable);
        Assert.False(TerrainStampTextures.Decode(TextureFormat.R16, new byte[8], -2, 2, 0).IsReadable);
        Assert.False(TerrainStampTextures.Decode(TextureFormat.R8, new byte[4], 2, -2, 0).IsReadable);
        Assert.False(TerrainStampTextures.Decode(TextureFormat.R32Float, new byte[8], 2, 2, 0).IsReadable);
    }

    private TerrainHeightStamp AddPlateau(TerrainComponent terrain, Float3 localPosition, float size, float height)
    {
        TerrainHeightStamp stamp = AddStamp(terrain.GameObject, "Plateau", localPosition);
        stamp.Shape = TerrainStampShape.Plateau;
        stamp.FalloffShape = TerrainStampFalloff.None;
        stamp.Size = new Float2(size, size);
        stamp.Height = height;
        return stamp;
    }

    // Every page of every level is what importing the stamped ground from scratch gives, occlusion included
    private static void AssertFreshlyStamped(TerrainComponent terrain, TerrainData data)
    {
        terrain.SyncStamps(loadImages: false, bakeOcclusion: true);
        GTerrain? stamped = terrain.EffectiveTerrain;
        Assert.NotNull(stamped);
        TerrainExport export = stamped.Export();
        using MemoryStream stream = new();
        TerrainImporter.Import(export.Heights, export.Settings, stream);
        stream.Position = 0;
        using GTerrain fresh = GTerrain.Load(stream);
        AssertSamePages(fresh, stamped);
    }

    // Every page of every level the same to the bit, in all it holds
    private static void AssertSamePages(GTerrain fresh, GTerrain stamped)
    {
        foreach (TerrainPageKey key in fresh.PageKeys)
        {
            TerrainPage? expected = fresh.GetPage(key), actual = stamped.GetPage(key);
            Assert.NotNull(expected);
            Assert.NotNull(actual);
            Assert.True(expected.Heights.AsSpan().SequenceEqual(actual.Heights), $"heights {key}");
            Assert.True(expected.NormalAo.AsSpan().SequenceEqual(actual.NormalAo), $"normals {key}");
            Assert.True(AreSameSplat(expected.Splat, actual.Splat), $"splat {key}");
            Assert.True(AreSame(expected.Holes, actual.Holes), $"holes {key}");
            Assert.True(AreSame(expected.Details, actual.Details), $"details {key}");
        }
        foreach (TerrainPageKey key in fresh.PageKeys)
            for (int q = 0; q < 4; q++)
            {
                fresh.TryGetQuarterBounds(key, q, out double low, out double high);
                stamped.TryGetQuarterBounds(key, q, out double stampedLow, out double stampedHigh);
                Assert.Equal((low, high), (stampedLow, stampedHigh));
            }

        // A page that keeps none reads as nothing anywhere
        static bool AreSame(byte[]? expected, byte[]? actual) => expected != null && actual != null
            ? expected.AsSpan().SequenceEqual(actual)
            : (expected ?? actual).AsSpan().IndexOfAnyExcept((byte)0) < 0;

        // A page without splat weights reads as all layer 0
        static bool AreSameSplat(byte[]? expected, byte[]? actual)
        {
            if (expected != null && actual != null)
                return expected.AsSpan().SequenceEqual(actual);
            byte[]? present = expected ?? actual;
            if (present == null)
                return true;
            int maps = present.Length / (TerrainPage.Samples * 4);
            for (int i = 0; i < TerrainPage.Samples; i++)
            {
                if (present[i * 4] != 255 || present[i * 4 + 1] != 0 || present[i * 4 + 2] != 0 || present[i * 4 + 3] != 0)
                    return false;
                for (int m = 1; m < maps; m++)
                {
                    int at = (m * TerrainPage.Samples + i) * 4;
                    if (present[at] != 0 || present[at + 1] != 0 || present[at + 2] != 0 || present[at + 3] != 0)
                        return false;
                }
            }
            return true;
        }
    }

    [Fact]
    public void BaseEdit_AwayFromTheStamp_ShowsOnThePagesItChanged()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(512f, 100f, 513);
        TerrainHeightStamp stamp = AddPlateau(terrain, new Float3(100f, 0f, 100f), 24f, 10f);
        Update(scene);

        // On the stamp's page, under the Add stamp, then on a page only coarser levels share with it
        data.Edit(TerrainBrush.Raise, new Float2(20f, 20f), 6f, 8f);
        data.Edit(TerrainBrush.Raise, new Float2(100f, 100f), 4f, 5f);
        data.Edit(TerrainBrush.Raise, new Float2(400f, 400f), 6f, 7f);
        Update(scene);

        Assert.Equal(8f, terrain.GetHeight(20, 20), 1);
        Assert.Equal(7f, terrain.GetHeight(400, 400), 1);
        Assert.Equal(15f, terrain.GetHeight(100, 100), 1);
        AssertFreshlyStamped(terrain, data);

        stamp.Enabled = false;
        Update(scene);
        data.Edit(TerrainBrush.Raise, new Float2(100f, 100f), 4f, 3f);
        Update(scene);
        Assert.Equal(8f, terrain.GetHeight(100, 100), 1);
        AssertFreshlyStamped(terrain, data);
    }

    private sealed class GroundProbe : Component
    {
        public TerrainComponent? Terrain;
        public float AtStart, AtFirstStep;
        private bool _stepped;

        public override void Start() => AtStart = HeightNow();

        public override void FixedUpdate()
        {
            if (!_stepped)
                AtFirstStep = HeightNow();
            _stepped = true;
        }

        private float HeightNow() => Terrain.IsValid() ? Terrain.GetHeight(32, 32) : -1f;
    }

    /// <summary>A scene that starts with stamps in it never runs over the bare ground beneath them.</summary>
    [Fact]
    public void Stamps_AreInPlace_AtStartAndTheFirstFixedStep()
    {
        Scene scene = CreateScene(enable: true);
        TerrainData data = new() { Size = 64f, Height = 100f };
        data.ResizeHeightmap(65);
        GameObject go = CreateGameObject("Terrain");
        GroundProbe probe = go.AddComponent<GroundProbe>();
        TerrainComponent terrain = go.AddComponent<TerrainComponent>();
        (terrain.Data, probe.Terrain) = (data, terrain);
        AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 10f);
        scene.Add(go);
        Tick(scene, 1);
        Assert.Equal((10f, 10f), (MathF.Round(probe.AtStart, 1), MathF.Round(probe.AtFirstStep, 1)));
    }

    [Fact]
    public void Data_RebuiltOrSwapped_IsStampedBeforeThePhysicsReadsIt()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 10f);
        Update(scene);

        // Built anew, it is stamped by the time the call returns
        data.ResizeHeightmap(129);
        Assert.Equal(10f, terrain.GetHeight(64, 64), 1);
        data.RemoveLayer(1);
        Assert.Equal(10f, terrain.GetHeight(64, 64), 1);

        TerrainData other = new() { Size = 64f, Height = 100f };
        other.ResizeHeightmap(65);
        terrain.Data = other;
        scene.FixedUpdate();
        Assert.Equal(10f, terrain.GetHeight(32, 32), 1);

        // The old data has nothing more to do with it
        data.ResizeHeightmap(33);
        Assert.Equal(10f, terrain.GetHeight(32, 32), 1);

        terrain.Data = null;
        Update(scene);
        Assert.Null(terrain.EffectiveTerrain);
        Assert.Equal(0f, terrain.GetHeight(32, 32));
    }

    [Theory]
    [InlineData("turned off", false)]
    [InlineData("lowered", true)]
    [InlineData("cut out", true)]
    [InlineData("collider off", true)]
    public void RestingBox_FallsOnceTheGroundUnderItIsGone(string change, bool asleep)
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 50f, 65);
        scene.Physics.UseMultithreading = false;
        TerrainCollider collider = terrain.GameObject.AddComponent<TerrainCollider>();
        TerrainHeightStamp plateau = AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 10f);
        GameObject box = CreateGameObject("Box");
        box.Transform.Position = new Float3(32.3f, 10.6f, 32.4f);
        Rigidbody3D body = box.AddComponent<Rigidbody3D>();
        box.AddComponent<BoxCollider>();
        scene.Add(box);
        Tick(scene, 120);
        Assert.Equal(10.5f, box.Transform.Position.Y, 0.1f);
        body.SetActive(!asleep);
        Tick(scene, 1);
        Assert.Equal(!asleep, IsAwake());

        // Changes elsewhere and paint beneath it are nothing to it
        data.Edit(TerrainBrush.Raise, new Float2(8f, 8f), 4f, 3f);
        data.Edit(TerrainBrush.Paint, new Float2(32f, 32f), 8f, 1f, layer: 1);
        Update(scene);
        Assert.Equal(!asleep, IsAwake());

        switch (change)
        {
            case "turned off": plateau.Enabled = false; break;
            case "lowered": plateau.Height = 2f; break;
            case "cut out": AddSurface<TerrainHoleStamp>(terrain, new Float3(32f, 0f, 32f), 10f); break;
            case "collider off": collider.Enabled = false; break;
            default: data.SetHeights(new float[65 * 65]); break;
        }
        Tick(scene, 150);
        float ground = change == "lowered" ? 2f : change is "cut out" or "collider off" ? -5f : 0f;
        Assert.True(box.Transform.Position.Y < ground + 0.6f, $"{change}: {box.Transform.Position.Y}");
        if (ground >= 0f)
            Assert.Equal(ground + 0.5f, box.Transform.Position.Y, 0.1f);

        bool IsAwake() => body.Native is { IsActive: true };
    }

    /// <summary>A sleeping dynamic box on a separate platform wakes when a height stamp raises terrain into it.</summary>
    [Fact]
    public void SleepingBoxOnPlatform_WakesWhenTerrainRisesIntoIt()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 50f, 65);
        scene.Physics.UseMultithreading = false;
        TerrainCollider collider = terrain.GameObject.AddComponent<TerrainCollider>();

        GameObject platform = CreateGameObject("Platform");
        platform.Transform.Position = new Float3(32f, 4f, 32f);
        platform.AddComponent<Rigidbody3D>().MotionType = Jitter2.Dynamics.MotionType.Static;
        platform.AddComponent<BoxCollider>().Size = new Float3(6f, 1f, 6f);
        scene.Add(platform);

        GameObject box = CreateGameObject("Box");
        box.Transform.Position = new Float3(32f, 5.1f, 32f);
        Rigidbody3D body = box.AddComponent<Rigidbody3D>();
        box.AddComponent<BoxCollider>();
        scene.Add(box);

        Tick(scene, 120);
        Assert.Equal(5.0f, box.Transform.Position.Y, 0.1f);
        Assert.True(TickUntil(scene, () => !body.IsActive, 600) >= 0, $"box did not sleep at y={box.Transform.Position.Y}");
        Assert.DoesNotContain(body.Native!.Contacts, c => c.Body1 == scene.Physics.World.NullBody || c.Body2 == scene.Physics.World.NullBody);

        // Unregistering a terrain must not wake a sleeping body that is not touching it
        collider.Enabled = false;
        Tick(scene, 1);
        Assert.False(body.IsActive);

        collider.Enabled = true;
        AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 12f);
        // Only FixedUpdate runs before physics steps (no Update), so collider must sync on ground replacement immediately
        terrain.FixedUpdate();
        Tick(scene, 1);
        Assert.True(body.IsActive);
    }

    /// <summary>SubtreeVersion tracks structural edits under a terrain without bumping for unrelated objects.</summary>
    [Fact]
    public void SubtreeVersion_TracksStampHierarchyChanges_AndIgnoresUnrelatedObjects()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 50f, 65);
        Update(scene);
        uint initial = terrain.GameObject.SubtreeVersion;

        GameObject unrelated = CreateGameObject("Unrelated");
        scene.Add(unrelated);
        Assert.Equal(initial, terrain.GameObject.SubtreeVersion);

        TerrainHeightStamp stamp = AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 10f);
        Assert.True(terrain.GameObject.SubtreeVersion > initial);
        Update(scene);
        Assert.Equal(10f, terrain.GetHeight(32, 32), 1);

        GameObject folder = CreateGameObject("Folder");
        folder.SetParent(terrain.GameObject, worldPositionStays: false);
        stamp.GameObject.SetParent(folder, worldPositionStays: false);
        TerrainHeightStamp top = AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 20f);
        top.BlendMode = TerrainStampBlendMode.Set;
        top.GameObject.SetParent(folder, worldPositionStays: false);
        Update(scene);
        Assert.Equal(20f, terrain.GetHeight(32, 32), 1);

        // Moving the Set-mode plateau ahead applies it first so the 10f Add plateau stacks on top
        uint reparented = terrain.GameObject.SubtreeVersion;
        top.GameObject.SetSiblingIndex(0);
        Assert.True(terrain.GameObject.SubtreeVersion > reparented);
        Update(scene);
        Assert.Equal(30f, terrain.GetHeight(32, 32), 1);

        // Moving the TerrainComponent to another GameObject must invalidate cached stamps even if SubtreeVersion matches
        GameObject other = CreateGameObject("Other");
        scene.Add(other);
        Assert.True(other.AddComponent(terrain));
        Update(scene);
        Assert.Equal(0f, terrain.GetHeight(32, 32), 2);
    }

    /// <summary>A capture from one TerrainData asset cannot be restored into a different asset, even when headers and build counts match.</summary>
    [Fact]
    public void Restore_FromAnotherTerrainData_ReturnsFalseAndLeavesTargetAlone()
    {
        (_, _, TerrainData a) = CreateFlatTerrain(64f, 50f, 65);
        (_, _, TerrainData b) = CreateFlatTerrain(64f, 50f, 65);
        TerrainSnapshot fromA = a.Capture();
        var originalB = b.Terrain;

        Assert.False(b.Restore(fromA));
        Assert.Same(originalB, b.Terrain);

        // Rewinding via RestoreBuild must not let a subsequent rebuild reuse an abandoned build ID
        TerrainBuild build1 = a.CaptureBuild();
        a.ResizeHeightmap(33);
        TerrainSnapshot abandoned = a.Capture();
        a.RestoreBuild(build1);
        a.ResizeHeightmap(33);
        Assert.False(a.Restore(abandoned));
    }

    /// <summary>Nothing is kept over ground no stamp changes, so a terrain done with them costs what one without does.</summary>
    [Fact]
    public void Ground_WithoutStamps_IsTheDatasOwnAgain()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainHeightStamp stamp = AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 10f);
        Update(scene);
        Assert.NotSame(data.Terrain, terrain.EffectiveTerrain);
        Assert.True(BakeAll(terrain));
        Assert.Same(data.Terrain, terrain.EffectiveTerrain);
        Assert.Equal(10f, terrain.GetHeight(32, 32), 1);

        // One turned off for a moment, as in comparing with and without, keeps it until the ground has rested
        stamp.Enabled = true;
        Update(scene);
        GTerrain? stamped = terrain.EffectiveTerrain;
        stamp.Enabled = false;
        Update(scene);
        Assert.Same(stamped, terrain.EffectiveTerrain);
        Assert.False(terrain.SyncStamps(loadImages: false, bakeOcclusion: true));
        Assert.Same(data.Terrain, terrain.EffectiveTerrain);
    }

    [Fact]
    public void Trees_PlacedWhileStamped_Show()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 10f);
        Update(scene);
        data.AddTree(new TreeInstance { Position = new Float2(0.5f, 0.5f) });
        GTerrain? ground = terrain.EffectiveTerrain;
        Assert.NotNull(ground);
        Assert.Single(ground.Trees);
    }

    [Fact]
    public void Stamp_MovedOffTheTerrain_ThenUnparented_LeavesNothingBehind()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainHeightStamp stamp = AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 10f);
        Update(scene);

        stamp.Transform.LocalPosition = new Float3(500f, 0f, -300f);
        Update(scene);
        Assert.Equal(0f, terrain.GetHeight(32, 32), 2);
        Assert.False(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));

        // Hanging over the corner, only the part on the terrain counts
        stamp.Transform.LocalPosition = new Float3(0f, 0f, 64f);
        Update(scene);
        Assert.Equal(10f, terrain.GetHeight(0, 64), 1);
        AssertFreshlyStamped(terrain, data);

        stamp.GameObject.SetParent(null, worldPositionStays: true);
        Update(scene);
        Assert.Equal(0f, terrain.GetHeight(0, 64), 2);
        Assert.Equal(0, terrain.ActiveStampCount);

        stamp.GameObject.SetParent(terrain.GameObject, worldPositionStays: true);
        Update(scene);
        Assert.Equal(10f, terrain.GetHeight(0, 64), 1);
        stamp.GameObject.Dispose();
        Update(scene);
        Assert.Equal(0f, terrain.GetHeight(0, 64), 2);
    }

    /// <summary>Moving a terrain takes its stamps along, and the scene-view raycast returns the distance to the stamped ground.</summary>
    [Fact]
    public void Terrain_MovedAndRaycasted_FollowsStampedGround()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        AddPlateau(terrain, new Float3(32f, 5f, 32f), 16f, 10f).BlendMode = TerrainStampBlendMode.Set;
        Update(scene);
        Rendering.IRaycastRenderer clicked = terrain;
        Ray slanted = new(new Float3(20f, 65f, 10f), new Float3(12f, -50f, 22f));
        Assert.True(terrain.Raycast(slanted, out Float3 hit, out _));
        Assert.Equal(15f, hit.Y, 1);
        Assert.True(clicked.Raycast(slanted, out float distance));
        Assert.Equal(Float3.Distance(slanted.Origin, hit), distance, 3);

        terrain.Transform.Position = new Float3(128f, 40f, -64f);
        Update(scene);
        Assert.Equal(15f, terrain.GetHeight(32, 32), 1);
        Assert.True(terrain.Raycast(new Ray(new Float3(160.25f, 200f, -32.25f), new Float3(0f, -1f, 0f)), out hit, out _));
        Assert.Equal(55f, hit.Y, 1);

        Assert.False(clicked.Raycast(new Ray(new Float3(500f, 65f, 10f), -Float3.UnitY), out distance));
        Assert.Equal(0f, distance);
        terrain.Data = null;
        Assert.False(clicked.Raycast(slanted, out distance));
        Assert.Equal(0f, distance);
    }

    [Fact]
    public void TextureStamp_WithoutAReadableImage_LeavesTheGroundAlone()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.Edit(TerrainBrush.Flatten, new Float2(32f, 32f), 28f, 1f, 30f);
        float ground = data.GetHeight(32, 32);
        TerrainHeightStamp stamp = AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 10f);
        stamp.Source = TerrainStampSource.Texture;
        stamp.BlendMode = TerrainStampBlendMode.Set;
        Update(scene);
        Assert.Equal(ground, terrain.GetHeight(32, 32), 2);

        // Nothing reads a texture back without a GPU
        Texture2D image = new(2, 2, TextureFormat.R16);
        stamp.Heightmap = image;
        Update(scene);
        Assert.Equal(ground, terrain.GetHeight(32, 32), 2);
        Assert.False(BakeAll(terrain));
        Assert.True(stamp.Enabled);

        image.Dispose();
        Update(scene);
        Assert.Equal(ground, terrain.GetHeight(32, 32), 2);
    }

    [Fact]
    public void Occlusion_BakedOnceTheStampsRest_IsWhatAFullBakeGives()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(256f, 100f, 257);
        TerrainHeightStamp a = AddPlateau(terrain, new Float3(50f, 0f, 50f), 30f, 20f);
        TerrainHeightStamp b = AddPlateau(terrain, new Float3(200f, 0f, 190f), 30f, 20f);
        Update(scene);
        a.Transform.LocalPosition = new Float3(60f, 0f, 55f);
        Assert.True(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));

        // A full sync elsewhere still bakes what the drag left
        b.Transform.LocalPosition = new Float3(190f, 0f, 180f);
        Assert.True(terrain.SyncStamps(loadImages: false, bakeOcclusion: true));
        AssertFreshlyStamped(terrain, data);
    }

    [Fact]
    public void GetStamps_ListsThoseTurnedOffToo_InOrder_AndSkipsNestedTerrains()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        TerrainHeightStamp a = AddStamp(terrain.GameObject, "A", Float3.Zero);
        TerrainHeightStamp below = AddStamp(a.GameObject, "Below A", Float3.Zero);
        TerrainHeightStamp b = AddStamp(terrain.GameObject, "B", Float3.Zero);
        below.Enabled = false;

        GameObject go = CreateGameObject("Inner");
        go.SetParent(terrain.GameObject, worldPositionStays: false);
        TerrainComponent inner = go.AddComponent<TerrainComponent>();
        TerrainData innerData = new() { Size = 64f, Height = 100f };
        innerData.ResizeHeightmap(65);
        inner.Data = innerData;
        AddPlateau(inner, new Float3(32f, 0f, 32f), 16f, 10f);

        Update(scene);
        List<TerrainHeightStamp> stamps = [];
        terrain.GetStamps(stamps);
        Assert.Equal(new[] { "A", "Below A", "B" }, stamps.Select(s => s.GameObject.Name));
        Assert.Same(b, stamps[2]);
        Assert.Equal(2, terrain.ActiveStampCount);
        Assert.Equal(10f, inner.GetHeight(32, 32), 1);
        Assert.Equal(0f, terrain.GetHeight(32, 32), 2);
    }

    #region Surface Stamps

    private T AddSurface<T>(TerrainComponent terrain, Float3 localPosition, float size) where T : TerrainSurfaceStamp, new()
    {
        GameObject go = CreateGameObject(typeof(T).Name);
        go.SetParent(terrain.GameObject, worldPositionStays: false);
        go.Transform.LocalPosition = localPosition;
        T stamp = go.AddComponent<T>();
        stamp.Size = new Float2(size, size);
        stamp.FalloffShape = TerrainStampFalloff.None;
        return stamp;
    }

    private TerrainSplatStamp AddSlopeRock(TerrainComponent terrain, int layer)
    {
        TerrainSplatStamp rock = AddSurface<TerrainSplatStamp>(terrain, Float3.Zero, 64f);
        rock.CoverWholeTerrain = true;
        rock.LayerIndex = layer;
        rock.Mask.UseSlopeFilter = true;
        rock.Mask.MinSlope = 30f;
        rock.Mask.SlopeFalloff = 8f;
        return rock;
    }

    private TerrainHeightStamp AddCone(TerrainComponent terrain, Float3 localPosition, float size, float height)
    {
        TerrainHeightStamp cone = AddPlateau(terrain, localPosition, size, height);
        cone.Shape = TerrainStampShape.Cone;
        return cone;
    }

    // What every sample of the ground reads as, all channels together
    private static (float Height, bool Hole, string Paint)[] ReadGround(TerrainComponent terrain, TerrainData data)
    {
        int side = data.HeightmapResolution;
        var ground = new (float, bool, string)[side * side];
        for (int z = 0; z < side; z++)
            for (int x = 0; x < side; x++)
                ground[z * side + x] = (terrain.GetHeight(x, z), terrain.IsCellHole(x, z), string.Join(' ',
                    Enumerable.Range(0, data.LayerCount).Select(l => MathF.Round(terrain.GetSplat(x, z, l) * 255f))
                        .Concat(Enumerable.Range(0, data.DetailPrototypes.Count).Select(p => MathF.Round(terrain.GetDetailDensity(p, x, z) * 255f)))));
        return ground;
    }

    // The ground as it stands is what stamping it anew from nothing gives
    private void AssertSurfaceFreshlyStamped(Scene scene, TerrainComponent terrain, TerrainData data)
    {
        (float, bool, string)[] kept = ReadGround(terrain, data);
        terrain.Data = null;
        Update(scene);
        terrain.Data = data;
        Update(scene);
        Assert.Equal(ReadGround(terrain, data), kept);
    }

    [Fact]
    public void SplatStamp_BySlope_FollowsAHeightStampAsItMoves()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainSplatStamp rock = AddSlopeRock(terrain, 1);
        Update(scene);
        Assert.Equal(0f, terrain.GetSplat(26, 20, 1));

        // Added after the rock in the hierarchy, and still what the rock goes by
        TerrainHeightStamp cone = AddCone(terrain, new Float3(20f, 0f, 20f), 24f, 20f);
        Update(scene);
        Assert.Equal(1f, terrain.GetSplat(26, 20, 1), 2);
        Assert.Equal(0f, terrain.GetSplat(26, 20, 0), 2);
        Assert.Equal(0f, terrain.GetSplat(50, 50, 1));

        cone.Transform.LocalPosition = new Float3(44f, 0f, 44f);
        Update(scene);
        Assert.Equal(0f, terrain.GetSplat(26, 20, 1));
        Assert.Equal(1f, terrain.GetSplat(50, 44, 1), 2);

        rock.Enabled = false;
        Update(scene);
        Assert.Equal(0f, terrain.GetSplat(50, 44, 1));
        Assert.True(terrain.GetHeight(50, 44) > 5f);

        rock.Enabled = true;
        cone.Enabled = false;
        Update(scene);
        Assert.Equal(0f, terrain.GetSplat(50, 44, 1));
        Assert.Equal(0f, data.GetSplat(50, 44, 1));

        // A plateau ends sharply on its last sample, so the slope changes on the one just past it
        TerrainHeightStamp plateau = AddPlateau(terrain, new Float3(32f, 0f, 32f), 16f, 10f);
        Update(scene);
        Assert.Equal((0f, 1f, 1f), (MathF.Round(terrain.GetHeight(23, 32), 2), MathF.Round(terrain.GetSplat(23, 32, 1), 2), MathF.Round(terrain.GetSplat(41, 32, 1), 2)));
        plateau.Enabled = false;
        Update(scene);
        Assert.Equal(0f, terrain.GetSplat(23, 32, 1));
        AssertSurfaceFreshlyStamped(scene, terrain, data);
    }

    [Fact]
    public void SplatStamp_ByHeight_CapsAPeakWithSnow()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        AddCone(terrain, new Float3(32f, 0f, 32f), 48f, 80f);
        TerrainSplatStamp snow = AddSurface<TerrainSplatStamp>(terrain, Float3.Zero, 64f);
        snow.CoverWholeTerrain = true;
        snow.LayerIndex = 2;
        snow.Mask.UseHeightFilter = true;
        snow.Mask.MinHeight = 55f;
        snow.Mask.MaxHeight = 200f;
        snow.Mask.HeightFalloff = 12f;
        Update(scene);
        Assert.Equal(1f, terrain.GetSplat(32, 32, 2));
        Assert.Equal(0f, terrain.GetSplat(48, 32, 2));

        // 50 m up, a little way into the fade
        Assert.InRange(terrain.GetSplat(41, 32, 2), 0.2f, 0.9f);

        // Inverted Min/Max stays continuous across the boundary
        TerrainStampMask mask = new() { UseHeightFilter = true, MinHeight = 60f, MaxHeight = 40f, HeightFalloff = 10f };
        StampBand band = mask.Snapshot().Height;
        Assert.Equal(band.Evaluate(59.99f), band.Evaluate(60.01f), 0.01f);
    }

    /// <summary>When many small layers round above 255, the overflow spreads across layers instead of zeroing the strongest one.</summary>
    [Fact]
    public void SplatStamp_OnManyLayers_DistributesNegativeRoundingResidual()
    {
        const int Layers = 32;
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        while (data.LayerCount < Layers)
            data.AddLayer(new TerrainLayer());
        float[][] weights = new float[Layers][];
        for (int layer = 0; layer < Layers; layer++)
        {
            weights[layer] = new float[65 * 65];
            Array.Fill(weights[layer], (layer == 0 ? 7f : 8f) / 255f);
        }
        data.SetLayerWeights(weights);

        for (int layer = 1; layer <= 3; layer++)
        {
            TerrainSplatStamp stamp = AddSurface<TerrainSplatStamp>(terrain, Float3.Zero, 64f);
            stamp.CoverWholeTerrain = true;
            stamp.LayerIndex = layer;
            stamp.Strength = 0.021f;
        }
        Update(scene);

        int sum = 0;
        for (int layer = 0; layer < Layers; layer++)
            sum += (int)MathF.Round(terrain.GetSplat(32, 32, layer) * 255f);
        Assert.Equal(255, sum);
        for (int layer = 1; layer <= 3; layer++)
            Assert.True(terrain.GetSplat(32, 32, layer) > 0f, $"layer {layer}");
    }

    [Fact]
    public void SplatStamp_ByCurvature_TellsRidgesFromValleys()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.Edit(TerrainBrush.Flatten, new Float2(32f, 32f), 60f, 1f, 30f);
        AddCone(terrain, new Float3(16f, 0f, 32f), 16f, 20f);
        AddCone(terrain, new Float3(48f, 0f, 32f), 16f, 20f).BlendMode = TerrainStampBlendMode.Subtract;
        TerrainSplatStamp stamp = AddSurface<TerrainSplatStamp>(terrain, Float3.Zero, 64f);
        stamp.CoverWholeTerrain = true;
        stamp.LayerIndex = 1;
        stamp.Mask.UseCurvatureFilter = true;
        stamp.Mask.MinCurvature = 0.5f;
        stamp.Mask.MaxCurvature = 1000f;
        stamp.Mask.CurvatureFalloff = 0.1f;
        Update(scene);
        Assert.Equal(1f, terrain.GetSplat(16, 32, 1));
        Assert.Equal(0f, terrain.GetSplat(48, 32, 1));
        Assert.Equal(0f, terrain.GetSplat(32, 10, 1));

        stamp.Mask.MinCurvature = -1000f;
        stamp.Mask.MaxCurvature = -0.5f;
        Update(scene);
        Assert.Equal(0f, terrain.GetSplat(16, 32, 1));
        Assert.Equal(1f, terrain.GetSplat(48, 32, 1));
    }

    [Fact]
    public void Mask_Noise_ThinsTheStampOutTheSameWayForASeed()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainSplatStamp stamp = AddSurface<TerrainSplatStamp>(terrain, Float3.Zero, 64f);
        stamp.CoverWholeTerrain = true;
        stamp.LayerIndex = 1;
        stamp.Mask.UseNoiseBreakup = true;
        stamp.Mask.PatchDensity = 0.2f;
        stamp.Mask.BreakupAmount = 1f;
        float[] Painted()
        {
            Update(scene);
            return Enumerable.Range(0, 65 * 65).Select(i => terrain.GetSplat(i % 65, i / 65, 1)).ToArray();
        }

        float[] first = Painted();
        Assert.True(first.Max() > 0.95f && first.Min() < 0.05f, $"from {first.Min()} to {first.Max()}");
        stamp.Mask.BreakupSeed = 7;
        Assert.NotEqual(first, Painted());
        stamp.Mask.BreakupSeed = 1337;
        Assert.Equal(first, Painted());
        AssertSurfaceFreshlyStamped(scene, terrain, data);
    }

    [Fact]
    public void SplatStamps_MixLikeTheBrush_AndTheWeightsAlwaysAddUp()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.Edit(TerrainBrush.Paint, new Float2(32f, 32f), 40f, 0.5f, layer: 1);
        for (int layer = 1; layer <= 3; layer++)
        {
            TerrainSplatStamp stamp = AddSurface<TerrainSplatStamp>(terrain, new Float3(28f + layer, 0f, 32f), 40f);
            stamp.FalloffShape = TerrainStampFalloff.Circular;
            stamp.Falloff = 1f;
            stamp.LayerIndex = layer;
            stamp.Strength = 0.37f;
        }
        Update(scene);
        for (int z = 0; z < 65; z++)
            for (int x = 0; x < 65; x++)
            {
                float[] painted = [.. Enumerable.Range(0, 4).Select(l => MathF.Round(terrain.GetSplat(x, z, l) * 255f))];
                float[] before = [.. Enumerable.Range(0, 4).Select(l => MathF.Round(data.GetSplat(x, z, l) * 255f))];
                // The brush rounds each layer by itself, and ground no stamp reaches keeps what it left
                if (!painted.SequenceEqual(before))
                    Assert.Equal(255f, painted.Sum());
            }
        // Later stamps cover earlier ones
        Assert.True(terrain.GetSplat(30, 32, 3) > terrain.GetSplat(30, 32, 2));
        Assert.True(terrain.GetSplat(30, 32, 0) > 0f);
    }

    // The highest triangles over a point, which there are none of where the ground is cut away
    private static bool NavMeshCovers(TerrainComponent terrain, float x, float z)
    {
        List<NavMeshGeometrySource> sources = [];
        NavMeshGeometryCollector.CollectTerrain(terrain, 0.25f, NavMeshAreas.Walkable, sources);
        NavMeshGeometrySource source = Assert.Single(sources);
        for (int i = 0; i < source.Indices.Length; i += 3)
        {
            Float3 a = source.Vertices[source.Indices[i]], b = source.Vertices[source.Indices[i + 1]], c = source.Vertices[source.Indices[i + 2]];
            if (x >= MathF.Min(a.X, MathF.Min(b.X, c.X)) && x <= MathF.Max(a.X, MathF.Max(b.X, c.X)) &&
                z >= MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) && z <= MathF.Max(a.Z, MathF.Max(b.Z, c.Z)))
                return true;
        }
        return false;
    }

    [Fact]
    public void HoleStamp_OpensPhysicsAndNavigation_AndHealsWhenTurnedOff()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 50f, 65);
        TerrainCollider collider = terrain.GameObject.AddComponent<TerrainCollider>();
        TerrainHoleStamp hole = AddSurface<TerrainHoleStamp>(terrain, new Float3(32f, 0f, 32f), 8f);
        Update(scene);
        Assert.True(terrain.IsCellHole(32, 32));
        Assert.True(collider.IsCellHole(32, 32));
        Assert.False(data.IsCellHole(32, 32));
        // The quads whose middles are inside: from 28 up to 36, the one starting at 36 left whole
        Assert.True(terrain.IsCellHole(28, 28));
        Assert.True(terrain.IsCellHole(35, 35));
        Assert.False(terrain.IsCellHole(27, 32));
        Assert.False(terrain.IsCellHole(36, 32));
        Assert.False(scene.Physics.CheckSphere(new Float3(32.3f, 0f, 32.4f), 0.5f));
        Assert.True(scene.Physics.CheckSphere(new Float3(10.3f, 0f, 10.4f), 0.5f));
        Assert.False(NavMeshCovers(terrain, 32.3f, 32.4f));
        Assert.True(NavMeshCovers(terrain, 10.3f, 10.4f));

        hole.Enabled = false;
        Update(scene);
        Assert.False(collider.IsCellHole(32, 32));
        Assert.True(scene.Physics.CheckSphere(new Float3(32.3f, 0f, 32.4f), 0.5f));
        Assert.True(NavMeshCovers(terrain, 32.3f, 32.4f));
    }

    [Fact]
    public void HoleStamp_FillingIn_LeavesTheHoleInTheData()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 50f, 65);
        data.Edit(TerrainBrush.Hole, new Float2(32.5f, 32.5f), 6f, 1f);
        TerrainHoleStamp fill = AddSurface<TerrainHoleStamp>(terrain, new Float3(30f, 0f, 32f), 6f);
        fill.CutHole = false;
        Update(scene);
        Assert.False(terrain.IsCellHole(31, 32));
        Assert.True(terrain.IsCellHole(35, 32));
        Assert.True(data.IsCellHole(31, 32));
        fill.Enabled = false;
        Update(scene);
        Assert.True(terrain.IsCellHole(31, 32));
    }

    [Fact]
    public void HoleStamp_EdgeCutoff_ShrinksAFadedHole()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 50f, 65);
        TerrainHoleStamp hole = AddSurface<TerrainHoleStamp>(terrain, new Float3(32f, 0f, 32f), 30f);
        hole.FalloffShape = TerrainStampFalloff.Circular;
        hole.Falloff = 1f;
        int Cut(float cutoff)
        {
            hole.EdgeCutoff = cutoff;
            Update(scene);
            return Enumerable.Range(0, 64 * 64).Count(i => terrain.IsCellHole(i % 64, i / 64));
        }
        int low = Cut(0f), middle = Cut(0.5f), high = Cut(0.9f);
        Assert.True(low > middle && middle > high && high > 0, $"{low} {middle} {high}");
        // Even at none, only ground the stamp reaches is cut
        Assert.InRange(low, 600, 720);
    }

    [Fact]
    public void DetailStamp_Modes_ChangeOneKindOrClearThemAll()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.AddDetailPrototype(new DetailPrototype());
        data.SetDetailDensities([Enumerable.Repeat(0.4f, 65 * 65).ToArray(), Enumerable.Repeat(0.6f, 65 * 65).ToArray()]);
        TerrainDetailStamp stamp = AddSurface<TerrainDetailStamp>(terrain, new Float3(32f, 0f, 32f), 16f);
        stamp.PrototypeIndex = 1;
        stamp.Density = 0.3f;
        void AssertDensities(TerrainDetailStampMode mode, float strength, float first, float second)
        {
            stamp.Mode = mode;
            stamp.Strength = strength;
            Update(scene);
            Assert.Equal(first, terrain.GetDetailDensity(0, 32, 32), 2);
            Assert.Equal(second, terrain.GetDetailDensity(1, 32, 32), 2);
            Assert.Equal(0.4f, terrain.GetDetailDensity(0, 10, 10), 2);
            Assert.Equal(0.6f, terrain.GetDetailDensity(1, 10, 10), 2);
        }

        AssertDensities(TerrainDetailStampMode.Set, 1f, 0.4f, 0.3f);
        AssertDensities(TerrainDetailStampMode.Set, 0.5f, 0.4f, 0.45f);
        AssertDensities(TerrainDetailStampMode.Add, 1f, 0.4f, 0.9f);
        AssertDensities(TerrainDetailStampMode.Subtract, 1f, 0.4f, 0.3f);
        AssertDensities(TerrainDetailStampMode.ClearAll, 1f, 0f, 0f);
        AssertDensities(TerrainDetailStampMode.ClearAll, 0.5f, 0.2f, 0.3f);
        Assert.Equal(0.6f, data.GetDetailDensity(1, 32, 32), 2);
        AssertSurfaceFreshlyStamped(scene, terrain, data);
    }

    [Fact]
    public void DetailStamp_FollowsSlopeAndTheLayerOtherStampsPaint()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.SetDetailDensities([new float[65 * 65]]);
        TerrainDetailStamp grass = AddSurface<TerrainDetailStamp>(terrain, Float3.Zero, 64f);
        grass.CoverWholeTerrain = true;
        grass.OnlyOnLayer = true;
        grass.Mask.UseSlopeFilter = true;
        grass.Mask.MaxSlope = 20f;
        AddCone(terrain, new Float3(20f, 0f, 20f), 24f, 20f);
        Update(scene);
        Assert.Equal(0f, terrain.GetDetailDensity(0, 26, 20));
        Assert.Equal(1f, terrain.GetDetailDensity(0, 50, 50));

        // Paint beneath the grass in the hierarchy still counts
        TerrainSplatStamp dirt = AddSurface<TerrainSplatStamp>(terrain, new Float3(50f, 0f, 50f), 10f);
        dirt.LayerIndex = 3;
        Update(scene);
        Assert.Equal(0f, terrain.GetDetailDensity(0, 50, 50));
        dirt.Strength = 0.5f;
        Update(scene);
        Assert.Equal(0.5f, terrain.GetDetailDensity(0, 50, 50), 2);
        dirt.Transform.LocalPosition = new Float3(50f, 0f, 20f);
        Update(scene);
        Assert.Equal(1f, terrain.GetDetailDensity(0, 50, 50));
        AssertSurfaceFreshlyStamped(scene, terrain, data);

        // So does paint in the data itself, with no other stamp painting
        dirt.Enabled = false;
        Update(scene);
        data.Edit(TerrainBrush.Paint, new Float2(50f, 50f), 6f, 1f, layer: 2);
        Update(scene);
        Assert.Equal(0f, terrain.GetDetailDensity(0, 50, 50));
        AssertSurfaceFreshlyStamped(scene, terrain, data);
    }

    // One stamp of every kind, their masks going by the ground and each other's paint
    private List<TerrainStampBase> AddOneOfEach(TerrainComponent terrain)
    {
        TerrainHeightStamp cone = AddCone(terrain, new Float3(30f, 0f, 30f), 24f, 20f);
        TerrainSplatStamp rock = AddSlopeRock(terrain, 1);
        TerrainHoleStamp hole = AddSurface<TerrainHoleStamp>(terrain, new Float3(12f, 0f, 50f), 8f);
        TerrainDetailStamp grass = AddSurface<TerrainDetailStamp>(terrain, Float3.Zero, 64f);
        grass.CoverWholeTerrain = true;
        grass.OnlyOnLayer = true;
        grass.Density = 0.7f;
        return [cone, rock, hole, grass];
    }

    [Fact]
    public void BakeStamps_WritesEveryChannel_LeavingTheGroundTheSame()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        List<TerrainStampBase> stamps = AddOneOfEach(terrain);
        TerrainSplineStamp road = AddPath(terrain, new Float3(6f, 4f, 58f), new Float3(58f, 4f, 58f));
        (road.Strength, road.PaintStrength, road.LayerIndex, road.PaintLayer, road.ClearDetails, road.Width) = (0.5f, 0.5f, 2, true, true, 6f);
        stamps.Add(road);
        TerrainSplatStamp away = AddSurface<TerrainSplatStamp>(terrain, new Float3(900f, 0f, 0f), 8f);
        Update(scene);
        (float, bool, string)[] stamped = ReadGround(terrain, data);
        TerrainSnapshot before = data.Capture();

        Assert.True(BakeAll(terrain));
        Assert.All(stamps, stamp => Assert.False(stamp.Enabled));
        Assert.True(away.Enabled);
        Assert.Equal(stamped, ReadGround(terrain, data));
        Assert.Equal(20f, data.GetHeight(30, 30), 1);
        Assert.Equal(1f, data.GetSplat(36, 30, 1), 2);
        Assert.True(data.IsCellHole(12, 50));
        Assert.Equal(0.7f, data.GetDetailDensity(0, 55, 10), 2);
        Update(scene);
        Assert.Equal(stamped, ReadGround(terrain, data));
        Assert.False(BakeAll(terrain));

        Assert.True(data.Restore(before));
        stamps.ForEach(stamp => stamp.Enabled = true);
        Update(scene);
        Assert.Equal(stamped, ReadGround(terrain, data));
        Assert.Equal(0f, data.GetSplat(36, 30, 1));
        Assert.False(data.IsCellHole(12, 50));

        Assert.True(terrain.BakeStamps([road]));
        Assert.False(terrain.BakeStamps([road]));
    }

    [Fact]
    public void BakeStamps_OneSurfaceStamp_SeesTheStampedGround()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        List<TerrainStampBase> stamps = AddOneOfEach(terrain);
        Update(scene);
        (float, bool, string)[] stamped = ReadGround(terrain, data);
        foreach (TerrainStampBase stamp in Enumerable.Reverse(stamps))
        {
            Assert.True(terrain.BakeStamps([stamp]));
            Assert.False(stamp.Enabled);
            Assert.Equal(stamped, ReadGround(terrain, data));
        }
        Assert.Equal(1f, data.GetSplat(36, 30, 1), 2);
        Assert.Equal(20f, data.GetHeight(30, 30), 1);
    }

    /// <summary>Grass baked with one paint stamp still grows on what another, left live, paints, whose paint stays out of the data.</summary>
    [Fact]
    public void BakeStamps_PaintAndDetails_GrowOnThePaintLeftLive()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.SetDetailDensities([new float[65 * 65]]);
        TerrainSplatStamp live = AddSurface<TerrainSplatStamp>(terrain, new Float3(16f, 0f, 32f), 10f);
        TerrainSplatStamp baked = AddSurface<TerrainSplatStamp>(terrain, new Float3(48f, 0f, 32f), 10f);
        TerrainDetailStamp grass = AddSurface<TerrainDetailStamp>(terrain, new Float3(32f, 0f, 32f), 60f);
        (live.LayerIndex, baked.LayerIndex, grass.OnlyOnLayer, grass.RequiredLayerIndex) = (2, 1, true, 2);
        Update(scene);
        (float, bool, string)[] stamped = ReadGround(terrain, data);

        Assert.True(terrain.BakeStamps([baked, grass]));
        Assert.Equal((1f, 0f), (data.GetDetailDensity(0, 16, 32), data.GetDetailDensity(0, 48, 32)));
        Assert.Equal((0f, 1f), (data.GetSplat(16, 32, 2), data.GetSplat(48, 32, 1)));
        Assert.Equal(stamped, ReadGround(terrain, data));
    }

    [Fact]
    public void BaseSurfaceEdits_CoexistWithSurfaceStamps_AndUndo()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        AddOneOfEach(terrain);
        TerrainSplatStamp half = AddSurface<TerrainSplatStamp>(terrain, new Float3(50f, 0f, 50f), 12f);
        half.LayerIndex = 3;
        half.Strength = 0.5f;
        data.AddDetailPrototype(new DetailPrototype());
        TerrainDetailStamp more = AddSurface<TerrainDetailStamp>(terrain, new Float3(20f, 0f, 56f), 8f);
        more.PrototypeIndex = 1;
        more.Mode = TerrainDetailStampMode.Add;
        more.Density = 0.25f;
        Update(scene);
        float grown = terrain.GetDetailDensity(1, 20, 56);
        (float, bool, string)[] stamped = ReadGround(terrain, data);
        TerrainSnapshot before = data.Capture();

        data.Edit(TerrainBrush.Paint, new Float2(50f, 50f), 10f, 1f, layer: 2);
        data.Edit(TerrainBrush.Hole, new Float2(20.5f, 12.5f), 2f, 1f);
        data.Edit(TerrainBrush.Hole, new Float2(14.5f, 50.5f), 4f, 1f);
        data.Edit(TerrainBrush.Raise, new Float2(50f, 20f), 4f, 9f);
        data.Edit(TerrainBrush.Detail, new Float2(20f, 56f), 6f, 0.5f, layer: 1);
        Update(scene);
        float brushed = data.GetDetailDensity(1, 20, 56);
        Assert.InRange(brushed, 0.1f, 0.7f);
        Assert.Equal(brushed + 0.25f, terrain.GetDetailDensity(1, 20, 56), 2);
        Assert.Equal(0.5f, terrain.GetSplat(50, 50, 2), 2);
        Assert.Equal(0.5f, terrain.GetSplat(50, 50, 3), 2);
        Assert.True(terrain.IsCellHole(20, 12));
        Assert.True(terrain.IsCellHole(12, 50));
        Assert.Equal(0f, terrain.GetDetailDensity(0, 50, 50));
        Assert.True(terrain.GetSplat(52, 20, 1) > 0.5f);
        AssertSurfaceFreshlyStamped(scene, terrain, data);

        Assert.True(data.Restore(before));
        Update(scene);
        Assert.Equal(grown, terrain.GetDetailDensity(1, 20, 56));
        Assert.Equal(stamped, ReadGround(terrain, data));
    }

    // Only what changed is worked out again, and no order of changes may show in the result
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Stamps_ChangedAtRandom_MatchStampingAnew_ToTheBit(int seed)
    {
        const int Side = 512;
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(Side, 200f, Side + 1);
        data.SetHeights([.. Enumerable.Range(0, (Side + 1) * (Side + 1)).Select(_ => 0.2f)]);
        TerrainSplineStamp road = AddPath(terrain, [.. Enumerable.Range(0, 9).Select(i => new Float3(20f + i * 58f, 40f + i * 3f, 30f + i * 56f))]);
        (road.PaintLayer, road.LayerIndex, road.ClearDetails) = (true, 3, true);
        TerrainSplineStamp river = AddPath(terrain, new Float3(40f, 38f, 480f), new Float3(200f, 38f, 330f), new Float3(470f, 38f, 60f));
        river.HeightOffset = -6f;
        List<TerrainStampBase> stamps = [.. AddOneOfEach(terrain), road, river, AddCone(terrain, new Float3(60f, 0f, 60f), 40f, 30f), AddCone(terrain, new Float3(450f, 0f, 450f), 40f, 30f)];
        TerrainDetailStamp more = AddSurface<TerrainDetailStamp>(terrain, new Float3(300f, 0f, 200f), 50f);
        (more.Mode, more.Density) = (TerrainDetailStampMode.Subtract, 0.4f);
        stamps.Add(more);

        Random random = new(seed);
        List<TerrainSnapshot> history = [];
        for (int step = 0; step < 72; step++)
        {
            TerrainStampBase stamp = stamps[random.Next(stamps.Count)];
            TerrainSplineStamp path = random.Next(2) == 0 ? road : river;
            switch (random.Next(12))
            {
                case 0: stamp.Enabled = !stamp.Enabled; break;
                case 1: stamp.GameObject.SetSiblingIndex(random.Next(stamps.Count)); break;
                case 2: Brush(TerrainBrush.Raise, 4f, 0); break;
                case 3: Brush(TerrainBrush.Paint, 0.6f, random.Next(4)); break;
                case 4: Brush(TerrainBrush.Hole, 1f, 0); break;
                case 5: Brush(TerrainBrush.Detail, 0.7f, 0); break;
                case 6 when history.Count > 0: Assert.True(data.Restore(history[random.Next(history.Count)])); break;
                case 7: path.Points[random.Next(2) * (path.Points.Count - 1)].LocalPosition = Somewhere(); break;
                case 8: path.Points[random.Next(path.Points.Count)].WidthScale = 0.5f + random.NextSingle() * 2f; break;
                case 9:
                    // Two far apart moved as a group
                    foreach (TerrainStampBase moved in stamps.TakeLast(3))
                        moved.Transform.LocalPosition += new Float3(random.Next(9) - 4, 0f, random.Next(9) - 4);
                    break;
                case 10 when step % 3 == 0:
                    history.Add(data.Capture());
                    terrain.BakeStamps([stamp]);
                    break;
                default: stamp.Transform.LocalPosition = stamp is TerrainSplineStamp ? new Float3(random.Next(20), random.Next(4), random.Next(20)) : Somewhere(); break;
            }
            Update(scene);
            if (random.Next(6) == 0)
                terrain.SyncStamps(loadImages: false, bakeOcclusion: true);
            if (step % 6 == 5)
                AssertStampedAnew(terrain, data);
        }

        Float3 Somewhere() => new(random.Next(Side), 40f, random.Next(Side));

        void Brush(TerrainBrush brush, float strength, int layer)
        {
            history.Add(data.Capture());
            data.Edit(brush, new Float2(random.Next(Side), random.Next(Side)), 3f + random.Next(30), strength, layer: layer);
        }
    }

    // A second stack that has only ever seen the stamps as they are gives the same terrain
    private static void AssertStampedAnew(TerrainComponent terrain, TerrainData data)
    {
        terrain.SyncStamps(loadImages: false, bakeOcclusion: true);
        GTerrain? stamped = terrain.EffectiveTerrain;
        Assert.NotNull(stamped);
        List<TerrainStampBase> stamps = [];
        terrain.GetStamps(stamps);
        stamps.RemoveAll(stamp => !stamp.EnabledInHierarchy);
        using TerrainStampStack anew = new(data);
        anew.Sync(stamps, terrain.Transform.Position);
        anew.FlushPendingBake();
        AssertSamePages(anew.Composed, stamped);
    }

    [Fact]
    public void SyncStamps_WithNothingChanged_AllocatesNothing()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        List<TerrainStampBase> stamps = AddOneOfEach(terrain);
        Update(scene);
        AssertRests(terrain);

        // Where a stamp over the whole terrain stands is nothing to it either
        stamps[1].Transform.LocalPosition = new Float3(5f, 6f, 7f);
        Assert.False(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
    }

    [Fact]
    public void Stamps_OnATerrainWithoutDetailsOrASecondLayer_ChangeNothing()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.RemoveLayer(3);
        TerrainSplatStamp paint = AddSurface<TerrainSplatStamp>(terrain, new Float3(32f, 0f, 32f), 8f);
        paint.LayerIndex = 3;
        Update(scene);
        Assert.Equal(1f, terrain.GetSplat(32, 32, 2));

        while (data.LayerCount > 1)
            data.RemoveLayer(data.LayerCount - 1);
        while (data.DetailPrototypes.Count > 0)
            data.RemoveDetailPrototype(0);
        AddSurface<TerrainDetailStamp>(terrain, new Float3(32f, 0f, 32f), 8f);
        TerrainHoleStamp hole = AddSurface<TerrainHoleStamp>(terrain, new Float3(32f, 0f, 32f), 8f);
        Update(scene);
        Assert.Equal(1f, terrain.GetSplat(32, 32, 0));
        Assert.True(terrain.IsCellHole(32, 32));
        Assert.True(BakeAll(terrain));
        Assert.False(hole.Enabled);
        Assert.True(paint.Enabled);
    }

    // Scenes can hold a height stamp with its own fields mixed in with those its base class declares
    [Fact]
    public void HeightStamp_SavedWithItsFieldsInAnotherOrder_Loads()
    {
        const string Saved = """
            { "$id": 1, "$type": "Prowl.Runtime.Terrain.TerrainHeightStamp, Prowl.Terrain, Version=4.1.0.0, Culture=neutral, PublicKeyToken=null",
              "Source": 1L, "Shape": 3L, "BlendMode": 3L, "Heightmap": NULL, "Size": { "X": 31F, "Y": 17F }, "Height": 9F, "Strength": 0.8F,
              "FalloffShape": 1L, "Falloff": 0.6F, "FalloffCurve": 2F, "Invert": true, "RimHeight": 0.4F, "Seed": 7, "BumpsAcross": 5F,
              "DetailLayers": 2, "DetailStrength": 0.3F, "RidgedNoise": true, "_identifier": "76abadf5-ccb4-4005-8160-8221c07f1f22",
              "_enabled": true, "HideFlags": 0L, "Name": "NewTerrainHeightStamp" }
            """;
        TerrainHeightStamp? stamp = Serializer.Deserialize<TerrainHeightStamp>(EchoObject.ReadFromString(Saved));
        Assert.NotNull(stamp);
        Assert.Equal((TerrainStampSource.Noise, TerrainStampShape.Crater, TerrainStampBlendMode.Max, TerrainStampFalloff.Box), (stamp.Source, stamp.Shape, stamp.BlendMode, stamp.FalloffShape));
        Assert.Equal((new Float2(31f, 17f), 9f, 0.8f, 0.6f, 2f), (stamp.Size, stamp.Height, stamp.Strength, stamp.Falloff, stamp.FalloffCurve));
        Assert.Equal((true, 0.4f, 7, 5f, 2, 0.3f, true),
            (stamp.Invert, stamp.RimHeight, stamp.Seed, stamp.BumpsAcross, stamp.DetailLayers, stamp.DetailStrength, stamp.RidgedNoise));
    }

    [Fact]
    public void Stamps_RoundTripThroughEchoSerializer()
    {
        static T RoundTrip<T>(T value) => Assert.IsType<T>(Serializer.Deserialize<T>(Serializer.Serialize(value)));

        TerrainSplatStamp rock = CreateGameObject("Rock").AddComponent<TerrainSplatStamp>();
        (rock.CoverWholeTerrain, rock.LayerIndex, rock.Mask.UseSlopeFilter, rock.Mask.MinSlope) = (true, 2, true, 33f);
        TerrainSplatStamp loadedRock = RoundTrip(rock);
        Assert.Equal((true, 2, true, 33f), (loadedRock.CoverWholeTerrain, loadedRock.LayerIndex, loadedRock.Mask.UseSlopeFilter, loadedRock.Mask.MinSlope));

        TerrainSplineStamp road = CreateGameObject("Road").AddComponent<TerrainSplineStamp>();
        road.Points = [new() { LocalPosition = new Float3(1f, 2f, 3f), WidthScale = 0.5f }, new() { LocalPosition = new Float3(4f, 5f, 6f) }];
        (road.Loop, road.HeightBlendMode) = (true, TerrainStampBlendMode.Min);
        TerrainSplineStamp loadedRoad = RoundTrip(road);
        Assert.Equal((true, TerrainStampBlendMode.Min), (loadedRoad.Loop, loadedRoad.HeightBlendMode));
        Assert.Equal(road.Points.Select(p => (p.LocalPosition, p.WidthScale)), loadedRoad.Points.Select(p => (p.LocalPosition, p.WidthScale)));

        TerrainMeshStamp mesh = CreateGameObject("Mesh").AddComponent<TerrainMeshStamp>();
        (mesh.Surface, mesh.BlendMode, mesh.HeightOffset, mesh.Strength, mesh.SkirtWidth) = (TerrainMeshSurface.Bottom, TerrainStampBlendMode.Min, -3f, 0.6f, 9f);
        TerrainMeshStamp loadedMesh = RoundTrip(mesh);
        Assert.Equal((mesh.Surface, mesh.BlendMode, mesh.HeightOffset, mesh.Strength, mesh.SkirtWidth), (loadedMesh.Surface, loadedMesh.BlendMode, loadedMesh.HeightOffset, loadedMesh.Strength, loadedMesh.SkirtWidth));
    }

    #endregion

    #region Spline Stamps

    // A path under the terrain, its points given in the terrain's own metres
    private TerrainSplineStamp AddPath(TerrainComponent terrain, params Float3[] points)
    {
        GameObject go = CreateGameObject("Path");
        go.SetParent(terrain.GameObject, worldPositionStays: false);
        TerrainSplineStamp path = go.AddComponent<TerrainSplineStamp>();
        foreach (Float3 point in points)
            path.Points.Add(new TerrainSplinePoint { LocalPosition = point });
        return path;
    }

    // Ground rising a metre for every four along x, from 5
    private (Scene Scene, TerrainComponent Terrain, TerrainData Data) CreateSlope()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.SetHeights([.. Enumerable.Range(0, 65 * 65).Select(i => (5f + i % 65 * 0.25f) / 100f)]);
        return (scene, terrain, data);
    }

    private static float PaintOf(TerrainComponent terrain, int x, int z) =>
        Enumerable.Range(0, 4).Sum(layer => MathF.Round(terrain.GetSplat(x, z, layer) * 255f));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SplineStamp_LevelsPaintsAndClearsARoad_AndRevertsWhenTurnedOff(bool curved)
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateSlope();
        data.SetDetailDensities([Enumerable.Repeat(1f, 65 * 65).ToArray()]);
        TerrainCollider collider = terrain.GameObject.AddComponent<TerrainCollider>();
        Update(scene);
        (float, bool, string)[] untouched = ReadGround(terrain, data);

        float bend = curved ? 12f : 0f;
        TerrainSplineStamp road = AddPath(terrain, new Float3(6f, 18f, 32f), new Float3(32f, 18f, 32f + bend), new Float3(58f, 18f, 32f));
        road.PaintLayer = road.ClearDetails = true;
        road.LayerIndex = 2;
        Update(scene);

        Spline middle = road.GetWorldPath();
        for (int i = 0; i <= 20; i++)
        {
            Float3 at = middle.Evaluate(i / 20f);
            int x = (int)MathF.Round(at.X), z = (int)MathF.Round(at.Z);
            Assert.Equal(18f, terrain.GetHeight(x, z), 2);
            Assert.Equal(1f, terrain.GetSplat(x, z, 2), 2);
            Assert.Equal(0f, terrain.GetDetailDensity(0, x, z));
            Assert.Equal(18f, collider.GetWorldHeight(at.X, at.Z), 0.01f);
        }
        Assert.True(scene.Physics.CheckSphere(new Float3(10.3f, 17.8f, 32.4f), 0.5f));
        Assert.Contains(NavMeshHeightsNear(terrain, 32f, 32f + bend), height => MathF.Abs(height - 18f) < 0.05f);

        // 4 metres of road to each side, then 6 of bank, 3 of fading paint and 2 of thinning grass
        int side = (int)(32f + bend);
        Assert.Equal(18f, terrain.GetHeight(32, side + 3), 2);
        Assert.InRange(terrain.GetHeight(32, side + 7), data.GetHeight(32, side + 7) + 0.5f, 17.5f);
        Assert.Equal(data.GetHeight(32, side + 11), terrain.GetHeight(32, side + 11));
        Assert.InRange(terrain.GetSplat(32, side + 5, 2), 0.1f, 0.95f);
        Assert.Equal(0f, terrain.GetSplat(32, side + 8, 2));
        Assert.Equal(1f, terrain.GetDetailDensity(0, 32, side + 8));
        for (int z = 0; z < 65; z++)
            for (int x = 0; x < 65; x++)
                Assert.Equal(255f, PaintOf(terrain, x, z));
        Assert.Equal(5f + 32f * 0.25f, data.GetHeight(32, side), 2);

        road.Enabled = false;
        Update(scene);
        Assert.Equal(untouched, ReadGround(terrain, data));
        Assert.Equal(5f + 32f * 0.25f, collider.GetWorldHeight(32f, side), 0.01f);
        Assert.DoesNotContain(NavMeshHeightsNear(terrain, 32f, 32f + bend), height => height > 17f);
    }

    private static List<float> NavMeshHeightsNear(TerrainComponent terrain, float x, float z)
    {
        List<NavMeshGeometrySource> sources = [];
        NavMeshGeometryCollector.CollectTerrain(terrain, 0.25f, NavMeshAreas.Walkable, sources);
        return [.. Assert.Single(sources).Vertices.Where(v => MathF.Abs(v.X - x) < 3f && MathF.Abs(v.Z - z) < 3f).Select(v => v.Y)];
    }

    /// <summary>The spots found by skipping far runs of the path are those trying every piece of it finds.</summary>
    [Fact]
    public void SplinePath_FindsTheNearestSpot_ThatTryingEveryPieceFinds()
    {
        var random = new Random(3);
        foreach (bool closed in new[] { false, true })
        {
            Float3[] points = [.. Enumerable.Range(0, 14).Select(_ => new Float3(random.Next(200), random.Next(40), random.Next(200)))];
            Spline curve = Spline.CreateCatmullRom(points, closed, tension: 0f);
            SplinePath path = new(curve, Spline.CreateCatmullRom([.. points.Select(_ => Float3.UnitX)], closed, tension: 1f), 16);
            Float3[] corners = [.. Enumerable.Range(0, curve.SegmentCount * 16 + 1).Select(i => curve.Evaluate(i / (curve.SegmentCount * 16f)))];
            for (int i = 0; i < 2000; i++)
            {
                Float3 at = new(random.Next(-20, 220), 0f, random.Next(-20, 220));
                float nearest = Enumerable.Range(1, corners.Length - 1).Min(c =>
                {
                    Float3 from = corners[c - 1] with { Y = 0f }, along = corners[c] with { Y = 0f } - from;
                    return Float3.Length(at - from - along * Math.Clamp(Float3.Dot(at - from, along) / MathF.Max(Float3.LengthSquared(along), 1e-9f), 0f, 1f));
                });
                Assert.True(path.TryFindNearest(at.X, at.Z, float.PositiveInfinity, out SplineHit hit));
                Assert.Equal(nearest, hit.Distance, 0.01f);
                Float3 spot = curve.Evaluate(hit.Along);
                Assert.Equal(spot.Y, hit.Height, 0.5f);
                Assert.Equal(nearest > 9f, !path.TryFindNearest(at.X, at.Z, 9f, out _));
            }
        }
    }

    [Fact]
    public void SplineStamp_Closed_RunsAllTheWayRound()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainSplineStamp ring = AddPath(terrain, new Float3(50f, 9f, 32f), new Float3(32f, 9f, 50f), new Float3(14f, 9f, 32f), new Float3(32f, 9f, 14f));
        ring.Width = 5f;
        ring.BankFalloff = 2f;
        ring.PaintLayer = true;
        ring.LayerIndex = 1;
        ring.PaintWidth = 5f;
        ring.Loop = true;
        Update(scene);
        for (int degrees = 0; degrees < 360; degrees++)
        {
            Float3 at = OnRing(degrees);
            Assert.Equal(9f, terrain.GetHeight((int)MathF.Round(at.X), (int)MathF.Round(at.Z)), 2);
            Assert.Equal(1f, terrain.GetSplat((int)MathF.Round(at.X), (int)MathF.Round(at.Z), 1), 2);
        }
        Assert.Equal(0f, terrain.GetHeight(32, 32));
        // It turns the same way through its first point as through the others
        Spline path = ring.GetWorldPath();
        Assert.Equal(0f, Float3.Length(path.Evaluate(1f) - path.Evaluate(0f)), 0.001f);
        Assert.Equal(1f, Float3.Dot(Float3.Normalize(path.EvaluateDerivative(0f)), Float3.Normalize(path.EvaluateDerivative(1f))), 0.001f);

        // Left open, the last quarter is missing
        ring.Loop = false;
        Update(scene);
        Float3 missing = OnRing(315);
        Assert.Equal(0f, terrain.GetHeight((int)MathF.Round(missing.X), (int)MathF.Round(missing.Z)));
        AssertSurfaceFreshlyStamped(scene, terrain, data);

        static Float3 OnRing(int degrees)
        {
            (float sin, float cos) = MathF.SinCos(degrees * MathF.PI / 180f);
            return new Float3(32f + 17.6f * cos, 0f, 32f + 17.6f * sin);
        }
    }

    [Fact]
    public void SplineStamp_Min_CarvesARiver_WithoutRaisingLowGround()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateSlope();
        TerrainSplineStamp river = AddPath(terrain, new Float3(4f, 14f, 32f), new Float3(60f, 14f, 32f));
        river.HeightBlendMode = TerrainStampBlendMode.Min;
        river.HeightOffset = -4f;
        Update(scene);
        // The bed is at 10, which the ground rises past at x 20
        Assert.Equal(10f, terrain.GetHeight(50, 32), 2);
        Assert.Equal(10f, terrain.GetHeight(24, 34), 2);
        Assert.Equal(data.GetHeight(10, 32), terrain.GetHeight(10, 32));
        for (int z = 0; z < 65; z++)
            for (int x = 0; x < 65; x++)
                Assert.True(terrain.GetHeight(x, z) <= data.GetHeight(x, z) + 0.002f, $"raised at {x}, {z}");

        river.HeightBlendMode = TerrainStampBlendMode.Add;
        river.HeightOffset = 3f;
        Update(scene);
        Assert.Equal(data.GetHeight(50, 32) + 3f, terrain.GetHeight(50, 32), 2);
    }

    [Fact]
    public void SplineStamp_WidthScale_WidensThePathBetweenItsPoints()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        TerrainSplineStamp road = AddPath(terrain, new Float3(8f, 10f, 32f), new Float3(32f, 10f, 32f), new Float3(56f, 10f, 32f));
        road.BankFalloff = 0f;
        road.Points[1].WidthScale = 3f;
        Update(scene);
        foreach ((int x, int half) in new[] { (8, 4), (20, 8), (32, 12) })
        {
            Assert.Equal(10f, terrain.GetHeight(x, 32 + half - 1), 2);
            Assert.Equal(0f, terrain.GetHeight(x, 32 + half + 1));
        }
    }

    [Fact]
    public void SplineStamp_FollowsItsObject_TurnedAndScaled()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        terrain.Transform.Position = new Float3(100f, 7f, -50f);
        TerrainSplineStamp road = AddPath(terrain, new Float3(-10f, 1f, 0f), new Float3(10f, 1f, 0f));
        road.Transform.LocalPosition = new Float3(32f, 4f, 32f);
        road.Transform.LocalRotation = Quaternion.AxisAngle(Float3.UnitY, Maths.PI * 0.5f);
        road.Transform.LocalScale = new Float3(2f, 3f, 1f);
        Update(scene);
        // Turned to run along z from 12 to 52, its height scaled to 3 above the object
        Assert.Equal(7f, terrain.GetHeight(32, 13), 2);
        Assert.Equal(7f, terrain.GetHeight(35, 51), 2);
        Assert.Equal(0f, terrain.GetHeight(45, 32));
    }

    // Paint and grass follow their own settings while the heights stay as they are
    [Fact]
    public void SplineStamp_SurfaceSettings_ApplyWithoutAnyHeightChange()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.SetDetailDensities([Enumerable.Repeat(1f, 65 * 65).ToArray()]);
        TerrainSplineStamp road = AddPath(terrain, new Float3(6f, 0f, 32f), new Float3(58f, 0f, 32f));
        road.AffectHeight = false;
        road.LayerIndex = 1;
        Assert.False(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
        road.PaintLayer = true;
        Assert.True(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
        Assert.Equal((1f, 0f), (terrain.GetSplat(32, 34, 1), terrain.GetSplat(32, 44, 1)));
        road.PaintWidth = 30f;
        Assert.True(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
        Assert.Equal(1f, terrain.GetSplat(32, 44, 1));
        road.ClearDetails = true;
        Assert.True(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
        Assert.Equal((0f, 1f), (terrain.GetDetailDensity(0, 32, 35), terrain.GetDetailDensity(0, 32, 44)));
        road.PaintLayer = road.ClearDetails = false;
        Assert.True(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
        Assert.Equal((0f, 1f), (terrain.GetSplat(32, 34, 1), terrain.GetDetailDensity(0, 32, 35)));
    }

    [Fact]
    public void SplineStamp_AppliesInHierarchyOrder_WithEveryOtherKind()
    {
        (Scene scene, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        TerrainSplineStamp road = AddPath(terrain, new Float3(6f, 10f, 32f), new Float3(58f, 10f, 32f));
        road.PaintLayer = true;
        road.LayerIndex = 1;
        TerrainHeightStamp plateau = AddPlateau(terrain, new Float3(32f, 0f, 32f), 8f, 5f);
        TerrainSplatStamp patch = AddSurface<TerrainSplatStamp>(terrain, new Float3(32f, 0f, 32f), 8f);
        patch.LayerIndex = 2;
        Update(scene);
        Assert.Equal((15f, 1f), (MathF.Round(terrain.GetHeight(32, 32), 2), terrain.GetSplat(32, 32, 2)));
        // The ground beneath it is without the plateau that comes after it, and beneath that one is the road
        Assert.True(terrain.TryGetHeightBeneath(road, new Float3(32f, 0f, 32f), out float beneath));
        Assert.Equal(0f, beneath, 2);
        Assert.True(terrain.TryGetHeightBeneath(plateau, new Float3(32f, 0f, 32f), out beneath));
        Assert.Equal(10f, beneath, 2);

        road.GameObject.SetSiblingIndex(2);
        Update(scene);
        Assert.Equal((10f, 1f), (MathF.Round(terrain.GetHeight(32, 32), 2), terrain.GetSplat(32, 32, 1)));
        Assert.True(terrain.TryGetHeightBeneath(road, new Float3(32f, 0f, 32f), out beneath));
        Assert.Equal(5f, beneath, 2);
        Assert.False(terrain.TryGetHeightBeneath(road, new Float3(80f, 0f, 32f), out _));
    }

    [Fact]
    public void RaycastBeneath_MeetsTheGroundTheStampStandsOver()
    {
        (_, TerrainComponent terrain, _) = CreateSlope();
        terrain.Transform.Position = new Float3(10f, 20f, 30f);
        TerrainSplineStamp road = AddPath(terrain, new Float3(6f, 60f, 32f), new Float3(58f, 60f, 32f));
        terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        Assert.Equal(60f, terrain.GetHeight(32, 32), 2);

        foreach (Float3 from in new[] { new Float3(42f, 200f, 62f), new Float3(0f, 90f, 0f), new Float3(200f, 90f, 62.5f) })
        {
            Float3 target = new(42.3f, 20f + 5f + 32.3f * 0.25f, 62.1f);
            Assert.True(terrain.RaycastBeneath(road, new Ray(from, target - from), out Float3 hit));
            Assert.Equal(0f, Float3.Length(hit - target), 0.02f);
        }
        Assert.False(terrain.RaycastBeneath(road, new Ray(new Float3(42f, 200f, 62f), Float3.UnitY), out _));
        Assert.False(terrain.RaycastBeneath(road, new Ray(new Float3(500f, 200f, 62f), -Float3.UnitY), out _));

        // Flat ground at the very bottom is still ground
        (_, TerrainComponent flat, _) = CreateFlatTerrain(64f, 100f, 65);
        Assert.True(flat.RaycastBeneath(road, new Ray(new Float3(20f, 50f, 20f), -Float3.UnitY), out Float3 floor));
        Assert.Equal(0f, floor.Y, 0.001f);
    }

    /// <summary>So far out a step of one sample is lost to rounding, and the ray still has to get to its end.</summary>
    [Fact]
    public async Task RaycastBeneath_FromVeryFarAway_Ends()
    {
        (_, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        TerrainHeightStamp stamp = AddStamp(terrain.GameObject, "Hill", new Float3(32f, 0f, 32f));
        Ray ray = new(new Float3(32f, 1e9f, 32f), -Float3.UnitY);
        await Task.Run(() => terrain.RaycastBeneath(stamp, ray, out _), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>A stamp whose size or points are nowhere reaches nothing, rather than the terrain's corner.</summary>
    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void Stamp_AtNoRealPlace_LeavesTheTerrainAlone(float at)
    {
        (_, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        TerrainHeightStamp stamp = AddStamp(terrain.GameObject, "Lost", new Float3(32f, 0f, 32f));
        stamp.Transform.LocalEulerAngles = new Float3(0f, 45f, 0f);
        (stamp.Shape, stamp.FalloffShape, stamp.Height, stamp.Size) = (TerrainStampShape.Plateau, TerrainStampFalloff.None, 10f, new Float2(at, at));
        AddPath(terrain, new Float3(at, 10f, at), new Float3(at, 10f, at));
        terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        Assert.Equal((0f, 0f), (terrain.GetHeight(0, 0), terrain.GetHeight(64, 64)));
        Assert.False(BakeAll(terrain));
    }

    /// <summary>A disposed terrain takes up neither its data nor its stamps again, which would then hold on to it.</summary>
    [Fact]
    public void SyncStamps_OnceDisposed_LeavesNoListener()
    {
        (_, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        AddStamp(terrain.GameObject, "Hill", new Float3(32f, 0f, 32f));
        Assert.True(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
        terrain.Dispose();
        Assert.False(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
        Assert.Same(data.Terrain, terrain.EffectiveTerrain);
        FieldInfo? rebuilt = typeof(TerrainData).GetField(nameof(TerrainData.Rebuilt), BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(rebuilt);
        Assert.Null(rebuilt.GetValue(data));
    }

    /// <summary>The terrain and the scene view ask for the path in turn every frame, and neither makes it anew for the other.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(12)]
    public void SplineStamp_AtRest_AllocatesNothing_AndNeedsTwoPoints(int points)
    {
        (_, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        terrain.Transform.Position = new Float3(100f, 5f, -40f);
        TerrainSplineStamp path = AddPath(terrain, [.. Enumerable.Range(0, points).Select(i => new Float3(4f + i * 5f, 10f, 30f + i % 3 * 4f))]);
        path.PaintLayer = path.ClearDetails = path.Loop = true;
        Assert.Equal(points > 1, terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
        Assert.Equal(points > 1, terrain.GetHeight(4, 30) > 5f);
        AssertRests(terrain, () => AssertStartsAt(new Float3(104f, 0f, -10f)));

        // Asked for before the terrain sees that it moved
        path.Transform.Position += new Float3(-3f, 0f, 0f);
        AssertStartsAt(new Float3(101f, 0f, -10f));
        Assert.Equal(points > 1, terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
        AssertStartsAt(new Float3(101f, 0f, -10f));
        Assert.Equal(points > 1, BakeAll(terrain));

        void AssertStartsAt(Float3 at)
        {
            Assert.True(path.TryFindNearest(at, out _, out float distance) == points > 1);
            Assert.True(distance < 1e-3f);
        }
    }

    #endregion

    #region Mesh Stamps

    // A stamp that sets the ground to a mesh, without a skirt
    private TerrainMeshStamp AddMesh(TerrainComponent terrain, Mesh? mesh, Float3 localPosition)
    {
        GameObject go = CreateGameObject("Mesh");
        go.SetParent(terrain.GameObject, worldPositionStays: false);
        go.Transform.LocalPosition = localPosition;
        TerrainMeshStamp stamp = go.AddComponent<TerrainMeshStamp>();
        (stamp.Mesh, stamp.BlendMode, stamp.SkirtWidth) = (mesh, TerrainStampBlendMode.Set, 0f);
        return stamp;
    }

    // Without indices where none are given
    private static Mesh MeshOf(Float3[] vertices, uint[] indices)
    {
        Mesh mesh = new() { Vertices = vertices };
        if (indices.Length > 0)
            mesh.Indices = indices;
        mesh.RecalculateBounds();
        return mesh;
    }

    // The terrain's heights with the stamps over it, each of them a height the terrain can have
    private static float[] HeightsOf(TerrainComponent terrain, TerrainData data)
    {
        terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        int side = data.HeightmapResolution;
        float[] heights = [.. Enumerable.Range(0, side * side).Select(i => terrain.GetHeight(i % side, i / side))];
        Assert.All(heights, height => Assert.InRange(height, 0f, data.Height));
        return heights;
    }

    [Fact]
    public void MeshStamp_FollowsTheTopOrTheBottomOfItsMesh()
    {
        (_, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainMeshStamp stamp = AddMesh(terrain, Mesh.CreateCube(new Float3(10f, 4f, 10f)), new Float3(32f, 20f, 32f));
        AssertBox(22f);
        stamp.Surface = TerrainMeshSurface.Bottom;
        AssertBox(18f);

        // One slope over another, rising from 10 to 26 m and from 5 to 13
        stamp.Mesh = MeshOf([new(-8f, 10f, -8f), new(8f, 26f, -8f), new(8f, 26f, 8f), new(-8f, 10f, 8f), new(-8f, 5f, -8f), new(8f, 13f, -8f), new(8f, 13f, 8f), new(-8f, 5f, 8f)],
            [0, 1, 2, 0, 2, 3, 4, 6, 5, 4, 7, 6]);
        stamp.Transform.LocalPosition = new Float3(32f, 0f, 32f);
        foreach ((TerrainMeshSurface surface, float from, float rise) in new[] { (TerrainMeshSurface.Top, 10f, 1f), (TerrainMeshSurface.Bottom, 5f, 0.5f) })
        {
            stamp.Surface = surface;
            float[] heights = HeightsOf(terrain, data);
            for (int x = 24; x <= 40; x++)
                Assert.Equal(from + (x - 24) * rise, heights[33 * 65 + x], 0.01f);
            Assert.Equal((0f, 0f), (heights[33 * 65 + 23], heights[33 * 65 + 41]));
        }
        AssertStampedAnew(terrain, data);

        // Its edges lie on samples, which are the mesh's too
        void AssertBox(float height)
        {
            float[] heights = HeightsOf(terrain, data);
            for (int i = 0; i < heights.Length; i++)
                Assert.Equal(i % 65 is >= 27 and <= 37 && i / 65 is >= 27 and <= 37 ? height : 0f, heights[i], 0.01f);
        }
    }

    /// <summary>A sheet turned every way and stretched unevenly puts the ground in the plane its corners lie in, whichever side is up.</summary>
    [Theory]
    [InlineData(20f, 35f, 15f, 1.2f)]
    [InlineData(-35f, 110f, 25f, 1.2f)]
    [InlineData(20f, 35f, 195f, 1.2f)]
    [InlineData(20f, 35f, 15f, -1.2f)]
    public void MeshStamp_TurnedAndStretched_LiesInThePlaneOfItsMesh(float pitch, float yaw, float roll, float stretch)
    {
        (_, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        terrain.Transform.Position = new Float3(100f, 7f, -50f);
        TerrainMeshStamp stamp = AddMesh(terrain, Mesh.CreatePlane(24f, 20f), new Float3(31.3f, 40f, 32.6f));
        stamp.Transform.LocalEulerAngles = new Float3(pitch, yaw, roll);
        stamp.Transform.LocalScale = new Float3(stretch, 2f, 0.8f);

        Float3 Corner(float x, float z) => stamp.Transform.TransformPoint(new Float3(x, 0f, z)) - terrain.Transform.Position;
        Float3 corner = Corner(-12f, -10f), across = Corner(12f, -10f) - corner, along = Corner(-12f, 10f) - corner;
        float area = across.X * along.Z - across.Z * along.X;
        float[] heights = HeightsOf(terrain, data);
        int inside = 0;
        for (int i = 0; i < heights.Length; i++)
        {
            float x = i % 65 - corner.X, z = i / 65 - corner.Z;
            float u = (x * along.Z - z * along.X) / area, v = (z * across.X - x * across.Z) / area;
            // Too near an edge to say which side rounding leaves it on
            float margin = MathF.Min(MathF.Min(u, 1f - u), MathF.Min(v, 1f - v));
            if (MathF.Abs(margin) < 1e-3f)
                continue;
            Assert.Equal(margin > 0f ? corner.Y + across.Y * u + along.Y * v : 0f, heights[i], 0.01f);
            inside += margin > 0f ? 1 : 0;
        }
        Assert.True(inside > 200, $"{inside} samples under the sheet");
    }

    /// <summary>
    /// Past its edge the mesh fades into the ground over the skirt by the metres to the nearest spot of it, found here by
    /// trying every one, and nothing changes beyond.
    /// </summary>
    [Theory]
    [InlineData(6f, 1f)]
    [InlineData(6f, 3f)]
    [InlineData(6f, 0.4f)]
    [InlineData(60f, 1f)]
    public void MeshStamp_Skirt_FadesIntoTheGroundAroundIt(float skirt, float curve)
    {
        (_, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainMeshStamp stamp = AddMesh(terrain, Mesh.CreateCube(new Float3(18f, 4f, 9f)), new Float3(24f, 48f, 30f));
        stamp.Transform.LocalEulerAngles = new Float3(0f, 30f, 0f);
        bool[] under = [.. HeightsOf(terrain, data).Select(height => height > 0f)];
        Assert.True(under.Count(covered => covered) > 100);

        (stamp.SkirtWidth, stamp.FalloffCurve) = (skirt, curve);
        float[] heights = HeightsOf(terrain, data);
        for (int i = 0; i < heights.Length; i++)
        {
            float nearest = float.MaxValue;
            for (int j = 0; j < under.Length; j++)
                if (under[j])
                    nearest = MathF.Min(nearest, Float2.Length(new Float2(i % 65 - j % 65, i / 65 - j / 65)));
            float expected = under[i] ? 50f : nearest < skirt ? 50f * StampFootprint.ComputeFade(nearest / skirt, 1f, curve) : 0f;
            // Passed on from sample to sample, the nearest spot of a mesh far away can come out a few hundredths of a sample off
            Assert.Equal(expected, heights[i], nearest > 10f ? 0.04f : 0.01f);
        }

        // Straight out from the mesh the ground only ever falls
        float[] outward = heights[(30 * 65 + 24)..(31 * 65)];
        Assert.True(outward.Zip(outward.Skip(1)).All(pair => pair.Second <= pair.First), string.Join(' ', outward));
        AssertStampedAnew(terrain, data);
    }

    /// <summary>The skirt starts at the height of the mesh's nearest edge, not at that of its middle.</summary>
    [Fact]
    public void MeshStamp_Skirt_StartsAtTheHeightOfTheEdge()
    {
        (_, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainMeshStamp stamp = AddMesh(terrain, MeshOf([new(-8f, 10f, -8f), new(8f, 42f, -8f), new(8f, 42f, 8f), new(-8f, 10f, 8f)], [0, 1, 2, 0, 2, 3]), new Float3(32f, 0f, 32f));
        stamp.SkirtWidth = 4f;
        float[] heights = HeightsOf(terrain, data);
        Assert.Equal((5f, 21f), (MathF.Round(heights[32 * 65 + 22], 1), MathF.Round(heights[32 * 65 + 42], 1)));
    }

    [Fact]
    public void MeshStamp_WithoutAMesh_UsesTheMeshRenderersBesideIt()
    {
        (_, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        TerrainMeshStamp stamp = AddMesh(terrain, null, new Float3(32f, 20f, 32f));
        AssertMiddle(0f, null);
        MeshRenderer renderer = stamp.GameObject.AddComponent<MeshRenderer>();
        AssertMiddle(0f, null);
        renderer.Mesh = Mesh.CreateCube(new Float3(10f, 4f, 10f));
        AssertMiddle(22f, renderer.Mesh);
        Assert.True(stamp.TryGetWorldBounds(out AABB bounds));
        Assert.Equal((new Float3(27f, 18f, 27f), new Float3(37f, 22f, 37f)), (bounds.Min, bounds.Max));

        stamp.Mesh = Mesh.CreateCube(new Float3(10f, 8f, 10f));
        AssertMiddle(24f, stamp.Mesh);
        stamp.Mesh = null;
        AssertMiddle(22f, renderer.Mesh);
        renderer.Mesh = null;
        AssertMiddle(0f, null);
        Assert.False(stamp.TryGetWorldBounds(out _));

        void AssertMiddle(float height, Mesh? resolved)
        {
            terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
            Assert.Equal(height, terrain.GetHeight(32, 32), 0.01f);
            Assert.True(ReferenceEquals(resolved, stamp.ResolvedMesh));
        }
    }

    [Fact]
    public void MeshStamp_IsStoodOnAndWalkedOn_AndBakesIntoTheTerrain()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainCollider collider = terrain.GameObject.AddComponent<TerrainCollider>();
        TerrainMeshStamp stamp = AddMesh(terrain, Mesh.CreateCube(new Float3(12f, 4f, 12f)), new Float3(32f, 20f, 32f));
        stamp.SkirtWidth = 3f;
        TerrainMeshStamp away = AddMesh(terrain, stamp.Mesh, new Float3(900f, 20f, 0f));
        Update(scene);
        AssertStood();
        Assert.Equal(0f, data.GetHeight(32, 32), 3);
        (float, bool, string)[] stamped = ReadGround(terrain, data);

        Assert.True(BakeAll(terrain));
        Assert.Equal((false, true), (stamp.Enabled, away.Enabled));
        Assert.Equal(22f, data.GetHeight(32, 32), 0.01f);
        Assert.Equal(stamped, ReadGround(terrain, data));
        Update(scene);
        AssertStood();
        Assert.False(BakeAll(terrain));

        void AssertStood()
        {
            Assert.Equal(22f, collider.GetWorldHeight(32f, 32f), 0.01f);
            Assert.True(scene.Physics.Raycast(new Float3(32.3f, 90f, 32.4f), -Float3.UnitY, 100f, out RaycastHit hit));
            Assert.Equal(22f, hit.Point.Y, 0.05f);
            Assert.All(NavMeshHeightsNear(terrain, 32f, 32f), height => Assert.Equal(22f, height, 0.05f));
        }
    }

    private static void AssertRests(TerrainComponent terrain, Action? also = null)
    {
        terrain.SyncStamps(loadImages: false, bakeOcclusion: true);
        for (int i = 0; i < 50; i++)
        {
            terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
            also?.Invoke();
        }
        AssertAllocatesNothing(() =>
        {
            Assert.False(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
            also?.Invoke();
        });
    }

    private static void AssertAllocatesNothing(Action action)
    {
        // Several windows, so a one-off allocation by the runtime itself does not flake it
        long minAllocated = long.MaxValue;
        for (int window = 0; window < 5 && minAllocated > 0; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 50; i++)
                action();
            minAllocated = Math.Min(minAllocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.Equal(0L, minAllocated);
    }

    /// <summary>How high a mesh and its terrain stand is added to what is projected, so lifting either takes no new projection.</summary>
    [Theory]
    [InlineData(TerrainStampBlendMode.Set, 7f)]
    [InlineData(TerrainStampBlendMode.Max, 7f)]
    [InlineData(TerrainStampBlendMode.Min, 7f)]
    [InlineData(TerrainStampBlendMode.Add, 0f)]
    [InlineData(TerrainStampBlendMode.Subtract, 0f)]
    public void MeshStamp_Lifted_IsNotProjectedAgain(TerrainStampBlendMode mode, float rise)
    {
        (_, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.SetHeights([.. Enumerable.Repeat(mode == TerrainStampBlendMode.Min ? 0.9f : 0.1f, 65 * 65)]);
        TerrainMeshStamp stamp = AddMesh(terrain, Mesh.CreateSphere(8f, 12, 12), new Float3(32f, 30f, 32f));
        (stamp.BlendMode, stamp.SkirtWidth) = (mode, 4f);
        MeshProjection projected = Project();
        float before = HeightsOf(terrain, data)[32 * 65 + 32];

        stamp.Transform.LocalPosition += new Float3(0f, 7f, 0f);
        Assert.Same(projected, Project());
        Assert.Equal(before + rise, HeightsOf(terrain, data)[32 * 65 + 32], 0.01f);
        AssertStampedAnew(terrain, data);
        terrain.Transform.Position = new Float3(0f, 50f, 0f);
        Assert.Same(projected, Project());
        Assert.Equal(before + rise, HeightsOf(terrain, data)[32 * 65 + 32], 0.01f);

        stamp.Transform.LocalPosition += new Float3(1f, 0f, 0f);
        Assert.NotSame(projected, Project());

        MeshProjection Project()
        {
            StampSet set = new();
            Assert.True(stamp.Snapshot(TerrainStampStack.GridOf(data, terrain.Transform.Position), set));
            MeshProjection? mesh = Assert.Single(set.Heights).Mesh;
            Assert.NotNull(mesh);
            return mesh;
        }
    }

    /// <summary>A mesh just past the terrain's edge still raises the ground beside it by its skirt, as one on the edge does.</summary>
    [Theory]
    [InlineData(64f, 3.44f, 11f, 18.56f, 22f)]
    [InlineData(64.1f, 0f, 3.44f, 11f, 18.56f)]
    [InlineData(67.1f, 0f, 0f, 0f, 0f)]
    [InlineData(-6f, 3.44f, 11f, 18.56f, 22f)]
    [InlineData(-6.1f, 0f, 3.44f, 11f, 18.56f)]
    public void MeshStamp_OutsideTheTerrain_ReachesInByItsSkirt(float from, float third, float second, float first, float edge)
    {
        (_, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainMeshStamp stamp = AddMesh(terrain, Mesh.CreateCube(new Float3(6f, 4f, 6f)), new Float3(from + 3f, 20f, 32f));
        stamp.SkirtWidth = 4f;
        float[] heights = HeightsOf(terrain, data);
        foreach ((int inward, float expected) in new[] { (3, third), (2, second), (1, first), (0, edge) })
            Assert.Equal(expected, heights[32 * 65 + (from > 0f ? 64 - inward : inward)], 0.01f);
        Assert.Equal(edge > 0f, stamp.TryGetExtremes(terrain, out Float3 lowest, out Float3 highest));
        if (edge > 0f)
            Assert.Equal((22f, 22f, from > 0f ? 64f : 0f), (lowest.Y, highest.Y, lowest.X));

        // However wide the skirt, and nowhere near the terrain
        stamp.SkirtWidth = float.PositiveInfinity;
        Assert.All(HeightsOf(terrain, data), height => Assert.Equal(22f, height, 0.01f));
        stamp.Transform.LocalPosition = new Float3(1e9f, 20f, 32f);
        stamp.SkirtWidth = 4f;
        Assert.All(HeightsOf(terrain, data), height => Assert.Equal(0f, height));
    }

    /// <summary>The box goes by where the vertices are, as the ground does, and not by the box the mesh keeps, which can be out of date.</summary>
    [Fact]
    public void MeshStamp_WorldBounds_FitTheVertices()
    {
        (_, TerrainComponent terrain, _) = CreateFlatTerrain(64f, 100f, 65);
        TerrainMeshStamp stamp = AddMesh(terrain, Mesh.CreateSphere(5f, 64, 64), new Float3(32f, 20f, 32f));
        stamp.Transform.LocalEulerAngles = new Float3(35f, 45f, 20f);
        Float3 size = BoxOf().Size;
        Assert.All(new[] { size.X, size.Y, size.Z }, side => Assert.InRange(side, 9.95f, 10.001f));

        stamp.Transform.LocalEulerAngles = Float3.Zero;
        Mesh sheet = new() { Vertices = [new(-4f, 1f, -3f), new(4f, 1f, -3f), new(4f, 2f, 3f), new(float.NaN, 0f, 0f)], Indices = [0, 1, 2] };
        stamp.Mesh = sheet;
        Assert.Equal(new AABB(new Float3(28f, 21f, 29f), new Float3(36f, 22f, 35f)), BoxOf());
        sheet.Vertices = [.. sheet.Vertices.Select(vertex => vertex * 3f)];
        Assert.Equal(new AABB(new Float3(20f, 23f, 23f), new Float3(44f, 26f, 41f)), BoxOf());
        stamp.Transform.LocalPosition = new Float3(33f, 20f, 32f);
        Assert.Equal(21f, BoxOf().Min.X);

        AssertAllocatesNothing(() => stamp.TryGetWorldBounds(out _));
        sheet.Vertices = [new(float.NaN, 0f, 0f)];
        Assert.False(stamp.TryGetWorldBounds(out _));

        AABB BoxOf()
        {
            Assert.True(stamp.TryGetWorldBounds(out AABB box));
            return box;
        }
    }

    /// <summary>Added to the ground, a mesh lies on it by the lowest corner of its triangles, those of a wall included, and by nothing else in it.</summary>
    [Theory]
    [InlineData(TerrainStampBlendMode.Add, 1f)]
    [InlineData(TerrainStampBlendMode.Subtract, -1f)]
    public void MeshStamp_AddedToTheGround_LiesOnItsLowestTriangle(TerrainStampBlendMode mode, float way)
    {
        (_, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        data.SetHeights([.. Enumerable.Repeat(0.5f, 65 * 65)]);
        TerrainMeshStamp stamp = AddMesh(terrain, null, new Float3(32f, 20f, 32f));
        stamp.BlendMode = mode;
        Float3[] sheet = [new(-5f, 0f, -5f), new(5f, 0f, -5f), new(5f, 0f, 5f), new(-5f, 0f, 5f)];

        AssertChange(0f, MeshOf([.. sheet, new(0f, -32f, 0f)], [0, 1, 2, 0, 2, 3]));
        AssertChange(6f, MeshOf([.. sheet, new(-5f, -6f, -5f)], [0, 1, 2, 0, 2, 3, 0, 1, 4]));
        (stamp.HeightOffset, stamp.Strength) = (4f, 0.5f);
        Assert.Equal(50f + 5f * way, HeightsOf(terrain, data)[32 * 65 + 32], 0.01f);

        void AssertChange(float by, Mesh mesh)
        {
            stamp.Mesh = mesh;
            Assert.Equal(50f + by * way, HeightsOf(terrain, data)[32 * 65 + 32], 0.01f);
        }
    }

    /// <summary>A mesh is only projected again when something it depends on changes, however long it rests.</summary>
    [Fact]
    public void MeshStamp_AtRest_AllocatesNothing_AndFollowsEveryChange()
    {
        (_, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        Mesh mesh = Mesh.CreateCube(new Float3(10f, 4f, 10f));
        TerrainMeshStamp stamp = AddMesh(terrain, mesh, new Float3(32f, 20f, 32f));
        TerrainMeshStamp away = AddMesh(terrain, mesh, new Float3(900f, 20f, 32f));
        stamp.SkirtWidth = 4f;
        AssertRests(terrain);

        foreach (Action change in new Action[]
        {
            () => stamp.Transform.LocalPosition += new Float3(1f, 0f, 0f),
            () => stamp.Transform.LocalEulerAngles = new Float3(10f, 20f, 30f),
            () => stamp.Transform.LocalScale = new Float3(1f, 2f, 1f),
            () => stamp.SkirtWidth = 6f,
            () => stamp.FalloffCurve = 2f,
            () => stamp.Surface = TerrainMeshSurface.Bottom,
            // The mesh changed in place, rather than swapped for another
            () => mesh.Vertices = [.. mesh.Vertices.Select(vertex => vertex * 1.5f)],
            () => mesh.Indices = mesh.Indices[..^6],
            () => stamp.Mesh = Mesh.CreateSphere(8f, 12, 12),
            () => { stamp.Mesh = null; stamp.GameObject.AddComponent<MeshRenderer>().Mesh = mesh; },
        })
        {
            change();
            Assert.True(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
            AssertRests(terrain);
            AssertStampedAnew(terrain, data);
        }

        away.Enabled = stamp.Enabled = false;
        Assert.All(HeightsOf(terrain, data), height => Assert.Equal(0f, height));
    }

    /// <summary>What has no surface seen from above changes nothing, and what is broken in a mesh leaves the rest of it as it is.</summary>
    [Fact]
    public void MeshStamp_WithBrokenOrFlatTriangles_LeavesTheRestSound()
    {
        (_, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(64f, 100f, 65);
        TerrainMeshStamp stamp = AddMesh(terrain, null, new Float3(32f, 20f, 32f));
        stamp.SkirtWidth = 4f;
        Float3[] sheet = [new(-5f, 0f, -5f), new(5f, 0f, -5f), new(5f, 0f, 5f), new(-5f, 0f, 5f)];

        // A wall, a line and a spot
        AssertMiddle(0f, MeshOf([new(-5f, 0f, 0f), new(5f, 0f, 0f), new(5f, 9f, 0f), new(0f, 0f, -5f), new(0f, 3f, 0f), new(0f, 6f, 5f), sheet[0], sheet[0], sheet[0]], [0, 1, 2, 3, 4, 5, 6, 7, 8]));
        AssertMiddle(0f, MeshOf([sheet[0]], []));
        AssertMiddle(20f, MeshOf([sheet[0], sheet[1], sheet[2], sheet[0], sheet[2], sheet[3]], []));

        // Corners that are nowhere, and indices past the last
        AssertMiddle(20f, MeshOf([.. sheet, new(float.NaN, 0f, 0f), new(0f, float.PositiveInfinity, 0f), new(0f, 0f, float.NegativeInfinity)], [0, 1, 2, 0, 2, 3, 0, 1, 4, 0, 1, 5, 0, 1, 6, 0, 1, 77]));

        // Only what is drawn as triangles, whichever submesh it is in
        Mesh lines = MeshOf([.. sheet, .. sheet.Select(corner => corner + Float3.UnitY * 5f)], [4, 5, 6, 4, 6, 7, 0, 1, 2, 0, 2, 3]);
        lines.SetSubMesh(0, new SubMeshDescriptor(0, 6, Topology.Lines));
        lines.SetSubMesh(1, new SubMeshDescriptor(6, 6));
        AssertMiddle(20f, lines);
        lines.SetSubMesh(0, new SubMeshDescriptor(0, 6));
        AssertMiddle(25f, lines);

        // Squashed flat onto its side
        stamp.Transform.LocalScale = new Float3(0f, 1f, 1f);
        AssertMiddle(0f, lines);

        // Smaller than the gap between samples: skipped between them, caught when overlapping one
        stamp.Transform.LocalScale = Float3.One;
        stamp.Transform.LocalPosition = new Float3(32.5f, 20f, 32.5f);
        stamp.Mesh = Mesh.CreateCube(new Float3(0.4f, 0.4f, 0.4f));
        Assert.All(HeightsOf(terrain, data), height => Assert.Equal(0f, height));
        stamp.Transform.LocalPosition = new Float3(32.1f, 20f, 32.1f);
        Assert.Equal(20.2f, HeightsOf(terrain, data)[32 * 65 + 32], 0.01f);

        void AssertMiddle(float height, Mesh mesh)
        {
            stamp.Mesh = mesh;
            Assert.Equal(height, HeightsOf(terrain, data)[32 * 65 + 32], 0.01f);
        }
    }

    #endregion

    #region Virtual Paging & Spatial Index

    /// <summary>Whole-terrain rules and a diagonal path on a 4097x4097 map pin zero Base pages and materialize only queried Composed pages.</summary>
    [Fact]
    public void VirtualStampStack_4097_DoesNotPinBaseOrFullMapPages()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(4096f, 400f, 4097);

        TerrainHeightStamp noise = AddStamp(terrain.GameObject, "WorldNoise", new Float3(2048f, 0f, 2048f));
        noise.Source = TerrainStampSource.Noise;
        noise.BlendMode = TerrainStampBlendMode.Add;
        noise.FalloffShape = TerrainStampFalloff.None;
        noise.Size = new Float2(4096f, 4096f);
        noise.Height = 60f;
        noise.BumpsAcross = 8f;

        TerrainDetailStamp ungated = AddSurface<TerrainDetailStamp>(terrain, Float3.Zero, 4096f);
        (ungated.CoverWholeTerrain, ungated.OnlyOnLayer, ungated.PrototypeIndex, ungated.Density) = (true, false, 0, 0.6f);

        TerrainSplineStamp road = AddPath(terrain, new Float3(32f, 120f, 32f), new Float3(2048f, 140f, 2048f), new Float3(4064f, 160f, 4064f));
        (road.Width, road.BankFalloff, road.PaintLayer, road.LayerIndex, road.ClearDetails) = (10f, 6f, true, 2, true);

        TerrainSplatStamp rock = AddSlopeRock(terrain, 1);
        TerrainDetailStamp grass = AddSurface<TerrainDetailStamp>(terrain, Float3.Zero, 4096f);
        (grass.CoverWholeTerrain, grass.OnlyOnLayer, grass.RequiredLayerIndex, grass.Density) = (true, true, 0, 0.8f);

        Update(scene);
        GTerrain? composed = terrain.EffectiveTerrain;
        Assert.NotNull(composed);
        Assert.True(composed.IsVirtual);
        Assert.DoesNotContain(data.Terrain.PageKeys, data.Terrain.IsLoaded);
        Assert.DoesNotContain(composed.PageKeys, composed.IsLoaded);

        // Streaming the top 3 coarse levels (21 pinned GPU pages) pins neither Base nor Composed CPU caches
        for (int level = composed.Levels - 3; level < composed.Levels; level++)
        {
            (int pxCount, int pzCount) = composed.PagesAt(level);
            for (int pz = 0; pz < pzCount; pz++)
                for (int px = 0; px < pxCount; px++)
                    Assert.NotNull(composed.ReadPage(new TerrainPageKey(level, px, pz)));
        }
        Assert.DoesNotContain(data.Terrain.PageKeys, data.Terrain.IsLoaded);
        Assert.DoesNotContain(composed.PageKeys, composed.IsLoaded);

        // Query one sample on the diagonal path and one far off it (exact 2 L0 pages cached)
        Assert.Equal(140f, terrain.GetHeight(2048, 2048), 1);
        Assert.InRange(terrain.GetHeight(100, 3900), 0.01f, 65f);
        Assert.Equal(1f, terrain.GetSplat(2048, 2048, 2), 2);
        Assert.Equal(0f, terrain.GetDetailDensity(0, 2048, 2048));
        Assert.True(terrain.GetDetailDensity(0, 100, 3900) > 0.1f);
        Assert.DoesNotContain(data.Terrain.PageKeys, data.Terrain.IsLoaded);
        Assert.Equal(2, composed.PageKeys.Count(composed.IsLoaded));

        // Dragging the middle point of the 3-point diagonal bends the whole diagonal while leaving off-diagonal pages untouched
        List<TerrainEdited> dragEvents = [];
        composed.Edited += dragEvents.Add;
        road.Points[1].LocalPosition = new Float3(2048f, 180f, 2048f);
        Assert.True(terrain.SyncStamps(loadImages: false, bakeOcclusion: false));
        TerrainEdited drag = Assert.Single(dragEvents);
        Assert.True(drag.Pages.Count() < composed.PageKeys.Count() / 2, $"Expected localized invalidation, got {drag.Pages.Count()} of {composed.PageKeys.Count()} pages.");
        Assert.DoesNotContain(new TerrainPageKey(0, 0, 30), drag.Pages);
        Assert.Equal(180f, terrain.GetHeight(2048, 2048), 1);
        Assert.DoesNotContain(data.Terrain.PageKeys, data.Terrain.IsLoaded);
    }

    /// <summary>A diagonal path registers only into buckets its runs cross, and gathering preserves non-commutative stack order across global and local stamps.</summary>
    [Fact]
    public void StampIndex_DiagonalSpline_IsolatesBuckets_AndPreservesStackOrder()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(1024f, 100f, 1025);

        TerrainHeightStamp baseFloor = AddPlateau(terrain, new Float3(512f, 0f, 512f), 1024f, 10f);
        baseFloor.BlendMode = TerrainStampBlendMode.Set;

        TerrainSplatStamp globalBase = AddSurface<TerrainSplatStamp>(terrain, Float3.Zero, 1024f);
        (globalBase.CoverWholeTerrain, globalBase.LayerIndex, globalBase.Strength) = (true, 1, 1f);

        TerrainSplineStamp road = AddPath(terrain, new Float3(32f, 30f, 32f), new Float3(992f, 30f, 992f));
        (road.Width, road.BankFalloff, road.PaintLayer, road.LayerIndex) = (8f, 4f, true, 2);

        TerrainHeightStamp liftAll = AddPlateau(terrain, new Float3(512f, 0f, 512f), 1024f, 5f);
        liftAll.BlendMode = TerrainStampBlendMode.Add;

        TerrainSplatStamp globalTop = AddSurface<TerrainSplatStamp>(terrain, Float3.Zero, 1024f);
        (globalTop.CoverWholeTerrain, globalTop.LayerIndex, globalTop.Strength) = (true, 3, 0.5f);

        Update(scene);

        // Build StampIndex directly from the live stamps to verify bucket isolation
        StampGrid grid = TerrainStampStack.GridOf(data, terrain.Transform.Position);
        StampSet set = new();
        List<TerrainStampBase> live = [];
        terrain.GetStamps(live);
        foreach (TerrainStampBase stamp in live)
            stamp.Snapshot(grid, set);
        StampIndex heightIndex = StampIndex.Build([.. set.Heights], grid, 8, 8);
        Span<int> gathered = stackalloc int[set.Heights.Count];

        // Off-diagonal bucket (0, 7) skips the diagonal spline (index 1) and sees only [0, 2]
        int offCount = heightIndex.Gather(64, 960, 64, 960, gathered);
        Assert.Equal([0, 2], gathered[..offCount].ToArray());

        // On-diagonal bucket (4, 4) gathers [0, 1, 2] in strict stack order (Set 10 -> Set 30 -> Add 5)
        int onCount = heightIndex.Gather(512, 512, 512, 512, gathered);
        Assert.Equal([0, 1, 2], gathered[..onCount].ToArray());

        // Multi-bucket apron queries hit the bitset gather path across off-diagonal and diagonal buckets
        int multiOffCount = heightIndex.Gather(-1, 895, 129, 1025, gathered);
        Assert.Equal([0, 2], gathered[..multiOffCount].ToArray());
        int multiCrossCount = heightIndex.Gather(-1, -1, 129, 129, gathered);
        Assert.Equal([0, 1, 2], gathered[..multiCrossCount].ToArray());

        // Over 512 stamps exercises the rented ulong[] bitset path in ascending order
        HeightEval[] many = new HeightEval[540];
        for (int i = 0; i < many.Length; i++)
            many[i] = set.Heights[0] with { Footprint = set.Heights[0].Footprint with { Bounds = new CellRect(i, 0, i + 1, 1), Everywhere = false, Path = null } };
        StampIndex manyIndex = StampIndex.Build(many, grid, 8, 8);
        int[] manyOut = new int[many.Length];
        int manyCount = manyIndex.Gather(0, 0, 539, 0, manyOut);
        Assert.Equal(540, manyCount);
        for (int i = 0; i < manyCount; i++)
            Assert.Equal(i, manyOut[i]);

        // Non-commutative height order: on-road is 30 + 5 = 35 (not 30); off-road is 10 + 5 = 15
        Assert.Equal(35f, terrain.GetHeight(512, 512), 1);
        Assert.Equal(15f, terrain.GetHeight(64, 960), 1);

        // Non-commutative splat order: on-road is layer 1 -> road layer 2 -> 50% layer 3 (50% L2, 50% L3)
        Assert.Equal(0.5f, terrain.GetSplat(512, 512, 2), 2);
        Assert.Equal(0.5f, terrain.GetSplat(512, 512, 3), 2);
        Assert.Equal(0f, terrain.GetSplat(512, 512, 1), 2);
        Assert.Equal(0.5f, terrain.GetSplat(64, 960, 1), 2);
        Assert.Equal(0.5f, terrain.GetSplat(64, 960, 3), 2);
    }

    /// <summary>Terrain-shape masks on coarse splat levels (L1 and L2) match TerrainImporter point-decimation bit-for-bit.</summary>
    [Fact]
    public void SurfaceMasks_AtLevel1AndLevel2_MatchTerrainImporterBitForBit()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(512f, 200f, 513);
        data.SetHeights([.. Enumerable.Range(0, 513 * 513).Select(_ => 0.15f)]);

        AddCone(terrain, new Float3(140f, 0f, 140f), 90f, 70f);
        TerrainHeightStamp crater = AddStamp(terrain.GameObject, "Crater", new Float3(340f, 0f, 340f));
        (crater.Shape, crater.Size, crater.Height, crater.RimHeight) = (TerrainStampShape.Crater, new Float2(100f, 100f), 25f, 0.4f);
        TerrainSplineStamp road = AddPath(terrain, new Float3(40f, 45f, 460f), new Float3(260f, 60f, 260f), new Float3(470f, 35f, 40f));
        (road.PaintLayer, road.LayerIndex, road.ClearDetails) = (true, 3, true);
        AddMesh(terrain, Mesh.CreateCube(new Float3(30f, 12f, 30f)), new Float3(380f, 55f, 130f)).SkirtWidth = 8f;

        AddSlopeRock(terrain, 1);
        TerrainSplatStamp snow = AddSurface<TerrainSplatStamp>(terrain, Float3.Zero, 512f);
        (snow.CoverWholeTerrain, snow.LayerIndex, snow.Mask.UseHeightFilter, snow.Mask.MinHeight, snow.Mask.MaxHeight) = (true, 2, true, 65f, 200f);
        TerrainSplatStamp ridge = AddSurface<TerrainSplatStamp>(terrain, Float3.Zero, 512f);
        (ridge.CoverWholeTerrain, ridge.LayerIndex, ridge.Mask.UseCurvatureFilter, ridge.Mask.MinCurvature, ridge.Mask.MaxCurvature) = (true, 3, true, 0.25f, 1000f);
        TerrainHoleStamp cliffHole = AddSurface<TerrainHoleStamp>(terrain, new Float3(140f, 0f, 140f), 80f);
        (cliffHole.Mask.UseSlopeFilter, cliffHole.Mask.MinSlope, cliffHole.Mask.MaxSlope) = (true, 40f, 90f);
        TerrainDetailStamp grass = AddSurface<TerrainDetailStamp>(terrain, Float3.Zero, 512f);
        (grass.CoverWholeTerrain, grass.OnlyOnLayer, grass.Mask.UseSlopeFilter, grass.Mask.MaxSlope) = (true, true, true, 25f);

        Update(scene);
        GTerrain? composed = terrain.EffectiveTerrain;
        Assert.NotNull(composed);
        Assert.True(composed.Header.SplatLevels >= 3, $"Expected L0/L1/L2 splats, got SplatLevels={composed.Header.SplatLevels}");

        // Confirm masks actually produced non-zero coverage for layers 1..3, holes and details before parity comparison
        bool hasL1 = false, hasL2 = false, hasL3 = false, hasHole = false, hasDetail = false;
        for (int z = 0; z <= 512; z += 4)
            for (int x = 0; x <= 512; x += 4)
            {
                hasL1 |= terrain.GetSplat(x, z, 1) > 0.05f;
                hasL2 |= terrain.GetSplat(x, z, 2) > 0.05f;
                hasL3 |= terrain.GetSplat(x, z, 3) > 0.05f;
                hasDetail |= terrain.GetDetailDensity(0, x, z) > 0.05f;
                if (x < 512 && z < 512)
                    hasHole |= terrain.IsCellHole(x, z);
            }
        Assert.True(hasL1, "Expected slope mask to paint layer 1.");
        Assert.True(hasL2, "Expected height mask to paint layer 2.");
        Assert.True(hasL3, "Expected curvature/road masks to paint layer 3.");
        Assert.True(hasHole, "Expected cliff hole mask to cut at least one quad.");
        Assert.True(hasDetail, "Expected detail mask to populate detail prototype 0.");

        AssertFreshlyStamped(terrain, data);
    }

    /// <summary>Conservative quarter height bounds enclose actual synthesized heights across all 6 blend modes, Crater, Plateau, Spline, and Mesh stamps.</summary>
    [Fact]
    public void ConservativeQuarterBounds_AlwaysEncloseActualHeights_AcrossAllBlendModesAndSources()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(256f, 200f, 257);
        data.SetHeights([.. Enumerable.Range(0, 257 * 257).Select(i => 0.25f + (i % 257) / 256f * 0.1f)]);

        // Exercise every blend mode including negative height, inverted Crater/Plateau, Spline Add, and Mesh variants
        TerrainHeightStamp negAdd = AddPlateau(terrain, new Float3(40f, 0f, 40f), 30f, -20f);
        negAdd.BlendMode = TerrainStampBlendMode.Add;
        TerrainHeightStamp sub = AddPlateau(terrain, new Float3(90f, 0f, 40f), 28f, 35f);
        sub.BlendMode = TerrainStampBlendMode.Subtract;
        TerrainHeightStamp setStamp = AddPlateau(terrain, new Float3(180f, 10f, 40f), 32f, 90f);
        (setStamp.BlendMode, setStamp.Invert) = (TerrainStampBlendMode.Set, true);
        TerrainHeightStamp maxStamp = AddPlateau(terrain, new Float3(40f, 0f, 160f), 32f, 140f);
        maxStamp.BlendMode = TerrainStampBlendMode.Max;
        TerrainHeightStamp minStamp = AddPlateau(terrain, new Float3(100f, 0f, 160f), 32f, 15f);
        minStamp.BlendMode = TerrainStampBlendMode.Min;
        TerrainHeightStamp craterMul = AddStamp(terrain.GameObject, "CraterMul", new Float3(180f, 0f, 180f));
        (craterMul.Shape, craterMul.BlendMode, craterMul.Size, craterMul.RimHeight, craterMul.Invert) = (TerrainStampShape.Crater, TerrainStampBlendMode.Multiply, new Float2(40f, 40f), 0.6f, true);
        TerrainSplineStamp addRoad = AddPath(terrain, new Float3(20f, 120f, 220f), new Float3(100f, 30f, 230f));
        addRoad.HeightBlendMode = TerrainStampBlendMode.Add;
        Float3[] sheet = [new(-8f, 0f, -8f), new(8f, 0f, -8f), new(8f, 0f, 8f), new(-8f, 0f, 8f)];
        TerrainMeshStamp mesh = AddMesh(terrain, MeshOf([.. sheet, new(-8f, -15f, -8f)], [0, 1, 2, 0, 2, 3, 0, 1, 4]), new Float3(220f, 80f, 210f));
        (mesh.BlendMode, mesh.SkirtWidth) = (TerrainStampBlendMode.Min, 4f);

        Update(scene);
        GTerrain? composed = terrain.EffectiveTerrain;
        Assert.NotNull(composed);
        Assert.DoesNotContain(composed.PageKeys, composed.IsLoaded);

        // Capture conservative quarter bounds before any L0 page synthesizes
        Dictionary<(TerrainPageKey Key, int Q), (double Min, double Max)> conservative = [];
        foreach (TerrainPageKey key in composed.PageKeys.Where(k => k.Level == 0))
            for (int q = 0; q < 4; q++)
            {
                Assert.True(composed.TryGetQuarterBounds(key, q, out double min, out double max));
                conservative[(key, q)] = (min, max);
            }

        // Untouched quarter (page (1, 0) q3 covers x=192..256, z=64..128) must be tighter than the full [0, 200] range
        (double untouchedMin, double untouchedMax) = conservative[(new TerrainPageKey(0, 1, 0), 3)];
        Assert.True(untouchedMin > 1.0 && untouchedMax < 199.0, $"Expected tightened bounds on untouched quarter, got [{untouchedMin}, {untouchedMax}].");

        // Synthesize every L0 page so Graphite tightens quarter bounds to exact values
        foreach (TerrainPageKey key in composed.PageKeys.Where(k => k.Level == 0))
            Assert.NotNull(composed.GetPage(key));

        foreach (((TerrainPageKey key, int q), (double cMin, double cMax)) in conservative)
        {
            Assert.True(composed.TryGetQuarterBounds(key, q, out double eMin, out double eMax));
            Assert.True(cMin <= eMin + 1e-6, $"{key} q{q}: conservative min {cMin} > exact min {eMin}");
            Assert.True(cMax >= eMax - 1e-6, $"{key} q{q}: conservative max {cMax} < exact max {eMax}");
        }
    }

    [Fact]
    public void DetailDensity_Over64Prototypes_UsesPooledFallback()
    {
        (Scene scene, TerrainComponent terrain, TerrainData data) = CreateFlatTerrain(128f, 100f, 129);
        for (int i = data.DetailPrototypes.Count; i < 70; i++)
            data.AddDetailPrototype(new DetailPrototype { Density = 1f });

        TerrainDetailStamp stamp = AddSurface<TerrainDetailStamp>(terrain, new Float3(64f, 0f, 64f), 64f);
        (stamp.PrototypeIndex, stamp.Density, stamp.Strength) = (68, 0.75f, 1f);

        Update(scene);
        Assert.Equal(0.75f, terrain.GetDetailDensity(68, 64, 64), 2);
        Assert.Equal(0f, terrain.GetDetailDensity(67, 64, 64), 2);
    }

    [Fact]
    public void ReadHeightRegion_SingleSampleAndValidation()
    {
        (_, _, TerrainData data) = CreateFlatTerrain(128f, 100f, 129);
        data.Edit(TerrainBrush.Flatten, new Float2(0f, 0f), 8f, 1f, 40f);
        data.Edit(TerrainBrush.Flatten, new Float2(128f, 128f), 8f, 1f, 80f);
        GTerrain? ground = data.Terrain;
        Assert.NotNull(ground);

        Span<ushort> single = stackalloc ushort[1];
        ground.ReadHeightRegion(-5, -5, -5, -5, single);
        Assert.Equal((ushort)Math.Round(40.0 / 100.0 * 65535.0), single[0]);

        ground.ReadHeightRegion(200, 200, 200, 200, single);
        Assert.Equal((ushort)Math.Round(80.0 / 100.0 * 65535.0), single[0]);

        // Inverted box is a no-op
        single[0] = 123;
        ground.ReadHeightRegion(10, 10, 5, 10, single);
        Assert.Equal((ushort)123, single[0]);

        // Short destination buffer throws
        Assert.Throws<ArgumentException>(() => ground.ReadHeightRegion(0, 0, 1, 1, new ushort[3]));
    }

    #endregion
}
