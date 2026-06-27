// =====================================================================
// S2Source/cs2_envblend
// =====================================================================
// Faithful Adenex csgo_environment_blend port. Targets the new CS2 maps
// (inferno, cache, anubis, ...).
//
// Spec sources (in order of priority):
//   - cstool/adenex_blend_formula.md (sec 3,4 = exact HLSL trace)
//   - cstool/forinferno.md (sec 1 = M_A_CSGO2_Surface parameter table,
//                           sec 3 = MF_ColorCorrection / MF_SharedMaterialTint)
//
// Distinct from cs2_blend on purpose:
//   - cs2_blend serves the OLDER families (csgo_simple_2way_blend,
//     csgo_lightmappedgeneric, multiblend) used by dust2 / mirage / etc.
//   - cs2_envblend is dedicated to csgo_environment_blend specifically.
//     No shared paths, no F_FANCY_BLENDING branching, no L3. Detail
//     albedo/detail-normal support is included because Adenex routes those
//     through secondary UVs on this same master material family.
//
// What this shader does (per Adenex graph trace):
//   1. Sample L1/L2 albedo + normal + ORM + height.
//   2. Per-layer color correction chain:
//        base -> Brightness -> Contrast -> Saturation -> HueShift
//             -> mul(g_vTextureColorTint.rgb)
//      Defaults are no-op (1.0 / 1.0 / 1.0 / 0 / white).
//   3. Height blend via S2_HeightLerp - the asymmetric-scale, vertex-
//      paint-biased softmax that Adenex's graph computes (formula doc
//      sec 4). Default no OneMinus: paint=1 -> Layer 2 wins.
//   4. UV1-driven detail albedo/detail-normal overlays when VMAT authors
//      g_tDetail*/g_tNormalDetail*.
//   5. Layer-border accent at the transition zone (gated by Strength).
//   6. Shared color overlay grunge/paint pass when VMAT authors
//      g_tSharedColorOverlay1.
//   7. Per-instance tint through the same luma-preserving tint function
//      (g_vInstanceTint, gated by g_flAllowInstanceTint). Material clones
//      bake unique values per mesh (S2Bridge.cs ApplyTintInner pattern).
//   8. URP standard PBR with reflectivity-driven F0 (CS2 stores F0 in
//      `reflectivity1/2` like cs2_blend already does).
//
// What this shader does NOT do (deferred until base case is correct):
//   - Layer 3 (most CS2 envblend mats are 2-layer; the few with L3 will
//     fall back to the L2 result).
//   - Wetness / snow / triplanar.

