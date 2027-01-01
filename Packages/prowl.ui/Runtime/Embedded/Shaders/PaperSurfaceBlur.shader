Shader "Hidden/Paper/Surface Blur"
{
    Properties
    {
        _MainTex("Texture", Texture2D) = "white"
        _FontTex("Font Atlas", Texture2D) = "white"
        _BrushTransform("Brush Transform", Vector) = (1, 0, 0, 1)
        _BrushTranslation("Brush Translation", Vector) = (0, 0, 0, 0)
        _BrushType("Brush Type", Float) = 0
        _BrushColor1("Brush Color 1", Vector) = (1, 1, 1, 1)
        _BrushColor2("Brush Color 2", Vector) = (1, 1, 1, 1)
        _BrushParams("Brush Params", Vector) = (0, 0, 0, 0)
        _BrushParams2("Brush Params 2", Vector) = (0, 0, 0, 0)
        _TextureTransform("Texture Transform", Vector) = (1, 0, 0, 1)
        _TextureTranslation("Texture Translation", Vector) = (0, 0, 0, 0)
        _TexturePremultiplied("Texture Premultiplied", Float) = 0
        _SdfRange("SDF Range", Float) = 4
        _Luminance("Luminance", Float) = 20000
        _DoubleSided("Double Sided", Float) = 0
        _BackdropBlur("Backdrop Blur", Float) = 0
        _TextOutlineColor("Text Outline Color", Vector) = (0, 0, 0, 0)
        _TextShadowColor("Text Shadow Color", Vector) = (0, 0, 0, 0)
        _TextEffect("Text Effect", Vector) = (0, 0, 0, 0)
        _TextEffectReach("Text Effect Reach", Float) = 0
        _ZTest("Depth Test", Float) = 7 [Enum(ZTest)]
    }

    Pass
    {
        Name "Forward"
        Tags { "LightMode" = "Forward" "RenderQueue" = "3000" "SceneColor" = "Read" }
        Cull Off
        ZTest [_ZTest]
        ZWrite Off
        Blend One InverseSourceAlpha
        GLSLPROGRAM
        Shared
        {
            #define PAPER_SURFACE_BLUR
        }
        Vertex
        {
            #include "Prowl/PaperSurface.glsl"
        }
        Fragment
        {
            #include "Prowl/PaperSurface.glsl"
        }
        ENDGLSL
    }
}
