Shader "Hidden/Paper/Canvas"
{
    Pass
    {
        Name "Canvas"
        Cull Off
        ZTest Disabled
        ZWrite Off
        Blend One InverseSourceAlpha

        GLSLPROGRAM
        Vertex
        {
            in vec2 aPosition;
            in vec2 aTexCoord;
            in vec4 aColor;

            uniform mat4 projection;

            out vec2 fragTexCoord;
            out vec4 fragColor;
            out vec2 fragPos;

            void main()
            {
                fragTexCoord = aTexCoord;
                fragColor = aColor;
                fragPos = aPosition;
                gl_Position = projection * vec4(aPosition, 0.0, 1.0);
            }
        }

        Fragment
        {
            in vec2 fragTexCoord;
            in vec4 fragColor;
            in vec2 fragPos;

            out vec4 finalColor;

            uniform sampler2D texture0;
            uniform sampler2D fontTexture;

            // Packed 2D affines (A, C, B, D) plus (E, F), the framebuffer scale already folded in by Quill
            uniform vec4 scissorTransform;
            uniform vec2 scissorTranslation;
            uniform vec2 scissorExt;

            uniform vec4 brushTransform;
            uniform vec2 brushTranslation;
            uniform int brushType;
            uniform vec4 brushColor1;
            uniform vec4 brushColor2;
            uniform vec4 brushParams;
            uniform vec2 brushParams2;

            uniform vec4 textureTransform;
            uniform vec2 textureTranslation;
            uniform bool texturePremultiplied;  // true when texture0 is premultiplied, false for straight-alpha
            uniform bool textureLinear;  // true when texture0 holds colour as linear light, which the canvas needs encoded

            uniform float sdfPxRange;
            uniform vec4 textOutlineColor;
            uniform vec4 textShadowColor;
            uniform vec4 textEffect;
            uniform float textEffectReach;

            #define PAPER_TEXT_ATLAS fontTexture
            #include "Prowl/Paper.glsl"

            uniform sampler2D backdropTexture;
            uniform sampler2D backdropSharpTexture;
            uniform vec2 viewportSize;
            uniform vec2 viewportOrigin;
            uniform float backdropBlurAmount;
            uniform float backdropMix;
            uniform bool linearOutput;
            uniform bool topRowFirst;

            vec4 toOutput(vec4 premultiplied)
            {
                if (!linearOutput || premultiplied.a <= 0.0) return premultiplied;
                return vec4(Paper_DecodeSrgb(premultiplied.rgb / premultiplied.a) * premultiplied.a, premultiplied.a);
            }

            void main()
            {
                float mask = Paper_ScissorMask(scissorTransform, scissorTranslation, scissorExt, fragPos);
                vec4 color = fragColor;

                if (brushType > 0)
                    color = mix(brushColor1, brushColor2,
                        Paper_BrushFactor(brushType, Paper_Affine(brushTransform, brushTranslation, fragPos), brushParams, brushParams2));

                // Text: UV.x from 2.0 up samples the distance field atlas
                if (fragTexCoord.x >= 2.0)
                {
                    vec4 text = Paper_Text(fragTexCoord, fragPos, color, fragColor.a, sdfPxRange,
                        textOutlineColor, textShadowColor, textEffect, textEffectReach);
                    finalColor = toOutput(text * mask);
                    return;
                }

                // Edge coverage baked into the fringe vertices, 1 for the solid core and 0 at the outer edge
                float edgeAlpha = clamp(fragTexCoord.x, 0.0, 1.0);

                // The blend expects premultiplied colour, which Quill's vertex colours are but straight images are not
                vec4 texel = texture(texture0, Paper_Affine(textureTransform, textureTranslation, fragPos));
                bool straight = !texturePremultiplied;
                if (textureLinear)
                {
                    if (!straight) texel.rgb /= max(texel.a, 1e-5);
                    texel.rgb = Paper_EncodeSrgb(texel.rgb);
                    straight = true;
                }
                if (straight) texel.rgb *= texel.a;
                vec4 fill = color * texel;

                if (backdropBlurAmount > 0.0)
                {
                    vec2 local = (fragPos - viewportOrigin) / viewportSize;
                    vec2 uv = vec2(local.x, topRowFirst ? local.y : 1.0 - local.y);
                    vec3 blurred = mix(texture(backdropSharpTexture, uv).rgb, texture(backdropTexture, uv).rgb, backdropMix);
                    // The backdrop already holds the target's own colour, so only the fill is converted
                    vec4 over = toOutput(fill);
                    finalColor = vec4(blurred * (1.0 - over.a) + over.rgb, 1.0) * edgeAlpha * mask;
                    return;
                }

                finalColor = toOutput(fill * edgeAlpha * mask);
            }
        }
        ENDGLSL
    }

    Pass
    {
        Name "Blur"
        Cull Off
        ZTest Disabled
        ZWrite Off

        GLSLPROGRAM
        Shared
        {
            #pragma variant MODE DOWN UP COPY PRESENT
        }

        Vertex
        {
            out vec2 vUV;

            void main()
            {
                vec2 p = vec2(float((gl_VertexIndex << 1) & 2), float(gl_VertexIndex & 2));
                vUV = vec2(p.x, 1.0 - p.y);
                gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
            }
        }

        Fragment
        {
            uniform sampler2D _MainTex;
            uniform float _Offset;

            in vec2 vUV;
            out vec4 FragColor;

            void main()
            {
            #if defined(MODE_DOWN)
                vec2 halfpixel = (0.5 / vec2(textureSize(_MainTex, 0))) * _Offset;
                vec4 sum = texture(_MainTex, vUV) * 4.0;
                sum += texture(_MainTex, vUV - halfpixel);
                sum += texture(_MainTex, vUV + halfpixel);
                sum += texture(_MainTex, vUV + vec2(halfpixel.x, -halfpixel.y));
                sum += texture(_MainTex, vUV - vec2(halfpixel.x, -halfpixel.y));
                FragColor = sum / 8.0;
            #elif defined(MODE_UP)
                vec2 halfpixel = (0.25 / vec2(textureSize(_MainTex, 0))) * _Offset;
                vec4 sum = texture(_MainTex, vUV + vec2(-halfpixel.x * 2.0, 0.0));
                sum += texture(_MainTex, vUV + vec2(-halfpixel.x, halfpixel.y)) * 2.0;
                sum += texture(_MainTex, vUV + vec2(0.0, halfpixel.y * 2.0));
                sum += texture(_MainTex, vUV + vec2(halfpixel.x, halfpixel.y)) * 2.0;
                sum += texture(_MainTex, vUV + vec2(halfpixel.x * 2.0, 0.0));
                sum += texture(_MainTex, vUV + vec2(halfpixel.x, -halfpixel.y)) * 2.0;
                sum += texture(_MainTex, vUV + vec2(0.0, -halfpixel.y * 2.0));
                sum += texture(_MainTex, vUV + vec2(-halfpixel.x, -halfpixel.y)) * 2.0;
                FragColor = sum / 12.0;
            #elif defined(MODE_PRESENT)
                FragColor = texture(_MainTex, vec2(vUV.x, 1.0 - vUV.y));
            #else
                FragColor = texture(_MainTex, vUV);
            #endif
            }
        }
        ENDGLSL
    }
}
