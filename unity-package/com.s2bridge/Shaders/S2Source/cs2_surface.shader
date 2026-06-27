// Source-native URP shader for single-layer CS2 materials — props, plain
// world surfaces, foliage. No blend math, no vertex paint, no border/bevel.
// Use S2Source/cs2_blend for layered materials. Underlying property
// identifiers (g_t…, g_fl…, F_…) stay Source-native so the importer
// keeps writing to the same names; only the Inspector display names +
// grouping are professionalised.

Shader "S2Source/cs2_surface"
{
    Properties
    {
        [Header(Surface)]
        g_tColor1               ("Base Color", 2D) = "white" {}
        g_tNormalRoughness1     ("Normal", 2D) = "bump" {}
        g_tORM1                 ("Mask  (R AO  G Rough  B Metal)", 2D) = "white" {}
        g_tAmbientOcclusion1    ("Ambient Occlusion", 2D) = "white" {}
        g_tMetalness1           ("Metalness Map", 2D) = "black" {}
        [Toggle] F_SEPARATE_AO  ("Use Separate AO", Float) = 0
        [Toggle] F_SEPARATE_METALNESS ("Use Separate Metalness", Float) = 0
        reflectivity1           ("Reflectivity (F0)", Color) = (0.04,0.04,0.04,0)

        // [Adenex Color Correction] - VMAT-driven, hidden from Inspector.
        // brightness/contrast/saturation/hue/tint chain runs only when
        // g_nColorCorrectionMode1 != 0; default 0 -> raw albedo.
        [HideInInspector] g_nColorCorrectionMode1    ("L1 Color Correction Mode", Float) = 0
        [HideInInspector] g_fTextureColorBrightness1 ("L1 Brightness", Range(0,4)) = 1
        [HideInInspector] g_fTextureColorContrast1   ("L1 Contrast",   Range(0,4)) = 1
        [HideInInspector] g_fTextureColorSaturation1 ("L1 Saturation", Range(0,4)) = 1
        [HideInInspector] g_flHueShift1              ("L1 Hue Shift",  Range(-1,1)) = 0
        [HideInInspector] g_vTextureColorTint1       ("L1 Texture Tint", Color)    = (1,1,1,1)

        [Header(Material Tint)]
        // Same tint-control surface as cs2_envblend. L2 values are exposed so
        // VMAT/imported materials serialize the same controls; this single-
        // layer shader only consumes the L1 path.
        g_vColorTint                ("Base Tint (L1)", Color)         = (1,1,1,1)
        g_vLayer2Tint               ("Top Tint (L2)",  Color)         = (1,1,1,1)
        g_flModelTintAmount         ("Model Tint Amount", Range(0,1)) = 1
        [Toggle] g_bModelTint1      ("Apply Model Tint L1", Float) = 1
        [Toggle] g_bModelTint2      ("Apply Model Tint L2", Float) = 1
        g_flTintColorPower          ("Tint Color Power", Range(0.1,4)) = 1.4
        g_flTintColorSaturation     ("Tint Color Saturation", Range(0,1)) = 0.5
        g_fTintMaskBrightness1      ("L1 Tint Mask Brightness", Range(0,4)) = 1
        g_fTintMaskContrast1        ("L1 Tint Mask Contrast",   Range(0,4)) = 1
        g_fTintMaskBrightness2      ("L2 Tint Mask Brightness", Range(0,4)) = 1
        g_fTintMaskContrast2        ("L2 Tint Mask Contrast",   Range(0,4)) = 1
        g_tTintMask                 ("Tint Mask (gates Model Tint)", 2D) = "white" {}
        [Toggle] F_TINT_MASK        ("Enable Tint Mask", Float) = 0
        [Toggle] F_MATERIAL_TINT    ("Enable Material Tint", Float) = 0

        [Header(Self Illum)]
        g_tSelfIllumMask        ("Self Illum Mask", 2D) = "black" {}
        [Toggle] F_SELF_ILLUM   ("Enable Self Illum", Float) = 0
        g_vSelfIllumTint        ("Self Illum Tint", Color) = (1,1,1,1)
        g_flSelfIllumScale      ("Self Illum Scale", Range(0,8)) = 1

        [Header(Detail Overlay)]
        g_tDetail               ("Detail Texture", 2D) = "white" {}
        [Toggle] F_DETAIL_TEXTURE ("Enable Detail", Float) = 0
        g_flDetailBlendFactor   ("Detail Blend", Range(0,4)) = 0
        g_vDetailTexCoordScale  ("Detail UV Scale", Vector) = (1,1,0,0)
        [HideInInspector] [Toggle] g_bUseSecondaryUvForDetailTexture ("Detail Uses Secondary UV", Float) = 0

        [Header(Decal Overlay)]
        g_tDecal1               ("Decal Overlay", 2D) = "white" {}
        [Toggle] F_DECAL_TEXTURE ("Enable Decal Overlay", Float) = 0
        [Enum(Alpha,1, Additive,2, Multiply,3)] F_DECAL_BLEND_MODE ("Decal Blend Mode", Float) = 3
        [HideInInspector] [Toggle] F_FORCE_UV2 ("Force Secondary UV", Float) = 0
        [HideInInspector] [Toggle] g_bUseSecondaryUvForDecal ("Decal Uses Secondary UV", Float) = 0
        [HideInInspector] [Toggle] g_bUseSecondaryUvForTintMask ("Tint Mask Uses Secondary UV", Float) = 0
        [HideInInspector] [Toggle] g_bUseSecondaryUvForAmbientOcclusion ("AO Uses Secondary UV", Float) = 0
        [HideInInspector] [Toggle] g_bUseSecondaryUvForSelfIllum ("Self Illum Uses Secondary UV", Float) = 0

        [Header(Opacity)]
        g_tTranslucency         ("Opacity Mask", 2D) = "white" {}
        [Toggle] F_ALPHA_TEST   ("Alpha Test", Float) = 0
        g_flAlphaTestReference  ("Alpha Cutoff", Range(0,1)) = 0.5

        [Header(Render)]
        [Enum(UnityEngine.Rendering.CullMode)] _CullMode ("Cull Mode", Float) = 2

        [Header(Instance Tint)]
        g_vInstanceTint         ("Instance Tint", Color) = (1,1,1,1)
        [Toggle] g_flAllowInstanceTint ("Allow Instance Tint", Float) = 0
        [Enum(Shared Luma Preserve,0, Shaped Multiply,1)] g_flSurfaceInstanceTintMode ("Surface Tint Mode", Float) = 0
        g_flTintSaturation      ("Instance Tint Saturation", Range(0,1)) = 1.0
        g_flTintStrength        ("Instance Tint Strength", Range(0,1)) = 1.0
        g_flInstanceTintDarkAmountScale ("Dark Instance Tint Amount Scale", Range(0,1)) = 0.6
        g_flInstanceTintBrightAmountScale ("Bright Instance Tint Amount Scale", Range(0,1)) = 0.45
        [Toggle] g_bUseVertexTint  ("Use Vertex Tint", Float) = 0

        [Space(20)]
        [Header(Advanced)]
        g_flMetalness           ("Metalness", Range(0,1)) = 0
        g_flNormalStrength      ("Normal Strength", Range(0,4)) = 1.5
        g_fTextureNormalContrast1 ("Normal Contrast", Range(0,4)) = 1.35
        g_flRoughnessStrength   ("Roughness Strength", Range(0,4)) = 1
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

        TEXTURE2D(g_tColor1);            SAMPLER(samplerg_tColor1);
        TEXTURE2D(g_tNormalRoughness1);  SAMPLER(samplerg_tNormalRoughness1);
        TEXTURE2D(g_tORM1);              SAMPLER(samplerg_tORM1);
        TEXTURE2D(g_tAmbientOcclusion1);
        TEXTURE2D(g_tMetalness1);
        TEXTURE2D(g_tTranslucency);
        TEXTURE2D(g_tTintMask);
        TEXTURE2D(g_tSelfIllumMask);
        TEXTURE2D(g_tDetail);
        TEXTURE2D(g_tDecal1);

        // Per-instance tint is supplied via per-material asset clones
        // (one cached .mat per (base, tint) pair created at import time),
        // so g_vInstanceTint / g_flAllowInstanceTint live INSIDE
        // UnityPerMaterial. Declaring them outside the CBUFFER while
        // still listed in Properties{} broke SRP Batcher compatibility
        // AND let the value bleed across batched draws on some URP
        // versions, so cloned materials silently sampled the same global
        // tint and the import looked unchanged.

        CBUFFER_START(UnityPerMaterial)
            half4  g_vInstanceTint;
            half   g_flAllowInstanceTint;
            float4 g_tColor1_ST;
            half4  g_vColorTint;
            half4  g_vLayer2Tint;
            half4  reflectivity1;
            half   g_flMetalness;
            half   g_flNormalStrength;
            half   g_fTextureNormalContrast1;
            half   g_flRoughnessStrength;
            half   F_SEPARATE_AO;
            half   F_SEPARATE_METALNESS;
            half   F_ALPHA_TEST;
            half   g_flAlphaTestReference;
            half   F_MATERIAL_TINT;
            half   F_TINT_MASK;
            half   F_SELF_ILLUM;
            half4  g_vSelfIllumTint;
            half   g_flSelfIllumScale;
            half   F_DETAIL_TEXTURE;
            half   g_flDetailBlendFactor;
            float4 g_vDetailTexCoordScale;
            half   F_DECAL_TEXTURE;
            half   F_DECAL_BLEND_MODE;
            half   F_FORCE_UV2;
            half   g_bUseSecondaryUvForDetailTexture;
            half   g_bUseSecondaryUvForDecal;
            half   g_bUseSecondaryUvForTintMask;
            half   g_bUseSecondaryUvForAmbientOcclusion;
            half   g_bUseSecondaryUvForSelfIllum;
            half   g_flSurfaceInstanceTintMode;
            half   g_flTintSaturation;
            half   g_flTintStrength;
            half   g_flInstanceTintDarkAmountScale;
            half   g_flInstanceTintBrightAmountScale;
            // Color-correction chain gate (CS2's g_nColorCorrectionMode1).
            half   g_nColorCorrectionMode1;
            half   g_fTextureColorBrightness1;
            half   g_fTextureColorContrast1;
            half   g_fTextureColorSaturation1;
            half   g_flHueShift1;
            half4  g_vTextureColorTint1;
            half   g_bUseVertexTint;
            // Adenex MF_SharedMaterialTint
            half   g_flModelTintAmount;
            half   g_bModelTint1;
            half   g_bModelTint2;
            half   g_flTintColorPower;
            half   g_flTintColorSaturation;
            half   g_fTintMaskBrightness1;
            half   g_fTintMaskContrast1;
            half   g_fTintMaskBrightness2;
            half   g_fTintMaskContrast2;
        CBUFFER_END

        half3 S2_NormalStrength(half3 normalTS, half strength)
        {
            normalTS.xy *= strength;
            normalTS.z = sqrt(saturate(1.0h - dot(normalTS.xy, normalTS.xy)));
            return normalize(normalTS);
        }

        half S2_RoughnessStrength(half value, half strength)
        {
            return saturate(0.5h + (value - 0.5h) * strength);
        }

        half3 S2_SampleNormalTS(TEXTURE2D_PARAM(tex, samp), float2 uv, half strength, half contrast)
        {
            half4 s = SAMPLE_TEXTURE2D(tex, samp, uv);
            half3 nTS = UnpackNormal(s);
            nTS = normalize(lerp(half3(0.0h, 0.0h, 1.0h), nTS, max(contrast, 0.0h)));
            return S2_NormalStrength(nTS, strength);
        }

        half3 S2_ReflectivityF0(half metallic, half3 albedo, half3 baseF0)
        {
            half unsetWeight = step(length(baseF0), 0.002h);
            half3 dielectricF0 = lerp(baseF0, half3(0.04h, 0.04h, 0.04h), unsetWeight);
            return lerp(dielectricF0, albedo, metallic);
        }

        half3 S2_ShapeInstanceTint(half3 tint)
        {
            half luma = dot(tint, half3(0.299h, 0.587h, 0.114h));
            half3 desat = lerp(half3(luma, luma, luma), tint, max(g_flTintSaturation, 0.0h));
            return lerp(half3(1, 1, 1), desat, saturate(g_flTintStrength));
        }

        half S2_InstanceTintAmountScale(half3 tint)
        {
            half luma = dot(saturate(tint), half3(0.299h, 0.587h, 0.114h));
            half darkRamp = smoothstep(0.05h, 0.35h, luma);
            half brightRamp = smoothstep(0.85h, 1.0h, luma);
            half darkScale = lerp(saturate(g_flInstanceTintDarkAmountScale), 1.0h, darkRamp);
            half brightScale = lerp(1.0h, saturate(g_flInstanceTintBrightAmountScale), brightRamp);
            return darkScale * brightScale;
        }

        // RGB <-> HSV helpers for hue shift. Sgorsten / Sam Hocevar branchless impls.
        half3 S2_RGBtoHSV(half3 c)
        {
            half4 K = half4(0.0h, -1.0h / 3.0h, 2.0h / 3.0h, -1.0h);
            half4 p = lerp(half4(c.bg, K.wz), half4(c.gb, K.xy), step(c.b, c.g));
            half4 q = lerp(half4(p.xyw, c.r), half4(c.r, p.yzx), step(p.x, c.r));
            half d = q.x - min(q.w, q.y);
            half e = 1.0e-4h;
            return half3(abs(q.z + (q.w - q.y) / (6.0h * d + e)), d / (q.x + e), q.x);
        }
        half3 S2_HSVtoRGB(half3 c)
        {
            half4 K = half4(1.0h, 2.0h / 3.0h, 1.0h / 3.0h, 3.0h);
            half3 p = abs(frac(c.xxx + K.xyz) * 6.0h - K.www);
            return c.z * lerp(K.xxx, saturate(p - K.xxx), c.y);
        }
        half3 S2_HueShift(half3 rgb, half shift)
        {
            half3 hsv = S2_RGBtoHSV(rgb);
            hsv.x = frac(hsv.x + shift);
            return S2_HSVtoRGB(hsv);
        }

        // Adenex MF_CS2_Brightness -> MF_CS2_Contrast -> MF_ColorCorrection.
        // Brightness multiplies, contrast pivots around 0.5, saturation
        // lerps to luma, hue rotates. Order matches MasterMaterial.
        half3 S2_ApplyColorAdjust(half3 c, half brightness, half contrast, half saturation, half hueShift)
        {
            c *= brightness;
            c = saturate((c - 0.5h) * contrast + 0.5h);
            half luma = dot(c, half3(0.299h, 0.587h, 0.114h));
            c = lerp(half3(luma, luma, luma), c, saturation);
            if (abs(hueShift) > 1e-4h)
                c = S2_HueShift(saturate(c), hueShift);
            return c;
        }

        // Adenex MF_SharedMaterialTint - luma-preserving tint with mask
        // brightness/contrast preprocessing, tint color power, tint color
        // saturation. tintAmount==0 returns base unchanged.
        half3 S2_SharedMaterialTint(half3 baseColor, half3 tintColor, half tintAmount,
                                    half tintPower, half tintSaturation,
                                    half tintMask, half maskBrightness, half maskContrast)
        {
            half3 dW = abs(tintColor - half3(1.0h, 1.0h, 1.0h));
            if (tintAmount <= 0.0h || (dW.x + dW.y + dW.z) < 0.003h)
                return baseColor;

            half mask = saturate(tintMask * maskBrightness);
            mask = saturate((mask - 0.5h) * maskContrast + 0.5h);
            half3 lumaW = half3(0.299h, 0.587h, 0.114h);
            half baseLuma = dot(baseColor, lumaW);
            half tintLuma = max(dot(tintColor, lumaW), 0.001h);
            half3 adjustedTint = tintColor * (baseLuma / tintLuma);
            adjustedTint = pow(max(adjustedTint, 0.0h), max(tintPower, 0.001h));
            half adjLuma = dot(adjustedTint, lumaW);
            // Adenex spec: allow supersaturation by clamping >=0 only.
            adjustedTint = lerp(half3(adjLuma, adjLuma, adjLuma), adjustedTint, max(tintSaturation, 0.0h));
            half blendFactor = saturate(mask * tintAmount);
            return lerp(baseColor, adjustedTint, blendFactor);
        }

        // Decode the per-vertex tint that blender_script.py packs into UV6/UV7:
        //   uv6.xy = (R, 1-G), uv7.xy = (B, A).
        // When the FBX doesn't carry UV6/UV7 at all (older export, or Unity
        // dropped the streams), Unity zero-fills both → naive decode produces
        // (0, 1, 0, 0) which would multiply albedo by green-only and turn
        // every surface dark. Detect that exact zero-zero case and fall back
        // to white. Authored data from Blender always writes default (1,0)/(1,1)
        // → that decodes to (1,1,1,1) regardless, so this guard only fires
        // when the streams are genuinely missing.
        half4 S2_DecodeVertexTint(float2 uv6, float2 uv7)
        {
            half eps = 1e-4h;
            half streamPresent = step(eps, abs(uv6.x) + abs(uv6.y)
                                          + abs(uv7.x) + abs(uv7.y));
            half4 decoded = saturate(half4(uv6.x, 1.0h - uv6.y, uv7.x, uv7.y));
            return lerp(half4(1, 1, 1, 1), decoded, streamPresent);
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
                float2 texcoord   : TEXCOORD0;
                float2 lightmapUV : TEXCOORD1;
                float2 vertTintUV6: TEXCOORD2;   // packed vertex tint R,1-G
                float2 vertTintUV7: TEXCOORD3;   // packed vertex tint B,A
                float2 sourceUV1  : TEXCOORD4;   // Source TEXCOORD_1 after bake-safe exports
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float2 sourceUV1  : TEXCOORD10;
                float3 positionWS : TEXCOORD1;
                half3  normalWS   : TEXCOORD2;
                half4  tangentWS  : TEXCOORD3;
                DECLARE_LIGHTMAP_OR_SH(lightmapUV, vertexSH, 4);
                #ifdef _ADDITIONAL_LIGHTS_VERTEX
                half3 vertexLighting : TEXCOORD5;
                #endif
                half   fogFactor  : TEXCOORD6;
                float4 shadowCoord: TEXCOORD7;
                float2 vertTintUV6: TEXCOORD8;
                float2 vertTintUV7: TEXCOORD9;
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
                output.sourceUV1 = (abs(input.sourceUV1.x) + abs(input.sourceUV1.y) > 1.0e-5)
                    ? input.sourceUV1
                    : input.lightmapUV;
                output.normalWS = vni.normalWS;
                real sign = input.tangentOS.w * GetOddNegativeScale();
                output.tangentWS = half4(vni.tangentWS.xyz, sign);

                OUTPUT_LIGHTMAP_UV(input.lightmapUV, unity_LightmapST, output.lightmapUV);
                OUTPUT_SH(output.normalWS, output.vertexSH);

                #ifdef _ADDITIONAL_LIGHTS_VERTEX
                output.vertexLighting = VertexLighting(vpi.positionWS, vni.normalWS);
                #endif

                output.fogFactor = ComputeFogFactor(vpi.positionCS.z);
                output.shadowCoord = GetShadowCoord(vpi);
                output.vertTintUV6 = input.vertTintUV6;
                output.vertTintUV7 = input.vertTintUV7;
                return output;
            }

            half4 frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                float2 uv = input.uv;
                float2 secondaryUV = input.sourceUV1;
                half forceSecondary = saturate(F_FORCE_UV2);

                half4 base   = SAMPLE_TEXTURE2D(g_tColor1, samplerg_tColor1, uv);
                half4 orm    = SAMPLE_TEXTURE2D(g_tORM1, samplerg_tORM1, uv);
                half3 normalTS = S2_SampleNormalTS(TEXTURE2D_ARGS(g_tNormalRoughness1, samplerg_tNormalRoughness1), uv, g_flNormalStrength, g_fTextureNormalContrast1);

                // Opacity: base.a × optional translucency texture alpha.
                half opacity = base.a;
                if (F_ALPHA_TEST > 0.5h || F_TINT_MASK > 0.5h)
                {
                    half4 trans = SAMPLE_TEXTURE2D(g_tTranslucency, samplerg_tColor1, uv);
                    opacity *= trans.a;
                }
                if (F_ALPHA_TEST > 0.5h)
                    clip(opacity - g_flAlphaTestReference);

                // Adenex Color Chain (M_A_CSGO2_Surface, see
                // cstool/forinferno.md sec 1 + sec 3 MF_ColorCorrection):
                //   base -> Brightness -> Contrast -> Saturation -> HueShift
                //         -> mul(g_vTextureColorTint.rgb)
                //         -> vertex-paint tint (UV6/UV7 decoded)
                //         -> SharedMaterialTint(model tint, ...)
                //
                // The chain is gated by g_nColorCorrectionMode1. CS2 VMATs
                // ship that as an int (0 / 1+); 0 -> raw albedo, !=0 ->
                // apply. The earlier alpha-channel gate was wrong: CS2
                // VMATs ship g_vTextureColorTint with alpha=0 because
                // alpha is unused, which silently disabled mode=1 tints
                // and could over-tint mode=0 materials when the gate was
                // removed. Driving the whole chain off the actual mode
                // matches what Adenex's master material does at the
                // static-switch level.
                half3 albedo = base.rgb;
                if (g_nColorCorrectionMode1 > 0.5h)
                {
                    albedo = S2_ApplyColorAdjust(albedo,
                                g_fTextureColorBrightness1,
                                g_fTextureColorContrast1,
                                g_fTextureColorSaturation1,
                                g_flHueShift1);
                    albedo *= g_vTextureColorTint1.rgb;
                }

                if (g_bUseVertexTint > 0.5h)
                {
                    half4 vtint = S2_DecodeVertexTint(input.vertTintUV6, input.vertTintUV7);
                    albedo = S2_SharedMaterialTint(
                        albedo, vtint.rgb, g_flModelTintAmount * saturate(g_bModelTint1),
                        g_flTintColorPower, g_flTintColorSaturation,
                        1.0h, g_fTintMaskBrightness1, g_fTintMaskContrast1);
                }

                // Adenex MF_SharedMaterialTint. tint mask = 1 when F_TINT_MASK off.
                float2 tintMaskUV = (g_bUseSecondaryUvForTintMask > 0.5h) ? secondaryUV : uv;
                half tintMaskVal = (F_TINT_MASK > 0.5h)
                    ? SAMPLE_TEXTURE2D(g_tTintMask, samplerg_tColor1, tintMaskUV).r
                    : 1.0h;
                half materialTintAmount = saturate(F_MATERIAL_TINT) * saturate(g_flModelTintAmount);
                albedo = S2_SharedMaterialTint(
                    albedo, g_vColorTint.rgb, materialTintAmount,
                    g_flTintColorPower, g_flTintColorSaturation,
                    tintMaskVal, g_fTintMaskBrightness1, g_fTintMaskContrast1);

                // Detail overlay.
                if (F_DETAIL_TEXTURE > 0.5h)
                {
                    float2 detailBaseUV = (forceSecondary > 0.5h || g_bUseSecondaryUvForDetailTexture > 0.5h)
                        ? secondaryUV
                        : uv;
                    half4 det = SAMPLE_TEXTURE2D(g_tDetail, samplerg_tColor1, detailBaseUV * g_vDetailTexCoordScale.xy);
                    albedo *= lerp(half3(1,1,1), det.rgb * 2.0h, saturate(g_flDetailBlendFactor));
                }

                if (F_DECAL_TEXTURE > 0.5h)
                {
                    float2 decalUV = (forceSecondary > 0.5h || g_bUseSecondaryUvForDecal > 0.5h)
                        ? secondaryUV
                        : uv;
                    half4 decal = SAMPLE_TEXTURE2D(g_tDecal1, samplerg_tColor1, decalUV);
                    half decalMask = saturate(decal.a);
                    half3 alphaBlend = lerp(albedo, decal.rgb, decalMask);
                    half3 additiveBlend = saturate(albedo + decal.rgb * decalMask);
                    half3 multiplyBlend = lerp(albedo, albedo * decal.rgb, decalMask);
                    half decalMode = F_DECAL_BLEND_MODE;
                    half secondaryDecal = saturate(max(forceSecondary, g_bUseSecondaryUvForDecal));
                    // D2/Mirage csgo_vertexlitgeneric materials serialize
                    // secondary-UV grime/paint overlays as F_DECAL_BLEND_MODE=1.
                    // In Source this behaves as a modulate overlay, not an
                    // alpha replacement. Keep alpha only for non-secondary
                    // decals that explicitly ask for mode 1.
                    half useAlpha = (decalMode > 0.5h && decalMode < 1.5h && secondaryDecal < 0.5h) ? 1.0h : 0.0h;
                    half useAdd = (decalMode > 1.5h && decalMode < 2.5h) ? 1.0h : 0.0h;
                    albedo = (useAdd > 0.5h)
                        ? additiveBlend
                        : ((useAlpha > 0.5h) ? alphaBlend : multiplyBlend);
                }

                // Per-instance vwnod/rendercolor tint. Dust2/Mirage surface
                // props need the cs2_blend-style shaped multiply path; other
                // maps use the luma-preserving shared tint response.
                half instanceTintMask = (F_TINT_MASK > 0.5h)
                    ? saturate((saturate(tintMaskVal * g_fTintMaskBrightness1) - 0.5h)
                               * g_fTintMaskContrast1 + 0.5h)
                    : 1.0h;
                half instanceAmount = saturate(g_flAllowInstanceTint)
                    * saturate(g_flModelTintAmount)
                    * saturate(g_bModelTint1)
                    * S2_InstanceTintAmountScale(g_vInstanceTint.rgb)
                    * instanceTintMask;
                half3 shapedInstanceTint = S2_ShapeInstanceTint(g_vInstanceTint.rgb);
                half3 multiplyTinted = albedo * lerp(half3(1,1,1), shapedInstanceTint, instanceAmount);
                half3 sharedTinted = S2_SharedMaterialTint(
                    albedo, g_vInstanceTint.rgb, instanceAmount * saturate(g_flTintStrength),
                    1.0h, max(g_flTintSaturation, 0.0h),
                    1.0h, 1.0h, 1.0h);
                albedo = (g_flSurfaceInstanceTintMode > 0.5h) ? multiplyTinted : sharedTinted;

                // ORM (R=AO, G=Roughness, B=Metallic).
                half ao = orm.r;
                float2 aoUV = (g_bUseSecondaryUvForAmbientOcclusion > 0.5h) ? secondaryUV : uv;
                if (F_SEPARATE_AO > 0.5h)
                    ao = SAMPLE_TEXTURE2D(g_tAmbientOcclusion1, samplerg_tORM1, aoUV).r;
                albedo = S2_RealtimeCompensateAlbedo(albedo);
                ao = S2_RealtimeCompensateAO(ao);
                half roughness = S2_RoughnessStrength(orm.g, g_flRoughnessStrength);
                half smoothness = 1.0h - roughness;
                half metalness = orm.b;
                if (F_SEPARATE_METALNESS > 0.5h)
                    metalness = SAMPLE_TEXTURE2D(g_tMetalness1, samplerg_tORM1, uv).r;
                half metalnessScalar = (F_SEPARATE_METALNESS > 0.5h && g_flMetalness <= 0.0h) ? 1.0h : g_flMetalness;
                half metallic = saturate(metalness * metalnessScalar);

                // Reflectivity F0.
                half3 specColor = S2_ReflectivityF0(metallic, albedo, reflectivity1.rgb);

                // TBN.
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
                #ifdef _ADDITIONAL_LIGHTS_VERTEX
                inputData.vertexLighting = input.vertexLighting;
                #endif

                // Self-illum / emission.
                half3 emission = half3(0, 0, 0);
                if (F_SELF_ILLUM > 0.5h)
                {
                    float2 selfIllumUV = (g_bUseSecondaryUvForSelfIllum > 0.5h) ? secondaryUV : uv;
                    half3 illumMask = SAMPLE_TEXTURE2D(g_tSelfIllumMask, samplerg_tColor1, selfIllumUV).rgb;
                    emission = illumMask * g_vSelfIllumTint.rgb * g_flSelfIllumScale;
                }
                emission = S2_RealtimeCompensateEmission(emission, albedo);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = albedo;
                surfaceData.specular = specColor;
                surfaceData.metallic = metallic;
                surfaceData.smoothness = smoothness;
                surfaceData.normalTS = normalTS;
                surfaceData.occlusion = ao;
                surfaceData.emission = emission;
                surfaceData.alpha = opacity;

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
            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull [_CullMode]

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            float3 _LightDirection;
            float3 _LightPosition;

            struct Attributes { float4 positionOS:POSITION; float3 normalOS:NORMAL; float2 texcoord:TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Varyings   { float4 positionCS:SV_POSITION; float2 uv:TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };

            Varyings vert(Attributes input)
            {
                Varyings output = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);

                float3 positionWS = TransformObjectToWorld(input.positionOS.xyz);
                float3 normalWS = TransformObjectToWorldNormal(input.normalOS);

                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                float3 lightDirectionWS = normalize(_LightPosition - positionWS);
                #else
                float3 lightDirectionWS = _LightDirection;
                #endif

                float4 positionCS = TransformWorldToHClip(ApplyShadowBias(positionWS, normalWS, lightDirectionWS));
                #if UNITY_REVERSED_Z
                positionCS.z = min(positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #else
                positionCS.z = max(positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #endif
                output.positionCS = positionCS;
                output.uv = input.texcoord;
                return output;
            }

            half4 frag(Varyings input) : SV_TARGET
            {
                if (F_ALPHA_TEST > 0.5h)
                {
                    half opacity = SAMPLE_TEXTURE2D(g_tColor1, samplerg_tColor1, input.uv).a
                                 * SAMPLE_TEXTURE2D(g_tTranslucency, samplerg_tColor1, input.uv).a;
                    clip(opacity - g_flAlphaTestReference);
                }
                return 0;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ZWrite On
            ColorMask 0
            Cull [_CullMode]

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            struct Attributes { float4 positionOS:POSITION; float2 texcoord:TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Varyings   { float4 positionCS:SV_POSITION; float2 uv:TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };

            Varyings vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.uv = input.texcoord;
                return output;
            }

            half4 frag(Varyings input) : SV_TARGET
            {
                if (F_ALPHA_TEST > 0.5h)
                {
                    half opacity = SAMPLE_TEXTURE2D(g_tColor1, samplerg_tColor1, input.uv).a
                                 * SAMPLE_TEXTURE2D(g_tTranslucency, samplerg_tColor1, input.uv).a;
                    clip(opacity - g_flAlphaTestReference);
                }
                return 0;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            ZWrite On
            Cull [_CullMode]

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            struct Attributes { float4 positionOS:POSITION; float3 normalOS:NORMAL; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Varyings   { float4 positionCS:SV_POSITION; half3 normalWS:TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };

            Varyings vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                return output;
            }

            half4 frag(Varyings input) : SV_TARGET
            {
                half3 n = normalize(input.normalWS);
                return half4(n * 0.5h + 0.5h, 1);
            }
            ENDHLSL
        }
    }

    FallBack Off
    CustomEditor "S2Bridge.S2BridgeShaderGUI"
}
