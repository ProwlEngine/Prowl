using System;

using Prowl.Graphite.ShaderDef;
using Prowl.Vector;

using Xunit;

using static Prowl.Graphite.Rendering.Tests.RendererHarness;

namespace Prowl.Graphite.Rendering.Tests;

// Inline transient geometry with UVs, object data and a view filter
[Collection("GPU Tests")]
public sealed class TransientDrawTests : IDisposable
{
    private const string StreamsSource = """
        Shader "Test/TransientStreams"
        {
            Pass
            {
                Tags { "LightMode" = "Forward" }
                Cull Off
                GLSLPROGRAM
                Vertex
                {
                    #include "Graphite/Vertex.glsl"
                    layout(location = 0) out vec3 vStreams;
                    void main()
                    {
                        vStreams = vec3(vertexUV0, vertexUV1.x);
                        gl_Position = Graphite_ObjectToClip(vertexPosition);
                    }
                }
                Fragment
                {
                    #include "Graphite/Core.glsl"
                    #include "Graphite/Passes.glsl"
                    layout(location = 0) in vec3 vStreams;
                    layout(location = 0) out vec4 outColor;
                    void main()
                    {
                        outColor = vec4(vStreams, 1.0);
                        Graphite_WriteGBuffer(vec3(0.0, 0.0, -1.0), vec3(0.0), 1.0);
                    }
                }
                ENDGLSL
            }
        }
        """;

    private const string CustomSource = """
        Shader "Test/TransientCustom"
        {
            Pass
            {
                Tags { "LightMode" = "Forward" }
                Cull Off
                GLSLPROGRAM
                Vertex
                {
                    #include "Graphite/Vertex.glsl"
                    void main() { gl_Position = Graphite_ObjectToClip(vertexPosition); }
                }
                Fragment
                {
                    #include "Graphite/Core.glsl"
                    #include "Graphite/Passes.glsl"
                    layout(location = 0) out vec4 outColor;
                    void main()
                    {
                        outColor = vec4(Graphite_Object().custom0.rgb + Graphite_Object().custom1.rgb, 1.0);
                        Graphite_WriteGBuffer(vec3(0.0, 0.0, -1.0), vec3(0.0), 1.0);
                    }
                }
                ENDGLSL
            }
        }
        """;

    private static readonly Float3[] Quad = [new(-4, -4, 10), new(4, -4, 10), new(4, 4, 10), new(-4, 4, 10)];
    private static readonly uint[] QuadIndices = [0, 1, 2, 0, 2, 3];

    private readonly RendererHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    private Material MaterialOf(string source) => _harness.Renderer.CreateMaterial(_harness.Renderer.LoadShader(ShaderParser.Parse(source)));

    private static Float4 Middle(Float4[] pixels) => pixels[Size / 2 * Size + Size / 2];

    [Fact]
    public void Inline_UVs_reach_the_shader()
    {
        Float2[] uv0 = [new(0.25f, 0.5f), new(0.25f, 0.5f), new(0.25f, 0.5f), new(0.25f, 0.5f)];
        Float2[] uv1 = [new(0.75f, 0f), new(0.75f, 0f), new(0.75f, 0f), new(0.75f, 0f)];
        _harness.World.DrawTransient(new TransientDraw { Positions = Quad, UV0 = uv0, UV1 = uv1, Indices = QuadIndices, Material = MaterialOf(StreamsSource) });

        Float4 pixel = Middle(_harness.Frame(_harness.View()));

        Assert.Equal(0.25f, pixel.X, 0.01f);
        Assert.Equal(0.5f, pixel.Y, 0.01f);
        Assert.Equal(0.75f, pixel.Z, 0.01f);
    }

    [Fact]
    public void Object_data_reaches_the_shader()
    {
        _harness.World.DrawTransient(new TransientDraw
        {
            Positions = Quad,
            Indices = QuadIndices,
            Material = MaterialOf(CustomSource),
            Custom0 = new Float4(0.5f, 0, 0, 0),
            Custom1 = new Float4(0, 0.25f, 0, 0),
        });

        Float4 pixel = Middle(_harness.Frame(_harness.View()));

        Assert.Equal(0.5f, pixel.X, 0.01f);
        Assert.Equal(0.25f, pixel.Y, 0.01f);
    }

    [Fact]
    public void A_draw_skips_views_it_is_not_for()
    {
        _harness.World.DrawTransient(new TransientDraw
        {
            Positions = Quad,
            Indices = QuadIndices,
            Material = MaterialOf(CustomSource),
            Custom0 = new Float4(1, 1, 1, 0),
            Views = ViewKinds.SceneView,
        });

        Float4 pixel = Middle(_harness.Frame(_harness.View()));

        Assert.Equal(0f, pixel.X, 0.01f);
    }

    private const string TransparentSource = """
        Shader "Test/TransientTransparent"
        {
            Pass
            {
                Tags { "LightMode" = "Forward" "RenderQueue" = "3000" }
                Cull Off
                ZWrite Off
                Blend One InverseSourceAlpha
                GLSLPROGRAM
                Vertex
                {
                    #include "Graphite/Vertex.glsl"
                    void main() { gl_Position = Graphite_ObjectToClip(vertexPosition); }
                }
                Fragment
                {
                    #include "Graphite/Core.glsl"
                    layout(location = 0) out vec4 outColor;
                    void main() { outColor = vec4(1.0, 1.0, 1.0, 1.0); }
                }
                ENDGLSL
            }
        }
        """;

    [Theory]
    [InlineData(0.5f)]
    [InlineData(2f)]
    public void A_transparent_quad_larger_than_a_perspective_view_still_draws(float distance)
    {
        Float3[] quad = [new(-4, -4, distance), new(4, -4, distance), new(4, 4, distance), new(-4, 4, distance)];
        _harness.World.DrawTransient(new TransientDraw { Positions = quad, Indices = QuadIndices, Material = MaterialOf(TransparentSource) });
        RenderView view = _harness.View();
        view.Camera = ViewCamera.Perspective(Double3.Zero, new Float3(0, 0, 1), new Float3(0, 1, 0), MathF.PI / 2, aspect: 1);

        Float4 pixel = Middle(_harness.Frame(view));

        Assert.Equal(1f, pixel.X, 0.01f);
    }

    [Fact]
    public void Mismatched_UVs_are_refused()
    {
        Assert.Throws<ArgumentException>(() => _harness.World.DrawTransient(new TransientDraw
        {
            Positions = Quad,
            UV0 = new Float2[3],
            Material = MaterialOf(CustomSource),
        }));
    }
}
