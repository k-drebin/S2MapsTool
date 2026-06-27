Shader "S2Source/cs2_effects"
{
    Properties
    {
        g_tColor1 ("Color / Mask", 2D) = "white" {}
        g_tMask1 ("Mask 1", 2D) = "white" {}
        g_tMask2 ("Mask 2", 2D) = "white" {}
        g_tMask3 ("Mask 3", 2D) = "white" {}
        TextureColor1 ("Color Tint", Color) = (1,1,1,1)
        g_flColorBoost ("Color Boost", Range(0, 500)) = 1
        g_flOpacityScale ("Opacity Scale", Range(0, 2)) = 1
        g_vMask1PanSpeed ("Mask 1 Pan Speed", Vector) = (0,0,0,0)
        g_vMask2PanSpeed ("Mask 2 Pan Speed", Vector) = (0,0,0,0)
        g_vMask3PanSpeed ("Mask 3 Pan Speed", Vector) = (0,0,0,0)
        g_vMask1Scale ("Mask 1 Scale", Vector) = (1,1,0,0)
        g_vMask2Scale ("Mask 2 Scale", Vector) = (1,1,0,0)
        g_vMask3Scale ("Mask 3 Scale", Vector) = (1,1,0,0)
        [Toggle] F_ADDITIVE_BLEND ("Additive Blend", Float) = 0
        [Enum(UnityEngine.Rendering.CullMode)] _CullMode ("Cull Mode", Float) = 0
        [HideInInspector] _SrcBlend ("Src Blend", Float) = 5
        [HideInInspector] _DstBlend ("Dst Blend", Float) = 10
        [HideInInspector] _ZWrite ("ZWrite", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent"
        }

        Pass
        {
            Name "S2Effects"
            Tags { "LightMode" = "UniversalForward" }

            Blend [_SrcBlend] [_DstBlend]
            ZWrite [_ZWrite]
            ZTest LEqual
            Cull [_CullMode]

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                half4 color : COLOR;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                half4 color : COLOR;
                half fogFactor : TEXCOORD1;
                float2 uvRaw : TEXCOORD2;
            };

            TEXTURE2D(g_tColor1); SAMPLER(samplerg_tColor1);
            TEXTURE2D(g_tMask1);  SAMPLER(samplerg_tMask1);
            TEXTURE2D(g_tMask2);  SAMPLER(samplerg_tMask2);
            TEXTURE2D(g_tMask3);  SAMPLER(samplerg_tMask3);

            CBUFFER_START(UnityPerMaterial)
                float4 g_tColor1_ST;
                half4 TextureColor1;
                half g_flColorBoost;
                half g_flOpacityScale;
                float4 g_vMask1PanSpeed;
                float4 g_vMask2PanSpeed;
                float4 g_vMask3PanSpeed;
                float4 g_vMask1Scale;
                float4 g_vMask2Scale;
                float4 g_vMask3Scale;
                half F_ADDITIVE_BLEND;
            CBUFFER_END

            Varyings vert(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.uv = TRANSFORM_TEX(input.uv, g_tColor1);
                output.uvRaw = input.uv;
                output.color = input.color;
                output.fogFactor = ComputeFogFactor(output.positionCS.z);
                return output;
            }

            half MaskSample(Texture2D tex, SamplerState samp, float2 uv, float4 scale, float4 pan)
            {
                float2 suv = uv * max(scale.xy, float2(0.0001, 0.0001)) + pan.xy * _Time.y;
                return SAMPLE_TEXTURE2D(tex, samp, suv).r;
            }

            half4 frag(Varyings input) : SV_Target
            {
                half4 baseTex = SAMPLE_TEXTURE2D(g_tColor1, samplerg_tColor1, input.uv);
                half m1 = MaskSample(g_tMask1, samplerg_tMask1, input.uv, g_vMask1Scale, g_vMask1PanSpeed);
                half m2 = MaskSample(g_tMask2, samplerg_tMask2, input.uv, g_vMask2Scale, g_vMask2PanSpeed);
                half m3 = MaskSample(g_tMask3, samplerg_tMask3, input.uv, g_vMask3Scale, g_vMask3PanSpeed);
                half masks = saturate(min(min(m1, m2), m3));

                float2 edgeUv = saturate(input.uvRaw);
                half edge = min(min(edgeUv.x, 1.0h - edgeUv.x), min(edgeUv.y, 1.0h - edgeUv.y));
                half edgeFade = smoothstep(0.0h, 0.12h, edge);

                half luma = dot(baseTex.rgb, half3(0.299h, 0.587h, 0.114h));
                half authoredAlpha = baseTex.a < 0.999h ? baseTex.a : luma;
                half alpha = saturate(authoredAlpha * masks * edgeFade * max(g_flOpacityScale, 0.0h));
                clip(alpha - 0.003h);

                half boost = max(g_flColorBoost, 0.0h);
                half3 color = max(baseTex.rgb, luma.xxx) * TextureColor1.rgb * input.color.rgb * max(boost, 1.0h);
                color = MixFog(color, input.fogFactor);
                return half4(color, alpha);
            }
            ENDHLSL
        }
    }
}