Shader "S2Source/cs2_envblend"
{
    Properties
    {
        [Header(Layers)]
        g_tColor1                  ("L1 Base Color",      2D)    = "white" {}
        g_tNormalRoughness1        ("L1 Normal",          2D)    = "bump"  {}
        g_tORM1                    ("L1 ORM  (R AO  G Rough  B Metal)", 2D) = "white" {}
        g_tHeight1                 ("L1 Height",          2D)    = "gray"  {}
        g_tColor2                  ("L2 Base Color",      2D)    = "white" {}
        g_tNormalRoughness2        ("L2 Normal",          2D)    = "bump"  {}
        g_tORM2                    ("L2 ORM",             2D)    = "white" {}
        g_tHeight2                 ("L2 Height",          2D)    = "gray"  {}
        // Adenex Complete Guide "Texture Masks" blend method (the doc's
        // 2nd listed blend control). Per-layer grayscale: Black = layer
        // hidden, White = layer fully visible. Default "white" = no-op
        // when VMAT doesn't author a mask. Binder aliases CS2's
        // g_tBlendModulation onto g_tMask1 via TextureAlias(). Hidden in
        // Inspector — VMAT-driven, not for manual tuning.
        [HideInInspector] g_tMask1 ("L1 Blend Mask",      2D)    = "white" {}
        [HideInInspector] g_tMask2 ("L2 Blend Mask",      2D)    = "white" {}

        [Header(Detail)]
        // Adenex MF_Detailing. Detail color uses neutral gray by default so
        // the common `detail * 2` multiply is a no-op when a layer omits the
        // texture. Detail UV set defaults to 1, matching Source 2 secondary
        // UV / Unity UV channel 1.
        g_tDetail1                 ("L1 Detail",          2D)    = "gray" {}
        g_tDetail2                 ("L2 Detail",          2D)    = "gray" {}
        g_tNormalDetail1           ("L1 Detail Normal",   2D)    = "bump" {}
        g_tNormalDetail2           ("L2 Detail Normal",   2D)    = "bump" {}
        [Toggle] F_DETAIL_TEXTURE  ("Enable Detail Color", Float) = 0
        [Toggle] F_DETAIL_NORMAL   ("Enable Detail Normal", Float) = 0
        g_flDetailBlendFactor1     ("L1 Detail Blend",    Range(0,4)) = 0
        g_flDetailBlendFactor2     ("L2 Detail Blend",    Range(0,4)) = 0
        g_fDetailTextureNormalContrast1 ("L1 Detail Normal Contrast", Range(0,4)) = 1
        g_fDetailTextureNormalContrast2 ("L2 Detail Normal Contrast", Range(0,4)) = 1
        g_nDetailUVSet1            ("L1 Detail UV Set",   Range(0,1)) = 1
        g_nDetailUVSet2            ("L2 Detail UV Set",   Range(0,1)) = 1
        _DetailUVScale1            ("L1 Detail Scale (xy) and Offset (zw)", Vector) = (1,1,0,0)
        _DetailUVScale2            ("L2 Detail Scale (xy) and Offset (zw)", Vector) = (1,1,0,0)
        g_flDetailTexCoordRotation1 ("L1 Detail Rotation", Range(-6.283,6.283)) = 0
        g_flDetailTexCoordRotation2 ("L2 Detail Rotation", Range(-6.283,6.283)) = 0

        // [Per Layer Color Correction] - Adenex M_A_CSGO2_Surface chain
        // (brightness -> contrast -> saturation -> hue -> tint). Driven
        // ENTIRELY from VMAT direct-bind; no manual tuning. Hidden so the
        // Inspector stays readable - VMATs author 12+ sliders per material
        // and they bury everything else. Data still binds normally; the
        // params just don't render. To debug a tint issue, use
        // `Tools/Verify S2 Bridge Tints`.
        [HideInInspector] g_nColorCorrectionMode1    ("L1 Color Correction Mode", Float) = 0
        [HideInInspector] g_nColorCorrectionMode2    ("L2 Color Correction Mode", Float) = 0
        [HideInInspector] g_fTextureColorBrightness1 ("L1 Brightness",   Range(0,4)) = 1
        [HideInInspector] g_fTextureColorContrast1   ("L1 Contrast",     Range(0,4)) = 1
        [HideInInspector] g_fTextureColorSaturation1 ("L1 Saturation",   Range(0,4)) = 1
        [HideInInspector] g_flHueShift1              ("L1 Hue Shift",    Range(-1,1)) = 0
        [HideInInspector] g_vTextureColorTint1       ("L1 Texture Tint", Color) = (1,1,1,1)
        [HideInInspector] g_fTextureColorBrightness2 ("L2 Brightness",   Range(0,4)) = 1
        [HideInInspector] g_fTextureColorContrast2   ("L2 Contrast",     Range(0,4)) = 1
        [HideInInspector] g_fTextureColorSaturation2 ("L2 Saturation",   Range(0,4)) = 1
        [HideInInspector] g_flHueShift2              ("L2 Hue Shift",    Range(-1,1)) = 0
        [HideInInspector] g_vTextureColorTint2       ("L2 Texture Tint", Color) = (1,1,1,1)

        [Header(Height Blend)]
        // Unity 6 visual parity baseline. The bridge also writes these values
        // during material import so existing serialized .mat files reset.
        g_flHeightMapScale1        ("Height Map Scale 1",     Range(0,8))   = 1
        g_flHeightMapScale2        ("Height Map Scale 2",     Range(0,8))   = 1
        g_flHeightMapZeroPoint1    ("Height Map Zero Point 1",Range(0,1))   = 0.5
        g_flHeightMapZeroPoint2    ("Height Map Zero Point 2",Range(0,1))   = 0.5
        g_flBlendSoftness          ("Blend Softness",         Range(0.001,1)) = 0.1
        // Import baseline for Inferno envblend parity. 0.8 keeps height bias
        // present without overpowering vertex paint on common wall/floor blends.
        g_flHeightBlendContrast    ("Height Blend Contrast", Range(0,20)) = 0.8
        g_flLayer1BlendSharpness   ("L1 Blend Sharpness",     Range(0.1,20))  = 2.5
        g_flLayer2BlendSharpness   ("L2 Blend Sharpness",     Range(0.1,20))  = 2.5
        g_flLayer2Visibility       ("Layer 2 Visibility",     Range(0,1))     = 1
        [Toggle] g_flUseVertexBlend ("Use Vertex Paint",       Float)          = 1
        g_flNoVertexBlendValue     ("No Vertex Paint Value",  Range(0,1))     = 0
        g_flVertexPower            ("Vertex Power",           Range(0.1,8))     = 2.2
        // 0=R 1=G 2=B 3=A. Adenex StaticComponentMaskParameter default is R.
        // [ChannelToolbar] renders an R/G/B/A button row (S2ChannelToolbarDrawer).
        [ChannelToolbar] g_flVertexChannel ("Vertex Channel", Float) = 0
        [Toggle] g_bInvertHeightBlend ("Invert Height Blend",  Float) = 1
        // Flip-layers uses g_fl prefix (not g_b) to match the heuristic at
        // S2MaterialBuilderV2.ApplyLayerFlipHeuristic, which writes into
        // g_flFlipLayers when a VMAT's layer_name_2 matches the material
        // basename better than layer_name_1.
        [Toggle] g_flFlipLayers       ("Flip Layers (swap base and top)", Float) = 0

        [Header(Advanced)]
        // Empirical multipliers applied after VMAT pass-through. Same
        // Dust 2 calibration pattern from project_cs2_blend3_fancy_blending:
        // defaults are 1.0 (no-op), tune visually against in-game, then
        // they apply universally to all envblend materials. Per
        // adenex_blend_formula.md sec 10, the spec values often produce
        // too-soft blends in Unity vs the in-game look.
        g_flHeightMapScale1Boost   ("Scale 1 Boost",        Range(0.1,8)) = 1
        g_flHeightMapScale2Boost   ("Scale 2 Boost",        Range(0.1,8)) = 1
        g_flBlendSoftnessBoost     ("Blend Softness Boost", Range(0.1,8)) = 1
        g_flVertexPowerBoost       ("Vertex Power Boost",   Range(0.1,8)) = 1
        [HideInInspector] _S2DebugView ("S2 Debug View", Range(0,5)) = 0

        [Header(Material Tint)]
        // Adenex's per-layer master-material tint (forinferno.md sec 3).
        // Separate from the color-correction chain tints above and from
        // the per-instance tint below. Applied AFTER color correction
        // and BEFORE the height-blend lerp - so each layer gets tinted
        // first, then they blend together. Defaults (white tints,
        // amount=1, power=1, sat=1, mask brightness/contrast=1) make
        // this an identity when a VMAT doesn't author the tint values.
        g_vColorTint                ("Base Tint (L1)", Color)         = (1,1,1,1)
        g_vLayer2Tint               ("Top Tint (L2)",  Color)         = (1,1,1,1)
        g_flModelTintAmount         ("Model Tint Amount", Range(0,1)) = 1
        [Toggle] g_bModelTint1      ("Apply Model Tint L1", Float) = 1
        [Toggle] g_bModelTint2      ("Apply Model Tint L2", Float) = 1
        // Tint shaping defaults reduced 2026-05-16 per user feedback:
        // tints were "too bright and vibrant, looks real odd." Power 1.4
        // pushes midtones darker (slight dim + more contrast). Saturation
        // 0.5 cuts vibrance in half - tinted result is closer to gray
        // than full chroma. Affects all four tint passes (texture, vertex,
        // material, instance) since they all route through these params.
        g_flTintColorPower          ("Tint Color Power", Range(0.1,4)) = 1.4
        g_flTintColorSaturation     ("Tint Color Saturation", Range(0,1)) = 0.5
        g_fTintMaskBrightness1      ("L1 Tint Mask Brightness", Range(0,4)) = 1
        g_fTintMaskContrast1        ("L1 Tint Mask Contrast",   Range(0,4)) = 1
        g_fTintMaskBrightness2      ("L2 Tint Mask Brightness", Range(0,4)) = 1
        g_fTintMaskContrast2        ("L2 Tint Mask Contrast",   Range(0,4)) = 1
        g_tTintMask                 ("Tint Mask (gates Model Tint)", 2D) = "white" {}
        [Toggle] F_TINT_MASK        ("Enable Tint Mask", Float) = 0
        // Adenex "Enable Material Tint" static switch (forinferno.md sec 1).
        // Default OFF: with the shader's white tint defaults, leaving this
        // on would desaturate every untinted material to grayscale (luma-
        // preserving formula collapses white tint to baseLuma gray).
        // Materials whose VMAT authors a real tint flip this to 1.
        [Toggle] F_MATERIAL_TINT    ("Enable Material Tint", Float) = 0

        [Header(Layer Border)]
        g_vLayerBorderTint         ("Border Tint",            Color) = (1,1,1,1)
        g_flLayerBorderOffset      ("Border Offset",          Range(-1,1)) = 0
        g_flLayerBorderSoftness    ("Border Softness",        Range(0.001,1)) = 0.2
        g_flLayerBorderStrength    ("Border Strength",        Range(0,2)) = 0

        [Header(Shared Color Overlay)]
        // MF_SharedColorOverlay. Inferno uses this for decal-like plaster,
        // brick, and stone grunge that is authored inside envblend VMATs
        // rather than as separate overlay meshes.
        [Toggle] F_SHARED_COLOR_OVERLAY ("Enable Shared Color Overlay", Float) = 0
        g_tSharedColorOverlay1      ("Shared Color Overlay", 2D) = "gray" {}
        g_nColorOverlayMode         ("Color Overlay Mode", Float) = 0
        g_nColorOverlayTintMask     ("Color Overlay Tint Mask", Float) = 0
        g_nColorOverlayUVSet        ("Color Overlay UV Set", Range(0,1)) = 1
        g_vOverlayTexCoordCenter    ("Overlay UV Center", Vector) = (0.5,0.5,0,0)
        g_vOverlayTexCoordScale     ("Overlay UV Scale", Vector) = (1,1,0,0)
        g_flOverlayBrightnessContrast ("Overlay Brightness Contrast", Range(0,4)) = 1
        g_flOverlayDarknessContrast   ("Overlay Darkness Contrast", Range(0,4)) = 1

        [Header(Parallax)]
        // CS2 in-game shows surface relief from the height textures that
        // Adenex's flat heightlerp does not produce (per cstool research,
        // his M_A_CSGO2_Surface has no parallax / POM / displacement).
        // This is a BumpOffset-style approximation: offset UV by the
        // height delta projected onto tangent-space view direction. Cheap
        // (one extra height tap each per layer), no tessellation, runs in
        // forward and shadow passes.
        [Toggle] F_PARALLAX        ("Enable Parallax", Float) = 1
        g_flParallaxStrength       ("Parallax Strength", Range(0,0.2)) = 0.04

        [Header(Instance Tint)]
        // Per-instance tint, baked into per-(base, tint) material clones
        // by S2Bridge.cs:GetOrCreateTintedMaterial. CBUFFER membership
        // is required so SRP Batcher reliably pairs per-material values
        // with the bound material; cs2_decal already follows this layout.
        g_vInstanceTint            ("Instance Tint",          Color) = (1,1,1,1)
        [Toggle] g_flAllowInstanceTint ("Allow Instance Tint",Float) = 0
        g_flTintSaturation         ("Instance Tint Saturation", Range(0,1)) = 1.0
        g_flTintStrength           ("Instance Tint Strength",   Range(0,1)) = 1.0
        g_flInstanceTintDarkAmountScale ("Dark Instance Tint Amount Scale", Range(0,1)) = 0.6
        g_flInstanceTintBrightAmountScale ("Bright Instance Tint Amount Scale", Range(0,1)) = 0.45
        [Toggle] g_bUseVertexTint  ("Use Vertex Tint", Float) = 0

        // Per-layer vertex-color mode (CS2 VMAT keys, undocumented in cstool).
        // Empirically: 0 or absent = default, 1 = alt channel, 2 = "primary
        // layer" marker on materials where the conventional ordering is
        // inverted. Bound from VMAT; shader logic TBD pending RE. Data slot
        // only - the binder writes here so the values are visible per-mat.
        [IntRange] g_nVertexColorMode1 ("Vertex Color Mode 1", Range(0,3)) = 0
        [IntRange] g_nVertexColorMode2 ("Vertex Color Mode 2", Range(0,3)) = 0

        [Header(UV Tiling)]
        // Adenex M_A_CSGO2_Surface exposes per-layer "Layer 1 Scale&Offset"
        // / "Layer 2 Scale&Offset" Vector4 (xy = scale, zw = offset). VMATs
        // ship these as g_vTexCoordScale1/2 + g_vTexCoordOffset1/2 and the
        // binder packs them via PackUvScaleOffset. Default (1,1,0,0) =
        // identity so materials that don't author tiling are unaffected.
        // Without this, every L2 texture sampled at L1's tiling, which
        // collapses Adenex's per-layer scale variation.
        _Layer1ScaleOffset         ("L1 Scale (xy) and Offset (zw)", Vector) = (1,1,0,0)
        _Layer2ScaleOffset         ("L2 Scale (xy) and Offset (zw)", Vector) = (1,1,0,0)

        [Header(Shading)]
        g_flLayer1NormalStrength   ("L1 Normal Strength",  Range(0,4)) = 1
        g_flLayer2NormalStrength   ("L2 Normal Strength",  Range(0,4)) = 1
        // Adenex MF_NormalContrast: lerp(flat (0,0,1), sampledNormal, contrast).
        // contrast < 1 flattens the bump, contrast > 1 amplifies. CS2 VMATs
        // ship g_fTextureNormalContrast1/2 typically around 1.0-1.5. Default
        // 1.0 = identity so VMATs that omit it are unaffected. Named with
        // the raw Source 2 key so the binder's direct VMAT->property pass
        // routes it without translation.
        g_fTextureNormalContrast1  ("L1 Normal Contrast",  Range(0,4)) = 1
        g_fTextureNormalContrast2  ("L2 Normal Contrast",  Range(0,4)) = 1
        g_flMetalness              ("Metalness",           Range(0,1)) = 0
        g_flRoughnessStrength      ("Roughness Strength",  Range(0,4)) = 1
        // Adenex M_MKS_Master AO Strength (0..1). Lerps from white (no AO)
        // toward the texture's occlusion. Default 1.0 = full AO from
        // texture (neutral). Adenex bands for per-material Inspector
        // tuning: interior 0.8-1.0, exterior 0.5-0.7, trim 1.0.
        g_flAOStrength             ("AO Strength",         Range(0,1)) = 1
        // Reflectivity (F0) per layer. CS2 ships these as `reflectivity1`
        // / `reflectivity2` in the VMAT - the binder forwards them by
        // matching property name.
        reflectivity1              ("L1 Reflectivity (F0)",Color) = (0.04,0.04,0.04,0)
        reflectivity2              ("L2 Reflectivity (F0)",Color) = (0.04,0.04,0.04,0)

        [Header(Render)]
        [Enum(UnityEngine.Rendering.CullMode)] _CullMode ("Cull Mode", Float) = 2
    }

    SubShader
    {
        Tags
        {
            "RenderType"     = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue"          = "Geometry"
        }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonMaterial.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/SurfaceData.hlsl"
        #include "Packages/com.s2bridge/Shaders/S2Source/S2RealtimeCompensation.hlsl"

        // ----------------------------------------------------------------
        // Texture / sampler declarations.
        // ----------------------------------------------------------------
        TEXTURE2D(g_tColor1);            SAMPLER(samplerg_tColor1);
        TEXTURE2D(g_tNormalRoughness1);
        TEXTURE2D(g_tORM1);
        TEXTURE2D(g_tHeight1);
        TEXTURE2D(g_tColor2);            SAMPLER(samplerg_tColor2);
        TEXTURE2D(g_tNormalRoughness2);
        TEXTURE2D(g_tORM2);
        TEXTURE2D(g_tHeight2);
        TEXTURE2D(g_tMask1);
        TEXTURE2D(g_tMask2);
        TEXTURE2D(g_tDetail1);
        TEXTURE2D(g_tDetail2);
        TEXTURE2D(g_tNormalDetail1);
        TEXTURE2D(g_tNormalDetail2);
        TEXTURE2D(g_tTintMask);
        TEXTURE2D(g_tSharedColorOverlay1);

        // D3D11 ps_4_0 exposes only 16 sampler registers. URP shadows,
        // reflection probes, and light loops consume several of those, so
        // envblend cannot afford one unique sampler per CS2 texture slot.
        // Textures stay separate; sampler state is shared per layer.
        #define samplerg_tNormalRoughness1 samplerg_tColor1
        #define samplerg_tORM1             samplerg_tColor1
        #define samplerg_tHeight1          samplerg_tColor1
        #define samplerg_tMask1            samplerg_tColor1
        #define samplerg_tDetail1          samplerg_tColor1
        #define samplerg_tNormalDetail1    samplerg_tColor1
        #define samplerg_tTintMask         samplerg_tColor1
        #define samplerg_tSharedColorOverlay1 samplerg_tColor1
        #define samplerg_tNormalRoughness2 samplerg_tColor2
        #define samplerg_tORM2             samplerg_tColor2
        #define samplerg_tHeight2          samplerg_tColor2
        #define samplerg_tMask2            samplerg_tColor2
        #define samplerg_tDetail2          samplerg_tColor2
        #define samplerg_tNormalDetail2    samplerg_tColor2

        CBUFFER_START(UnityPerMaterial)
            // Per-instance tint comes first - the SRP Batcher requires it
            // INSIDE the CBUFFER; cs2_decal follows the same layout.
            half4  g_vInstanceTint;
            half   g_flAllowInstanceTint;
            half   g_flTintSaturation;
            half   g_flTintStrength;
            half   g_flInstanceTintDarkAmountScale;
            half   g_flInstanceTintBrightAmountScale;
            half   g_bUseVertexTint;
            half   g_nVertexColorMode1;
            half   g_nVertexColorMode2;
            // Layer 1 sampler ST (used for all L1 textures).
            float4 g_tColor1_ST;
            // Color correction.
            half   g_nColorCorrectionMode1;
            half   g_nColorCorrectionMode2;
            half   g_fTextureColorBrightness1;
            half   g_fTextureColorContrast1;
            half   g_fTextureColorSaturation1;
            half   g_flHueShift1;
            half4  g_vTextureColorTint1;
            half   g_fTextureColorBrightness2;
            half   g_fTextureColorContrast2;
            half   g_fTextureColorSaturation2;
            half   g_flHueShift2;
            half4  g_vTextureColorTint2;
            // Height blend.
            half   g_flHeightMapScale1;
            half   g_flHeightMapScale2;
            half   g_flHeightMapZeroPoint1;
            half   g_flHeightMapZeroPoint2;
            half   g_flBlendSoftness;
            half   g_flHeightBlendContrast;
            half   g_flLayer1BlendSharpness;
            half   g_flLayer2BlendSharpness;
            half   g_flLayer2Visibility;
            half   g_flUseVertexBlend;
            half   g_flNoVertexBlendValue;
            half   g_flVertexPower;
            half   g_flVertexChannel;
            half   g_bInvertHeightBlend;
            half   g_flFlipLayers;
            // Calibration boosts (default 1.0 = no-op). See Properties.
            half   g_flHeightMapScale1Boost;
            half   g_flHeightMapScale2Boost;
            half   g_flBlendSoftnessBoost;
            half   g_flVertexPowerBoost;
            half   _S2DebugView;
            // Adenex MF_SharedMaterialTint (per-layer master-material tint).
            half4  g_vColorTint;
            half4  g_vLayer2Tint;
            half   g_flModelTintAmount;
            half   g_bModelTint1;
            half   g_bModelTint2;
            half   g_flTintColorPower;
            half   g_flTintColorSaturation;
            half   g_fTintMaskBrightness1;
            half   g_fTintMaskContrast1;
            half   g_fTintMaskBrightness2;
            half   g_fTintMaskContrast2;
            half   F_TINT_MASK;
            half   F_MATERIAL_TINT;
            // Parallax (BumpOffset-style UV displacement from height).
            half   F_PARALLAX;
            half   g_flParallaxStrength;
            // Layer border.
            half4  g_vLayerBorderTint;
            half   g_flLayerBorderOffset;
            half   g_flLayerBorderSoftness;
            half   g_flLayerBorderStrength;
            // Shared color overlay.
            half   F_SHARED_COLOR_OVERLAY;
            half   g_nColorOverlayMode;
            half   g_nColorOverlayTintMask;
            half   g_nColorOverlayUVSet;
            float4 g_vOverlayTexCoordCenter;
            float4 g_vOverlayTexCoordScale;
            half   g_flOverlayBrightnessContrast;
            half   g_flOverlayDarknessContrast;
            // Per-layer UV tiling (Adenex Layer N Scale&Offset).
            float4 _Layer1ScaleOffset;
            float4 _Layer2ScaleOffset;
            // Detail overlay / detail normals (Adenex MF_Detailing).
            float4 _DetailUVScale1;
            float4 _DetailUVScale2;
            half   F_DETAIL_TEXTURE;
            half   F_DETAIL_NORMAL;
            half   g_flDetailBlendFactor1;
            half   g_flDetailBlendFactor2;
            half   g_fDetailTextureNormalContrast1;
            half   g_fDetailTextureNormalContrast2;
            half   g_nDetailUVSet1;
            half   g_nDetailUVSet2;
            half   g_flDetailTexCoordRotation1;
            half   g_flDetailTexCoordRotation2;
            // Shading.
            half   g_flLayer1NormalStrength;
            half   g_flLayer2NormalStrength;
            half   g_fTextureNormalContrast1;
            half   g_fTextureNormalContrast2;
            half   g_flMetalness;
            half   g_flRoughnessStrength;
            half   g_flAOStrength;
            half4  reflectivity1;
            half4  reflectivity2;
        CBUFFER_END

        // ----------------------------------------------------------------
        // Helpers (Adenex M_A_CSGO2_Surface utility material functions).
        // ----------------------------------------------------------------

        // MF_CS2_Brightness (forinferno.md sec 3): saturate(color * brightness).
        // brightness=1 is identity. Adenex's RemapValueRange path collapses
        // to a straight multiply for the [0..2] range we care about.
        half3 S2_Brightness(half3 c, half b) { return saturate(c * b); }

        // MF_CS2_Contrast (forinferno.md sec 3): pivot on 0.5, scale by
        // contrast factor.
        half3 S2_Contrast(half3 c, half k) { return (c - 0.5h) * k + 0.5h; }

        // RGB <-> HSV inline (matches MF_ColorCorrection's HueShift+
        // Desaturation chain). Branchless versions used by Cyril Crassin's
        // hue shift trick.
        half3 S2_RGBtoHSV(half3 rgb)
        {
            half4 K = half4(0.0h, -1.0h / 3.0h, 2.0h / 3.0h, -1.0h);
            half4 p = lerp(half4(rgb.bg, K.wz), half4(rgb.gb, K.xy), step(rgb.b, rgb.g));
            half4 q = lerp(half4(p.xyw, rgb.r), half4(rgb.r, p.yzx), step(p.x, rgb.r));
            half d = q.x - min(q.w, q.y);
            half e = 1.0e-4h;
            return half3(abs(q.z + (q.w - q.y) / (6.0h * d + e)),
                         d / (q.x + e),
                         q.x);
        }
        half3 S2_HSVtoRGB(half3 hsv)
        {
            half4 K = half4(1.0h, 2.0h / 3.0h, 1.0h / 3.0h, 3.0h);
            half3 p = abs(frac(hsv.xxx + K.xyz) * 6.0h - K.www);
            return hsv.z * lerp(K.xxx, saturate(p - K.xxx), hsv.y);
        }

        // Full per-layer color correction chain (MF_ColorCorrection):
        //   Brightness -> Contrast -> Saturation (desaturate to luma by
        //   1 - sat) -> Hue Shift -> Tint multiply.
        // Default values (1, 1, 1, 0, white) make this identity, so
        // materials that omit the keys aren't affected.
        half3 S2_ColorCorrection(half3 c, half brightness, half contrast,
                                 half saturation, half hue, half3 tint)
        {
            // Per Adenex forinferno.md sec 1: chain is Brightness -> Contrast
            // -> ColorCorrection(sat/hue) -> SharedMaterialTint. CS2 floors
            // ship brightness ~0.186 expecting lightmaps to compensate; we
            // have no lightmap import yet, so applying brightness literally
            // produces black floors. SKIP brightness until lightmaps land
            // (see s2_lightmaps.py / S2LightmapBinderV2 roadmap). Tint is
            // also skipped here per Adenex - belongs in SharedMaterialTint.
            // Contrast / Saturation / Hueshift apply and reduce vibrance
            // without darkening to black.
            c = S2_Contrast(c, contrast);
            half luma = dot(c, half3(0.299h, 0.587h, 0.114h));
            // Adenex MF_ColorCorrection uses `lerp(color, gray, 1-saturation)`
            // (forinferno.md sec 3 line 435) which mathematically equals
            // `lerp(gray, color, saturation)` WITHOUT clamping. saturation > 1
            // supersaturates via extrapolation - critical for inferno brick
            // (Saturation1=1.261) and other VMATs that ship sat > 1. Previous
            // `saturate(saturation)` clamped these to identity, washing them
            // out. max() prevents the negative-saturation hue-flip edge case.
            c = lerp(half3(luma, luma, luma), c, max(saturation, 0.0h));
            if (abs(hue) > 1e-4h)
            {
                half3 hsv = S2_RGBtoHSV(saturate(c));
                hsv.x = frac(hsv.x + hue);
                c = S2_HSVtoRGB(hsv);
            }
            return c;
        }

        // Adenex MF_SharedMaterialTint - luma-preserving tint with mask
        // brightness/contrast preprocessing, tint color power curve, and
        // tint color saturation control (forinferno.md sec 3).
        //   1) tintMask = brightness*contrast on the raw mask sample
        //   2) adjustedTint = tintColor scaled so its luma matches base luma
        //   3) adjustedTint = pow(adjustedTint, tintPower)
        //   4) adjustedTint = lerp(adjLuma_grey, adjustedTint, tintSaturation)
        //   5) finalColor = lerp(baseColor, adjustedTint, saturate(mask*amount))
        // tintAmount==0 returns base unchanged.
        half3 S2_SharedMaterialTint(half3 baseColor, half3 tintColor, half tintAmount,
                                    half tintPower, half tintSaturation,
                                    half tintMask, half maskBrightness, half maskContrast)
        {
            // 0. Adenex-style identity tint guard. Pure white means no tint.
            // Do not feed baseColor through the power/saturation shaping path;
            // that darkens and desaturates neutral envblend layers.
            half3 dW = abs(tintColor - half3(1.0h, 1.0h, 1.0h));
            if (tintAmount <= 0.0h || (dW.x + dW.y + dW.z) < 0.003h)
                return baseColor;

            // 1. Mask brightness * contrast (Adenex MF_CS2_Brightness/Contrast on mask)
            half mask = saturate(tintMask * maskBrightness);
            mask = saturate((mask - 0.5h) * maskContrast + 0.5h);

            // 2. Luma-preserving scale
            half3 lumaW = half3(0.299h, 0.587h, 0.114h);
            half baseLuma = dot(baseColor, lumaW);
            half tintLuma = max(dot(tintColor, lumaW), 0.001h);
            half3 adjustedTint = tintColor * (baseLuma / tintLuma);

            // 3. Power curve (clamp negatives before pow to keep DX backends sane)
            adjustedTint = pow(max(adjustedTint, 0.0h), max(tintPower, 0.001h));

            // 4. Desaturate the adjusted tint
            half adjLuma = dot(adjustedTint, lumaW);
            // Adenex spec: lerp toward saturated tint without clamping so
            // VMAT-authored supersaturation (>1) flows through. saturate()
            // here clipped legitimate >1 values to identity.
            adjustedTint = lerp(half3(adjLuma, adjLuma, adjLuma), adjustedTint, max(tintSaturation, 0.0h));

            // 5. Lerp into base by mask * amount
            half blendFactor = saturate(mask * tintAmount);
            return lerp(baseColor, adjustedTint, blendFactor);
        }

        // Adenex StaticComponentMaskParameter "Vertex Channel": pick a
        // single channel from the vertex color, default R.
        half S2_PickVertexChannel(half4 vc, half channel)
        {
            half ch = floor(channel + 0.5h);
            half picked = vc.r;
            picked = (ch > 0.5h && ch < 1.5h) ? vc.g : picked;
            picked = (ch > 1.5h && ch < 2.5h) ? vc.b : picked;
            picked = (ch > 2.5h) ? vc.a : picked;
            return saturate(picked);
        }

        // Normal-strength scaling: scale tangent-space xy, recompute z.
        half3 S2_NormalStrength(half3 nTS, half strength)
        {
            nTS.xy *= strength;
            nTS.z   = sqrt(saturate(1.0h - dot(nTS.xy, nTS.xy)));
            return normalize(nTS);
        }

        // Sample a normal-roughness texture, apply Adenex MF_NormalContrast
        // (lerp toward flat normal), then strength scale.
        // CS2 packs the normal in RG (DirectX-style) and roughness in B
        // (or sometimes alpha). For now we treat it as a standard normal
        // map - matches cs2_blend's convention.
        half3 S2_SampleNormalTS(TEXTURE2D_PARAM(tex, samp), float2 uv,
                                half strength, half contrast)
        {
            half4 raw = SAMPLE_TEXTURE2D(tex, samp, uv);
            half3 nTS = UnpackNormal(raw);
            // Adenex MF_NormalContrast: extrapolate from flat (0,0,1) along
            // the sampled normal. contrast=1 is identity; <1 flattens; >1
            // amplifies. Renormalize so subsequent math stays unit-length.
            nTS = lerp(half3(0.0h, 0.0h, 1.0h), nTS, max(contrast, 0.0h));
            nTS = normalize(nTS);
            return S2_NormalStrength(nTS, max(strength, 0.001h));
        }

        // Reoriented Normal Mapping: preserves base normal shape while
        // layering the high-frequency detail normal from MF_Detailing.
        half3 S2_BlendNormalRNM(half3 baseN, half3 detailN)
        {
            half3 t = baseN + half3(0.0h, 0.0h, 1.0h);
            half3 u = detailN * half3(-1.0h, -1.0h, 1.0h);
            return normalize(t * dot(t, u) - u * t.z);
        }

        float2 S2_DetailUV(float2 baseUV, float4 scaleOffset, half rotation)
        {
            float2 uv = baseUV * scaleOffset.xy + scaleOffset.zw;
            if (abs(rotation) > 1e-4h)
            {
                half s, c;
                sincos(rotation, s, c);
                float2 centered = uv - 0.5;
                uv = float2(centered.x * c - centered.y * s,
                            centered.x * s + centered.y * c) + 0.5;
            }
            return uv;
        }

        // Roughness strength as a contrast-around-0.5 operator (matches
        // cs2_blend; CS2's authored roughness sits in ORM.G).
        half S2_RoughnessStrength(half value, half strength)
        {
            return saturate(0.5h + (value - 0.5h) * strength);
        }

        // Reflectivity-driven F0: dielectric materials use the authored
        // F0 (typically 0.04), metals use albedo. CS2 stores F0 in
        // `reflectivity1/2`. Adenex blends per-layer F0 by the same
        // alpha as the albedo.
        half3 S2_ReflectivityF0(half metallic, half3 albedo, half3 f0Layer1,
                                half3 f0Layer2, half blend)
        {
            half3 f0 = lerp(f0Layer1, f0Layer2, blend);
            return lerp(f0, albedo, metallic);
        }

        // ----------------------------------------------------------------
        // S2_HeightLerp - Adenex Complete Guide aligned (2026-05-16).
        //
        // Implements the high-level concepts from cstool/Adenex_CS2_Material
        // _System_Complete_Guide.md (the SOLE current spec; prior detailed
        // node-trace docs were removed as outdated by the user):
        //
        //   * Vertex Painting: paint channel drives Layer 2 visibility on
        //     top of Layer 1, raised to Vertex Power (default 2.2).
        //   * Height-Based Blending: the heightmap difference biases the
        //     paint mask directly. Adenex has no extra height-contrast
        //     multiplier for csgo_environment_blend.
        //   * Per-Layer Blend Sharpness (0.1-20): power-curve sharpening
        //     on the final mask. Bands per doc: 0.1-1 soft, 1-3 medium,
        //     3-8 sharp, 8-20 hard.
        //
        // Sign-conscious formulation: paint=0 -> mask=0 -> show Layer 1;
        // paint=1 -> mask=1 -> show Layer 2. Source 2/Adenex compare
        // Layer 1 height against Layer 2 height before adding the paint bias.
        //
        // Scale1/Scale2/ZP1/ZP2 are Source-authored height shaping values.
        // ZP is the neutral baseline for that height texture; it must be
        // subtracted before scale is applied. Adding ZP turns high-biased
        // CS2 heightmaps into a constant layer bias and can flip the visible
        // tint/paint relationship on Inferno envblends.
        // ----------------------------------------------------------------
        half S2_HeightLerp(half h1Tex, half h2Tex, half vertexPaint,
                           half scale1, half scale2,
                           half zp1, half zp2,
                           half softness, half vertexPower,
                           half contrast,
                           half sharpness1, half sharpness2,
                           half invertHeight)
        {
            // Vertex paint power curve. Paint=0 -> Layer 1 only,
            // Paint=1 -> Layer 2 reveal. Power <= 0 disables the curve
            // and uses the authored vertex paint value directly.
            half paint = saturate(vertexPaint);
            half vc = pow(paint, max(vertexPower, 0.001h));

            half h1 = (h1Tex - zp1) * scale1;
            half h2 = (h2Tex - zp2) * scale2;
            if (invertHeight > 0.5h)
            {
                h1 = -h1;
                h2 = -h2;
            }

            half heightBias = (h1 - h2) * max(contrast, 0.0h);
            half paintBias = (vc * 2.0h) - 1.0h;
            half diff = paintBias + heightBias;

            // SmoothStep around zero. Softness controls the transition band.
            half band = max(softness * 2.0h, 0.001h);
            half mask = smoothstep(-band, band, diff);

            // Per-layer Blend Sharpness as asymmetric power curve. Higher
            // sharpness on Layer N -> harder edges where that layer wins.
            // mask^s2 / (mask^s2 + (1-mask)^s1): unequal exponents create
            // asymmetric S-curve. Both at 1.0 = linear (pure mask).
            half s1 = max(sharpness1, 0.001h);
            half s2 = max(sharpness2, 0.001h);
            half safeMask = saturate(mask);
            half mPow  = pow(safeMask,                   s2);
            half iPow  = pow(max(1.0h - safeMask, 0.0h), s1);
            half final = mPow / (mPow + iPow + 0.001h);

            return final;
        }

        // Border weight: narrow band-pass around the transition.
        // Strength=0 disables (default), so untouched materials are no-op.
        half S2_BorderWeight(half blendAlpha, half offset, half softness, half strength)
        {
            half center = saturate(0.5h + offset);
            half halfBand = max(softness, 0.001h);
            half d = abs(blendAlpha - center);
            return saturate(1.0h - d / halfBand) * saturate(strength);
        }

        half3 S2_ApplyBorderTint(half3 albedo, half borderWeight, half3 borderTint)
        {
            return lerp(albedo, albedo * borderTint, borderWeight);
        }

        half3 S2_ApplySharedColorOverlay(half3 albedo, half3 overlay,
                                          half brightContrast, half darkContrast)
        {
            half luma = dot(overlay, half3(0.299h, 0.587h, 0.114h));
            half bright = saturate((luma - 0.5h) * 2.0h) * max(brightContrast, 0.0h);
            half dark   = saturate((0.5h - luma) * 2.0h) * max(darkContrast, 0.0h);
            half factor = max(0.0h, 1.0h + bright - dark);
            return albedo * factor;
        }

        // Per-instance tint shaping (matches cs2_blend / cs2_surface so
        // the same tinted material assets work across all S2 shaders).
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

        // Adenex Dota2InterpolateTint: per-vertex tint packed into UV2/UV3 by
        // blender_script.py (Source 2's per-vertex COLOR). Decode per
        // cstool/forinferno.md sec 8: (uv6.R, 1-uv6.G, uv7.B, uv7.A) maps to
        // float2 pairs (uv6.x, uv6.y) + (uv7.x, uv7.y). Falls back to white
        // when both streams are zero (FBX missing vertex tint).
        half4 S2_DecodeVertexTint(float2 uv6, float2 uv7)
        {
            half eps = 1e-4h;
            half streamPresent = step(eps, abs(uv6.x) + abs(uv6.y)
                                          + abs(uv7.x) + abs(uv7.y));
            half4 decoded = saturate(half4(uv6.x, 1.0h - uv6.y, uv7.x, uv7.y));
            return lerp(half4(1, 1, 1, 1), decoded, streamPresent);
        }

        ENDHLSL

        // =====================================================
        // ForwardLit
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
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile _ LIGHTMAP_ON
            #pragma multi_compile _ DIRLIGHTMAP_COMBINED
            #pragma multi_compile_fog
            #pragma multi_compile_instancing
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
            // URP 17 reflection-probe keywords are now runtime if-checks
            // gated by sentinel macros. Declare them so blending+box
            // projection actually fire. See feedback_urp17_reflection_probe_keywords.
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_ATLAS
            #pragma multi_compile_fragment _ REFLECTION_PROBE_ROTATION

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 texcoord   : TEXCOORD0;
                float2 lightmapUV : TEXCOORD1;
                float2 vertTintUV6: TEXCOORD2;
                float2 vertTintUV7: TEXCOORD3;
                float2 sourceUV1  : TEXCOORD4;   // Source TEXCOORD_1 after bake-safe exports
                float4 color      : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float4 uv         : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                half3  normalWS   : TEXCOORD2;
                half4  tangentWS  : TEXCOORD3;
                DECLARE_LIGHTMAP_OR_SH(lightmapUV, vertexSH, 4);
                #ifdef _ADDITIONAL_LIGHTS_VERTEX
                half3  vertexLighting : TEXCOORD5;
                #endif
                half   fogFactor  : TEXCOORD6;
                float4 shadowCoord: TEXCOORD7;
                float2 vertTintUV6: TEXCOORD8;
                float2 vertTintUV7: TEXCOORD9;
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
                VertexNormalInputs   vni = GetVertexNormalInputs(input.normalOS, input.tangentOS);
                float2 sourceSecondaryUV = (abs(input.sourceUV1.x) + abs(input.sourceUV1.y) > 1.0e-5)
                    ? input.sourceUV1
                    : input.lightmapUV;

                output.positionCS = vpi.positionCS;
                output.positionWS = vpi.positionWS;
                output.uv         = float4(TRANSFORM_TEX(input.texcoord, g_tColor1), sourceSecondaryUV);
                output.normalWS   = vni.normalWS;
                real sign         = input.tangentOS.w * GetOddNegativeScale();
                output.tangentWS  = half4(vni.tangentWS.xyz, sign);
                output.color      = input.color;

                OUTPUT_LIGHTMAP_UV(input.lightmapUV, unity_LightmapST, output.lightmapUV);
                OUTPUT_SH(output.normalWS, output.vertexSH);

                #ifdef _ADDITIONAL_LIGHTS_VERTEX
                output.vertexLighting = VertexLighting(vpi.positionWS, vni.normalWS);
                #endif

                output.fogFactor   = ComputeFogFactor(vpi.positionCS.z);
                output.shadowCoord = GetShadowCoord(vpi);
                output.vertTintUV6 = input.vertTintUV6;
                output.vertTintUV7 = input.vertTintUV7;
                return output;
            }

            half4 frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                float2 uv = input.uv.xy;
                float2 secondaryUV = input.uv.zw;

                // ---- Parallax: BumpOffset UV displacement. ----------
                // Sample heights at base UV, average them, project onto
                // tangent-space view direction. Mutating uv here means
                // every subsequent texture sample (albedo, normal, ORM,
                // height-for-blend, tint mask) picks up the offset.
                if (F_PARALLAX > 0.5h)
                {
                    half h1Probe = SAMPLE_TEXTURE2D(g_tHeight1, samplerg_tHeight1, uv).r;
                    half h2Probe = SAMPLE_TEXTURE2D(g_tHeight2, samplerg_tHeight2, uv).r;
                    half hAvg    = (h1Probe + h2Probe) * 0.5h;
                    half depth   = hAvg - 0.5h;

                    half3 vWS = SafeNormalize(GetWorldSpaceViewDir(input.positionWS));
                    half sgnTS = input.tangentWS.w;
                    half3 biTW = sgnTS * cross(input.normalWS.xyz, input.tangentWS.xyz);
                    half3 vTS;
                    vTS.x = dot(vWS, input.tangentWS.xyz);
                    vTS.y = dot(vWS, biTW);
                    vTS.z = dot(vWS, input.normalWS.xyz);
                    // /vTS.z is the BumpOffset depth correction (deeper
                    // offset at grazing angles). Clamp denom away from 0
                    // so the offset doesn't explode at near-90 view.
                    uv += depth * g_flParallaxStrength * vTS.xy / max(vTS.z, 0.1h);
                }

                // ---- Per-layer UVs (Adenex Layer N Scale&Offset). ---
                // Parallax already mutated `uv`; per-layer scale/offset
                // composes on top of that. Default (1,1,0,0) is identity.
                float2 uv1 = uv * _Layer1ScaleOffset.xy + _Layer1ScaleOffset.zw;
                float2 uv2 = uv * _Layer2ScaleOffset.xy + _Layer2ScaleOffset.zw;

                // ---- Sample both layers' textures. ------------------
                half4 base1     = SAMPLE_TEXTURE2D(g_tColor1, samplerg_tColor1, uv1);
                half4 orm1      = SAMPLE_TEXTURE2D(g_tORM1,  samplerg_tORM1,  uv1);
                half4 h1Sample  = SAMPLE_TEXTURE2D(g_tHeight1, samplerg_tHeight1, uv1);
                half  h1Tex     = h1Sample.r;
                half  h1TintMask = h1Sample.g;
                half3 normalTS1 = S2_SampleNormalTS(TEXTURE2D_ARGS(g_tNormalRoughness1, samplerg_tNormalRoughness1),
                                                    uv1, g_flLayer1NormalStrength, g_fTextureNormalContrast1);

                half4 base2     = SAMPLE_TEXTURE2D(g_tColor2, samplerg_tColor2, uv2);
                half4 orm2      = SAMPLE_TEXTURE2D(g_tORM2,  samplerg_tORM2,  uv2);
                half4 h2Sample  = SAMPLE_TEXTURE2D(g_tHeight2, samplerg_tHeight2, uv2);
                half  h2Tex     = h2Sample.r;
                half  h2TintMask = h2Sample.g;
                half3 normalTS2 = S2_SampleNormalTS(TEXTURE2D_ARGS(g_tNormalRoughness2, samplerg_tNormalRoughness2),
                                                    uv2, g_flLayer2NormalStrength, g_fTextureNormalContrast2);

                // ---- Detail overlay / detail normal (Adenex MF_Detailing).
                // Detail UV set 1 means Source secondary UV (Unity channel 1).
                // Detail color uses the Source convention where neutral gray
                // multiplied by 2 leaves the layer unchanged.
                float2 detailBase1 = lerp(uv1, secondaryUV, step(0.5h, g_nDetailUVSet1));
                float2 detailBase2 = lerp(uv2, secondaryUV, step(0.5h, g_nDetailUVSet2));
                float2 detailUV1 = S2_DetailUV(detailBase1, _DetailUVScale1, g_flDetailTexCoordRotation1);
                float2 detailUV2 = S2_DetailUV(detailBase2, _DetailUVScale2, g_flDetailTexCoordRotation2);

                if (F_DETAIL_TEXTURE > 0.5h)
                {
                    half3 detail1 = SAMPLE_TEXTURE2D(g_tDetail1, samplerg_tDetail1, detailUV1).rgb;
                    half3 detail2 = SAMPLE_TEXTURE2D(g_tDetail2, samplerg_tDetail2, detailUV2).rgb;
                    base1.rgb *= lerp(half3(1, 1, 1), detail1 * 2.0h, saturate(g_flDetailBlendFactor1));
                    base2.rgb *= lerp(half3(1, 1, 1), detail2 * 2.0h, saturate(g_flDetailBlendFactor2));
                }

                if (F_DETAIL_NORMAL > 0.5h)
                {
                    half3 detailNormal1 = S2_SampleNormalTS(
                        TEXTURE2D_ARGS(g_tNormalDetail1, samplerg_tNormalDetail1),
                        detailUV1, 1.0h, g_fDetailTextureNormalContrast1);
                    half3 detailNormal2 = S2_SampleNormalTS(
                        TEXTURE2D_ARGS(g_tNormalDetail2, samplerg_tNormalDetail2),
                        detailUV2, 1.0h, g_fDetailTextureNormalContrast2);
                    normalTS1 = S2_BlendNormalRNM(normalTS1, detailNormal1);
                    normalTS2 = S2_BlendNormalRNM(normalTS2, detailNormal2);
                }

                // ---- Per-layer color correction chain. -------------
                // Source 2 applies authored contrast/saturation even when
                // g_nColorCorrectionMode is 0. S2_ColorCorrection still skips
                // brightness until baked lightmaps are restored.
                half3 base1Adj = S2_ColorCorrection(base1.rgb,
                              g_fTextureColorBrightness1,
                              g_fTextureColorContrast1,
                              g_fTextureColorSaturation1,
                              g_flHueShift1,
                              g_vTextureColorTint1.rgb);
                half3 base2Adj = S2_ColorCorrection(base2.rgb,
                              g_fTextureColorBrightness2,
                              g_fTextureColorContrast2,
                              g_fTextureColorSaturation2,
                              g_flHueShift2,
                              g_vTextureColorTint2.rgb);

                // ---- Per-layer texture tint via S2_SharedMaterialTint.
                // 20 of 71 inferno envblends author chromatic g_vTextureColor
                // Tint1/2 (warm/red-orange/tan); CS2 ships Mode=0 so the
                // Routing texture tint through luma-preserving
                // SharedMaterialTint applies the hue shift WITHOUT darkening
                // or oversaturating - the gray-bug guard inside no-ops on
                // the white-tint mats. Amount=1, mask=1 (no g_tTintMask path here).
                base1Adj = S2_SharedMaterialTint(
                    base1Adj, g_vTextureColorTint1.rgb, 1.0h,
                    g_flTintColorPower, g_flTintColorSaturation,
                    1.0h, g_fTintMaskBrightness1, g_fTintMaskContrast1);
                base2Adj = S2_SharedMaterialTint(
                    base2Adj, g_vTextureColorTint2.rgb, 1.0h,
                    g_flTintColorPower, g_flTintColorSaturation,
                    1.0h, g_fTintMaskBrightness2, g_fTintMaskContrast2);

                // ---- Per-vertex tint via Adenex MF_SharedMaterialTint.
                // CS2 stone-floor / soil / aggregates carry per-instance
                // variation via per-vertex COLOR (packed into UV2/UV3 by
                // blender_script.py). Adenex routes this through the same
                // MF_SharedMaterialTint chain that the static g_vColorTint
                // uses - luma-preserved, mask-modulated, subtle. Direct
                // multiplication would darken/shift adjacent meshes
                // differently and produce visible mesh seams. The gray-bug
                // guard inside S2_SharedMaterialTint no-ops the call when
                // the decoded tint is white (mesh without authored tint).
                if (g_bUseVertexTint > 0.5h)
                {
                    half4 vtint = S2_DecodeVertexTint(input.vertTintUV6, input.vertTintUV7);
                    base1Adj = S2_SharedMaterialTint(
                        base1Adj, vtint.rgb, g_flModelTintAmount,
                        g_flTintColorPower, g_flTintColorSaturation,
                        1.0h, g_fTintMaskBrightness1, g_fTintMaskContrast1);
                    base2Adj = S2_SharedMaterialTint(
                        base2Adj, vtint.rgb, g_flModelTintAmount,
                        g_flTintColorPower, g_flTintColorSaturation,
                        1.0h, g_fTintMaskBrightness2, g_fTintMaskContrast2);
                }

                // ---- Adenex MF_SharedMaterialTint per layer. --------
                // forinferno.md sec 3: master-material tint applied after
                // the color-correction chain, before the height blend.
                // Gated by F_MATERIAL_TINT - default OFF because the
                // luma-preserving formula with shader-default white tint
                // collapses to grayscale (gray bug). The VMAT flips this
                // toggle on for materials that authorize tint.
                if (F_MATERIAL_TINT > 0.5h)
                {
                    // Tint mask: when F_TINT_MASK is on, sample the texture;
                    // otherwise full mask (1.0) so per-layer brightness /
                    // contrast still shapes the application. Power and
                    // saturation are global per master material; mask
                    // brightness/contrast are per-layer.
                    half tintMaskVal = (F_TINT_MASK > 0.5h)
                        ? SAMPLE_TEXTURE2D(g_tTintMask, samplerg_tTintMask, uv).r
                        : 1.0h;
                    base1Adj = S2_SharedMaterialTint(
                        base1Adj, g_vColorTint.rgb, g_flModelTintAmount,
                        g_flTintColorPower, g_flTintColorSaturation,
                        tintMaskVal, g_fTintMaskBrightness1, g_fTintMaskContrast1);
                    base2Adj = S2_SharedMaterialTint(
                        base2Adj, g_vLayer2Tint.rgb, g_flModelTintAmount,
                        g_flTintColorPower, g_flTintColorSaturation,
                        tintMaskVal, g_fTintMaskBrightness2, g_fTintMaskContrast2);
                }

                // ---- Per-instance tint (mesh-tinted clones). --------
                // Worldnode/rendercolor tints are authored per drawcall, but
                // Adenex feeds Height1.G / Height2.G as the per-layer tint
                // masks into MF_SharedMaterialTint. Using mask=1 tints every
                // painted layer uniformly; using multiply makes dark wall
                // rendercolors crush the material. Keep the tint luma-
                // preserving and mask it per layer before height compositing.
                half instanceBaseAmount = saturate(g_flAllowInstanceTint)
                    * saturate(g_flModelTintAmount)
                    * saturate(g_flTintStrength)
                    * S2_InstanceTintAmountScale(g_vInstanceTint.rgb);
                half instanceAmount1 = instanceBaseAmount * saturate(g_bModelTint1);
                half instanceAmount2 = instanceBaseAmount * saturate(g_bModelTint2);
                base1Adj = S2_SharedMaterialTint(
                    base1Adj, g_vInstanceTint.rgb, instanceAmount1,
                    1.0h, max(g_flTintSaturation, 0.0h),
                    h1TintMask, g_fTintMaskBrightness1, g_fTintMaskContrast1);
                base2Adj = S2_SharedMaterialTint(
                    base2Adj, g_vInstanceTint.rgb, instanceAmount2,
                    1.0h, max(g_flTintSaturation, 0.0h),
                    h2TintMask, g_fTintMaskBrightness2, g_fTintMaskContrast2);

                // ---- Vertex paint -> blend alpha. -------------------
                half paintedVertexTop = S2_PickVertexChannel(input.color, g_flVertexChannel);
                if (g_flFlipLayers > 0.5h)
                    paintedVertexTop = 1.0h - paintedVertexTop;
                half vertexTop = lerp(saturate(g_flNoVertexBlendValue),
                                      paintedVertexTop,
                                      saturate(g_flUseVertexBlend));
                // Apply calibration boosts on top of VMAT pass-through
                // values. Defaults are 1.0 each so this is a no-op until
                // the user dials in empirically against in-game.
                half  blendAlpha = S2_HeightLerp(h1Tex, h2Tex, vertexTop,
                                                 g_flHeightMapScale1 * g_flHeightMapScale1Boost,
                                                 g_flHeightMapScale2 * g_flHeightMapScale2Boost,
                                                 g_flHeightMapZeroPoint1, g_flHeightMapZeroPoint2,
                                                 g_flBlendSoftness    * g_flBlendSoftnessBoost,
                                                 g_flVertexPower      * g_flVertexPowerBoost,
                                                 g_flHeightBlendContrast,
                                                 g_flLayer1BlendSharpness,
                                                 g_flLayer2BlendSharpness,
                                                 g_bInvertHeightBlend);

                // Adenex Complete Guide "Texture Masks" blend method:
                // per-layer grayscale visibility gates applied AFTER the
                // height/vertex-paint blend. INTENT was that default
                // white textures make this a no-op (m1=m2=1 collapses to
                // blendAlpha unchanged), but Unity 6 doesn't reliably
                // substitute the shader's `= "white" {}` default when a
                // material has fileID:0 on the slot — the SAMPLE returns
                // 0, which then collapses blendAlpha to 0 EVERYWHERE
                // (Layer 1 wins 100% of the time, height blend contrast
                // appears to have no effect). Gate the rewrite on
                // mask presence so unauthored materials fall through
                // with blendAlpha intact.
                half mask1 = SAMPLE_TEXTURE2D(g_tMask1, samplerg_tMask1, uv1).r;
                half mask2 = SAMPLE_TEXTURE2D(g_tMask2, samplerg_tMask2, uv2).r;
                half maskSum = mask1 + mask2;
                UNITY_BRANCH
                if (maskSum > 0.001h)
                {
                    half vis1  = mask1 * (1.0h - blendAlpha);
                    half vis2  = mask2 * blendAlpha;
                    blendAlpha = vis2 / (vis1 + vis2 + 0.001h);
                }
                // Default 1.0 is a no-op. Lower values preserve the authored
                // paint/height settings while letting layer 1 read through.
                blendAlpha = saturate(blendAlpha * saturate(g_flLayer2Visibility));

                if (_S2DebugView > 0.5h && _S2DebugView < 1.5h)
                    return half4(saturate(lerp(base1.rgb, base2.rgb, blendAlpha)), 1.0h);
                if (_S2DebugView > 1.5h && _S2DebugView < 2.5h)
                    return half4(paintedVertexTop.xxx, 1.0h);
                if (_S2DebugView > 2.5h && _S2DebugView < 3.5h)
                    return half4(blendAlpha.xxx, 1.0h);

                // ---- Composite albedo / normal / ORM. ---------------
                half3 albedo  = lerp(base1Adj, base2Adj, blendAlpha);
                half3 normalTS = normalize(lerp(normalTS1, normalTS2, blendAlpha));
                half4 orm     = lerp(orm1, orm2, blendAlpha);

                // ---- Layer border tint accent. ----------------------
                half  borderW = S2_BorderWeight(blendAlpha,
                                  g_flLayerBorderOffset,
                                  g_flLayerBorderSoftness,
                                  g_flLayerBorderStrength);
                albedo = S2_ApplyBorderTint(albedo, borderW, g_vLayerBorderTint.rgb);

                // ---- Shared color overlay (MF_SharedColorOverlay). --
                // These are the decal-like stains/paint/grime authored
                // inside envblend materials. Apply after layer blend and
                // border tint so one overlay pass affects the final
                // composite.
                if (F_SHARED_COLOR_OVERLAY > 0.5h)
                {
                    float2 overlayBaseUV = lerp(uv, secondaryUV, step(0.5h, g_nColorOverlayUVSet));
                    float2 overlayUV = (overlayBaseUV - g_vOverlayTexCoordCenter.xy)
                                     * g_vOverlayTexCoordScale.xy
                                     + g_vOverlayTexCoordCenter.xy;
                    half3 overlay = SAMPLE_TEXTURE2D(g_tSharedColorOverlay1,
                                                     samplerg_tSharedColorOverlay1,
                                                     overlayUV).rgb;
                    half3 overlaid = S2_ApplySharedColorOverlay(
                        albedo, overlay,
                        g_flOverlayBrightnessContrast,
                        g_flOverlayDarknessContrast);
                    albedo = lerp(albedo, overlaid, saturate(F_SHARED_COLOR_OVERLAY));
                }

                if (_S2DebugView > 3.5h && _S2DebugView < 4.5h)
                    return half4(saturate(albedo), 1.0h);

                albedo = S2_RealtimeCompensateAlbedo(albedo);
                if (_S2DebugView > 4.5h && _S2DebugView < 5.5h)
                    return half4(saturate(albedo), 1.0h);

                // ---- PBR (specular-via-F0 workflow). ----------------
                half ao = lerp(1.0h, orm.r, g_flAOStrength);
                ao = S2_RealtimeCompensateAO(ao);
                half roughness  = S2_RoughnessStrength(orm.g, g_flRoughnessStrength);
                half smoothness = 1.0h - roughness;
                half metallic   = saturate(orm.b * g_flMetalness);
                half3 specColor = S2_ReflectivityF0(metallic, albedo,
                                                    reflectivity1.rgb, reflectivity2.rgb,
                                                    blendAlpha);

                // ---- Build URP InputData / SurfaceData. -------------
                float sgn = input.tangentWS.w;
                float3 bitangent = sgn * cross(input.normalWS.xyz, input.tangentWS.xyz);
                half3x3 tbn = half3x3(input.tangentWS.xyz, bitangent.xyz, input.normalWS.xyz);
                half3 normalWS = NormalizeNormalPerPixel(TransformTangentToWorld(normalTS, tbn));

                InputData inputData = (InputData)0;
                inputData.positionWS = input.positionWS;
                inputData.normalWS = normalWS;
                inputData.viewDirectionWS = SafeNormalize(GetWorldSpaceViewDir(input.positionWS));
                inputData.shadowCoord = input.shadowCoord;
                inputData.fogCoord = InitializeInputDataFog(float4(input.positionWS, 1.0), input.fogFactor);
                inputData.bakedGI = S2_RealtimeCompensateBakedGI(
                    SAMPLE_GI(input.lightmapUV, input.vertexSH, normalWS));
                inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(input.positionCS);
                inputData.shadowMask = SAMPLE_SHADOWMASK(input.lightmapUV);
                #ifdef _ADDITIONAL_LIGHTS_VERTEX
                inputData.vertexLighting = input.vertexLighting;
                #endif

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo     = albedo;
                surfaceData.specular   = specColor;
                surfaceData.metallic   = metallic;
                surfaceData.smoothness = smoothness;
                surfaceData.normalTS   = normalTS;
                surfaceData.occlusion  = ao;
                surfaceData.emission   = S2_RealtimeCompensateEmission(half3(0,0,0), albedo);
                surfaceData.alpha      = 1.0h;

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
            struct Varyings   { float4 positionCS:SV_POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };

            Varyings vert(Attributes input)
            {
                Varyings output = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);

                float3 positionWS = TransformObjectToWorld(input.positionOS.xyz);
                float3 normalWS   = TransformObjectToWorldNormal(input.normalOS);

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
                return output;
            }

            half4 frag(Varyings input) : SV_TARGET { return 0; }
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

            struct Attributes { float4 positionOS:POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Varyings   { float4 positionCS:SV_POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };

            Varyings vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                return output;
            }

            half4 frag(Varyings input) : SV_TARGET { return 0; }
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
                return half4(NormalizeNormalPerPixel(input.normalWS) * 0.5 + 0.5, 0.0);
            }
            ENDHLSL
        }
    }

    FallBack "Universal Render Pipeline/Lit"
    CustomEditor "S2Bridge.S2BridgeShaderGUI"
}
