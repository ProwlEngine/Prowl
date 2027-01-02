using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

using Prowl.Aperture;
using Prowl.Vector;

using Xunit;

namespace Prowl.Graphite.Rendering.Tools.Tests;

/// <summary>Terrain packages built from small height maps, and the height, triangle and ray queries over them.</summary>
public sealed class TerrainTests
{
    /// <summary>A colour heightmap's heights are its first channel, not its brightness.</summary>
    [Theory]
    [InlineData(Aperture.PixelFormat.Rgb8)]
    [InlineData(Aperture.PixelFormat.Rgba16)]
    public void HeightmapFile_TakesTheFirstChannelOfColour(Aperture.PixelFormat format)
    {
        byte[] colour = [10, 200, 90, 255, 250, 0, 30, 255, 0, 255, 255, 255, 77, 77, 77, 255];
        byte[] pixels = new byte[4 * format.BytesPerPixel()];
        PixelConverter.ConvertRow(colour, Aperture.PixelFormat.Rgba8, pixels, format, 4);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        try
        {
            using (Image image = Image.FromPixels(pixels, 2, 2, format))
                image.Save(path);

            TerrainHeightmap map = TerrainHeightmapFile.Load(path);

            Assert.Equal([10 * 257, 250 * 257, 0, 77 * 257], map.Samples);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Heights are the stored values, even where the file says its colour is premultiplied by alpha.</summary>
    [Fact]
    public void HeightmapFile_LeavesPremultipliedColourAsStored()
    {
        byte[] dds = new byte[148 + 16];
        "DDS "u8.CopyTo(dds);
        // Offset and value: sizes, flags, height, width, mip levels, "DX10", then RGBA8, 2D, one slice, premultiplied.
        (int Offset, uint Value)[] header = [(4, 124), (8, 0x1007), (12, 2), (16, 2), (28, 1), (76, 32), (80, 4),
            (84, 0x30315844), (108, 0x1000), (128, 28), (132, 3), (140, 1), (144, 2)];
        foreach ((int offset, uint value) in header)
            BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(offset), value);
        new byte[] { 50, 0, 0, 255, 50, 0, 0, 128, 50, 0, 0, 64, 50, 0, 0, 0 }.CopyTo(dds, 148);

        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dds");
        try
        {
            File.WriteAllBytes(path, dds);
            Assert.Equal(Aperture.AlphaMode.Premultiplied, Image.Identify(path).Alpha);

            TerrainHeightmap map = TerrainHeightmapFile.Load(path);

            Assert.Equal([50 * 257, 50 * 257, 50 * 257, 50 * 257], map.Samples);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static TerrainData Build(int width, int height, Func<int, int, double> metres, TerrainImportSettings settings, Func<int, int, bool>? hole = null)
    {
        ushort[] samples = new ushort[width * height];
        for (int z = 0; z < height; z++)
            for (int x = 0; x < width; x++)
                samples[z * width + x] = (ushort)Math.Round((metres(x, z) - settings.Bottom) / settings.Range * 65535.0);
        TerrainHeightmap map = new(width, height, samples);
        if (hole != null)
        {
            map.Holes = new bool[width * height];
            for (int z = 0; z < height; z++)
                for (int x = 0; x < width; x++)
                    map.Holes[z * width + x] = hole(x, z);
        }
        MemoryStream stream = new();
        TerrainImporter.Import(map, settings, stream);
        stream.Position = 0;
        return TerrainData.Load(stream);
    }

    private static TerrainImportSettings Settings(double spacing = 1.0) => new() { Spacing = spacing, Bottom = -100.0, Range = 655.35 };

    // Heights land on multiples of 0.01 m so 16 bit quantisation over a 655.35 m range is exact
    private static double Bumpy(int x, int z) => ((x * 7 + z * 13) % 50) * 0.5 + x * 0.25;

    /// <summary>Heights between samples follow the two triangles of the quad, and samples keep their own height.</summary>
    [Fact]
    public void HeightBetweenSamplesFollowsTheFixedDiagonal()
    {
        // Cell (10, 10) splits from (10, 10) to (11, 11), so its raised corner (11, 10) lifts only the triangle under the diagonal
        using TerrainData data = Build(64, 64, (x, z) => x == 11 && z == 10 ? 10.0 : 0.0, Settings());
        Assert.True(data.TryGetHeight(new Double2(10.75, 10.25), out double below));
        Assert.Equal(5.0, below, 6);
        Assert.True(data.TryGetHeight(new Double2(10.25, 10.75), out double above));
        Assert.Equal(0.0, above, 6);
        Assert.True(data.TryGetHeight(new Double2(10.5, 10.5), out double diagonal));
        Assert.Equal(0.0, diagonal, 6);

        using TerrainData bumpy = Build(300, 260, Bumpy, Settings());
        Assert.Equal(299.0, bumpy.SizeX);
        Assert.Equal(259.0, bumpy.SizeZ);
        foreach ((int x, int z) in new[] { (0, 0), (5, 9), (127, 128), (128, 128), (129, 3), (255, 256), (299, 259) })
        {
            Assert.True(bumpy.TryGetHeight(new Double2(x, z), out double h));
            Assert.Equal(Bumpy(x, z), h, 6);
        }
    }

    /// <summary>The bounds of a page at any level hold every finest height under it.</summary>
    [Fact]
    public void PageBoundsCoverTheLeafHeightsUnderThem()
    {
        using TerrainData data = Build(600, 600, Bumpy, Settings());
        for (int level = 0; level < data.Levels; level++)
        {
            (int pagesX, int pagesZ) = data.PagesAt(level);
            for (int pz = 0; pz < pagesZ; pz++)
                for (int px = 0; px < pagesX; px++)
                {
                    Assert.True(data.TryGetPageBounds(new TerrainPageKey(level, px, pz), out double min, out double max));
                    int span = TerrainPage.Quads << level;
                    for (int z = pz * span; z <= Math.Min((pz + 1) * span, 599); z += 3)
                        for (int x = px * span; x <= Math.Min((px + 1) * span, 599); x += 3)
                        {
                            double h = Bumpy(x, z);
                            Assert.InRange(h, min - 1e-6, max + 1e-6);
                        }
                }
        }
    }

    /// <summary>Rays find walls pages away and slanted hits land on the ground, each with the normal of what it hit.</summary>
    [Fact]
    public void RaycastAcrossManyPagesHitsAWall()
    {
        // Flat at 0 with a 50 m wall from x 400 on
        using TerrainData data = Build(600, 300, (x, z) => x >= 400 ? 50.0 : 0.0, Settings());
        Assert.True(data.Raycast(new Double3(1.0, 20.0, 150.0), new Float3(1f, 0f, 0f), 1000.0, out TerrainHit hit));
        Assert.Equal(399.4, hit.Position.X, 4);
        Assert.True(hit.Normal.X < -0.9f);

        using TerrainData flat = Build(300, 300, (x, z) => 10.0, Settings());
        Assert.True(flat.Raycast(new Double3(150.3, 60.0, 140.7), Float3.Normalize(new Float3(1f, -1f, 0.5f)), 500.0, out TerrainHit slanted));
        Assert.Equal(10.0, slanted.Position.Y, 4);
        Assert.Equal(200.3, slanted.Position.X, 4);
        Assert.Equal(165.7, slanted.Position.Z, 4);
        Assert.Equal(1f, slanted.Normal.Y, 4);
        Assert.Equal(Math.Sqrt(50 * 50 * 2.25), slanted.Distance, 4);
    }

    /// <summary>
    /// Rays built to end on solid ground hit it there, whatever the ground's height in the package's range, the ray's
    /// angle or side, and wherever the target lies on a page seam, cell edge, diagonal or border. Rays with no ground on them miss.
    /// </summary>
    [Theory]
    [InlineData(-37.3, 211.7, 0.7, 0.0, 0.0, 0.0)]
    [InlineData(-100.0, 655.35, 1.0, 123456.789, -45.678, -98765.432)]
    [InlineData(12.3, 0.0, 0.7, 0.0, 0.0, 0.0)]
    public void RaycastHitsAllSolidGroundAndNothingElse(double bottom, double range, double spacing, double x, double y, double z)
    {
        TerrainImportSettings settings = new() { Spacing = spacing, Bottom = bottom, Range = range };
        Double3 position = new(x, y, z);
        Random random = new(12345);

        foreach ((string ground, double fraction) in new[] { ("bottom", 0.0), ("quarter", 0.25), ("top", 1.0) })
        {
            using TerrainData flat = Build(300, 300, (_, _) => bottom + fraction * range, settings);
            flat.Position = position;
            foreach ((string kind, List<AimedRay> rays) in Aimed(flat, random))
            {
                Check(flat, $"{ground} {kind}", rays, true);
                Check(flat, $"{ground} {kind} stopping short", rays.ConvertAll(ray => ray with { Max = ray.Distance * 0.99 }), false);
                Check(flat, $"{ground} {kind} facing away", rays.ConvertAll(ray => ray with { Direction = -ray.Direction }), false);
                Check(flat, $"{ground} {kind} outside", rays.ConvertAll(ray => ray with { Origin = ray.Origin + new Double3(flat.SizeX * 2.0, 0, 0) }), false);
            }
        }

        using TerrainData rolling = Build(300, 300, (sx, sz) => bottom + range * (0.5 + 0.5 * Math.Sin(sx * 0.11) * Math.Cos(sz * 0.07)), settings);
        rolling.Position = position;
        foreach ((string kind, List<AimedRay> rays) in Aimed(rolling, random))
            foreach (AimedRay ray in rays)
            {
                // A rise on the way may stop the ray before the point it is aimed at
                Assert.True(rolling.Raycast(ray.Origin, ray.Direction, ray.Max, out TerrainHit hit) && hit.Distance < ray.Distance + 1e-6, $"rolling {kind}: {ray}");
                // A hit on the border can round to just outside the terrain, where there is no height to compare
                if (rolling.TryGetHeight(new Double2(hit.Position.X, hit.Position.Z), out double height))
                    Assert.Equal(height, hit.Position.Y, 6);
                // A ray changing sides of the ground before its hit went through a rise
                int side = 0;
                for (double t = 0.0; t < hit.Distance; t += 0.5)
                {
                    Double3 point = ray.Origin + Double3.Normalize(ray.Direction) * t;
                    if (!rolling.TryGetHeight(new Double2(point.X, point.Z), out double ground) || Math.Abs(point.Y - ground) < 1e-6)
                        continue;
                    int now = Math.Sign(point.Y - ground);
                    Assert.True(side == 0 || now == side, $"rolling {kind} went through the ground before {t}: {ray}, got {hit}");
                    side = now;
                }
            }

        // Single quad holes, one of them against a page seam
        (int X, int Z)[] holes = [(20, 30), (127, 60), (200, 128)];
        using TerrainData holed = Build(300, 300, (_, _) => bottom, settings, (sx, sz) => Array.IndexOf(holes, (sx, sz)) >= 0);
        holed.Position = position;
        List<AimedRay> through = new(), beside = new();
        foreach ((int hx, int hz) in holes)
            for (int i = 0; i < 40; i++)
            {
                Double2 inQuad = new(0.05 + random.NextDouble() * 0.9, 0.05 + random.NextDouble() * 0.9);
                Float3 direction = i % 2 == 0 ? new Float3(0f, -1f, 0f) : Slanted(random, 0.2, 1.0);
                through.Add(Aim(holed, new Double2(hx, hz) + inQuad, bottom, direction, 40.0));
                foreach ((int ox, int oz) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1) })
                    beside.Add(Aim(holed, new Double2(hx + ox, hz + oz) + inQuad, bottom, direction, 40.0));
            }
        Check(holed, "through holes", through, false);
        Check(holed, "beside holes", beside, true);
    }

    /// <summary>Rays a hair off vertical cross the pages around a corner in slivers, and still hit the ground there.</summary>
    [Fact]
    public void NearlyVerticalRaysHitPageCorners()
    {
        using TerrainData flat = Build(300, 300, (_, _) => 10.0, new TerrainImportSettings { Bottom = 10.0, Range = 0.0 });
        Random random = new(12345);
        List<AimedRay> rays = new();
        for (int i = 0; i < 2000; i++)
        {
            Double2 corner = new(random.Next(1, 3) * TerrainPage.Quads, random.Next(1, 3) * TerrainPage.Quads);
            rays.Add(Aim(flat, corner, 10.0, Slanted(random, 1e10, 1e12), 5.0 + random.NextDouble() * 60.0));
        }
        Check(flat, "nearly vertical", rays, true);
    }

    /// <summary>A ray starting at no real height misses without loading a page.</summary>
    [Fact]
    public void RaycastFromNaNHeightLoadsNoPages()
    {
        using TerrainData data = Build(300, 300, Bumpy, Settings());
        Assert.False(data.Raycast(new Double3(1.0, double.NaN, 1.0), new Float3(1f, -0.1f, 1f), 1000.0, out _));
        Assert.DoesNotContain(data.PageKeys, data.IsLoaded);
    }

    private readonly record struct AimedRay(Double3 Origin, Float3 Direction, double Distance, double Max);

    // A ray meeting a point of the ground, given in quads and metres above the terrain, after a distance, and going on past it
    private static AimedRay Aim(TerrainData data, Double2 quads, double height, Float3 direction, double distance)
    {
        Double3 target = data.Position + new Double3(quads.X * data.Header.Spacing, height, quads.Y * data.Header.Spacing);
        Double3 unit = Double3.Normalize(direction);
        return new AimedRay(target - unit * distance, direction, distance, distance + 25.0);
    }

    // A downward direction in any compass heading, falling between the two steepnesses for each metre across
    private static Float3 Slanted(Random random, double low, double high)
    {
        double heading = random.NextDouble() * Math.PI * 2.0;
        return new Float3((float)Math.Cos(heading), (float)-(low + random.NextDouble() * (high - low)), (float)Math.Sin(heading));
    }

    // Rays at the ground by kind, their targets spread over quads, page seams and corners, cell edges, diagonals and a border
    private static IEnumerable<(string Kind, List<AimedRay> Rays)> Aimed(TerrainData data, Random random)
    {
        (string Kind, Func<Float3> Direction)[] kinds =
        [
            ("vertical", () => new Float3(0f, -1f, 0f)),
            ("vertical from below", () => new Float3(0f, 1f, 0f)),
            ("slanted", () => Slanted(random, 0.2, 3.0)),
            ("slanted from below", () => -Slanted(random, 0.2, 3.0)),
            ("grazing", () => Slanted(random, 0.00001, 0.02)),
            ("along x", () => new Float3(random.Next(2) * 2 - 1, -0.7f, 0f)),
            ("along z", () => new Float3(0f, -0.7f, random.Next(2) * 2 - 1)),
            ("along the diagonal", () => new Float3(1f, -0.7f, 1f) * (random.Next(2) * 2 - 1)),
        ];
        foreach ((string kind, Func<Float3> direction) in kinds)
        {
            List<AimedRay> rays = new();
            for (int i = 0; i < 210; i++)
            {
                double u = 1.0 + random.NextDouble() * 297.0, v = 1.0 + random.NextDouble() * 297.0;
                int seam = random.Next(1, 3) * TerrainPage.Quads;
                Double2 quads = (i % 7) switch
                {
                    0 => new Double2(seam, v),
                    1 => new Double2(u, seam),
                    2 => new Double2(seam, seam),
                    3 => new Double2(Math.Floor(u), v),
                    4 => new Double2(Math.Floor(u) + 0.25, Math.Floor(v) + 0.25),
                    5 => new Double2(0, v),
                    _ => new Double2(u, v),
                };
                Double2 world = new(data.Position.X + quads.X * data.Header.Spacing, data.Position.Z + quads.Y * data.Header.Spacing);
                Assert.True(data.TryGetHeight(world, out double height));
                rays.Add(Aim(data, quads, height - data.Position.Y, direction(), 5.0 + random.NextDouble() * 60.0));
            }
            yield return (kind, rays);
        }
    }

    // Casts the rays, which all hit where they are aimed or all miss
    private static void Check(TerrainData data, string label, List<AimedRay> rays, bool hits)
    {
        foreach (AimedRay ray in rays)
        {
            Assert.True(data.Raycast(ray.Origin, ray.Direction, ray.Max, out TerrainHit hit) == hits, $"{label}: {ray}");
            if (hits)
                Assert.True(Math.Abs(hit.Distance - ray.Distance) < 1e-6 && Double3.Length(ray.Origin + Double3.Normalize(ray.Direction) * ray.Distance - hit.Position) < 1e-6, $"{label}: {ray}, got {hit}");
        }
    }

    /// <summary>A package written to a file reads back the heights it was given.</summary>
    [Fact]
    public void PackageRoundTripsThroughAFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"terrain_{Guid.NewGuid():N}.gterrain");
        try
        {
            ushort[] samples = new ushort[200 * 200];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (ushort)(i * 31 % 65536);
            TerrainImporter.Import(new TerrainHeightmap(200, 200, samples), Settings(), path);
            using TerrainData data = TerrainData.Open(path);
            for (int z = 0; z < 200; z += 7)
                for (int x = 0; x < 200; x += 11)
                {
                    Assert.True(data.TryGetHeight(new Double2(x, z), out double h));
                    Assert.Equal(-100.0 + samples[z * 200 + x] / 65535.0 * 655.35, h, 6);
                }
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Two upward triangles a quad, split as the renderer splits them, none in holes, only quads touching the box.</summary>
    [Fact]
    public void TrianglesCoverTheBoxWithoutHoles()
    {
        using TerrainData data = Build(64, 64, Bumpy, Settings(), (x, z) => x == 20 && z == 30);
        List<TerrainTriangle> triangles = new();
        data.GetTriangles(new Double3(18.5, -1000, 29.5), new Double3(21.5, 1000, 31.5), triangles);

        // Quads 18 to 21 along x and 29 to 31 along z, less the hole at 20, 30
        Assert.Equal((4 * 3 - 1) * 2, triangles.Count);
        foreach (TerrainTriangle t in triangles)
        {
            Double3 up = Double3.Cross(t.B - t.A, t.C - t.A);
            Assert.True(up.Y > 0, "triangles face up");
            Double3 centre = (t.A + t.B + t.C) / 3.0;
            Assert.False(Math.Floor(centre.X) == 20 && Math.Floor(centre.Z) == 30);
            Assert.True(data.TryGetHeight(new Double2(centre.X, centre.Z), out double h));
            Assert.Equal(h, centre.Y, 6);
        }
    }
}
