Shader "Hidden/Video/Frame"
{
    // Turns the planes of a compressed frame into colour, written bottom row first as every texture is.
    Pass
    {
        Name "Frame"
        Cull Off
        ZTest Disabled
        ZWrite Off

        GLSLPROGRAM
        Vertex
        {
            void main()
            {
                vec2 p = vec2(float((gl_VertexIndex << 1) & 2), float(gl_VertexIndex & 2));
                gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
            }
        }

        Fragment
        {
            uniform sampler2D _Luma;
            uniform sampler2D _ChromaU;
            uniform sampler2D _ChromaV;
            uniform sampler2D _Alpha;

            // What makes each colour from Y, U, V and 1
            uniform vec4 _Red;
            uniform vec4 _Green;
            uniform vec4 _Blue;
            uniform float _HasAlpha;

            out vec4 FragColor;

            vec3 ToLinear(vec3 c)
            {
                return mix(c / 12.92, pow((c + 0.055) / 1.055, vec3(2.4)), step(vec3(0.04045), c));
            }

            void main()
            {
                ivec2 size = textureSize(_Luma, 0), chromaSize = textureSize(_ChromaU, 0);
                ivec2 pixel = ivec2(gl_FragCoord.xy);
                pixel.y = size.y - 1 - pixel.y;

                // Chroma with fewer pixels sits on every other column of luma, and between its rows
                vec2 shrink = vec2(chromaSize.x < size.x ? 2.0 : 1.0, chromaSize.y < size.y ? 2.0 : 1.0);
                vec2 uv = vec2(float(pixel.x) / shrink.x + 0.5, (float(pixel.y) + 0.5) / shrink.y) / vec2(chromaSize);

                vec4 yuv = vec4(texelFetch(_Luma, pixel, 0).r, textureLod(_ChromaU, uv, 0.0).r, textureLod(_ChromaV, uv, 0.0).r, 1.0);
                vec3 colour = clamp(vec3(dot(_Red, yuv), dot(_Green, yuv), dot(_Blue, yuv)), 0.0, 1.0);

                // The target encodes what it is given as sRGB
                FragColor = vec4(ToLinear(colour), _HasAlpha > 0.5 ? texelFetch(_Alpha, pixel, 0).r : 1.0);
            }
        }
        ENDGLSL
    }
}
