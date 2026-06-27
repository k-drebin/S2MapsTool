// Source-native URP blend shader. Two-layer PBR with vertex-paint +
// blend-modulation, mirroring Adenex's M_A_CSGO2_Surface master.
// Underlying property identifiers (g_t…, g_fl…, F_…) stay Source-native
// so the importer / pipeline still speak the same language; only the
// Inspector display names + grouping are professionalised.
// The "ADVANCED" group at the bottom collects calibrated knobs that
// look right out of the box — touching them changes the look.

Shader "S2Source/cs2_blend"
{
    Properties
    {
        [Header(Base Layer)]
        g_tColor1               ("Base Color", 2D) = "white" {}
        g_tNormalRoughness1     ("Base Normal", 2D) = "bump" {}
        g_tORM1                 ("Base Mask  (R AO  G Rough  B Metal)", 2D) = "white" {}
        g_tAmbientOcclusion1    ("Base Ambient Occlusion", 2D) = "white" {}
        g_tMetalness1           ("Base Metalness Map", 2D) = "black" {}
        g_vColorTint            ("Base Tint", Color) = (1,1,1,1)
        reflectivity1           ("Base Reflectivity (F0)", Color) = (0.04,0.04,0.04,0)

        [Header(Top Layer)]
        g_tColor2               ("Top Color", 2D) = "white" {}
        g_tNormalRoughness2     ("Top Normal", 2D) = "bump" {}
        g_tORM2                 ("Top Mask  (R AO  G Rough  B Metal)", 2D) = "white" {}
        g_tAmbientOcclusion2    ("Top Ambient Occlusion", 2D) = "white" {}
        g_tMetalness2           ("Top Metalness Map", 2D) = "black" {}
        g_vLayer2Tint           ("Top Tint", Color) = (1,1,1,1)
        reflectivity2           ("Top Reflectivity (F0)", Color) = (0.04,0.04,0.04,0)

        [Header(Layer Border Tint)]
        g_vLayerBorderTint      ("RGBA", Color) = (1,1,1,1)

        [Header(Blend)]
        g_tBlendModulation      ("Blend Mask", 2D) = "white" {}

        [Header(Tint Mask)]
        g_tTintMask             ("Tint Mask  (gates Base Tint)", 2D) = "white" {}
        [Toggle] F_TINT_MASK    ("Enable Tint Mask", Float) = 0

        [Header(Self Illum)]
        g_tSelfIllumMask        ("Self Illum Mask", 2D) = "black" {}
        [Toggle] F_SELF_ILLUM   ("Enable Self Illum", Float) = 0
        g_vSelfIllumTint        ("Self Illum Tint", Color) = (1,1,1,1)
        g_flSelfIllumScale      ("Self Illum Scale", Range(0,8)) = 1

        [Header(Detail Overlay)]
        g_tDetail               ("Detail Texture", 2D) = "white" {}
        [Toggle] F_DETAIL_TEXTURE ("Enable Detail", Float) = 0
        g_flDetailBlendFactor   ("Detail Blend", Range(0,4)) = 1
        g_vDetailTexCoordScale  ("Detail UV Scale", Vector) = (1,1,0,0)

        [Header(Opacity)]
        g_tTranslucency         ("Opacity Mask", 2D) = "white" {}
        [Toggle] F_ALPHA_TEST   ("Alpha Test", Float) = 0
        g_flAlphaTestReference  ("Alpha Cutoff", Range(0,1)) = 0.5

        [Header(Render)]
        [Enum(UnityEngine.Rendering.CullMode)] _CullMode ("Cull Mode", Float) = 2

        [Header(Per Renderer Tint)]
        g_vInstanceTint         ("Instance Tint", Color) = (1,1,1,1)
        [Toggle] g_flAllowInstanceTint ("Allow Instance Tint", Float) = 0

        [Space(20)]
        [Header(ADVANCED   Calibrated Defaults   Editing Will Change The Look)]

        // Functional toggles — technical, but kept editable since the
        // factory writes to them per-material.
        F_LAYERS                ("Layer Count  (0=Single  1=Two)", Float) = 1
        F_FANCY_BLENDING        ("Fancy Blending Mode  (0 / 1 / 2)", Float) = 0
        [Toggle] F_SEPARATE_AO  ("Use Separate AO", Float) = 0
        [Toggle] F_SEPARATE_METALNESS ("Use Separate Metalness", Float) = 0
        g_flUseVertexBlend      ("Use Vertex Paint", Float) = 1
        g_flVertexChannel       ("Vertex Paint Channel  (0=R 1=G 2=B 3=A)", Range(0,3)) = 0
        g_flFlipLayers          ("Flip Layers", Range(0,1)) = 0

        // Blend transition shape — the calibration we settled on after
        // dust2 testing. Re-tune at your own risk.
        g_flBlendSoftness       ("Blend Softness  (smoothstep half-width)", Range(0.01,0.5)) = 0.12
        g_flBlendModulateRContrast ("Mask R Contrast", Range(0.5,4)) = 2.0
        g_flBlendModulateGContrast ("Mask G Contrast", Range(0.5,4)) = 1.0
        g_flVertexPower         ("Vertex Paint Power  (exponent)", Range(0.1,4)) = 1.5

        // Border band-pass tint around the transition.
        g_flLayerBorderOffset   ("Border Offset", Range(-1,1)) = 0
        g_flLayerBorderSoftness ("Border Softness  (band width)", Range(0,1)) = 0.2
        g_flLayerBorderStrength ("Border Strength", Range(0,2)) = 0

        // Source texture transforms, packed by the importer from g_v*Scale
        // and g_v*Offset VMAT keys. Defaults are identity.
        _Layer1ScaleOffset      ("Base UV Scale (xy) and Offset (zw)", Vector) = (1,1,0,0)
        _Layer2ScaleOffset      ("Top UV Scale (xy) and Offset (zw)", Vector) = (1,1,0,0)
        _BlendMaskScaleOffset   ("Blend Mask UV Scale (xy) and Offset (zw)", Vector) = (1,1,0,0)

        // Per-layer scalars.
        g_flMetalness           ("Metalness", Range(0,1)) = 0
        g_flLayer1NormalStrength ("Base Normal Strength", Range(0,4)) = 1.5
        g_flLayer2NormalStrength ("Top Normal Strength", Range(0,4)) = 1.5
        g_fTextureNormalContrast1 ("Base Normal Contrast", Range(0,4)) = 1.35
        g_fTextureNormalContrast2 ("Top Normal Contrast", Range(0,4)) = 1.35
        g_flRoughnessStrength   ("Roughness Strength", Range(0,4)) = 1

        // Per-renderer tint shaping (matches the surface shader). 1.0 =
        // pass-through. See cs2_surface.shader for the rationale on the
        // earlier 0.60/0.72 calibration being applied to the wrong path.
        g_flTintSaturation      ("Instance Tint Saturation", Range(0,1)) = 1.0
        g_flTintStrength        ("Instance Tint Strength", Range(0,1)) = 1.0
        g_flInstanceTintDarkAmountScale ("Dark Instance Tint Amount Scale", Range(0,1)) = 0.6
        g_flInstanceTintBrightAmountScale ("Bright Instance Tint Amount Scale", Range(0,1)) = 0.45

        // Dead — kept declared so older .mat assets that still reference
        // them deserialize cleanly. Hidden so they don't pollute the UI.
        [HideInInspector] g_flBlendSharpness      ("g_flBlendSharpness (unused)", Range(0.1,16.0)) = 4.0
        [HideInInspector] g_flBevelBlendStrength  ("g_flBevelBlendStrength (unused)", Range(-4,4)) = 0
        [HideInInspector] g_flBevelBlendWidth     ("g_flBevelBlendWidth (unused)", Range(0,4)) = 0
        [HideInInspector] g_flBevelBlendSharpness ("g_flBevelBlendSharpness (unused)", Range(0.1,16.0)) = 4.0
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
        TEXTURE2D(g_tColor2);            SAMPLER(samplerg_tColor2);
        TEXTURE2D(g_tNormalRoughness2);  SAMPLER(samplerg_tNormalRoughness2);
        TEXTURE2D(g_tORM2);              SAMPLER(samplerg_tORM2);
        TEXTURE2D(g_tAmbientOcclusion2);
        TEXTURE2D(g_tMetalness2);
        TEXTURE2D(g_tBlendModulation);
        TEXTURE2D(g_tTranslucency);
        TEXTURE2D(g_tTintMask);
        TEXTURE2D(g_tSelfIllumMask);
        TEXTURE2D(g_tDetail);

        CBUFFER_START(UnityPerMaterial)
            float4 g_tColor1_ST;
            half4  g_vColorTint;
            half4  reflectivity1;
            half4  g_vLayer2Tint;
            half4  reflectivity2;
            half4  g_vLayerBorderTint;
            half4  g_vInstanceTint;
            half   g_flBlendSoftness;
            half   g_flBlendModulateRContrast;
            half   g_flBlendModulateGContrast;
            half   g_flVertexPower;
            half   g_flBlendSharpness;          // legacy, unused in blend math
            half   g_flBevelBlendStrength;      // legacy, unused in blend math
            half   g_flBevelBlendWidth;         // legacy, unused in blend math
            half   g_flBevelBlendSharpness;     // legacy, unused in blend math
            half   g_flLayerBorderOffset;
            half   g_flLayerBorderSoftness;
            half   g_flLayerBorderStrength;
            float4 _Layer1ScaleOffset;
            float4 _Layer2ScaleOffset;
            float4 _BlendMaskScaleOffset;
            half   g_flMetalness;
            half   g_flLayer1NormalStrength;
            half   g_flLayer2NormalStrength;
            half   g_fTextureNormalContrast1;
            half   g_fTextureNormalContrast2;
            half   g_flRoughnessStrength;
            half   F_LAYERS;
            half   F_FANCY_BLENDING;
            half   F_SEPARATE_AO;
            half   F_SEPARATE_METALNESS;
            half   g_flUseVertexBlend;
            half   g_flVertexChannel;
            half   g_flFlipLayers;
            half   g_flTintSaturation;
            half   g_flTintStrength;
            half   g_flInstanceTintDarkAmountScale;
            half   g_flInstanceTintBrightAmountScale;
            half   g_flAllowInstanceTint;
            // Alpha / cutout
            half   F_ALPHA_TEST;
            half   g_flAlphaTestReference;
            // Tint mask
            half   F_TINT_MASK;
            // Self-illum / emission
            half   F_SELF_ILLUM;
            half4  g_vSelfIllumTint;
            half   g_flSelfIllumScale;
            // Detail overlay
            half   F_DETAIL_TEXTURE;
            half   g_flDetailBlendFactor;
            float4 g_vDetailTexCoordScale;
        CBUFFER_END

        // ---- Blend helpers (Adenex-style, mirrors M_A_CSGO2_Surface) ----
        // No pow() sharpness, no bevel. Transition shape comes from smoothstep
        // half-width (BlendSoftness) plus CheapContrast on mask R/G channels.
        // Vertex paint influence controlled via VertexPower exponent.

        // Pick vertex paint channel per-material (Adenex Vertex Channel selector).
        // 0=R 1=G 2=B 3=A.
        half S2_VertexTop(half4 vertexColor)
        {
            half ch = floor(g_flVertexChannel + 0.5h);
            half picked = vertexColor.g;
            picked = (ch < 0.5h) ? vertexColor.r : picked;
            picked = (ch > 1.5h && ch < 2.5h) ? vertexColor.b : picked;
            picked = (ch > 2.5h) ? vertexColor.a : picked;
            // Flip layers toggle — invert paint so base/top swap roles.
            picked = lerp(saturate(picked), 1.0h - saturate(picked), step(0.5h, g_flFlipLayers));
            return saturate(picked);
        }

        // Desaturate + dampen per-instance tint before multiplying the albedo.
        // Saturation=1 keeps full color, 0 collapses to luma grayscale.
        // Strength lerps between white and (de)saturated tint for intensity control.
        half3 S2_ShapeInstanceTint(half3 tint)
        {
            half luma = dot(tint, half3(0.299h, 0.587h, 0.114h));
            half3 desat = lerp(half3(luma, luma, luma), tint, saturate(g_flTintSaturation));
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

        // Unreal-style CheapContrast: (x - 0.5) * contrast + 0.5, saturated.
        half S2_CheapContrast(half value, half contrast)
        {
            return saturate((value - 0.5h) * contrast + 0.5h);
        }

        // Scale vertex paint influence. VertexPower > 1 dampens, < 1 amplifies.
        // Matches Adenex "Vertex Power" + MaterialExpressionPower node.
        half S2_ApplyVertexPower(half value, half vertexPower)
        {
            return pow(saturate(value), max(vertexPower, 0.001h));
        }

        // Painted blend: trusts vertex paint when useVertexBlend=1, falls back to
        // (1 - mask.g) when paint isn't authored. Applies VertexPower curve.
        half S2_GetPaintedBlend(half vertexTop, half4 mask, half vertexWeight)
        {
            half fallback = 1.0h - saturate(mask.g);
            half paintedRaw = S2_ApplyVertexPower(vertexTop, g_flVertexPower);
            return lerp(fallback, paintedRaw, saturate(vertexWeight));
        }

        // Raw blend: CheapContrast on mask channels (Adenex-style), combine with
        // painted vertex, then smoothstep for the transition shape. No power curve.
        // Adenex's "Fancy blending 0/1/2" are separate scalars in his master - each
        // selects a different blend algorithm branch. Emulate per-mode here.
        half S2_ComputeRawBlend(half vertexTop, half4 mask, half vertexWeight, half fancyMode)
        {
            // Mode 0: pure mask-based blend, no vertex paint.
            if (fancyMode < 0.5h)
                return S2_CheapContrast(saturate(mask.g), g_flBlendModulateGContrast);

            half weight = saturate(vertexWeight);
            half painted = S2_GetPaintedBlend(vertexTop, mask, weight);

            // Contrast-shaped mask channels.
            half maskR = S2_CheapContrast(saturate(mask.r), g_flBlendModulateRContrast);
            half maskG = S2_CheapContrast(saturate(mask.g), g_flBlendModulateGContrast);

            if (fancyMode < 1.5h)
            {
                // Mode 1 still uses Source blend modulation: red controls edge
                // width/sharpness, green biases back toward the base layer.
                half width = max(maskR, 0.0005h);
                half shifted = saturate((painted - maskG) / width + 0.5h);
                return shifted;
            }

            // Mode 2: CS2's fancy blend - paint drives the direction, mask.r
            // modulates the transition width, mask.g sharply shifts the midpoint.
            half bias = maskG;
            half width = max(maskR, 0.0005h);
            half shifted = saturate((painted - bias) / width + 0.5h);
            return shifted;
        }

        // SmoothStep remap — softness is the half-width of the transition window.
        // Small softness = crisp edge, large = soft gradient. No pow().
        half S2_RemapBlend(half rawBlend, half softness, half unusedSharpness)
        {
            half halfW = max(softness, 0.01h);
            return smoothstep(0.5h - halfW, 0.5h + halfW, rawBlend);
        }

        // Border weight: narrow band-pass window around the transition.
        // Source authors LayerBorderStrength/Softness in a way that our
        // interpretation over-tints even "subtle" authored values. Heavy dampen:
        // band width capped to 6%, strength multiplier 0.18 — so authored
        // strength=0.5 produces barely-visible 9% peak tint, and authored 1.0
        // gives 18% peak tint. Per-material slider still available to override.
        half S2_BorderWeight(half blend, half offset, half softness, half strength, half fancyMode)
        {
            if (strength <= 0.0h || softness <= 0.0h || fancyMode <= 0.0h)
                return 0.0h;
            half center = saturate(0.5h + offset);
            half halfW = lerp(0.003h, 0.06h, saturate(softness));
            half minBorder = saturate(center - halfW);
            half maxBorder = saturate(center + halfW);
            half window = saturate(blend - minBorder) - saturate(blend - maxBorder);
            half peak = max(maxBorder - minBorder, 0.001h);
            window /= peak;
            return saturate(window * saturate(strength) * 0.18h);
        }

        // Bevel is unused in Adenex's master. Retain as inert helper so callers
        // don't need to change; always returns 0.
        half S2_BevelAccent(half rawBlend, half width, half strength, half sharpness, half fancyMode)
        {
            return 0.0h;
        }

        half3 S2_ApplyBorderTint(half3 albedo, half3 baseAlb, half3 layerAlb, half borderWeight, half fancyMode)
        {
            half amount = saturate(borderWeight);
            half3 tint = g_vLayerBorderTint.rgb;
            half3 simple = albedo * tint;
            half3 fancy = saturate(lerp(baseAlb, layerAlb, 0.5h) * tint * 1.05h);
            return lerp(albedo, lerp(simple, fancy, step(1.5h, fancyMode)), amount);
        }

        half3 S2_ApplyBevel(half3 albedo, half3 baseAlb, half3 layerAlb, half bevelWeight, half strength)
        {
            half amt = saturate(bevelWeight);
            half dir = strength < 0.0h ? 0.0h : 1.0h;
            half3 edgeLayer = lerp(baseAlb, layerAlb, dir);
            half3 midLayer = lerp(baseAlb, layerAlb, 0.5h);
            half3 accent = lerp(midLayer, edgeLayer, saturate(abs(strength) * 0.25h));
            accent *= g_vLayerBorderTint.rgb;
            accent *= 1.0h - saturate(-strength * 0.08h);
            accent = saturate(accent + saturate(strength * 0.06h));
            return lerp(albedo, accent, amt);
        }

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

        // Source 2 ships normal + roughness packed: RGB = normal, A = roughness.
        // But the Unity import pipeline splits roughness into the ORM G channel,
        // so g_tNormalRoughness* here is sampled as a plain normal (DXT5nm safe).
        half3 S2_SampleNormalTS(TEXTURE2D_PARAM(tex, samp), float2 uv, half strength, half contrast)
        {
            half4 s = SAMPLE_TEXTURE2D(tex, samp, uv);
            half3 nTS = UnpackNormal(s);
            nTS = normalize(lerp(half3(0.0h, 0.0h, 1.0h), nTS, max(contrast, 0.0h)));
            return S2_NormalStrength(nTS, strength);
        }

        // Reflectivity-based F0 for non-metals. Source 2 authors reflectivity
        // as per-layer specular color; blend between layers, then crossfade
        // against metallic workflow (fully-metal surfaces take albedo as F0).
        half3 S2_ReflectivityF0(half metallic, half3 albedo, half3 baseF0, half3 layerF0, half blend)
        {
            half3 dielectricF0 = lerp(baseF0, layerF0, blend);
            // Fall back to standard 0.04 if source reflectivity is effectively unset.
            half unsetWeight = step(length(dielectricF0), 0.002h);
            dielectricF0 = lerp(dielectricF0, half3(0.04h, 0.04h, 0.04h), unsetWeight);
            return lerp(dielectricF0, albedo, metallic);
        }
        ENDHLSL

        // =====================================================
        // ForwardLit — PBR lighting with Source-native blend
        // =====================================================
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

            // Force URP's specular workflow so reflectivity drives F0.
            #define _SPECULAR_SETUP 1

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 texcoord   : TEXCOORD0;
                float2 lightmapUV : TEXCOORD1;
                float4 color      : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv         : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                half3  normalWS   : TEXCOORD2;
                half4  tangentWS  : TEXCOORD3;
                DECLARE_LIGHTMAP_OR_SH(lightmapUV, vertexSH, 4);
                #ifdef _ADDITIONAL_LIGHTS_VERTEX
                half3 vertexLighting : TEXCOORD5;
                #endif
                half   fogFactor  : TEXCOORD6;
                float4 shadowCoord: TEXCOORD7;
                float4 color      : COLOR;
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
                output.color = input.color;

                OUTPUT_LIGHTMAP_UV(input.lightmapUV, unity_LightmapST, output.lightmapUV);
                OUTPUT_SH(output.normalWS, output.vertexSH);

                #ifdef _ADDITIONAL_LIGHTS_VERTEX
                output.vertexLighting = VertexLighting(vpi.positionWS, vni.normalWS);
                #endif

                output.fogFactor = ComputeFogFactor(vpi.positionCS.z);
                output.shadowCoord = GetShadowCoord(vpi);
                return output;
            }

            half4 frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                float2 uv = input.uv;
                float2 uv1 = uv * _Layer1ScaleOffset.xy + _Layer1ScaleOffset.zw;
                float2 uv2 = uv * _Layer2ScaleOffset.xy + _Layer2ScaleOffset.zw;
                float2 maskUV = uv * _BlendMaskScaleOffset.xy + _BlendMaskScaleOffset.zw;
                half isLayered = step(0.5h, F_LAYERS);

                // Layer 1 samples (always sampled).
                half4 base1     = SAMPLE_TEXTURE2D(g_tColor1, samplerg_tColor1, uv1);
                half4 orm1      = SAMPLE_TEXTURE2D(g_tORM1, samplerg_tORM1, uv1);
                half3 normalTS1 = S2_SampleNormalTS(TEXTURE2D_ARGS(g_tNormalRoughness1, samplerg_tNormalRoughness1), uv1, g_flLayer1NormalStrength, g_fTextureNormalContrast1);

                // Layer 2 samples (conditionally meaningful).
                half4 base2     = SAMPLE_TEXTURE2D(g_tColor2, samplerg_tColor2, uv2);
                half4 orm2      = SAMPLE_TEXTURE2D(g_tORM2, samplerg_tORM2, uv2);
                half3 normalTS2 = S2_SampleNormalTS(TEXTURE2D_ARGS(g_tNormalRoughness2, samplerg_tNormalRoughness2), uv2, g_flLayer2NormalStrength, g_fTextureNormalContrast2);

                // Blend mask.
                half4 mask = SAMPLE_TEXTURE2D(g_tBlendModulation, samplerg_tORM1, maskUV);

                // Opacity / alpha test — foliage, leaves, fences need clip before lighting.
                half opacity = base1.a;
                if (F_ALPHA_TEST > 0.5h || F_TINT_MASK > 0.5h || F_SELF_ILLUM > 0.5h)
                {
                    // Only sample translucency if any mask-using feature is active (saves texels).
                    half4 trans = SAMPLE_TEXTURE2D(g_tTranslucency, samplerg_tColor1, uv);
                    opacity *= trans.a;
                }
                if (F_ALPHA_TEST > 0.5h)
                    clip(opacity - g_flAlphaTestReference);

                // Tint mask — only apply g_vColorTint where the mask is bright.
                half3 tintedBase = base1.rgb;
                if (F_TINT_MASK > 0.5h)
                {
                    half tintMaskVal = SAMPLE_TEXTURE2D(g_tTintMask, samplerg_tColor1, uv).r;
                    tintedBase = lerp(base1.rgb, base1.rgb * g_vColorTint.rgb, tintMaskVal);
                }
                else
                {
                    tintedBase = base1.rgb * g_vColorTint.rgb;
                }

                // Detail overlay — multiplied into albedo.
                if (F_DETAIL_TEXTURE > 0.5h)
                {
                    half4 det = SAMPLE_TEXTURE2D(g_tDetail, samplerg_tColor1, uv * g_vDetailTexCoordScale.xy);
                    tintedBase *= lerp(half3(1,1,1), det.rgb * 2.0h, saturate(g_flDetailBlendFactor));
                }

                // Apply tints.
                half3 baseAlb  = tintedBase;
                half3 layerAlb = base2.rgb * g_vLayer2Tint.rgb;

                // Blend math — vertex paint × mask modulation → raw blend → softness/sharpness remap.
                half vertexTop = S2_VertexTop(input.color);
                half rawBlend = S2_ComputeRawBlend(vertexTop, mask, g_flUseVertexBlend, F_FANCY_BLENDING);
                half blend = S2_RemapBlend(rawBlend, g_flBlendSoftness, 0.0h);
                // Border is band-pass around the final smoothed blend.
                half borderW = S2_BorderWeight(blend, g_flLayerBorderOffset, g_flLayerBorderSoftness, g_flLayerBorderStrength, F_FANCY_BLENDING);
                half bevelW  = 0.0h;  // Adenex master does not use bevel.

                // If not layered, skip blend; use layer 1 directly.
                blend   *= isLayered;
                borderW *= isLayered;
                bevelW  *= isLayered;

                // Albedo composition.
                half3 albedo = lerp(baseAlb, layerAlb, blend);
                albedo = S2_ApplyBorderTint(albedo, baseAlb, layerAlb, borderW, F_FANCY_BLENDING);
                albedo = S2_ApplyBevel(albedo, baseAlb, layerAlb, bevelW, g_flBevelBlendStrength);
                // Shape the instance tint (desat + strength) before multiplying
                // so Source rendercolors don't wash the albedo.
                half3 shapedTint = S2_ShapeInstanceTint(g_vInstanceTint.rgb);
                half instanceAmount = saturate(g_flAllowInstanceTint)
                    * S2_InstanceTintAmountScale(g_vInstanceTint.rgb);
                albedo *= lerp(half3(1,1,1), shapedTint, instanceAmount);
                albedo = S2_RealtimeCompensateAlbedo(albedo);

                // Normals.
                half3 normalTS = normalize(lerp(normalTS1, normalTS2, blend));

                // ORM (R=AO, G=Roughness, B=Metallic).
                half4 orm = lerp(orm1, orm2, blend);
                if (F_SEPARATE_AO > 0.5h)
                {
                    half ao1 = SAMPLE_TEXTURE2D(g_tAmbientOcclusion1, samplerg_tORM1, uv1).r;
                    half ao2 = SAMPLE_TEXTURE2D(g_tAmbientOcclusion2, samplerg_tORM2, uv2).r;
                    orm.r = lerp(ao1, ao2, blend);
                }
                if (F_SEPARATE_METALNESS > 0.5h)
                {
                    half metal1 = SAMPLE_TEXTURE2D(g_tMetalness1, samplerg_tORM1, uv1).r;
                    half metal2 = SAMPLE_TEXTURE2D(g_tMetalness2, samplerg_tORM2, uv2).r;
                    orm.b = lerp(metal1, metal2, blend);
                }
                half ao = orm.r;
                ao = S2_RealtimeCompensateAO(ao);
                half roughness = S2_RoughnessStrength(orm.g, g_flRoughnessStrength);
                half smoothness = 1.0h - roughness;
                // Metalness: ORM.B × authored g_flMetalness scalar (Source 2 allows both).
                half metalnessScalar = (F_SEPARATE_METALNESS > 0.5h && g_flMetalness <= 0.0h) ? 1.0h : g_flMetalness;
                half metallic = saturate(orm.b * metalnessScalar);

                // Reflectivity-driven F0.
                half3 specColor = S2_ReflectivityF0(metallic, albedo, reflectivity1.rgb, reflectivity2.rgb, blend);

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

                // Self-illum / emission from mask.
                half3 emission = half3(0, 0, 0);
                if (F_SELF_ILLUM > 0.5h)
                {
                    half3 illumMask = SAMPLE_TEXTURE2D(g_tSelfIllumMask, samplerg_tColor1, uv).rgb;
                    emission = illumMask * g_vSelfIllumTint.rgb * g_flSelfIllumScale;
                }
                emission = S2_RealtimeCompensateEmission(emission, albedo);

                // SurfaceData with specular workflow: specular = reflectivity F0.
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

        // =====================================================
        // ShadowCaster
        // =====================================================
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

        // =====================================================
        // DepthOnly
        // =====================================================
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

        // =====================================================
        // DepthNormals
        // =====================================================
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
