// URP shader for CS2's csgo_environment / csgo_environment_blend / csgo_complex
// material families. Up to three blendable PBR layers with detail normals,
// border blending, bevel features, shared color overlay.
//
// Property names follow Unity conventions (underscore-prefixed, PascalCase).
// The Source 2 -> Unity translation lives in S2MaterialBuilderV2.cs's
// EnvironmentVmatToUnity dictionary so VMAT keys stay matched 1:1.
//
// PHASE 1 SCOPE: All Tier 1 + Tier 2 properties declared. Fragment samples
// layer 1 fully (color + normal + ORM + detail normal); layers 2/3 contribute
// via vertex-paint mask blend. Phase 2 replaces with proper height-aware
// blend + border + bevel math.

Shader "S2Source/cs2_environment"
{
    Properties
    {
        // ---------------- Layer 1 ----------------
        [Header(Layer 1)]
        _BaseMap1               ("Color 1", 2D) = "white" {}
        _NormalMap1             ("Normal 1", 2D) = "bump" {}
        _ORM1                   ("ORM 1  (R AO  G Rough  B Metal)", 2D) = "white" {}
        _HeightMap1             ("Height 1", 2D) = "white" {}
        _UVScaleOffset1         ("UV Scale/Offset 1", Vector) = (1,1,0,0)
        _UVRotation1            ("UV Rotation 1", Float) = 0
        _UVSet1                 ("UV Set 1 (0 or 1)", Range(0,1)) = 0
        _ColorBrightness1       ("Color Brightness 1", Range(0,4)) = 1
        _ColorContrast1         ("Color Contrast 1", Range(0,4)) = 1
        _ColorSaturation1       ("Color Saturation 1", Range(0,2)) = 1
        _RoughnessBrightness1   ("Roughness Brightness 1", Range(0,4)) = 1
        _RoughnessContrast1     ("Roughness Contrast 1", Range(0,4)) = 1
        _NormalContrast1        ("Normal Contrast 1", Range(0,4)) = 1
        _HeightScale1           ("Height Scale 1", Range(0,4)) = 1
        _AOLevels1              ("AO Levels 1 (min,max)", Vector) = (0,1,0,0)
        [Toggle] _Metallic1     ("Metallic 1", Float) = 0
        [Toggle] _ApplyInstanceTint1 ("Apply Instance Tint 1", Float) = 1
        _ColorTint1             ("Color Tint 1", Color) = (1,1,1,1)

        // ---------------- Layer 2 ----------------
        [Space(10)] [Header(Layer 2)]
        _BaseMap2               ("Color 2", 2D) = "white" {}
        _NormalMap2             ("Normal 2", 2D) = "bump" {}
        _ORM2                   ("ORM 2", 2D) = "white" {}
        _HeightMap2             ("Height 2", 2D) = "white" {}
        _UVScaleOffset2         ("UV Scale/Offset 2", Vector) = (1,1,0,0)
        _UVRotation2            ("UV Rotation 2", Float) = 0
        _UVSet2                 ("UV Set 2", Range(0,1)) = 0
        _ColorBrightness2       ("Color Brightness 2", Range(0,4)) = 1
        _ColorContrast2         ("Color Contrast 2", Range(0,4)) = 1
        _ColorSaturation2       ("Color Saturation 2", Range(0,2)) = 1
        _RoughnessBrightness2   ("Roughness Brightness 2", Range(0,4)) = 1
        _RoughnessContrast2     ("Roughness Contrast 2", Range(0,4)) = 1
        _NormalContrast2        ("Normal Contrast 2", Range(0,4)) = 1
        _HeightScale2           ("Height Scale 2", Range(0,4)) = 1
        _AOLevels2              ("AO Levels 2", Vector) = (0,1,0,0)
        _BlendSoftness2         ("Blend Softness 2", Range(0,1)) = 0.5
        [Toggle] _Metallic2     ("Metallic 2", Float) = 0
        [Toggle] _ApplyInstanceTint2 ("Apply Instance Tint 2", Float) = 1
        _ColorTint2             ("Color Tint 2", Color) = (1,1,1,1)
        _UnderlyingHeightInfluence2 ("Underlying Height Influence 2", Range(0,1)) = 0.5

        // Border blend feature for layer 2
        [Toggle] _ENABLE_BLEND_EFFECTS_2 ("Enable Border Effects 2", Float) = 0
        _BorderOffset2          ("Border Offset 2", Range(0,1)) = 0
        _BorderSoftness2        ("Border Softness 2", Range(0,1)) = 0.1
        _BorderSpread2          ("Border Spread 2", Range(0,4)) = 1
        _BorderTint2            ("Border Tint 2", Color) = (1,1,1,1)
        [Toggle] _BorderTintMask2 ("Border Tint Mask 2", Float) = 0
        _BorderLayerAmount2     ("Border Layer Amount 2", Vector) = (1,1,1,1)
        [Toggle] _ENABLE_BORDER_ROUGHNESS_2 ("Border Roughness 2", Float) = 0
        _BorderRoughness2       ("Border Roughness Value 2", Range(0,1)) = 0.5
        _BevelCurve2            ("Bevel Curve 2", Range(0,4)) = 1
        _BevelSoftness2         ("Bevel Softness 2", Range(0,1)) = 0.2
        _BevelSpread2           ("Bevel Spread 2", Range(0,4)) = 1
        _BevelStrength2         ("Bevel Strength 2", Range(0,4)) = 1
        _BevelOffset2           ("Bevel Offset 2", Range(0,1)) = 0
        _BevelLayerAmount2      ("Bevel Layer Amount 2", Vector) = (1,1,1,1)

        // ---------------- Layer 3 ----------------
        [Space(10)] [Header(Layer 3)]
        [Toggle] _ENABLE_LAYER_3 ("Enable Layer 3", Float) = 0
        _BaseMap3               ("Color 3", 2D) = "white" {}
        _NormalMap3             ("Normal 3", 2D) = "bump" {}
        _ORM3                   ("ORM 3", 2D) = "white" {}
        _HeightMap3             ("Height 3", 2D) = "white" {}
        _UVScaleOffset3         ("UV Scale/Offset 3", Vector) = (1,1,0,0)
        _UVRotation3            ("UV Rotation 3", Float) = 0
        _UVSet3                 ("UV Set 3", Range(0,1)) = 0
        _ColorBrightness3       ("Color Brightness 3", Range(0,4)) = 1
        _ColorContrast3         ("Color Contrast 3", Range(0,4)) = 1
        _ColorSaturation3       ("Color Saturation 3", Range(0,2)) = 1
        _RoughnessBrightness3   ("Roughness Brightness 3", Range(0,4)) = 1
        _NormalContrast3        ("Normal Contrast 3", Range(0,4)) = 1
        _HeightScale3           ("Height Scale 3", Range(0,4)) = 1
        _AOLevels3              ("AO Levels 3", Vector) = (0,1,0,0)
        _BlendSoftness3         ("Blend Softness 3", Range(0,1)) = 0.5
        [Toggle] _Metallic3     ("Metallic 3", Float) = 0
        [Toggle] _ApplyInstanceTint3 ("Apply Instance Tint 3", Float) = 1
        _ColorTint3             ("Color Tint 3", Color) = (1,1,1,1)
        _UnderlyingHeightInfluence3 ("Underlying Height Influence 3", Range(0,1)) = 0.5

        // Border blend feature for layer 3
        [Toggle] _ENABLE_BLEND_EFFECTS_3 ("Enable Border Effects 3", Float) = 0
        _BorderOffset3          ("Border Offset 3", Range(0,1)) = 0
        _BorderSoftness3        ("Border Softness 3", Range(0,1)) = 0.1
        _BorderSpread3          ("Border Spread 3", Range(0,4)) = 1
        _BorderTint3            ("Border Tint 3", Color) = (1,1,1,1)
        [Toggle] _BorderTintMask3 ("Border Tint Mask 3", Float) = 0
        _BorderLayerAmount3     ("Border Layer Amount 3", Vector) = (1,1,1,1)
        _BevelCurve3            ("Bevel Curve 3", Range(0,4)) = 1
        _BevelSoftness3         ("Bevel Softness 3", Range(0,1)) = 0.2
        _BevelSpread3           ("Bevel Spread 3", Range(0,4)) = 1
        _BevelStrength3         ("Bevel Strength 3", Range(0,4)) = 1
        _BevelOffset3           ("Bevel Offset 3", Range(0,1)) = 0
        _BevelLayerAmount3      ("Bevel Layer Amount 3", Vector) = (1,1,1,1)

        // Layer 3 channel-replace overrides
        _ColorReplace3          ("Color Replace 3", Range(0,1)) = 0
        _NormalReplace3         ("Normal Replace 3", Range(0,1)) = 0
        _AOReplace3             ("AO Replace 3", Range(0,1)) = 0
        _MetalnessReplace3      ("Metalness Replace 3", Range(0,1)) = 0
        _RoughnessReplace3      ("Roughness Replace 3", Range(0,1)) = 0

        // ---------------- Detail Normals ----------------
        [Space(10)] [Header(Detail Normals)]
        [Toggle] _ENABLE_DETAIL_NORMAL ("Enable Detail Normals", Float) = 0
        _DetailNormal1          ("Detail Normal 1", 2D) = "bump" {}
        _DetailUVScale1         ("Detail UV Scale 1", Vector) = (4,4,0,0)
        _DetailUVSet1           ("Detail UV Set 1", Range(0,1)) = 0
        _DetailNormalContrast1  ("Detail Normal Contrast 1", Range(0,4)) = 1
        _DetailNormal2          ("Detail Normal 2", 2D) = "bump" {}
        _DetailUVScale2         ("Detail UV Scale 2", Vector) = (4,4,0,0)
        _DetailUVSet2           ("Detail UV Set 2", Range(0,1)) = 0
        _DetailNormalContrast2  ("Detail Normal Contrast 2", Range(0,4)) = 1
        _DetailUVRotation2      ("Detail UV Rotation 2", Float) = 0
        _DetailNormal3          ("Detail Normal 3", 2D) = "bump" {}
        _DetailUVScale3         ("Detail UV Scale 3", Vector) = (4,4,0,0)
        _DetailUVSet3           ("Detail UV Set 3", Range(0,1)) = 0
        _DetailNormalContrast3  ("Detail Normal Contrast 3", Range(0,4)) = 1

        // ---------------- Shared Color Overlay (Tier 2) ----------------
        [Space(10)] [Header(Shared Color Overlay)]
        [Toggle] _ENABLE_SHARED_COLOR_OVERLAY ("Enable Shared Color Overlay", Float) = 0
        _SharedColorOverlay     ("Shared Color Overlay", 2D) = "white" {}
        _OverlayUVSet           ("Color Overlay UV Set", Range(0,1)) = 0
        _OverlayUVCenter        ("Overlay UV Center", Vector) = (0.5, 0.5, 0, 0)
        _OverlayUVScale         ("Overlay UV Scale", Vector) = (1, 1, 0, 0)
        _OverlayUVRotation      ("Overlay UV Rotation", Float) = 0
        _OverlayBrightnessContrast ("Overlay Brightness Contrast", Range(0,4)) = 1
        _OverlayDarknessContrast   ("Overlay Darkness Contrast", Range(0,4)) = 1
        _OverlayLayerStrengths  ("Overlay Layer Strengths (xyz=L1L2L3)", Vector) = (1,1,1,0)
        _OverlayTintMaskStrengths ("Overlay TintMask Strengths", Vector) = (1,1,1,0)
        _OverlayStrength2       ("Overlay Strength 2", Range(0,1)) = 1
        _OverlayStrength3       ("Overlay Strength 3", Range(0,1)) = 1

        // ---------------- Tint Masks (Tier 2) ----------------
        // CS2 distinguishes:
        //   - g_tTintMask{N}    -> _TintMaskTex{N}    : actual texture path in VMAT
        //   - TextureTintMask{N}-> _TintMaskColor{N}  : 4-float fallback color in VMAT
        // Both must coexist as separate properties because the VMAT may carry either.
        [Space(10)] [Header(Tint Masks)]
        _TintMaskTex1           ("Tint Mask Texture 1", 2D) = "white" {}
        _TintMaskTex2           ("Tint Mask Texture 2", 2D) = "white" {}
        _TintMaskTex3           ("Tint Mask Texture 3", 2D) = "white" {}
        _TintMaskColor1         ("Tint Mask Fallback Color 1", Color) = (1,1,1,0)
        _TintMaskColor2         ("Tint Mask Fallback Color 2", Color) = (1,1,1,0)
        _TintMaskColor3         ("Tint Mask Fallback Color 3", Color) = (1,1,1,0)
        _TintMaskBrightness1    ("Tint Mask Brightness 1", Range(0,4)) = 1
        _TintMaskContrast1      ("Tint Mask Contrast 1", Range(0,4)) = 1
        _TintMaskBrightness2    ("Tint Mask Brightness 2", Range(0,4)) = 1
        _TintMaskContrast2      ("Tint Mask Contrast 2", Range(0,4)) = 1
        _TintMaskBrightness3    ("Tint Mask Brightness 3", Range(0,4)) = 1
        _TintMaskContrast3      ("Tint Mask Contrast 3", Range(0,4)) = 1

        // ---------------- Snow / Wetness toggles ----------------
        [Space(10)] [Header(Snow and Wetness)]
        [Toggle] _SnowLayer1    ("Snow Layer 1", Float) = 0
        [Toggle] _SnowLayer2    ("Snow Layer 2", Float) = 0
        [Toggle] _SnowLayer3    ("Snow Layer 3", Float) = 0
        _WetnessDarkening1      ("Wetness Darkening 1", Range(0,1)) = 0
        _WetnessDarkening2      ("Wetness Darkening 2", Range(0,1)) = 0
        _WetnessDarkening3      ("Wetness Darkening 3", Range(0,1)) = 0

        // ---------------- Blend modifiers ----------------
        [Space(10)] [Header(Blend Modifiers)]
        [Toggle] _USE_NEW_BLENDING ("Use New Height Blend", Float) = 1
        _BlendDistanceModifier  ("Blend Distance Modifier", Range(0,4)) = 0

        // ---------------- Per-renderer instance tint ----------------
        [Space(10)] [Header(Instance Tint)]
        _InstanceTint           ("Instance Tint", Color) = (1,1,1,1)
        [Toggle] _AllowInstanceTint ("Allow Instance Tint", Float) = 0
        _ModelTintAmount        ("Model Tint Amount", Range(0,4)) = 1
        _TintSaturation         ("Instance Tint Saturation", Range(0,1)) = 1.0
        _TintStrength           ("Instance Tint Strength", Range(0,1)) = 1.0

        // ---------------- Render state ----------------
        [Space(10)] [Header(Render)]
        [Enum(UnityEngine.Rendering.CullMode)] _CullMode ("Cull Mode", Float) = 2
        [Toggle] _ALPHA_TEST    ("Alpha Test", Float) = 0
        _AlphaCutoff            ("Alpha Cutoff", Range(0,1)) = 0.5
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Geometry"
        }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonMaterial.hlsl"
        #include "Packages/com.s2bridge/Shaders/S2Source/S2RealtimeCompensation.hlsl"

        TEXTURE2D(_BaseMap1);             SAMPLER(sampler_BaseMap1);
        TEXTURE2D(_NormalMap1);           SAMPLER(sampler_NormalMap1);
        TEXTURE2D(_ORM1);                 SAMPLER(sampler_ORM1);
        TEXTURE2D(_HeightMap1);           SAMPLER(sampler_HeightMap1);
        TEXTURE2D(_BaseMap2);             SAMPLER(sampler_BaseMap2);
        TEXTURE2D(_NormalMap2);           SAMPLER(sampler_NormalMap2);
        TEXTURE2D(_ORM2);                 SAMPLER(sampler_ORM2);
        TEXTURE2D(_HeightMap2);           SAMPLER(sampler_HeightMap2);
        TEXTURE2D(_BaseMap3);             SAMPLER(sampler_BaseMap3);
        TEXTURE2D(_NormalMap3);           SAMPLER(sampler_NormalMap3);
        TEXTURE2D(_ORM3);                 SAMPLER(sampler_ORM3);
        TEXTURE2D(_HeightMap3);           SAMPLER(sampler_HeightMap3);
        TEXTURE2D(_DetailNormal1);        SAMPLER(sampler_DetailNormal1);
        TEXTURE2D(_DetailNormal2);        SAMPLER(sampler_DetailNormal2);
        TEXTURE2D(_DetailNormal3);        SAMPLER(sampler_DetailNormal3);
        TEXTURE2D(_SharedColorOverlay);   SAMPLER(sampler_SharedColorOverlay);
        TEXTURE2D(_TintMaskTex1);         SAMPLER(sampler_TintMaskTex1);
        TEXTURE2D(_TintMaskTex2);         SAMPLER(sampler_TintMaskTex2);
        TEXTURE2D(_TintMaskTex3);         SAMPLER(sampler_TintMaskTex3);

        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap1_ST;
            float4 _UVScaleOffset1, _UVScaleOffset2, _UVScaleOffset3;
            float4 _DetailUVScale1, _DetailUVScale2, _DetailUVScale3;
            float4 _OverlayUVCenter, _OverlayUVScale;
            half4  _AOLevels1, _AOLevels2, _AOLevels3;
            half4  _BorderTint2, _BorderTint3;
            half4  _BorderLayerAmount2, _BorderLayerAmount3;
            half4  _BevelLayerAmount2, _BevelLayerAmount3;
            half4  _ColorTint1, _ColorTint2, _ColorTint3;
            half4  _OverlayLayerStrengths, _OverlayTintMaskStrengths;
            half4  _InstanceTint;
            half4  _TintMaskColor1, _TintMaskColor2, _TintMaskColor3;

            half   _UVRotation1, _UVRotation2, _UVRotation3;
            half   _DetailUVRotation2;
            half   _OverlayUVRotation;
            half   _UVSet1, _UVSet2, _UVSet3;
            half   _DetailUVSet1, _DetailUVSet2, _DetailUVSet3;
            half   _OverlayUVSet;

            half   _ColorBrightness1, _ColorBrightness2, _ColorBrightness3;
            half   _ColorContrast1,   _ColorContrast2,   _ColorContrast3;
            half   _ColorSaturation1, _ColorSaturation2, _ColorSaturation3;
            half   _RoughnessBrightness1, _RoughnessBrightness2, _RoughnessBrightness3;
            half   _RoughnessContrast1,   _RoughnessContrast2;
            half   _NormalContrast1, _NormalContrast2, _NormalContrast3;
            half   _DetailNormalContrast1, _DetailNormalContrast2, _DetailNormalContrast3;
            half   _TintMaskBrightness1, _TintMaskBrightness2, _TintMaskBrightness3;
            half   _TintMaskContrast1,   _TintMaskContrast2,   _TintMaskContrast3;
            half   _BorderRoughness2, _BorderRoughness3;

            half   _HeightScale1, _HeightScale2, _HeightScale3;
            half   _BlendSoftness2, _BlendSoftness3;
            half   _BlendDistanceModifier;
            half   _UnderlyingHeightInfluence2, _UnderlyingHeightInfluence3;

            half   _BorderOffset2, _BorderSoftness2, _BorderSpread2;
            half   _BorderOffset3, _BorderSoftness3, _BorderSpread3;
            half   _BevelCurve2, _BevelSoftness2, _BevelSpread2, _BevelStrength2, _BevelOffset2;
            half   _BevelCurve3, _BevelSoftness3, _BevelSpread3, _BevelStrength3, _BevelOffset3;
            half   _OverlayBrightnessContrast, _OverlayDarknessContrast;
            half   _OverlayStrength2, _OverlayStrength3;

            half   _ColorReplace3, _NormalReplace3, _AOReplace3;
            half   _MetalnessReplace3, _RoughnessReplace3;
            half   _WetnessDarkening1, _WetnessDarkening2, _WetnessDarkening3;
            half   _AlphaCutoff, _ModelTintAmount;
            half   _TintSaturation, _TintStrength, _AllowInstanceTint;

            half   _Metallic1, _Metallic2, _Metallic3;
            half   _ApplyInstanceTint1, _ApplyInstanceTint2, _ApplyInstanceTint3;
            half   _SnowLayer1, _SnowLayer2, _SnowLayer3;
            half   _BorderTintMask2, _BorderTintMask3;

            half   _ENABLE_LAYER_3, _ENABLE_DETAIL_NORMAL, _ENABLE_SHARED_COLOR_OVERLAY;
            half   _ENABLE_BLEND_EFFECTS_2, _ENABLE_BLEND_EFFECTS_3;
            half   _ENABLE_BORDER_ROUGHNESS_2;
            half   _USE_NEW_BLENDING, _ALPHA_TEST;
        CBUFFER_END

        half3 S2_NormalStrength(half3 normalTS, half strength)
        {
            normalTS.xy *= strength;
            normalTS.z = sqrt(saturate(1.0h - dot(normalTS.xy, normalTS.xy)));
            return normalize(normalTS);
        }

        half3 S2_SampleNormalTS(TEXTURE2D_PARAM(tex, samp), float2 uv, half strength)
        {
            half4 s = SAMPLE_TEXTURE2D(tex, samp, uv);
            return S2_NormalStrength(UnpackNormal(s), strength);
        }

        // Reoriented Normal Mapping (RNM) — combines a base normal and a
        // detail normal in tangent space without the detail flattening or
        // overpowering the base. https://blog.selfshadow.com/publications/blending-in-detail/
        half3 S2_BlendNormalRNM(half3 baseN, half3 detailN)
        {
            half3 t = baseN  + half3(0, 0, 1);
            half3 u = detailN * half3(-1, -1, 1);
            return normalize(t * dot(t, u) - u * t.z);
        }

        half3 S2_ColorAdjust(half3 c, half brightness, half contrast, half saturation)
        {
            c *= brightness;
            c = (c - 0.5h) * contrast + 0.5h;
            half luma = dot(c, half3(0.299h, 0.587h, 0.114h));
            return lerp(half3(luma, luma, luma), c, saturation);
        }

        half3 S2_ShapeInstanceTint(half3 tint)
        {
            half luma = dot(tint, half3(0.299h, 0.587h, 0.114h));
            half3 desat = lerp(half3(luma, luma, luma), tint, max(_TintSaturation, 0.0h));
            return lerp(half3(1, 1, 1), desat, saturate(_TintStrength));
        }

        // Per-layer UV: scale, offset (z/w of _UVScaleOffsetN), rotate.
        float2 S2_LayerUV(float2 baseUV, float4 scaleOffset, half rotation)
        {
            float2 uv = baseUV * scaleOffset.xy + scaleOffset.zw;
            if (abs(rotation) > 1e-4)
            {
                half s, c;
                sincos(rotation, s, c);
                float2 centered = uv - 0.5;
                uv = float2(centered.x * c - centered.y * s,
                            centered.x * s + centered.y * c) + 0.5;
            }
            return uv;
        }
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Cull [_CullMode]

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag

            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
            // URP 17 reflection-probe keywords are now runtime if-checks
            // gated by sentinel macros. Declare them so blending+box
            // projection actually fire. See feedback_urp17_reflection_probe_keywords.
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_ATLAS
            #pragma multi_compile_fragment _ REFLECTION_PROBE_ROTATION
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile _ LIGHTMAP_ON
            #pragma multi_compile _ DIRLIGHTMAP_COMBINED
            #pragma multi_compile_fog
            #pragma multi_compile_instancing

            #define _SPECULAR_SETUP 1
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 uv0        : TEXCOORD0;
                float2 lightmapUV : TEXCOORD1;
                float4 color      : COLOR;
                float2 uv1        : TEXCOORD4;   // Source TEXCOORD_1 after bake-safe exports
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv0        : TEXCOORD0;
                float2 uv1        : TEXCOORD1;
                float3 positionWS : TEXCOORD2;
                half3  normalWS   : TEXCOORD3;
                half4  tangentWS  : TEXCOORD4;
                half4  vcolor     : TEXCOORD5;
                DECLARE_LIGHTMAP_OR_SH(lightmapUV, vertexSH, 6);
                half   fogFactor  : TEXCOORD7;
                float4 shadowCoord: TEXCOORD8;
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
                float2 sourceUv1 = (abs(input.uv1.x) + abs(input.uv1.y) > 1.0e-5)
                    ? input.uv1
                    : input.lightmapUV;

                output.positionCS = vpi.positionCS;
                output.positionWS = vpi.positionWS;
                output.uv0 = input.uv0;
                output.uv1 = sourceUv1;
                output.vcolor = input.color;
                output.normalWS = vni.normalWS;
                real sign = input.tangentOS.w * GetOddNegativeScale();
                output.tangentWS = half4(vni.tangentWS.xyz, sign);

                OUTPUT_LIGHTMAP_UV(input.lightmapUV, unity_LightmapST, output.lightmapUV);
                OUTPUT_SH(output.normalWS, output.vertexSH);

                output.fogFactor = ComputeFogFactor(vpi.positionCS.z);
                output.shadowCoord = GetShadowCoord(vpi);
                return output;
            }

            // PHASE 1 fragment: layer 1 sampled fully (color + normal + ORM
            // + detail normal). Layers 2/3 contribute via simple vertex-paint
            // mask blend (vcolor.r drives layer 2, vcolor.g drives layer 3).
            // Phase 2 will replace the vertex-paint blend with the proper
            // height-aware _USE_NEW_BLENDING math + border + bevel.
            half4 frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                // Pick base UV per layer based on _UVSetN (0 = uv0, 1 = uv1).
                float2 baseUV1 = lerp(input.uv0, input.uv1, step(0.5h, _UVSet1));
                float2 baseUV2 = lerp(input.uv0, input.uv1, step(0.5h, _UVSet2));
                float2 baseUV3 = lerp(input.uv0, input.uv1, step(0.5h, _UVSet3));

                float2 uv1 = S2_LayerUV(baseUV1, _UVScaleOffset1, _UVRotation1);
                float2 uv2 = S2_LayerUV(baseUV2, _UVScaleOffset2, _UVRotation2);
                float2 uv3 = S2_LayerUV(baseUV3, _UVScaleOffset3, _UVRotation3);

                // ---- Layer 1 sample chain ----
                half4 c1 = SAMPLE_TEXTURE2D(_BaseMap1, sampler_BaseMap1, uv1);
                half4 o1 = SAMPLE_TEXTURE2D(_ORM1, sampler_ORM1, uv1);
                half3 n1 = S2_SampleNormalTS(TEXTURE2D_ARGS(_NormalMap1, sampler_NormalMap1), uv1, _NormalContrast1);

                if (_ENABLE_DETAIL_NORMAL > 0.5h)
                {
                    float2 baseDUV1 = lerp(input.uv0, input.uv1, step(0.5h, _DetailUVSet1));
                    float2 duv1 = baseDUV1 * _DetailUVScale1.xy + _DetailUVScale1.zw;
                    half3 dn1 = S2_SampleNormalTS(TEXTURE2D_ARGS(_DetailNormal1, sampler_DetailNormal1),
                                                   duv1, _DetailNormalContrast1);
                    n1 = S2_BlendNormalRNM(n1, dn1);
                }

                half3 albedo1 = S2_ColorAdjust(c1.rgb, _ColorBrightness1,
                                               _ColorContrast1, _ColorSaturation1)
                                * _ColorTint1.rgb;
                half  ao1 = lerp(_AOLevels1.x, _AOLevels1.y, o1.r);
                half  rough1 = saturate(o1.g * _RoughnessBrightness1);
                half  metal1 = o1.b * _Metallic1;

                half3 albedo  = albedo1;
                half3 normalTS = n1;
                half  ao       = ao1;
                half  rough    = rough1;
                half  metal    = metal1;

                // ---- Layer 2 (Phase 1 placeholder: vertex-paint R lerp) ----
                half mask2 = saturate(input.vcolor.r);
                if (mask2 > 0.001h)
                {
                    half4 c2 = SAMPLE_TEXTURE2D(_BaseMap2, sampler_BaseMap2, uv2);
                    half4 o2 = SAMPLE_TEXTURE2D(_ORM2, sampler_ORM2, uv2);
                    half3 n2 = S2_SampleNormalTS(TEXTURE2D_ARGS(_NormalMap2, sampler_NormalMap2), uv2, _NormalContrast2);

                    if (_ENABLE_DETAIL_NORMAL > 0.5h)
                    {
                        float2 baseDUV2 = lerp(input.uv0, input.uv1, step(0.5h, _DetailUVSet2));
                        float2 duv2 = S2_LayerUV(baseDUV2, _DetailUVScale2, _DetailUVRotation2);
                        half3 dn2 = S2_SampleNormalTS(TEXTURE2D_ARGS(_DetailNormal2, sampler_DetailNormal2),
                                                       duv2, _DetailNormalContrast2);
                        n2 = S2_BlendNormalRNM(n2, dn2);
                    }

                    half3 albedo2 = S2_ColorAdjust(c2.rgb, _ColorBrightness2,
                                                   _ColorContrast2, _ColorSaturation2)
                                    * _ColorTint2.rgb;
                    half  ao2 = lerp(_AOLevels2.x, _AOLevels2.y, o2.r);
                    half  rough2 = saturate(o2.g * _RoughnessBrightness2);
                    half  metal2 = o2.b * _Metallic2;

                    albedo   = lerp(albedo, albedo2, mask2);
                    normalTS = normalize(lerp(normalTS, n2, mask2));
                    ao       = lerp(ao, ao2, mask2);
                    rough    = lerp(rough, rough2, mask2);
                    metal    = lerp(metal, metal2, mask2);
                }

                // ---- Layer 3 (gated by _ENABLE_LAYER_3) ----
                if (_ENABLE_LAYER_3 > 0.5h)
                {
                    half mask3 = saturate(input.vcolor.g);
                    if (mask3 > 0.001h)
                    {
                        half4 c3 = SAMPLE_TEXTURE2D(_BaseMap3, sampler_BaseMap3, uv3);
                        half4 o3 = SAMPLE_TEXTURE2D(_ORM3, sampler_ORM3, uv3);
                        half3 n3 = S2_SampleNormalTS(TEXTURE2D_ARGS(_NormalMap3, sampler_NormalMap3), uv3, _NormalContrast3);

                        if (_ENABLE_DETAIL_NORMAL > 0.5h)
                        {
                            float2 baseDUV3 = lerp(input.uv0, input.uv1, step(0.5h, _DetailUVSet3));
                            float2 duv3 = baseDUV3 * _DetailUVScale3.xy + _DetailUVScale3.zw;
                            half3 dn3 = S2_SampleNormalTS(TEXTURE2D_ARGS(_DetailNormal3, sampler_DetailNormal3),
                                                           duv3, _DetailNormalContrast3);
                            n3 = S2_BlendNormalRNM(n3, dn3);
                        }

                        half3 albedo3 = S2_ColorAdjust(c3.rgb, _ColorBrightness3,
                                                       _ColorContrast3, _ColorSaturation3)
                                        * _ColorTint3.rgb;
                        half  ao3    = lerp(_AOLevels3.x, _AOLevels3.y, o3.r);
                        half  rough3 = saturate(o3.g * _RoughnessBrightness3);
                        half  metal3 = o3.b * _Metallic3;

                        // Layer 3 channel-replace overrides.
                        albedo3  = lerp(albedo3, albedo, _ColorReplace3);
                        n3       = normalize(lerp(n3, normalTS, _NormalReplace3));
                        ao3      = lerp(ao3, ao, _AOReplace3);
                        rough3   = lerp(rough3, rough, _RoughnessReplace3);
                        metal3   = lerp(metal3, metal, _MetalnessReplace3);

                        albedo   = lerp(albedo, albedo3, mask3);
                        normalTS = normalize(lerp(normalTS, n3, mask3));
                        ao       = lerp(ao, ao3, mask3);
                        rough    = lerp(rough, rough3, mask3);
                        metal    = lerp(metal, metal3, mask3);
                    }
                }

                // ---- Shared color overlay (Tier 2 stub: writes albedo only) ----
                if (_ENABLE_SHARED_COLOR_OVERLAY > 0.5h)
                {
                    float2 baseOUV = lerp(input.uv0, input.uv1, step(0.5h, _OverlayUVSet));
                    float2 ouv = (baseOUV - _OverlayUVCenter.xy) * _OverlayUVScale.xy
                                 + _OverlayUVCenter.xy;
                    half3 ov = SAMPLE_TEXTURE2D(_SharedColorOverlay, sampler_SharedColorOverlay, ouv).rgb;
                    half oluma = dot(ov, half3(0.299h, 0.587h, 0.114h));
                    half upper = saturate((oluma - 0.5h) * 2.0h);
                    half lower = saturate((0.5h - oluma) * 2.0h);
                    albedo = lerp(albedo, albedo * (1.0h + (upper - lower)),
                                  saturate(_OverlayLayerStrengths.x));
                }

                // Per-instance tint via luma-preserving formula (matches
                // cs2_envblend 2026-05-17 fix). Direct multiply darkened
                // albedo by the tint magnitude; luma-preserving keeps
                // brightness intact while hue shifts toward the tint.
                {
                    half3 lumaW = half3(0.299h, 0.587h, 0.114h);
                    half3 tintColor = _InstanceTint.rgb;
                    half3 dW = abs(tintColor - half3(1.0h, 1.0h, 1.0h));
                    tintColor = lerp(tintColor, albedo, 1.0h - step(0.003h, dW.x + dW.y + dW.z));
                    half baseLuma = dot(albedo, lumaW);
                    half tintLuma = max(dot(tintColor, lumaW), 0.001h);
                    half3 tinted = tintColor * (baseLuma / tintLuma);
                    half tLuma = dot(tinted, lumaW);
                    tinted = lerp(half3(tLuma, tLuma, tLuma), tinted,
                                  max(_TintSaturation, 0.0h));
                    half amount = saturate(_AllowInstanceTint)
                                * saturate(_ModelTintAmount)
                                * saturate(_TintStrength);
                    albedo = lerp(albedo, tinted, amount);
                }

                // Alpha test.
                if (_ALPHA_TEST > 0.5h)
                    clip(c1.a - _AlphaCutoff);

                albedo = S2_RealtimeCompensateAlbedo(albedo);
                ao = S2_RealtimeCompensateAO(ao);

                // TBN + normal to world.
                float sgn = input.tangentWS.w;
                float3 bitangent = sgn * cross(input.normalWS.xyz, input.tangentWS.xyz);
                half3x3 tbn = half3x3(input.tangentWS.xyz, bitangent.xyz, input.normalWS.xyz);
                half3 normalWS = normalize(mul(normalTS, tbn));

                InputData inputData = (InputData)0;
                inputData.positionWS = input.positionWS;
                inputData.positionCS = input.positionCS;
                inputData.normalWS = normalWS;
                inputData.viewDirectionWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                inputData.shadowCoord = input.shadowCoord;
                inputData.fogCoord = InitializeInputDataFog(float4(input.positionWS, 1.0), input.fogFactor);
                inputData.bakedGI = S2_RealtimeCompensateBakedGI(
                    SAMPLE_GI(input.lightmapUV, input.vertexSH, normalWS));
                inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(input.positionCS);
                inputData.shadowMask = SAMPLE_SHADOWMASK(input.lightmapUV);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = albedo;
                surfaceData.specular = lerp(half3(0.04h, 0.04h, 0.04h), albedo, metal);
                surfaceData.metallic = metal;
                surfaceData.smoothness = 1.0h - rough;
                surfaceData.normalTS = normalTS;
                surfaceData.occlusion = ao;
                surfaceData.emission = S2_RealtimeCompensateEmission(half3(0,0,0), albedo);
                surfaceData.alpha = 1.0h;

                half4 color = UniversalFragmentPBR(inputData, surfaceData);
                color.rgb = MixFog(color.rgb, inputData.fogCoord);
                return color;
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ColorMask 0
            Cull [_CullMode]

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex shadowVert
            #pragma fragment shadowFrag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            float3 _LightDirection;
            float3 _LightPosition;

            struct ShadowAttr { float4 positionOS : POSITION; float3 normalOS : NORMAL; };
            struct ShadowVar  { float4 positionCS : SV_POSITION; };

            ShadowVar shadowVert(ShadowAttr i)
            {
                ShadowVar o;
                float3 wp = TransformObjectToWorld(i.positionOS.xyz);
                float3 wn = TransformObjectToWorldNormal(i.normalOS);
                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                float3 ld = normalize(_LightPosition - wp);
                #else
                float3 ld = _LightDirection;
                #endif
                o.positionCS = TransformWorldToHClip(ApplyShadowBias(wp, wn, ld));
                #if UNITY_REVERSED_Z
                o.positionCS.z = min(o.positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #else
                o.positionCS.z = max(o.positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #endif
                return o;
            }

            half4 shadowFrag(ShadowVar i) : SV_TARGET { return 0; }
            ENDHLSL
        }
    }
    CustomEditor "S2Bridge.S2BridgeShaderGUI"
}
