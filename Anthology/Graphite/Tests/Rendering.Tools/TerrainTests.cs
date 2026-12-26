using System;
using System.Collections.Generic;
using System.IO;

using Prowl.Vector;

using Xunit;

namespace Prowl.Graphite.Rendering.Tools.Tests;

/// <summary>Terrain packages built from small height maps, and the height, triangle and ray queries over them.</summary>
public sealed class TerrainTests
{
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

    /// <summary>Rays find walls pages away, slanted and straight down hits land on the ground, and holes let rays through.</summary>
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

        using TerrainData bumpy = Build(300, 300, Bumpy, Settings());
        Double2 xz = new(170.37, 131.81);
        Assert.True(bumpy.TryGetHeight(xz, out double height));
        Assert.True(bumpy.Raycast(new Double3(xz.X, 1000.0, xz.Y), new Float3(0f, -1f, 0f), 2000.0, out TerrainHit down));
        Assert.Equal(height, down.Position.Y, 4);

        using TerrainData holed = Build(64, 64, (x, z) => 10.0, Settings(), (x, z) => x == 20 && z == 30);
        Assert.False(holed.Raycast(new Double3(20.5, 50.0, 30.5), new Float3(0f, -1f, 0f), 100.0, out _));
        Assert.True(holed.Raycast(new Double3(21.5, 50.0, 30.5), new Float3(0f, -1f, 0f), 100.0, out _));
    }

    /// <summary>
    /// Rays built to end on solid ground hit it there, whatever the ground's height in the package's range, the ray's
    /// angle or side, and wherever the target lies on a page seam, cell edge or diagonal. Rays with no ground on them miss.
    /// </summary>
    [Theory]
    [InlineData(-100.0, 655.35, 1.0, 0.0, 0.0, 0.0)]
    [InlineData(0.0, 600.0, 1.0, 0.0, 0.0, 0.0)]
    [InlineData(-37.3, 211.7, 0.7, 0.0, 0.0, 0.0)]
    [InlineData(-100.0, 655.35, 1.0, 1234.567, -45.678, -987.654)]
    [InlineData(-37.3, 211.7, 0.7, -5123.4, 812.9, 77.7)]
    public void RaycastHitsAllSolidGroundAndNothingElse(double bottom, double range, double spacing, double x, double y, double z)
    {
        TerrainImportSettings settings = new() { Spacing = spacing, Bottom = bottom, Range = range };
        Double3 position = new(x, y, z);
        Random random = new(12345);
        List<string> failures = new();

        foreach ((string ground, double fraction) in new[] { ("bottom", 0.0), ("quarter", 0.25), ("top", 1.0) })
        {
            using TerrainData flat = Build(300, 300, (_, _) => bottom + fraction * range, settings);
            flat.Position = position;
            foreach ((string kind, List<AimedRay> rays) in Aimed(flat, random))
            {
                Check(flat, $"{ground} {kind}", rays, ray => ray.Distance, failures);
                Check(flat, $"{ground} {kind} stopping short", rays.ConvertAll(ray => ray with { Max = ray.Distance * 0.99 }), _ => null, failures);
                Check(flat, $"{ground} {kind} facing away", rays.ConvertAll(ray => ray with { Direction = -ray.Direction }), _ => null, failures);
                Check(flat, $"{ground} {kind} outside", rays.ConvertAll(ray => ray with { Origin = ray.Origin + new Double3(flat.SizeX * 2.0, 0, 0) }), _ => null, failures);
            }
        }

        using TerrainData rolling = Build(300, 300, (sx, sz) => bottom + range * (0.5 + 0.5 * Math.Sin(sx * 0.11) * Math.Cos(sz * 0.07)), settings);
        rolling.Position = position;
        foreach ((string kind, List<AimedRay> aimed) in Aimed(rolling, random))
        {
            List<AimedRay> rays = aimed.ConvertAll(ray => ray with { Distance = Nearest(rolling, ray) });
            Check(rolling, $"rolling {kind}", rays, ray => ray.Distance, failures);
            Check(rolling, $"rolling {kind} stopping short", rays.ConvertAll(ray => ray with { Max = ray.Distance * 0.99 }), _ => null, failures);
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
        Check(holed, "through holes", through, _ => null, failures);
        Check(holed, "beside holes", beside, ray => ray.Distance, failures);

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private readonly record struct AimedRay(Double3 Origin, Float3 Direction, double Distance, double Max);

    // A ray meeting a point of the ground, given in quads and metres above the terrain, after a distance, and going on past it
    private static AimedRay Aim(TerrainData data, Double2 quads, double height, Float3 direction, double distance)
    {
        Double3 target = data.Position + new Double3(quads.X * data.Header.Spacing, height, quads.Y * data.Header.Spacing);
        Double3 unit = Double3.Normalize(new Double3(direction.X, direction.Y, direction.Z));
        return new AimedRay(target - unit * distance, direction, distance, distance + 25.0);
    }

    // A downward direction in any compass heading, falling between the two steepnesses for each metre across
    private static Float3 Slanted(Random random, double low, double high)
    {
        double heading = random.NextDouble() * Math.PI * 2.0;
        return new Float3((float)Math.Cos(heading), (float)-(low + random.NextDouble() * (high - low)), (float)Math.Sin(heading));
    }

    // Rays at the ground by kind, their targets spread over quads, page seams and corners, cell edges and diagonals
    private static List<(string Kind, List<AimedRay> Rays)> Aimed(TerrainData data, Random random)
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
        List<(string, List<AimedRay>)> result = new();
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
                    _ => new Double2(u, v),
                };
                Double2 world = new(data.Position.X + quads.X * data.Header.Spacing, data.Position.Z + quads.Y * data.Header.Spacing);
                Assert.True(data.TryGetHeight(world, out double height));
                rays.Add(Aim(data, quads, height - data.Position.Y, direction(), 5.0 + random.NextDouble() * 60.0));
            }
            result.Add((kind, rays));
        }
        return result;
    }

    // Casts the rays, noting how many hit or miss against what is expected, with the first few that do
    private static void Check(TerrainData data, string label, List<AimedRay> rays, Func<AimedRay, double?> expected, List<string> failures)
    {
        List<string> wrong = new();
        foreach (AimedRay ray in rays)
        {
            double? distance = expected(ray);
            bool found = data.Raycast(ray.Origin, ray.Direction, ray.Max, out TerrainHit hit);
            Double3 unit = Double3.Normalize(new Double3(ray.Direction.X, ray.Direction.Y, ray.Direction.Z));
            if (found == distance.HasValue && (distance is not { } d || (Math.Abs(hit.Distance - d) < 1e-6 && Double3.Length(ray.Origin + unit * d - hit.Position) < 1e-6)))
                continue;
            wrong.Add($"  from {ray.Origin} along {ray.Direction} for {ray.Max}: expected {(distance is { } e ? $"{e}" : "a miss")}, got {(found ? $"{hit.Distance}" : "a miss")}");
        }
        if (wrong.Count > 0)
            failures.Add($"{label}: {wrong.Count} of {rays.Count} wrong{Environment.NewLine}{string.Join(Environment.NewLine, wrong.GetRange(0, Math.Min(wrong.Count, 2)))}");
    }

    // Where the ray first meets any triangle around it, at the latest where it was aimed, solved in the ground plane without the terrain's own traversal
    private static double Nearest(TerrainData data, AimedRay ray)
    {
        Double3 unit = Double3.Normalize(new Double3(ray.Direction.X, ray.Direction.Y, ray.Direction.Z));
        Double3 end = ray.Origin + unit * ray.Max, pad = new(1.0, 1.0, 1.0);
        List<TerrainTriangle> triangles = new();
        data.GetTriangles(Maths.Min(ray.Origin, end) - pad, Maths.Max(ray.Origin, end) + pad, triangles);
        double nearest = ray.Distance;
        foreach (TerrainTriangle triangle in triangles)
        {
            Double3 normal = Double3.Cross(triangle.B - triangle.A, triangle.C - triangle.A);
            double t = Double3.Dot(triangle.A - ray.Origin, normal) / Double3.Dot(unit, normal);
            if (!(t >= 0 && t < nearest))
                continue;
            Double3 point = ray.Origin + unit * t;
            if (Inside(triangle.A, triangle.B, point) && Inside(triangle.B, triangle.C, point) && Inside(triangle.C, triangle.A, point))
                nearest = t;
        }
        return nearest;

        static bool Inside(Double3 from, Double3 to, Double3 point) =>
            (to.Z - from.Z) * (point.X - from.X) - (to.X - from.X) * (point.Z - from.Z) >= -1e-9;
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
