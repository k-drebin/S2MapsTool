// Source-native URP shader for CS2 decal / overlay materials. Models
// Adenex's M_A_CSGO2_Decals master (deferred-decal master in UE5), but
// targets URP and the decal MESH geometry that worldnodes produce —
// not URP Decal Projector volumes — because CS2 ships decals as quads
// inside the world-FBX. Underlying property identifiers stay
// Source-native (g_t…, g_v…, g_fl…, F_…) so the importer can write
// to them with the same code paths it uses for cs2_surface and
// cs2_blend; only the Inspector display names + grouping are
// professionalised.

Shader "S2Source/cs2_decal"
{
    Properties
    {
        [Header(Decal)]
        g_tColor1               ("Decal Color  (RGBA)", 2D) = "white" {}
        g_tNormalRoughness1     ("Decal Normal", 2D) = "bump" {}
        g_tORM1                 ("Decal Mask  (R AO  G Rough  B Metal)", 2D) = "white" {}
        g_tAmbientOcclusion1    ("Decal Ambient Occlusion", 2D) = "white" {}
        g_tMetalness1           ("Decal Metalness Map", 2D) = "black" {}
        [Toggle] F_SEPARATE_AO  ("Use Separate AO", Float) = 0
        [Toggle] F_SEPARATE_METALNESS ("Use Separate Metalness", Float) = 0
        g_tTranslucency         ("Translucency Mask  (R)", 2D) = "white" {}
        [Toggle] F_TRANSLUCENT_MASK ("Use Translucency Mask", Float) = 0
        g_flTranslucencyStrength ("Translucency Strength", Range(0,4)) = 1
        g_flTranslucencyContrast ("Translucency Contrast", Range(0,4)) = 1
        g_flTranslucencyBias     ("Translucency Bias", Range(-1,1)) = 0

        [Header(Sprite Sheet Animation)]
        [Toggle] F_TEXTURE_ANIMATION ("Animate Texture Atlas", Float) = 0
        g_vAnimationGrid           ("Atlas Grid  (cols  rows)", Vector) = (1,1,0,0)
        g_flAnimationNumCells      ("Active Cells", Range(1,256)) = 1
        g_flAnimationTimePerFrame  ("Seconds Per Frame", Range(0.001,1)) = 0.05
        g_flAnimationTimeOffset    ("Time Offset", Range(-10,10)) = 0
        g_flAnimationStartFrame    ("Start Frame", Range(0,255)) = 0
        g_vColorTint            ("Color Tint", Color) = (1,1,1,1)
        reflectivity1           ("Reflectivity (F0)", Color) = (0.04,0.04,0.04,0)

        [Header(Tint Mask)]
        g_tTintMask             ("Tint Mask", 2D) = "white" {}
        [Toggle] F_TINT_MASK    ("Enable Tint Mask", Float) = 0

        [Header(Self Illum)]
        g_tSelfIllumMask        ("Self Illum Mask", 2D) = "black" {}
        [Toggle] F_SELF_ILLUM   ("Enable Self Illum", Float) = 0
        g_vSelfIllumTint        ("Emissive Color", Color) = (1,1,1,1)
        g_flSelfIllumScale      ("Emissive Scale", Range(0,16)) = 1

        [Header(Vertex Color Tint)]
        [Toggle] F_PAINT_VERTEX_COLORS ("Use Vertex Colors", Float) = 0

        [Header(Opacity)]
        g_flOpacityScale        ("Opacity Scale", Range(0,2)) = 1
        [Toggle] F_ALPHA_TEST   ("Alpha Test", Float) = 0
        g_flAlphaTestReference  ("Alpha Cutoff", Range(0,1)) = 0.003

        [Header(Render)]
        [Enum(UnityEngine.Rendering.CullMode)] _CullMode ("Cull Mode", Float) = 0
        // Blend mode: 0 = Alpha, 1 = Additive
        // (caustics, light glints, sun flares — sample brightens the surface),
        // 2 = Multiply (default overlays/shadow decals).
        [Enum(Alpha,0, Additive,1, Multiply,2)] _DecalBlendMode ("Blend Mode", Float) = 2
        [HideInInspector] _SrcBlend ("Src Blend", Float) = 2
        [HideInInspector] _DstBlend ("Dst Blend", Float) = 0
        [HideInInspector] _ZWrite  ("ZWrite", Float) = 0

        [Header(Instance Tint)]
        g_vInstanceTint            ("Instance Tint", Color) = (1,1,1,1)
        [Toggle] g_flAllowInstanceTint ("Allow Instance Tint", Float) = 0

        [Space(20)]
        [Header(Advanced)]

        // Tint mask correction stack (Adenex Brightness/Contrast 1).
        // Pass-through defaults — only edit if the authored mask is bad.
        g_flTintMaskBrightness  ("Tint Mask Brightness", Range(-1,2)) = 0
        g_flTintMaskContrast    ("Tint Mask Contrast", Range(0,4)) = 1
        g_flTintAmount          ("Tint Amount", Range(0,1)) = 1
        g_flTintColorSaturation ("Tint Color Saturation", Range(0,1)) = 1

        // Emissive lift from albedo (signs/screens stay readable in unlit areas).
        g_flSelfIllumAlbedoFactor ("Emissive Albedo Factor", Range(0,1)) = 0
        g_flOverlayLightingFloor   ("Alpha Overlay Lighting Floor", Range(0,1)) = 0

        // Normal + scalars.
        g_flNormalStrength      ("Normal Strength", Range(0,4)) = 1
        [Toggle] F_FLIP_NORMAL  ("Flip Normal", Float) = 0
        g_flMetalness           ("Metalness", Range(0,1)) = 0
        g_flMetalnessForce      ("Force Metallic  (override Mask.B)", Range(0,1)) = 0
        g_flRoughnessStrength   ("Roughness Strength", Range(0,4)) = 1

        // Per-renderer tint shaping. 1.0 = pass-through. See
        // cs2_surface.shader for why 0.60/0.72 was wrong.
        g_flInstanceTintSaturation ("Instance Tint Saturation", Range(0,1)) = 1.0
        g_flInstanceTintStrength   ("Instance Tint Strength", Range(0,1)) = 1.0
        g_flInstanceTintDarkAmountScale ("Dark Instance Tint Amount Scale", Range(0,1)) = 0.6
        g_flInstanceTintBrightAmountScale ("Bright Instance Tint Amount Scale", Range(0,1)) = 0.45
    }

    SubShader
    {
        // Transparent-50 so decals draw after opaque world but before
        // regular transparency (matches the old S2Next/Decal placement
        // and Adenex's deferred-decal blend slot).
        Tags
        {
            "RenderType" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Transparent-50"
            "DisableBatching" = "True"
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

        CBUFFER_START(UnityPerMaterial)
            float4 g_tColor1_ST;
            half4  g_vColorTint;
            half4  reflectivity1;
            half4  g_vInstanceTint;
            half   g_flMetalness;
            half   g_flMetalnessForce;
            half   F_SEPARATE_AO;
            half   F_SEPARATE_METALNESS;
            half   g_flNormalStrength;
            half   F_FLIP_NORMAL;
            half   g_flRoughnessStrength;
            half   g_flAllowInstanceTint;
            half   F_ALPHA_TEST;
            half   g_flAlphaTestReference;
            half   g_flOpacityScale;
            half   F_TRANSLUCENT_MASK;
            half   g_flTranslucencyStrength;
            half   g_flTranslucencyContrast;
            half   g_flTranslucencyBias;
            half   F_TEXTURE_ANIMATION;
            float4 g_vAnimationGrid;
            float  g_flAnimationNumCells;
            float  g_flAnimationTimePerFrame;
            float  g_flAnimationTimeOffset;
            float  g_flAnimationStartFrame;
            half   F_TINT_MASK;
            half   g_flTintMaskBrightness;
            half   g_flTintMaskContrast;
            half   g_flTintAmount;
            half   g_flTintColorSaturation;
            half   F_SELF_ILLUM;
            half4  g_vSelfIllumTint;
            half   g_flSelfIllumScale;
            half   g_flSelfIllumAlbedoFactor;
            half   g_flOverlayLightingFloor;
            half   F_PAINT_VERTEX_COLORS;
            half   _DecalBlendMode;
            half   g_flInstanceTintSaturation;
            half   g_flInstanceTintStrength;
            half   g_flInstanceTintDarkAmountScale;
            half   g_flInstanceTintBrightAmountScale;
        CBUFFER_END

        // Reconstruct Z from XY so a strength multiplier on a tangent-space
        // normal stays unit-length.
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

        // CheapContrast equivalent — same shape Adenex uses inside the
        // tint-mask correction stack.
        half S2_CheapContrast(half value, half contrast)
        {
            return saturate((value - 0.5h) * contrast + 0.5h);
        }

        // Adenex's MF_ColorCorrection-style desaturate toward luma.
        half3 S2_Desaturate(half3 color, half saturation)
        {
            half luma = dot(color, half3(0.299h, 0.587h, 0.114h));
            // Adenex spec: allow supersaturation by clamping >=0 only.
            return lerp(half3(luma, luma, luma), color, max(saturation, 0.0h));
        }

        // CS2 sprite-sheet atlas (csgo_static_overlay caustics, animated
        // smoke decals). Picks current frame from time + per-frame, computes
        // (col, row) inside the grid, and remaps the input UV into that cell.
        float2 S2_AtlasUV(float2 uv)
        {
            if (F_TEXTURE_ANIMATION < 0.5h)
                return uv;

            float cols = max(1.0, g_vAnimationGrid.x);
            float rows = max(1.0, g_vAnimationGrid.y);
            float numCells = max(1.0, g_flAnimationNumCells);
            float framesPerSec = 1.0 / max(0.0001, g_flAnimationTimePerFrame);
            float t = (_Time.y + g_flAnimationTimeOffset) * framesPerSec
                    + g_flAnimationStartFrame;
            float frame = floor(fmod(t, numCells));
            float col   = fmod(frame, cols);
            float row   = floor(frame / cols);
            // Source 2 atlases are top-row-first — flip V row index so frame 0
            // sits at the visual top of the grid.
            row = (rows - 1.0) - row;
            float2 cell = float2(1.0 / cols, 1.0 / rows);
            return frac(uv) * cell + float2(col, row) * cell;
        }

        // Per-renderer tint shaping — matches cs2_surface so the same
        // S2MaterialFactory tint-shaping defaults apply uniformly across
        // surface/blend/decal materials.
        half3 S2_ShapeInstanceTint(half3 tint)
        {
            half luma = dot(tint, half3(0.299h, 0.587h, 0.114h));
            half3 desat = lerp(half3(luma, luma, luma), tint, max(g_flInstanceTintSaturation, 0.0h));
            return lerp(half3(1, 1, 1), desat, saturate(g_flInstanceTintStrength));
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
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }
            Blend [_SrcBlend] [_DstBlend]
            ZWrite [_ZWrite]
            Cull [_CullMode]
            // Polygon offset toward the camera so a co-planar decal mesh
            // doesn't z-fight with the wall/floor it's sat on top of.
            Offset -1, -1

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
                half   fogFactor   : TEXCOORD6;
                float4 shadowCoord : TEXCOORD7;
                half4  vertexColor : COLOR;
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
                output.vertexColor = input.color;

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

                // Atlas UV — when F_TEXTURE_ANIMATION is on this remaps the UV
                // into the current animation cell so all texture samples (color,
                // mask, normal, ORM, illum) come from the same frame.
                float2 uv = S2_AtlasUV(input.uv);

                // Decal RGBA — alpha is opacity (T_Decal in Adenex).
                half4 base = SAMPLE_TEXTURE2D(g_tColor1, samplerg_tColor1, uv);
                half3 albedo = base.rgb;

                // Tint mask correction stack: brightness offset → contrast
                // around 0.5. Mirrors Adenex's "Tint Mask Brightness 1 /
                // Contrast 1" parameters on M_A_CSGO2_Decals.
                half tintMaskRaw = SAMPLE_TEXTURE2D(g_tTintMask, samplerg_tColor1, uv).r;
                half tintMask = S2_CheapContrast(saturate(tintMaskRaw + g_flTintMaskBrightness),
                                                 g_flTintMaskContrast);
                half tintMaskGate = lerp(1.0h, tintMask, saturate(F_TINT_MASK));

                // Tint color shaped by amount + saturation, gated by mask.
                half3 modelTint = S2_Desaturate(g_vColorTint.rgb, g_flTintColorSaturation);
                half3 tintMul = lerp(half3(1, 1, 1), modelTint, saturate(g_flTintAmount) * tintMaskGate);
                albedo *= tintMul;

                // Vertex color tint (Adenex "Paint Vertex Colors" switch).
                // Some imported Source decal meshes carry black/missing vertex
                // color data; treat that as neutral so painted decals do not
                // collapse to black while preserving real non-black paint.
                half vertexColorLuma = dot(input.vertexColor.rgb, half3(0.299h, 0.587h, 0.114h));
                half3 safeVertexColor = lerp(half3(1, 1, 1), input.vertexColor.rgb, step(0.015h, vertexColorLuma));
                albedo *= lerp(half3(1, 1, 1), safeVertexColor, saturate(F_PAINT_VERTEX_COLORS));

                // Per-instance tint via luma-preserving SharedMaterialTint
                // (matches cs2_envblend 2026-05-17 fix). Direct multiply
                // darkened albedo by the tint magnitude. Luma-preserving
                // keeps brightness intact while hue shifts toward the tint.
                {
                    half3 lumaW = half3(0.299h, 0.587h, 0.114h);
                    half3 tintColor = g_vInstanceTint.rgb;
                    half3 dW = abs(tintColor - half3(1.0h, 1.0h, 1.0h));
                    tintColor = lerp(tintColor, albedo, 1.0h - step(0.003h, dW.x + dW.y + dW.z));
                    half baseLuma = dot(albedo, lumaW);
                    half tintLuma = max(dot(tintColor, lumaW), 0.001h);
                    half3 tinted = tintColor * (baseLuma / tintLuma);
                    half tLuma = dot(tinted, lumaW);
                    tinted = lerp(half3(tLuma, tLuma, tLuma), tinted,
                                  max(g_flInstanceTintSaturation, 0.0h));
                    half amount = saturate(g_flAllowInstanceTint)
                        * saturate(g_flInstanceTintStrength)
                        * S2_InstanceTintAmountScale(g_vInstanceTint.rgb);
                    albedo = lerp(albedo, tinted, amount);
                }

                // Opacity. CS2 csgo_static_overlay decals carry the silhouette
                // mask in a separate TextureTranslucency texture, NOT in the
                // color texture's alpha. When F_TRANSLUCENT_MASK is on, sample
                // the mask's red channel as the authoritative opacity. Falls
                // back to base.a for decals authored with embedded alpha.
                // Translucency Bias / Contrast / Strength let the artist
                // dial the mask shape: bias offsets the mid-gray, contrast
                // sharpens the edge, strength scales the final opacity.
                half decalAlpha = (F_TRANSLUCENT_MASK > 0.5h)
                    ? SAMPLE_TEXTURE2D(g_tTranslucency, samplerg_tColor1, uv).r
                    : base.a;
                decalAlpha = saturate(decalAlpha + g_flTranslucencyBias);
                decalAlpha = S2_CheapContrast(decalAlpha, g_flTranslucencyContrast);
                decalAlpha = saturate(decalAlpha * g_flTranslucencyStrength);
                // g_vColorTint.a is NOT an opacity multiplier in CS2 — Source 2
                // authors decals as (1,1,1,0) where the 4th component is a
                // control flag, not alpha. Including it here zeroed every
                // opacity slider. Tint affects RGB only.
                half opacity = decalAlpha * g_flOpacityScale;
                if (F_ALPHA_TEST > 0.5h)
                    clip(opacity - g_flAlphaTestReference);

                // ORM (R=AO, G=Roughness, B=Metallic).
                half4 orm = SAMPLE_TEXTURE2D(g_tORM1, samplerg_tORM1, uv);
                half ao = orm.r;
                if (F_SEPARATE_AO > 0.5h)
                    ao = SAMPLE_TEXTURE2D(g_tAmbientOcclusion1, samplerg_tORM1, uv).r;
                half roughness = S2_RoughnessStrength(orm.g, g_flRoughnessStrength);
                half smoothness = 1.0h - roughness;
                half metalness = orm.b;
                if (F_SEPARATE_METALNESS > 0.5h)
                    metalness = SAMPLE_TEXTURE2D(g_tMetalness1, samplerg_tORM1, uv).r;
                half metalnessScalar = (F_SEPARATE_METALNESS > 0.5h && g_flMetalness <= 0.0h) ? 1.0h : g_flMetalness;
                half metallic = saturate(max(metalness * metalnessScalar, g_flMetalnessForce));

                // Reflectivity F0 (per-layer override).
                half3 specColor = lerp(reflectivity1.rgb, albedo, metallic);
                if (length(reflectivity1.rgb) < 0.002h)
                    specColor = lerp(half3(0.04h, 0.04h, 0.04h), albedo, metallic);

                // Tangent-space normal with optional flip and strength.
                half3 normalTS = UnpackNormal(SAMPLE_TEXTURE2D(g_tNormalRoughness1, samplerg_tNormalRoughness1, uv));
                if (F_FLIP_NORMAL > 0.5h)
                    normalTS.xy = -normalTS.xy;
                normalTS = S2_NormalStrength(normalTS, g_flNormalStrength);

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

                // Emissive: Albedo Factor lifts a portion of the lit albedo
                // into emission so emissive decals (signs, screens) remain
                // visible in unlit areas.
                half3 emission = half3(0, 0, 0);
                if (F_SELF_ILLUM > 0.5h)
                {
                    half3 illumMask = SAMPLE_TEXTURE2D(g_tSelfIllumMask, samplerg_tColor1, uv).rgb;
                    emission = illumMask * g_vSelfIllumTint.rgb * g_flSelfIllumScale;
                    emission += albedo * saturate(g_flSelfIllumAlbedoFactor);
                }
                ao = S2_RealtimeCompensateAO(ao);
                emission = S2_RealtimeCompensateEmission(emission, albedo);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = albedo;
                surfaceData.specular = specColor;
                surfaceData.metallic = metallic;
                surfaceData.smoothness = smoothness;
                surfaceData.normalTS = normalTS;
                surfaceData.occlusion = ao;
                surfaceData.emission = emission;
                surfaceData.alpha = saturate(opacity);

                half4 color = UniversalFragmentPBR(inputData, surfaceData);
                color.rgb = MixFog(color.rgb, inputData.fogCoord);

                // Source static-overlay art commonly authors an albedo fill
                // without enabling the masked self-illum feature. Keep those
                // decals lit, but stop their RGB from collapsing toward black
                // in Unity's low indirect light. This is a floor, not added
                // emission, so normally lit pixels and authored alpha remain
                // unchanged. Multiply decals deliberately bypass this path.
                if (_DecalBlendMode < 0.5h && F_SELF_ILLUM < 0.5h)
                {
                    half overlayLightingFloor = saturate(g_flOverlayLightingFloor);
                    color.rgb = max(color.rgb, saturate(albedo) * overlayLightingFloor);
                }

                if (_DecalBlendMode > 1.5h)
                {
                    color.rgb = lerp(half3(1, 1, 1), saturate(albedo), saturate(opacity));
                    color.a = 1.0h;
                }
                else
                {
                    color.a = saturate(opacity);
                }
                return color;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            ZWrite Off
            ColorMask RGBA
            Cull [_CullMode]

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            struct Attributes { float4 positionOS:POSITION; float3 normalOS:NORMAL; float2 texcoord:TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Varyings   { float4 positionCS:SV_POSITION; float2 uv:TEXCOORD0; half3 normalWS:TEXCOORD1; UNITY_VERTEX_INPUT_INSTANCE_ID };

            Varyings vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.uv = input.texcoord;
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                return output;
            }

            half4 frag(Varyings input) : SV_TARGET
            {
                if (F_ALPHA_TEST > 0.5h)
                {
                    float2 uv = S2_AtlasUV(input.uv);
                    half decalAlpha = (F_TRANSLUCENT_MASK > 0.5h)
                        ? SAMPLE_TEXTURE2D(g_tTranslucency, samplerg_tColor1, uv).r
                        : SAMPLE_TEXTURE2D(g_tColor1, samplerg_tColor1, uv).a;
                    decalAlpha = saturate(decalAlpha + g_flTranslucencyBias);
                    decalAlpha = saturate((decalAlpha - 0.5h) * g_flTranslucencyContrast + 0.5h);
                    decalAlpha = saturate(decalAlpha * g_flTranslucencyStrength);
                    half opacity = decalAlpha * g_flOpacityScale;
                    clip(opacity - g_flAlphaTestReference);
                }
                half3 n = normalize(input.normalWS);
                return half4(n * 0.5h + 0.5h, 1);
            }
            ENDHLSL
        }
    }

    // No ShadowCaster pass — decals shouldn't cast shadows.
    Fallback "Universal Render Pipeline/Unlit"
    CustomEditor "S2Bridge.S2BridgeShaderGUI"
}
