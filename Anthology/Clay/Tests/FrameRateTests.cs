// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Globalization;
using System.Text;

using Prowl.Clay.Importer;

namespace Prowl.Clay.Tests;

/// <summary>
/// The frame rate each clip reports: read from the file for FBX and BVH, and inferred from the key
/// spacing for glTF, which stores none.
/// </summary>
public sealed class FrameRateTests
{
    // ---- glTF ---------------------------------------------------------------------------------

    /// <summary>Loads a glTF with one node and one translation channel keyed at the given times.</summary>
    private static Model LoadGltf(float[] times)
    {
        float[] output = new float[times.Length * 3];
        var bytes = new byte[times.Length * 4 + output.Length * 4];
        Buffer.BlockCopy(times, 0, bytes, 0, times.Length * 4);
        Buffer.BlockCopy(output, 0, bytes, times.Length * 4, output.Length * 4);

        int timesBytes = times.Length * 4;
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "scene": 0,
          "scenes": [ { "nodes": [ 0 ] } ],
          "nodes": [ { "name": "Mover" } ],
          "animations": [ {
            "name": "Clip",
            "samplers": [ { "input": 0, "output": 1, "interpolation": "LINEAR" } ],
            "channels": [ { "sampler": 0, "target": { "node": 0, "path": "translation" } } ]
          } ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": {{times.Length}}, "type": "SCALAR" },
            { "bufferView": 1, "componentType": 5126, "count": {{times.Length}}, "type": "VEC3" }
          ],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": {{timesBytes}} },
            { "buffer": 0, "byteOffset": {{timesBytes}}, "byteLength": {{output.Length * 4}} }
          ],
          "buffers": [ { "byteLength": {{bytes.Length}}, "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(bytes)}}" } ]
        }
        """;

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return ModelImporter.Load(stream, "gltf", ModelImporterSettings.Raw);
    }

    /// <summary>Key times for every frame from <paramref name="first"/> to <paramref name="last"/> at the given rate.</summary>
    private static float[] Frames(double rate, int first, int last)
    {
        var times = new float[last - first + 1];
        for (int i = 0; i < times.Length; i++)
            times[i] = (float)((first + i) / rate);
        return times;
    }

    [Theory]
    [InlineData(24.0)]
    [InlineData(25.0)]
    [InlineData(30.0)]
    [InlineData(60.0)]
    [InlineData(120.0)]
    [InlineData(30000.0 / 1001.0)]
    public void Gltf_KeysOnEveryFrame_InferTheirRate(double rate)
    {
        Model model = LoadGltf(Frames(rate, 0, 300));

        float? inferred = Assert.Single(model.AnimationClips).FrameRate;

        Assert.NotNull(inferred);
        Assert.Equal(rate, inferred!.Value, 4);
    }

    [Fact]
    public void Gltf_KeysThatStartLate_AreMeasuredFromTheFirstKey()
    {
        // Frames 10 to 70 at 24 fps, plus a quarter frame, so they only line up counted from the first key.
        float[] times = Frames(24.0, 10, 70).Select(t => t + 0.25f / 24f).ToArray();

        Assert.Equal(24f, Assert.Single(LoadGltf(times).AnimationClips).FrameRate);
    }

    [Fact]
    public void Gltf_SparseKeysOnAShared24FpsGrid_Infer24()
    {
        // Hand keyed on frames 0, 9 and 19 of a 24 fps timeline: not every frame, but every key on one.
        Assert.Equal(24f, Assert.Single(LoadGltf([0f, 9f / 24f, 19f / 24f]).AnimationClips).FrameRate);
    }

    [Fact]
    public void Gltf_KeysOnNoStandardGrid_ReportNoRate()
    {
        Assert.Null(Assert.Single(LoadGltf([0f, 0.013f, 0.71f]).AnimationClips).FrameRate);
    }

    [Fact]
    public void Gltf_ALateKeyOffTheGrid_ReportsNoRate()
    {
        // 200 frames at 24 fps, then a key off that grid: every key is checked, the last one included.
        float[] times = [.. Frames(24.0, 0, 199), 200.37f / 24f];

        Assert.Null(Assert.Single(LoadGltf(times).AnimationClips).FrameRate);
    }

    [Fact]
    public void Gltf_ASingleKey_ReportsNoRate()
    {
        Assert.Null(Assert.Single(LoadGltf([0.5f]).AnimationClips).FrameRate);
    }

    // ---- BVH ----------------------------------------------------------------------------------

    /// <summary>Loads a two-frame BVH of a single joint with the given frame time, written as it appears in the file.</summary>
    private static Model LoadBvh(string frameTime)
    {
        string bvh = $$"""
            HIERARCHY
            ROOT Hips
            {
              OFFSET 0 0 0
              CHANNELS 6 Xposition Yposition Zposition Zrotation Xrotation Yrotation
              End Site
              {
                OFFSET 0 1 0
              }
            }
            MOTION
            Frames: 2
            Frame Time: {{frameTime}}
            0 0 0 0 0 0
            0 1 0 0 0 0

            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(bvh));
        return ModelImporter.Load(stream, "bvh");
    }

    [Theory]
    [InlineData("0.033333", 30f)]
    [InlineData("0.0416667", 24f)]
    [InlineData("0.008333", 120f)]
    [InlineData("0.04", 25f)]
    public void Bvh_ReportsTheRateItsFrameTimeRoundsTo(string frameTime, float expected)
    {
        Assert.Equal(expected, Assert.Single(LoadBvh(frameTime).AnimationClips).FrameRate);
    }

    [Fact]
    public void Bvh_AnUnusualFrameTime_IsReportedAsIs()
    {
        float? rate = Assert.Single(LoadBvh("0.05").AnimationClips).FrameRate;

        Assert.NotNull(rate);
        Assert.Equal(20f, rate!.Value, 3);
    }

    // ---- FBX ----------------------------------------------------------------------------------

    /// <summary>
    /// Loads an ASCII FBX with one model and one take translating it along X, with the given
    /// GlobalSettings properties (Properties70 "P:" lines).
    /// </summary>
    private static Model LoadFbx(string globalProperties)
    {
        const long OneSecond = 46186158000;
        string fbx = $$"""
            ; FBX 7.4.0 project file
            FBXHeaderExtension:  {
                FBXHeaderVersion: 1003
                FBXVersion: 7400
                Creator: "Clay tests"
            }
            GlobalSettings:  {
                Version: 1000
                Properties70:  {
                    {{globalProperties}}
                }
            }
            Objects:  {
                Model: 100, "Model::Mover", "Null" {
                    Version: 232
                }
                AnimationStack: 200, "AnimStack::Take", "" {
                }
                AnimationLayer: 300, "AnimLayer::Base", "" {
                }
                AnimationCurveNode: 400, "AnimCurveNode::T", "" {
                }
                AnimationCurve: 500, "AnimCurve::", "" {
                    Default: 0
                    KeyVer: 4009
                    KeyTime: *2 {
                        a: 0,{{OneSecond.ToString(CultureInfo.InvariantCulture)}}
                    }
                    KeyValueFloat: *2 {
                        a: 0,1
                    }
                }
            }
            Connections:  {
                C: "OO",100,0
                C: "OO",300,200
                C: "OO",400,300
                C: "OP",400,100, "Lcl Translation"
                C: "OP",500,400, "d|X"
            }

            """;
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(fbx));
        return ModelImporter.Load(stream, "fbx", ModelImporterSettings.Raw);
    }

    [Theory]
    [InlineData(6, 30f)]
    [InlineData(11, 24f)]
    [InlineData(10, 25f)]
    [InlineData(3, 60f)]
    [InlineData(1, 120f)]
    [InlineData(9, 30000f / 1001f)]
    public void Fbx_ReportsTheRateOfItsTimeMode(int timeMode, float expected)
    {
        Model model = LoadFbx($"P: \"TimeMode\", \"enum\", \"\", \"\",{timeMode}");

        Assert.Equal(expected, Assert.Single(model.AnimationClips).FrameRate);
    }

    [Fact]
    public void Fbx_ACustomTimeMode_ReportsTheCustomRate()
    {
        Model model = LoadFbx("""
            P: "TimeMode", "enum", "", "",14
                    P: "CustomFrameRate", "double", "Number", "",15
            """);

        Assert.Equal(15f, Assert.Single(model.AnimationClips).FrameRate);
    }

    [Fact]
    public void Fbx_WithNoTimeMode_InfersTheRateFromItsKeys()
    {
        // The fixture keys whole seconds, which every standard rate fits, so the first preference wins.
        Model model = LoadFbx("P: \"UpAxis\", \"int\", \"Integer\", \"\",1");

        Assert.Equal(30f, Assert.Single(model.AnimationClips).FrameRate);
    }
}
