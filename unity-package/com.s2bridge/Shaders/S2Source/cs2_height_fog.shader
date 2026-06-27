Shader "S2Source/cs2_height_fog"
{
    Properties
    {
        _FogColor ("Fog Color", Color) = (0.5,0.65,0.8,1)
        _FogStart ("Fog Start", Float) = 12
        _FogEnd ("Fog End", Float) = 350
        _FogHeightStart ("Height Start", Float) = 0
        _FogHeightEnd ("Height End", Float) = 260
        _FogStrength ("Fog Strength", Range(0,1)) = 1
        _FogOpacity ("Max Opacity", Range(0,1)) = 1
        _FogFalloff ("Distance Falloff", Range(0.05,4)) = 1
        _FogHeightFalloff ("Height Falloff", Range(0.05,4)) = 1
        _UseHeightFog ("Use Height Fog", Float) = 1
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent-100"
        }

        Pass
        {
            Name "S2HeightFog"
            Tags { "LightMode" = "UniversalForward" }

            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            ZTest LEqual
            Cull Front

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
            };

            CBUFFER_START(UnityPerMaterial)
                half4 _FogColor;
                float _FogStart;
                float _FogEnd;
                float _FogHeightStart;
                float _FogHeightEnd;
                half _FogStrength;
                half _FogOpacity;
                half _FogFalloff;
                half _FogHeightFalloff;
                half _UseHeightFog;
            CBUFFER_END

            Varyings vert(Attributes input)
            {
                Varyings output;
                output.positionWS = TransformObjectToWorld(input.positionOS.xyz);
                output.positionCS = TransformWorldToHClip(output.positionWS);
                return output;
            }

            half4 frag(Varyings input) : SV_Target
            {
                float dist = distance(_WorldSpaceCameraPos.xyz, input.positionWS);
                float distRange = max(_FogEnd - _FogStart, 1.0);
                half distFog = saturate((dist - _FogStart) / distRange);
                distFog = pow(distFog, max(_FogFalloff, 0.05h));

                float heightRange = max(_FogHeightEnd - _FogHeightStart, 1.0);
                half heightFog = 1.0h - saturate((input.positionWS.y - _FogHeightStart) / heightRange);
                heightFog = pow(heightFog, max(_FogHeightFalloff, 0.05h));
                heightFog = lerp(1.0h, heightFog, saturate(_UseHeightFog));

                half alpha = saturate(distFog * heightFog * _FogStrength * _FogOpacity * 0.22h);
                return half4(_FogColor.rgb, alpha);
            }
            ENDHLSL
        }
    }
}
