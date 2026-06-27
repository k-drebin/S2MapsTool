Shader "S2Source/cs2_native_lightmap"
{
    Properties
    {
        _IrradianceTex ("CS2 Irradiance", 2D) = "white" {}
        _DirectShadowTex ("CS2 Direct Shadows", 2D) = "white" {}
        _DirectionalIrradianceTex ("CS2 Directional Irradiance", 2D) = "white" {}
        _BakeStrength ("Bake Strength", Range(0, 1)) = 0.55
        _ShadowStrength ("Shadow Strength", Range(0, 2)) = 0.75
        _Exposure ("Irradiance Exposure", Range(0, 4)) = 1.25
        _FlipV ("Flip V", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent+40"
        }

        Pass
        {
            Name "S2NativeBakeMultiply"
            Tags { "LightMode" = "UniversalForward" }

            Blend DstColor Zero
            ZWrite Off
            ZTest LEqual
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
            };

            TEXTURE2D(_IrradianceTex);            SAMPLER(sampler_IrradianceTex);
            TEXTURE2D(_DirectShadowTex);          SAMPLER(sampler_DirectShadowTex);
            TEXTURE2D(_DirectionalIrradianceTex); SAMPLER(sampler_DirectionalIrradianceTex);

            CBUFFER_START(UnityPerMaterial)
                float4 _IrradianceTex_ST;
                half _BakeStrength;
                half _ShadowStrength;
                half _Exposure;
                half _FlipV;
            CBUFFER_END

            Varyings vert(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.uv = TRANSFORM_TEX(input.uv, _IrradianceTex);
                return output;
            }

            half4 frag(Varyings input) : SV_Target
            {
                float2 uv = input.uv;
                uv.y = lerp(uv.y, 1.0 - uv.y, saturate(_FlipV));

                half3 irradiance = SAMPLE_TEXTURE2D(_IrradianceTex, sampler_IrradianceTex, uv).rgb;
                half3 directional = SAMPLE_TEXTURE2D(_DirectionalIrradianceTex, sampler_DirectionalIrradianceTex, uv).rgb;
                half3 directShadow = SAMPLE_TEXTURE2D(_DirectShadowTex, sampler_DirectShadowTex, uv).rgb;

                half shadow = dot(directShadow, half3(0.3333h, 0.3333h, 0.3334h));
                shadow = lerp(1.0h, saturate(shadow), saturate(_ShadowStrength));

                half3 bounce = max(irradiance, directional * 0.5h) * max(_Exposure, 0.0h);
                half3 bake = saturate(bounce) * shadow;
                half3 multiplier = lerp(half3(1.0h, 1.0h, 1.0h), bake, saturate(_BakeStrength));
                return half4(multiplier, 1.0h);
            }
            ENDHLSL
        }
    }
}
