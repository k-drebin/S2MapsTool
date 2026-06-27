Shader "S2Source/cs2_foliage"
{
    // CS2 foliage: alpha-tested, two-sided, vertex-driven wind sway, cheap
    // back-light translucency for leaves. Wind mask comes from a vertex
    // color channel — 0 = anchor (trunk/root, no sway), 1 = full sway (leaf
    // tips). Authoring tools commonly use vertex.alpha for this; switch via
    // g_flWindMaskChannel (0=R 1=G 2=B 3=A).
    //
    // Property names follow Source-2 native conventions (g_t*, g_v*, g_fl*)
    // so S2MaterialFactory can pass values straight through without remap.
    Properties
    {
        [Header(Albedo)]
        g_tColor1               ("Base Color  (RGBA  with mask in A)", 2D) = "white" {}
        g_vColorTint            ("Color Tint",                          Color) = (1,1,1,1)
        g_flAlphaTestReference  ("Alpha Cutoff",                        Range(0,1))   = 0.5

        [Header(Material Tint)]
        g_flModelTintAmount     ("Model Tint Amount",                    Range(0,1))   = 1.0
        g_flTintColorPower      ("Tint Color Power",                     Range(0.01,4)) = 1.4
        g_flTintColorSaturation ("Tint Color Saturation",                Range(0,2))   = 1.0
        g_tTintMask             ("Tint Mask  (gates Model Tint)",        2D) = "white" {}
        [Toggle] F_TINT_MASK    ("Enable Tint Mask",                     Float) = 0

        [Header(Instance Tint)]
        g_vInstanceTint         ("Instance Tint",                        Color) = (1,1,1,1)
        [Toggle] g_flAllowInstanceTint ("Allow Instance Tint",           Float) = 0
        g_flInstanceTintDarkAmountScale   ("Dark Tint Amount Scale",     Range(0,1)) = 0.6
        g_flInstanceTintBrightAmountScale ("Bright Tint Amount Scale",   Range(0,1)) = 0.45

        [Header(Normal and Mask)]
        g_tNormalRoughness1     ("Normal",                              2D) = "bump"  {}
        g_flNormalStrength      ("Normal Strength",                     Range(0,4))   = 1.0
        g_tORM1                 ("Mask  (R AO  G Rough  B Metal)",      2D) = "white" {}
        g_tAmbientOcclusion1    ("Ambient Occlusion",                   2D) = "white" {}
        g_tMetalness1           ("Metalness Map",                       2D) = "black" {}
        [Toggle] F_SEPARATE_AO  ("Use Separate AO",                     Float) = 0
        [Toggle] F_SEPARATE_METALNESS ("Use Separate Metalness",        Float) = 0
        g_flMetalness           ("Metalness",                           Range(0,1))   = 0.0
        g_flRoughnessStrength   ("Roughness Strength",                  Range(0,4))   = 1.0

        [Header(Wind Sway)]
        [Toggle(F_ENABLE_WIND)] g_bEnableWind ("Enable Wind",           Float)        = 1
        // Calibrated for cinematic-camera framing — visible motion only on close
        // pulls, never the "every leaf is shivering" look. Range cap kept at 1
        // so per-material overrides can boost when needed.
        g_flWindStrength        ("Wind Strength",                       Range(0,1))   = 0.015
        g_flWindSpeed           ("Wind Speed",                          Range(0,4))   = 0.6
        g_flWindFrequency       ("Wind Frequency",                      Range(0,8))   = 0.6
        [ChannelToolbar] g_flWindMaskChannel ("Wind Mask Channel", Float) = 3

        [Header(Translucency)]
        g_flTranslucency        ("Back-light through Leaves",           Range(0,1))   = 0.30

        [Header(Render)]
        [Enum(UnityEngine.Rendering.CullMode)] _CullMode("Cull Mode",   Float)        = 0
    }

    SubShader
    {
        Tags { "RenderType"="TransparentCutout" "Queue"="AlphaTest" "RenderPipeline"="UniversalPipeline" }
        LOD 200

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForward" }
            Cull [_CullMode]

            HLSLPROGRAM
            #pragma vertex   FoliageVert
            #pragma fragment FoliageFrag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile _ _ADDITIONAL_LIGHTS _ADDITIONAL_LIGHTS_VERTEX
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
            // URP 17 reflection-probe keywords are now runtime if-checks
            // gated by sentinel macros. Declare them so blending+box
            // projection actually fire. See feedback_urp17_reflection_probe_keywords.
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_ATLAS
            #pragma multi_compile_fragment _ REFLECTION_PROBE_ROTATION
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile _ LIGHTMAP_ON
            #pragma multi_compile _ DIRLIGHTMAP_COMBINED
            #pragma shader_feature_local F_ENABLE_WIND

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.s2bridge/Shaders/S2Source/S2RealtimeCompensation.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 g_tColor1_ST;
                float4 g_vColorTint;
                float4 g_vInstanceTint;
                float  g_flAlphaTestReference;
                float  g_flModelTintAmount;
                float  g_flTintColorPower;
                float  g_flTintColorSaturation;
                float  F_TINT_MASK;
                float  g_flAllowInstanceTint;
                float  g_flInstanceTintDarkAmountScale;
                float  g_flInstanceTintBrightAmountScale;
                float  g_flNormalStrength;
                float  g_flMetalness;
                float  g_flRoughnessStrength;
                float  F_SEPARATE_AO;
                float  F_SEPARATE_METALNESS;
                float  g_flWindStrength;
                float  g_flWindSpeed;
                float  g_flWindFrequency;
                float  g_flWindMaskChannel;
                float  g_flTranslucency;
            CBUFFER_END

            TEXTURE2D(g_tColor1);            SAMPLER(sampler_g_tColor1);
            TEXTURE2D(g_tTintMask);
            TEXTURE2D(g_tNormalRoughness1);  SAMPLER(sampler_g_tNormalRoughness1);
            TEXTURE2D(g_tORM1);              SAMPLER(sampler_g_tORM1);
            TEXTURE2D(g_tAmbientOcclusion1);
            TEXTURE2D(g_tMetalness1);

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 uv         : TEXCOORD0;
                float2 lightmapUV : TEXCOORD1;
                float4 color      : COLOR;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                float4 tangentWS  : TEXCOORD2;
                float2 uv         : TEXCOORD3;
                DECLARE_LIGHTMAP_OR_SH(lightmapUV, vertexSH, 4);
            };

            float SelectChannel(float4 c, float idx)
            {
                if (idx < 0.5) return c.r;
                if (idx < 1.5) return c.g;
                if (idx < 2.5) return c.b;
                return c.a;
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

            half3 S2_FoliageTint(half3 baseColor, half3 tintColor, half tintAmount,
                                  half tintPower, half tintSaturation, half tintMask)
            {
                half3 dW = abs(tintColor - half3(1.0h, 1.0h, 1.0h));
                if (tintAmount <= 0.0h || (dW.x + dW.y + dW.z) < 0.003h)
                    return baseColor;

                half mask = saturate(tintMask);
                half3 lumaW = half3(0.299h, 0.587h, 0.114h);
                half baseLuma = dot(baseColor, lumaW);
                half tintLuma = max(dot(saturate(tintColor), lumaW), 0.001h);
                half tintSat = max(tintSaturation, 1.0h);
                half3 saturatedTint = saturate(lerp(half3(tintLuma, tintLuma, tintLuma), saturate(tintColor), tintSat));
                half power = lerp(1.0h, max(tintPower, 0.001h), 0.25h);
                saturatedTint = pow(max(saturatedTint, 0.0h), power);

                half3 multiplied = baseColor * saturatedTint;
                half3 colorized = saturatedTint * saturate(baseLuma + 0.20h);
                half highLuma = smoothstep(0.35h, 0.85h, baseLuma);
                half3 adjustedTint = lerp(multiplied, colorized, highLuma);
                return lerp(baseColor, saturate(adjustedTint), saturate(mask * tintAmount));
            }

            Varyings FoliageVert(Attributes IN)
            {
                Varyings OUT;

                // Phase-shifted sin sway, scaled by per-vertex wind mask.
                // Compiled out entirely when F_ENABLE_WIND is disabled, so
                // potato-PC users pay zero shader cost when wind is off.
                #ifdef F_ENABLE_WIND
                float t      = _Time.y * g_flWindSpeed;
                float phase  = dot(IN.positionOS.xyz, float3(0.7, 0.0, 0.3));
                float sway   = sin(phase * g_flWindFrequency + t) * g_flWindStrength;
                float maskW  = SelectChannel(IN.color, g_flWindMaskChannel);
                IN.positionOS.xyz += float3(sway, 0, sway * 0.5) * maskW;
                #endif

                VertexPositionInputs vp = GetVertexPositionInputs(IN.positionOS.xyz);
                VertexNormalInputs   vn = GetVertexNormalInputs(IN.normalOS, IN.tangentOS);
                OUT.positionCS = vp.positionCS;
                OUT.positionWS = vp.positionWS;
                OUT.normalWS   = vn.normalWS;
                OUT.tangentWS  = float4(vn.tangentWS, IN.tangentOS.w * GetOddNegativeScale());
                OUT.uv         = TRANSFORM_TEX(IN.uv, g_tColor1);
                OUTPUT_LIGHTMAP_UV(IN.lightmapUV, unity_LightmapST, OUT.lightmapUV);
                OUTPUT_SH(OUT.normalWS, OUT.vertexSH);
                return OUT;
            }

            half4 FoliageFrag(Varyings IN) : SV_Target
            {
                half4 baseSample = SAMPLE_TEXTURE2D(g_tColor1, sampler_g_tColor1, IN.uv);
                half tintMask = (F_TINT_MASK > 0.5h)
                    ? SAMPLE_TEXTURE2D(g_tTintMask, sampler_g_tColor1, IN.uv).r
                    : 1.0h;

                half3 albedoRgb = S2_FoliageTint(
                    baseSample.rgb, g_vColorTint.rgb, saturate(g_flModelTintAmount),
                    g_flTintColorPower, g_flTintColorSaturation, tintMask);

                half instanceAmount = saturate(g_flAllowInstanceTint)
                    * saturate(g_flModelTintAmount)
                    * S2_InstanceTintAmountScale(g_vInstanceTint.rgb);
                albedoRgb = S2_FoliageTint(
                    albedoRgb, g_vInstanceTint.rgb, instanceAmount,
                    g_flTintColorPower, g_flTintColorSaturation, tintMask);

                half4 albedo = half4(albedoRgb, baseSample.a);
                clip(albedo.a - g_flAlphaTestReference);

                half4 mask     = SAMPLE_TEXTURE2D(g_tORM1, sampler_g_tORM1, IN.uv);
                half3 normalTS = UnpackNormalScale(
                    SAMPLE_TEXTURE2D(g_tNormalRoughness1, sampler_g_tNormalRoughness1, IN.uv),
                    g_flNormalStrength);

                SurfaceData s = (SurfaceData)0;
                half3 compensatedAlbedo = S2_RealtimeCompensateAlbedo(albedo.rgb);
                half ao = mask.r;
                if (F_SEPARATE_AO > 0.5)
                    ao = SAMPLE_TEXTURE2D(g_tAmbientOcclusion1, sampler_g_tORM1, IN.uv).r;
                half metalness = mask.b;
                if (F_SEPARATE_METALNESS > 0.5)
                    metalness = SAMPLE_TEXTURE2D(g_tMetalness1, sampler_g_tORM1, IN.uv).r;
                half metalnessScalar = (F_SEPARATE_METALNESS > 0.5 && g_flMetalness <= 0.0) ? 1.0h : g_flMetalness;
                s.albedo     = compensatedAlbedo;
                s.metallic   = saturate(metalnessScalar * metalness);
                s.smoothness = 1.0 - mask.g * g_flRoughnessStrength;
                s.occlusion  = S2_RealtimeCompensateAO(ao);
                s.normalTS   = normalTS;
                s.alpha      = albedo.a;
                // Cheap leaf back-light: scale base by mask.b * translucency.
                s.emission   = S2_RealtimeCompensateEmission(
                    compensatedAlbedo * mask.b * g_flTranslucency * 0.25,
                    compensatedAlbedo);

                InputData inputData = (InputData)0;
                inputData.positionWS = IN.positionWS;
                float sgn = IN.tangentWS.w;
                float3 bitangent = sgn * cross(IN.normalWS, IN.tangentWS.xyz);
                inputData.normalWS = TransformTangentToWorld(s.normalTS,
                    half3x3(IN.tangentWS.xyz, bitangent, IN.normalWS));
                inputData.normalWS = NormalizeNormalPerPixel(inputData.normalWS);
                inputData.viewDirectionWS = SafeNormalize(GetWorldSpaceViewDir(IN.positionWS));
                inputData.shadowCoord     = TransformWorldToShadowCoord(IN.positionWS);
                inputData.bakedGI         = S2_RealtimeCompensateBakedGI(
                    SAMPLE_GI(IN.lightmapUV, IN.vertexSH, inputData.normalWS));
                inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(IN.positionCS);

                return UniversalFragmentPBR(inputData, s);
            }
            ENDHLSL
        }
    }
    FallBack "Universal Render Pipeline/Lit"
    CustomEditor "S2Bridge.S2BridgeShaderGUI"
}
