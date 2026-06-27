Shader "S2Source/cs2_glass"
{
    Properties
    {
        [Header(Glass)]
        g_tColor1               ("Glass Tint", 2D) = "white" {}
        g_tDetail               ("Dust / Dirt", 2D) = "black" {}
        g_tNormalRoughness1     ("Normal", 2D) = "bump" {}
        g_tORM1                 ("Mask  (R AO  G Rough  B Metal)", 2D) = "white" {}
        GlassTintColor          ("Tint Color", Color) = (0.72, 0.88, 1.0, 1)
        GlassMaskTransmission   ("Transmission", Color) = (0.34, 0.34, 0.34, 0)
        g_flTranslucencyRemap   ("Opacity Remap", Vector) = (0.30, 1.0, 0, 0)
        g_flGlassReflectivity   ("Reflectivity", Range(0,1)) = 0.12
        g_flGlassRoughness      ("Roughness Scale", Range(0,1)) = 0.18
        g_flDustStrength        ("Dust Strength", Range(0,1)) = 0.45
        g_flNormalStrength      ("Normal Strength", Range(0,3)) = 1.0

        [Header(Instance Tint)]
        g_vInstanceTint         ("Instance Tint", Color) = (1,1,1,1)
        [Toggle] g_flAllowInstanceTint ("Allow Instance Tint", Float) = 0
        g_flModelTintAmount     ("Model Tint Amount", Range(0,1)) = 1

        [Header(Render)]
        [Enum(UnityEngine.Rendering.CullMode)] _CullMode ("Cull Mode", Float) = 2
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "Queue" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
            "IgnoreProjector" = "True"
        }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            ZTest LEqual
            Cull [_CullMode]

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_ATLAS
            #pragma multi_compile_fragment _ REFLECTION_PROBE_ROTATION
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fog
            #pragma multi_compile_instancing

            #define _SPECULAR_SETUP 1
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            TEXTURE2D(g_tColor1);           SAMPLER(samplerg_tColor1);
            TEXTURE2D(g_tDetail);           SAMPLER(samplerg_tDetail);
            TEXTURE2D(g_tNormalRoughness1); SAMPLER(samplerg_tNormalRoughness1);
            TEXTURE2D(g_tORM1);             SAMPLER(samplerg_tORM1);

            CBUFFER_START(UnityPerMaterial)
                float4 g_tColor1_ST;
                float4 g_tDetail_ST;
                float4 g_tNormalRoughness1_ST;
                half4  GlassTintColor;
                half4  GlassMaskTransmission;
                half4  g_flTranslucencyRemap;
                half   g_flGlassReflectivity;
                half   g_flGlassRoughness;
                half   g_flDustStrength;
                half   g_flNormalStrength;
                half4  g_vInstanceTint;
                half   g_flAllowInstanceTint;
                half   g_flModelTintAmount;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 texcoord   : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                half3  normalWS   : TEXCOORD2;
                half4  tangentWS  : TEXCOORD3;
                half   fogFactor  : TEXCOORD4;
                float4 shadowCoord: TEXCOORD5;
                UNITY_VERTEX_INPUT_INSTANCE_ID
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings vert(Attributes input)
            {
                Varyings output = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);

                VertexPositionInputs vpi = GetVertexPositionInputs(input.positionOS.xyz);
                VertexNormalInputs vni = GetVertexNormalInputs(input.normalOS, input.tangentOS);

                output.positionCS = vpi.positionCS;
                output.positionWS = vpi.positionWS;
                output.uv = TRANSFORM_TEX(input.texcoord, g_tColor1);
                output.normalWS = vni.normalWS;
                real sign = input.tangentOS.w * GetOddNegativeScale();
                output.tangentWS = half4(vni.tangentWS.xyz, sign);
                output.fogFactor = ComputeFogFactor(vpi.positionCS.z);
                output.shadowCoord = GetShadowCoord(vpi);
                return output;
            }

            half4 frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                half4 tintTex = SAMPLE_TEXTURE2D(g_tColor1, samplerg_tColor1, input.uv);
                half4 dustTex = SAMPLE_TEXTURE2D(g_tDetail, samplerg_tDetail, TRANSFORM_TEX(input.uv, g_tDetail));
                half4 orm = SAMPLE_TEXTURE2D(g_tORM1, samplerg_tORM1, input.uv);
                half3 normalTS = UnpackNormalScale(
                    SAMPLE_TEXTURE2D(g_tNormalRoughness1, samplerg_tNormalRoughness1,
                                     TRANSFORM_TEX(input.uv, g_tNormalRoughness1)),
                    g_flNormalStrength);

                float sgn = input.tangentWS.w;
                float3 bitangent = sgn * cross(input.normalWS.xyz, input.tangentWS.xyz);
                half3x3 tbn = half3x3(input.tangentWS.xyz, bitangent.xyz, input.normalWS.xyz);
                half3 normalWS = normalize(mul(normalTS, tbn));
                half3 viewDirWS = SafeNormalize(GetWorldSpaceViewDir(input.positionWS));
                half fresnel = pow(saturate(1.0h - dot(normalWS, viewDirWS)), 4.0h);

                half dust = saturate(dot(dustTex.rgb, half3(0.299h, 0.587h, 0.114h)) * g_flDustStrength);
                half3 glassTint = tintTex.rgb * GlassTintColor.rgb;
                glassTint = lerp(glassTint, glassTint * g_vInstanceTint.rgb,
                                 saturate(g_flAllowInstanceTint * g_flModelTintAmount));

                half transmission = saturate(dot(GlassMaskTransmission.rgb, half3(0.333h, 0.333h, 0.333h)));
                half3 albedo = lerp(glassTint * (0.18h + transmission * 0.25h),
                                    dustTex.rgb,
                                    dust * 0.55h);

                half roughness = saturate(max(0.04h, orm.g * g_flGlassRoughness + dust * 0.25h));
                half smoothness = 1.0h - roughness;
                half reflectivity = saturate(g_flGlassReflectivity + fresnel * 0.35h);

                half minAlpha = saturate(g_flTranslucencyRemap.x);
                half maxAlpha = saturate(min(g_flTranslucencyRemap.y, 0.78h));
                half alpha = saturate(lerp(minAlpha, maxAlpha, fresnel) + dust * 0.22h);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = albedo;
                surfaceData.specular = reflectivity.xxx;
                surfaceData.metallic = 0.0h;
                surfaceData.smoothness = smoothness;
                surfaceData.normalTS = normalTS;
                surfaceData.occlusion = saturate(orm.r);
                surfaceData.emission = glassTint * fresnel * 0.08h;
                surfaceData.alpha = alpha;

                InputData inputData = (InputData)0;
                inputData.positionWS = input.positionWS;
                inputData.positionCS = input.positionCS;
                inputData.normalWS = normalWS;
                inputData.viewDirectionWS = viewDirWS;
                inputData.shadowCoord = input.shadowCoord;
                inputData.fogCoord = InitializeInputDataFog(float4(input.positionWS, 1.0), input.fogFactor);
                inputData.bakedGI = SampleSH(normalWS);
                inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(input.positionCS);

                half4 color = UniversalFragmentPBR(inputData, surfaceData);
                color.rgb = MixFog(color.rgb, inputData.fogCoord);
                color.a = alpha;
                return color;
            }
            ENDHLSL
        }
    }
    FallBack Off
    CustomEditor "S2Bridge.S2BridgeShaderGUI"
}
