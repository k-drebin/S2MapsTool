using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace S2Bridge
{
    /// <summary>
    /// Texture import + material asset creation. Adenex-parity port of
    /// Script6:546-1273 (`create_materials`).
    ///
    /// Reads the materials dict from `<map>_materials.json` directly (each
    /// entry is a flat dict of vmat keys -> values), copies referenced
    /// texture files from the decompiled root into Assets, sets per-texture
    /// import settings (normal map flag, sRGB off for linear data), and
    /// creates one Material asset per vmat path bound to the right
    /// S2Source/cs2_* shader per Adenex's master-material precedence rules.
    ///
    /// Returns a vmat-path -> Material (and basename -> Material) lookup so
    /// the placer can swap the FBX importer's placeholder materials for
    /// the real ones via Adenex's `find_material` precedence.
    /// </summary>
    internal static class S2MaterialBuilderV2
    {
        private const string SurfaceShaderName     = "S2Source/cs2_surface";
        private const string BlendShaderName       = "S2Source/cs2_blend";
        private const string DecalShaderName       = "S2Source/cs2_decal";
        private const string FoliageShaderName     = "S2Source/cs2_foliage";
        private const string WaterShaderName       = "S2Source/cs2_water";
        private const string GlassShaderName       = "S2Source/cs2_glass";
        // PBR environment family (csgo_environment, csgo_environment_blend,
        // csgo_complex). 3-layer height-aware blend with detail normals,
        // border/bevel features, shared color overlay. Spec lives at
        // Desktop/cs2_environment_shader_spec.md.
        private const string EnvironmentShaderName = "S2Source/cs2_environment";
        // Adenex csgo_environment_blend port for the new CS2 maps (inferno,
        // cache, anubis). Distinct from cs2_blend, which keeps serving the
        // older families (csgo_simple_2way_blend, csgo_lightmappedgeneric,
        // multiblend) used by dust2 / mirage. See
        // Shaders/S2Source/cs2_envblend.shader for the formula reference.
        private const string EnvBlendShaderName    = "S2Source/cs2_envblend";
        private const string EffectsShaderName     = "S2Source/cs2_effects";

        // Shader family names that should route to cs2_environment. Match
        // the exact `shader = "..."` field from VMAT (sans the .vfx suffix).
        private static readonly HashSet<string> EnvironmentShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "csgo_environment", "csgo_environment_blend", "csgo_complex" };

        // Source 2 VMAT key -> Unity-native cs2_environment property name.
        // Adenex/CS2 use Valve's hungarian-style keys (g_tColor1, F_ALPHA_TEST,
        // TextureTintMask1, ...). The cs2_environment shader follows Unity's
        // underscore-prefix PascalCase convention so the Inspector reads
        // cleanly and type-distinct keys (texture vs color) don't collide.
        // Anything not in this map falls through and is dropped on env mats
        // (intentional - keeps the binder strict instead of writing into
        // unintended slots). Layer-UV scale/offset keys are handled by the
        // PackUvScaleOffset block below, NOT this map.
        private static readonly Dictionary<string, string> EnvironmentVmatToUnity =
            new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // ---- Layer textures (g_t* + Texture* aliases collapse here) ----
            { "g_tColor1", "_BaseMap1" }, { "g_tColor2", "_BaseMap2" }, { "g_tColor3", "_BaseMap3" },
            { "TextureColor1", "_BaseMap1" }, { "TextureColor2", "_BaseMap2" }, { "TextureColor3", "_BaseMap3" },
            { "g_tNormal1", "_NormalMap1" }, { "g_tNormal2", "_NormalMap2" }, { "g_tNormal3", "_NormalMap3" },
            { "TextureNormal1", "_NormalMap1" }, { "TextureNormal2", "_NormalMap2" }, { "TextureNormal3", "_NormalMap3" },
            { "g_tORM1", "_ORM1" }, { "g_tORM2", "_ORM2" }, { "g_tORM3", "_ORM3" },
            { "g_tHeight1", "_HeightMap1" }, { "g_tHeight2", "_HeightMap2" }, { "g_tHeight3", "_HeightMap3" },
            // Detail normals
            { "g_tNormalDetail1", "_DetailNormal1" },
            { "g_tNormalDetail2", "_DetailNormal2" },
            { "g_tNormalDetail3", "_DetailNormal3" },
            // Tint mask (texture form vs fallback color form must NOT collide)
            { "g_tTintMask1", "_TintMaskTex1" },
            { "g_tTintMask2", "_TintMaskTex2" },
            { "g_tTintMask3", "_TintMaskTex3" },
            { "TextureTintMask1", "_TintMaskColor1" },
            { "TextureTintMask2", "_TintMaskColor2" },
            { "TextureTintMask3", "_TintMaskColor3" },
            // Shared color overlay
            { "g_tSharedColorOverlay1", "_SharedColorOverlay" },

            // ---- Per-layer floats / ints ----
            { "g_flTexCoordRotation1", "_UVRotation1" },
            { "g_flTexCoordRotation2", "_UVRotation2" },
            { "g_flTexCoordRotation3", "_UVRotation3" },
            { "g_nUVSet1", "_UVSet1" }, { "g_nUVSet2", "_UVSet2" }, { "g_nUVSet3", "_UVSet3" },
            { "g_fTextureColorBrightness1", "_ColorBrightness1" },
            { "g_fTextureColorBrightness2", "_ColorBrightness2" },
            { "g_fTextureColorBrightness3", "_ColorBrightness3" },
            { "g_fTextureColorContrast1", "_ColorContrast1" },
            { "g_fTextureColorContrast2", "_ColorContrast2" },
            { "g_fTextureColorContrast3", "_ColorContrast3" },
            { "g_fTextureColorSaturation1", "_ColorSaturation1" },
            { "g_fTextureColorSaturation2", "_ColorSaturation2" },
            { "g_fTextureColorSaturation3", "_ColorSaturation3" },
            { "g_fTextureRoughnessBrightness1", "_RoughnessBrightness1" },
            { "g_fTextureRoughnessBrightness2", "_RoughnessBrightness2" },
            { "g_fTextureRoughnessBrightness3", "_RoughnessBrightness3" },
            { "g_fTextureRoughnessContrast1", "_RoughnessContrast1" },
            { "g_fTextureRoughnessContrast2", "_RoughnessContrast2" },
            { "g_fTextureNormalContrast1", "_NormalContrast1" },
            { "g_fTextureNormalContrast2", "_NormalContrast2" },
            { "g_fTextureNormalContrast3", "_NormalContrast3" },
            { "g_flHeightMapScale1", "_HeightScale1" },
            { "g_flHeightMapScale2", "_HeightScale2" },
            { "g_flHeightMapScale3", "_HeightScale3" },
            { "g_bMetalness1", "_Metallic1" }, { "g_bMetalness2", "_Metallic2" }, { "g_bMetalness3", "_Metallic3" },
            { "g_bModelTint1", "_ApplyInstanceTint1" },
            { "g_bModelTint2", "_ApplyInstanceTint2" },
            { "g_bModelTint3", "_ApplyInstanceTint3" },

            // ---- Per-layer vectors / colors ----
            { "g_vAmbientOcclusionLevels1", "_AOLevels1" },
            { "g_vAmbientOcclusionLevels2", "_AOLevels2" },
            { "g_vAmbientOcclusionLevels3", "_AOLevels3" },
            { "g_vTextureColorTint1", "_ColorTint1" },
            { "g_vTextureColorTint2", "_ColorTint2" },
            { "g_vTextureColorTint3", "_ColorTint3" },

            // ---- Detail normal extras ----
            { "g_nDetailUVSet1", "_DetailUVSet1" },
            { "g_nDetailUVSet2", "_DetailUVSet2" },
            { "g_nDetailUVSet3", "_DetailUVSet3" },
            { "g_fDetailTextureNormalContrast1", "_DetailNormalContrast1" },
            { "g_fDetailTextureNormalContrast2", "_DetailNormalContrast2" },
            { "g_fDetailTextureNormalContrast3", "_DetailNormalContrast3" },
            { "g_flDetailTexCoordRotation2", "_DetailUVRotation2" },

            // ---- Blend math ----
            { "g_flBlendSoftness2", "_BlendSoftness2" },
            { "g_flBlendSoftness3", "_BlendSoftness3" },
            { "g_flBlendSoftnessDistanceModifierStrength", "_BlendDistanceModifier" },
            { "g_flUnderlyingHeightMapInfluence2", "_UnderlyingHeightInfluence2" },
            { "g_flUnderlyingHeightMapInfluence3", "_UnderlyingHeightInfluence3" },

            // ---- Border / bevel (layer 2 + 3) ----
            { "g_flBorderOffset2", "_BorderOffset2" }, { "g_flBorderOffset3", "_BorderOffset3" },
            { "g_flBorderSoftness2", "_BorderSoftness2" }, { "g_flBorderSoftness3", "_BorderSoftness3" },
            { "g_flBorderSpread2", "_BorderSpread2" }, { "g_flBorderSpread3", "_BorderSpread3" },
            { "g_vBorderTint2", "_BorderTint2" }, { "g_vBorderTint3", "_BorderTint3" },
            { "g_bBorderTintMask2", "_BorderTintMask2" }, { "g_bBorderTintMask3", "_BorderTintMask3" },
            { "g_vBorderLayerAmount2", "_BorderLayerAmount2" },
            { "g_vBorderLayerAmount3", "_BorderLayerAmount3" },
            { "g_fBorderRoughness2", "_BorderRoughness2" },
            { "g_fBorderRoughness3", "_BorderRoughness3" },
            { "g_flBevelCurve2", "_BevelCurve2" }, { "g_flBevelCurve3", "_BevelCurve3" },
            { "g_flBevelSoftness2", "_BevelSoftness2" }, { "g_flBevelSoftness3", "_BevelSoftness3" },
            { "g_flBevelSpread2", "_BevelSpread2" }, { "g_flBevelSpread3", "_BevelSpread3" },
            { "g_flBevelStrength2", "_BevelStrength2" }, { "g_flBevelStrength3", "_BevelStrength3" },
            { "g_flBevelOffset2", "_BevelOffset2" }, { "g_flBevelOffset3", "_BevelOffset3" },
            { "g_vBevelLayerAmount2", "_BevelLayerAmount2" },
            { "g_vBevelLayerAmount3", "_BevelLayerAmount3" },

            // ---- Layer 3 channel-replace overrides ----
            { "g_flColorReplace3", "_ColorReplace3" },
            { "g_flNormalReplace3", "_NormalReplace3" },
            { "g_flAOReplace3", "_AOReplace3" },
            { "g_flMetalnessReplace3", "_MetalnessReplace3" },
            { "g_flRoughnessReplace3", "_RoughnessReplace3" },

            // ---- Shared color overlay ----
            { "g_nColorOverlayUVSet", "_OverlayUVSet" },
            { "g_vOverlayTexCoordCenter", "_OverlayUVCenter" },
            { "g_flOverlayTexCoordRotation", "_OverlayUVRotation" },
            { "g_flOverlayBrightnessContrast", "_OverlayBrightnessContrast" },
            { "g_flOverlayDarknessContrast", "_OverlayDarknessContrast" },
            { "g_vColorOverlayLayerStrengths", "_OverlayLayerStrengths" },
            { "g_vColorOverlayTintMaskStrengths", "_OverlayTintMaskStrengths" },
            { "g_flColorOverlay2", "_OverlayStrength2" },
            { "g_flColorOverlay3", "_OverlayStrength3" },

            // ---- Tint mask floats ----
            { "g_fTintMaskBrightness1", "_TintMaskBrightness1" },
            { "g_fTintMaskBrightness2", "_TintMaskBrightness2" },
            { "g_fTintMaskBrightness3", "_TintMaskBrightness3" },
            { "g_fTintMaskContrast1", "_TintMaskContrast1" },
            { "g_fTintMaskContrast2", "_TintMaskContrast2" },
            { "g_fTintMaskContrast3", "_TintMaskContrast3" },

            // ---- Snow / wetness ----
            { "g_bSnowLayer1", "_SnowLayer1" },
            { "g_bSnowLayer2", "_SnowLayer2" },
            { "g_bSnowLayer3", "_SnowLayer3" },
            { "g_flWetnessDarkeningStrength1", "_WetnessDarkening1" },
            { "g_flWetnessDarkeningStrength2", "_WetnessDarkening2" },
            { "g_flWetnessDarkeningStrength3", "_WetnessDarkening3" },

            // ---- Instance tint ----
            { "g_flModelTintAmount", "_ModelTintAmount" },

            // ---- Static switches (Source 2 F_* -> Unity _* toggles) ----
            { "F_USE_NEW_BLENDING", "_USE_NEW_BLENDING" },
            { "F_ENABLE_LAYER_3", "_ENABLE_LAYER_3" },
            { "F_DETAIL_NORMAL", "_ENABLE_DETAIL_NORMAL" },
            { "F_SHARED_COLOR_OVERLAY", "_ENABLE_SHARED_COLOR_OVERLAY" },
            { "F_BLEND_EFFECTS_2", "_ENABLE_BLEND_EFFECTS_2" },
            { "F_BLEND_EFFECTS_3", "_ENABLE_BLEND_EFFECTS_3" },
            { "F_BORDER_ROUGHNESS_2", "_ENABLE_BORDER_ROUGHNESS_2" },

            // ---- Alpha test ----
            { "F_ALPHA_TEST", "_ALPHA_TEST" },
            { "g_flAlphaTestReference", "_AlphaCutoff" },
        };

        // csgo_environment_blend (the new CS2 blend family) ships its
        // between-layer parameters with a "2" suffix (BlendSoftness2,
        // BorderTint2, BorderOffset2, ...). cs2_blend.shader uses the legacy
        // un-suffixed names from csgo_simple_2way_blend / csgo_lightmappedgeneric.
        // Without this rename pass, agg_* meshes built from csgo_environment_blend
        // VMATs render with the shader's compile-time defaults (BlendSoftness=0.1,
        // BorderStrength=0) instead of the values authored in the VMAT — that's
        // why inferno's soil_trail meshes look like flat single-layer dirt.
        // Spread -> Strength is the closest semantic map: in CS2's blend, Spread
        // controls how visible the border accent is, which is exactly what
        // LayerBorderStrength gates here.
        private static readonly Dictionary<string, string> CsgoEnvBlendToCs2Blend =
            new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "g_flBlendSoftness2",  "g_flBlendSoftness"     },
            { "g_flHeightBlendContrast2", "g_flHeightBlendContrast" },
            { "g_flBlendSharpness1", "g_flLayer1BlendSharpness" },
            { "g_flBlendSharpness2", "g_flLayer2BlendSharpness" },
            { "g_flLayer1BlendSharpness2", "g_flLayer1BlendSharpness" },
            { "g_flLayer2BlendSharpness2", "g_flLayer2BlendSharpness" },
            { "g_vBorderTint2",      "g_vLayerBorderTint"    },
            { "g_flBorderOffset2",   "g_flLayerBorderOffset" },
            { "g_flBorderSoftness2", "g_flLayerBorderSoftness" },
            { "g_flBorderSpread2",   "g_flLayerBorderStrength" },
        };

        private static readonly string[] TextureExtensions = { ".png", ".tga", ".jpg", ".jpeg", ".exr" };

        // Adenex Script6:244-261 — every CS2 shader family CS2 ships with.
        // Used by ResolveShader to pick the right S2Source target shader.
        private static readonly HashSet<string> FoliageShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "csgo_foliage", "vr_foliage", "vr_xen_foliage", "grasstile_preview" };
        private static readonly HashSet<string> GlassShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "csgo_glass", "vr_glass" };
        private static readonly HashSet<string> WaterShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "csgo_simple_liquid", "csgo_water_fancy", "csgo_water",
              "vr_simple_liquid", "vr_water_fancy", "vr_water", "water_dota" };
        private static readonly HashSet<string> OverlayShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "csgo_static_overlay", "vr_static_overlay" };
        // Effects shaders drive Inferno's sky cloud cards, sun glow, and
        // steam planes. Older imports skipped them with Adenex's destroy-actor
        // rule, which removed the visible CS2 sky layer entirely.
        private static readonly HashSet<string> EffectsShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "csgo_effects" };

        /// <summary>
        /// Build all materials referenced by the manifest.
        /// </summary>
        /// <param name="materialsBlock">The `materials` dict from the manifest.</param>
        /// <param name="texturesRoot">Absolute path to the decompiled root (textures live under it).</param>
        /// <param name="mapAssetFolder">Asset-relative folder, e.g. "Assets/CSGO/Maps/de_mirage".</param>
        /// <returns>Lookup: vmat basename (lowercase) -> Material asset.</returns>
        public static Dictionary<string, Material> BuildMaterials(
            IDictionary<string, object> materialsBlock,
            string texturesRoot,
            string mapAssetFolder)
        {
            var result = new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase);
            if (materialsBlock == null || materialsBlock.Count == 0)
            {
                S2Log.Warning("[S2MaterialBuilderV2] No materials in <map>_materials.json.");
                return result;
            }
            if (string.IsNullOrEmpty(texturesRoot) || !Directory.Exists(texturesRoot))
            {
                S2Log.Error($"[S2MaterialBuilderV2] decompiled_root missing on disk: '{texturesRoot}'. " +
                               "Pick a map folder under <decompiled_root>/maps/<map_name>/.");
                return result;
            }

            string textureAssetFolder = mapAssetFolder + "/Textures";
            string materialAssetFolder = mapAssetFolder + "/Materials";
            EnsureAssetFolder(textureAssetFolder);
            EnsureAssetFolder(materialAssetFolder);

            // First pass: import every texture referenced by any material.
            // Track which textures are normal maps so we can flip the flag.
            var textureToAssetPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var normalTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var linearTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int matIndex = 0;
            int totalMats = materialsBlock.Count;
            foreach (var kv in materialsBlock)
            {
                EditorUtility.DisplayProgressBar(
                    "S2 Bridge -Textures",
                    $"Scanning material {++matIndex}/{totalMats}",
                    0.05f + 0.30f * ((float)matIndex / Mathf.Max(1, totalMats)));

                if (!(kv.Value is IDictionary<string, object> mat)) continue;
                foreach (var prop in mat)
                {
                    if (!IsTextureProperty(prop.Key)) continue;
                    string relPath = prop.Value as string;
                    if (string.IsNullOrEmpty(relPath)) continue;

                    bool isNormal = prop.Key.IndexOf("Normal", StringComparison.OrdinalIgnoreCase) >= 0
                                    || TexturePathHasToken(relPath, "normal");
                    bool isLinear = isNormal
                                    || prop.Key.IndexOf("ORM",       StringComparison.OrdinalIgnoreCase) >= 0
                                    || prop.Key.IndexOf("Roughness", StringComparison.OrdinalIgnoreCase) >= 0
                                    || prop.Key.IndexOf("Metalness", StringComparison.OrdinalIgnoreCase) >= 0
                                    || prop.Key.IndexOf("AO",        StringComparison.OrdinalIgnoreCase) >= 0
                                    || prop.Key.IndexOf("Mask",      StringComparison.OrdinalIgnoreCase) >= 0
                                    || prop.Key.IndexOf("Height",    StringComparison.OrdinalIgnoreCase) >= 0
                                    || prop.Key.IndexOf("BlendModulation", StringComparison.OrdinalIgnoreCase) >= 0
                                    || TexturePathHasToken(relPath, "orm")
                                    || TexturePathHasToken(relPath, "roughness")
                                    || TexturePathHasToken(relPath, "metalness")
                                    || TexturePathHasToken(relPath, "ao")
                                    || TexturePathHasToken(relPath, "mask")
                                    || TexturePathHasToken(relPath, "height")
                                    || TexturePathHasToken(relPath, "blendmod");

                    if (isNormal) normalTextures.Add(relPath);
                    if (isLinear) linearTextures.Add(relPath);
                }
            }

            // Now actually copy + import each unique texture.
            var allTexturePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in materialsBlock)
            {
                if (!(kv.Value is IDictionary<string, object> mat)) continue;
                foreach (var prop in mat)
                {
                    if (!IsTextureProperty(prop.Key)) continue;
                    if (prop.Value is string s && !string.IsNullOrEmpty(s))
                        allTexturePaths.Add(s);
                }
            }

            // Unity 6 asset import is asynchronous by default — every
            // ImportAsset call returns immediately and the actual file
            // read happens later. Without batching via
            // StartAssetEditing / StopAssetEditing, the second pass
            // (CreateMaterialAsset) runs BEFORE the textures finish
            // importing, so `AssetDatabase.LoadAssetAtPath<Texture2D>`
            // returns null and every material gets fileID:0 on every
            // slot. Wrapping the import loop in StartAssetEditing tells
            // Unity to defer the import-finalization, then a single
            // StopAssetEditing + ForceSynchronousImport refresh runs
            // them all to completion in one go. This regression must
            // never come back — see feedback_unity6_async_import.
            int texIndex = 0;
            AssetDatabase.StartAssetEditing();
            try
            {
                foreach (string relPath in allTexturePaths)
                {
                    EditorUtility.DisplayProgressBar(
                        "S2 Bridge -Textures",
                        $"Importing texture {++texIndex}/{allTexturePaths.Count}",
                        0.35f + 0.40f * ((float)texIndex / Mathf.Max(1, allTexturePaths.Count)));

                    string assetPath = ImportTexture(relPath, texturesRoot, textureAssetFolder,
                                                     normalTextures.Contains(relPath),
                                                     linearTextures.Contains(relPath));
                    if (!string.IsNullOrEmpty(assetPath))
                        textureToAssetPath[relPath] = assetPath;
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
            }
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            ForceImportRecordedTextures(textureToAssetPath.Values);
            ApplyRecordedTextureImportSettings(textureToAssetPath, normalTextures, linearTextures);
            EnsureRecordedTexturesLoadable(textureToAssetPath.Values);

            // (Previously a defensive cleanup loop ran here that called
            // LoadAssetAtPath<Texture2D> on every recorded path and
            // dropped paths that returned null. In Unity 6 that load
            // call can still return null at this point — even after
            // ForceSynchronousImport — and the cleanup ended up nuking
            // every valid entry, leaving CreateMaterialAsset with an
            // empty map and producing fileID:0 on every slot. We trust
            // ImportTexture's return path now; CreateMaterialAsset has
            // its own per-slot null-tolerance.)

            // Second pass: build Material assets.
            s_TextureBindingWarningCount = 0;
            s_PendingTextureBinds.Clear();
            matIndex = 0;
            foreach (var kv in materialsBlock)
            {
                EditorUtility.DisplayProgressBar(
                    "S2 Bridge -Materials",
                    $"Creating material {++matIndex}/{totalMats}",
                    0.75f + 0.20f * ((float)matIndex / Mathf.Max(1, totalMats)));

                string vmatPath = kv.Key;
                if (!(kv.Value is IDictionary<string, object> mat)) continue;

                Material material = CreateMaterialAsset(vmatPath, mat, textureToAssetPath, materialAssetFolder);
                if (material == null) continue;

                string basename = Path.GetFileNameWithoutExtension(vmatPath);
                result[basename] = material;
                result[vmatPath] = material;  // also keyed by full vmat path
            }

            EditorUtility.ClearProgressBar();
            AssetDatabase.SaveAssets();
            FlushPendingTextureBinds(4, "post-import");
            SchedulePendingTextureBindRetry();
            AssetDatabase.SaveAssets();
            S2Log.Info($"[S2MaterialBuilderV2] Imported {textureToAssetPath.Count} textures, " +
                      $"created {result.Values.Distinct().Count()} materials.");
            return result;
        }

        public static int ApplyEnvBlendAdenexDefaultsInFolder(string mapAssetFolder)
        {
            if (string.IsNullOrEmpty(mapAssetFolder))
                return 0;

            string root = mapAssetFolder.Replace('\\', '/').TrimEnd('/');
            string materialAssetFolder = root + "/Materials";
            if (!AssetDatabase.IsValidFolder(materialAssetFolder))
                return 0;

            int count = 0;
            foreach (string guid in AssetDatabase.FindAssets("t:Material", new[] { materialAssetFolder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var material = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (material == null || material.shader == null || material.shader.name != EnvBlendShaderName)
                    continue;

                ApplyEnvBlendAdenexDefaults(material);
                EditorUtility.SetDirty(material);
                count++;
            }

            if (count > 0)
                AssetDatabase.SaveAssets();
            return count;
        }

        // ----------------------------------------------------------------
        //  Texture import
        // ----------------------------------------------------------------
        private static string ImportTexture(string relPath, string texturesRoot, string textureAssetFolder,
                                            bool isNormal, bool isLinear)
        {
            // Source path on disk: relPath has no extension; try .png then .tga.
            string srcAbsBase = Path.Combine(texturesRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
            string srcAbs = null;
            string ext = null;
            foreach (var e in TextureExtensions)
            {
                if (File.Exists(srcAbsBase + e))
                {
                    srcAbs = srcAbsBase + e;
                    ext = e;
                    break;
                }
            }
            if (srcAbs == null)
            {
                // Already has an extension?
                foreach (var e in TextureExtensions)
                {
                    if (relPath.EndsWith(e, StringComparison.OrdinalIgnoreCase) && File.Exists(srcAbsBase))
                    {
                        srcAbs = srcAbsBase;
                        ext = e;
                        break;
                    }
                }
            }
            if (srcAbs == null)
            {
                // Texture missing on disk - skip silently; pipeline may have failed for it.
                return null;
            }

            string flatName = relPath.Replace('/', '_').Replace('\\', '_') + ext;
            string assetPath = textureAssetFolder + "/" + flatName;
            string projectRoot = Directory.GetParent(Application.dataPath).FullName;
            string dstAbs = Path.Combine(projectRoot, assetPath.Replace('/', Path.DirectorySeparatorChar));

            try
            {
                bool needCopy = !File.Exists(dstAbs)
                                || File.GetLastWriteTimeUtc(srcAbs) > File.GetLastWriteTimeUtc(dstAbs);
                if (needCopy)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dstAbs) ?? "");
                    File.Copy(srcAbs, dstAbs, overwrite: true);
                }

                // ALWAYS import — not just on file change. Unity 6 tracks
                // import state separately from filesystem mtime, so a
                // file that exists on disk with same mtime as source
                // can still be UNIMPORTED in the project Library (after
                // Library wipe, fresh clone, etc.). Skipping ImportAsset
                // when needCopy==false leaves `LoadAssetAtPath` returning
                // null for those textures, and CreateMaterialAsset binds
                // fileID:0 to every slot. ImportAsset on already-imported
                // assets is a no-op via Unity's internal hash check, so
                // unconditional call is cheap.
                if (needCopy || AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(assetPath) == null)
                    AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
            }
            catch (Exception ex)
            {
                S2Log.Warning($"[S2MaterialBuilderV2] Texture copy failed for '{relPath}': {ex.Message}");
                return null;
            }

            // Apply import settings (normal map / linear color space).
            var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
            if (importer != null)
            {
                bool dirty = false;
                if (isNormal && importer.textureType != TextureImporterType.NormalMap)
                {
                    importer.textureType = TextureImporterType.NormalMap;
                    dirty = true;
                }
                else if (!isNormal && importer.textureType != TextureImporterType.Default)
                {
                    importer.textureType = TextureImporterType.Default;
                    dirty = true;
                }
                bool wantLinear = isLinear;
                if (importer.sRGBTexture == wantLinear)  // sRGBTexture==true means sRGB; we want false for linear
                {
                    importer.sRGBTexture = !wantLinear;
                    dirty = true;
                }
                if (importer.wrapMode != TextureWrapMode.Repeat)
                {
                    importer.wrapMode = TextureWrapMode.Repeat;
                    dirty = true;
                }
                // Honor the standalone tool's Max Texture Size dropdown:
                // any texture larger than the user's cap gets downscaled
                // by Unity's importer on import. Default 4096 = full res
                // up to 4K source; lower values let lighter machines run
                // the importer without the GPU eating multi-GB atlases.
                int cap = Mathf.Clamp(S2BridgeImporter.Options.MaxTextureSize, 256, 4096);
                if (importer.maxTextureSize != cap)
                {
                    importer.maxTextureSize = cap;
                    dirty = true;
                }
                // Heightmaps need CPU readability so the per-material
                // zero-point auto-correction (step 5d in BindTexturesAndParams)
                // can sample their mean R. Detect by filename - cheap and
                // matches the VMAT property naming convention.
                bool isHeight = relPath.IndexOf("height", StringComparison.OrdinalIgnoreCase) >= 0;
                if (isHeight && !importer.isReadable)
                {
                    importer.isReadable = true;
                    dirty = true;
                }
                if (dirty)
                {
                    importer.SaveAndReimport();
                }
            }

            return assetPath;
        }

        private static void ForceImportRecordedTextures(IEnumerable<string> assetPaths)
        {
            var unique = new HashSet<string>(assetPaths.Where(p => !string.IsNullOrEmpty(p)), StringComparer.OrdinalIgnoreCase);
            foreach (string assetPath in unique)
            {
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            }
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }

        private static void ApplyRecordedTextureImportSettings(
            Dictionary<string, string> textureToAssetPath,
            HashSet<string> normalTextures,
            HashSet<string> linearTextures)
        {
            int changed = 0;
            foreach (var kv in textureToAssetPath)
            {
                string relPath = kv.Key;
                string assetPath = kv.Value;
                if (string.IsNullOrEmpty(assetPath)) continue;

                var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
                if (importer == null)
                {
                    AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                    importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
                }
                if (importer == null)
                {
                    S2Log.Warning($"[S2MaterialBuilderV2] Texture importer missing after import: {assetPath}");
                    continue;
                }

                bool dirty = false;
                bool isNormal = normalTextures.Contains(relPath);
                bool isLinear = linearTextures.Contains(relPath);
                if (isNormal && importer.textureType != TextureImporterType.NormalMap)
                {
                    importer.textureType = TextureImporterType.NormalMap;
                    dirty = true;
                }
                else if (!isNormal && importer.textureType != TextureImporterType.Default)
                {
                    importer.textureType = TextureImporterType.Default;
                    dirty = true;
                }

                bool wantLinear = isLinear;
                if (importer.sRGBTexture == wantLinear)
                {
                    importer.sRGBTexture = !wantLinear;
                    dirty = true;
                }
                if (importer.wrapMode != TextureWrapMode.Repeat)
                {
                    importer.wrapMode = TextureWrapMode.Repeat;
                    dirty = true;
                }

                int cap = Mathf.Clamp(S2BridgeImporter.Options.MaxTextureSize, 256, 4096);
                if (importer.maxTextureSize != cap)
                {
                    importer.maxTextureSize = cap;
                    dirty = true;
                }

                bool isHeight = relPath.IndexOf("height", StringComparison.OrdinalIgnoreCase) >= 0;
                if (isHeight && !importer.isReadable)
                {
                    importer.isReadable = true;
                    dirty = true;
                }

                if (dirty)
                {
                    importer.SaveAndReimport();
                    changed++;
                }
            }

            if (changed > 0)
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }

        private static void EnsureRecordedTexturesLoadable(IEnumerable<string> assetPaths)
        {
            var unique = new HashSet<string>(assetPaths.Where(p => !string.IsNullOrEmpty(p)), StringComparer.OrdinalIgnoreCase);
            if (unique.Count == 0) return;

            var missing = new List<string>();
            for (int attempt = 0; attempt < 4; attempt++)
            {
                missing.Clear();
                foreach (string assetPath in unique)
                {
                    if (LoadTextureForBinding(assetPath) == null)
                        missing.Add(assetPath);
                }

                if (missing.Count == 0) return;

                foreach (string assetPath in missing)
                    AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            }

            if (missing.Count > 0)
            {
                string sample = string.Join(", ", missing.Take(8));
                S2Log.Warning($"[S2MaterialBuilderV2] {missing.Count} texture asset(s) still could not be loaded before material binding. First paths: {sample}");
            }
        }

        private static Texture LoadTextureForBinding(string assetPath)
        {
            var tex = AssetDatabase.LoadAssetAtPath<Texture>(assetPath);
            if (tex != null) return tex;

            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            tex = AssetDatabase.LoadAssetAtPath<Texture>(assetPath);
            if (tex != null) return tex;

            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(assetPath))
            {
                if (asset is Texture t) return t;
            }
            return null;
        }

        private static string ResolveTextureBindProperty(
            Material material,
            string sourceKey,
            string targetKey,
            bool isEnv,
            bool isUrpLit)
        {
            if (material.HasProperty(targetKey))
                return targetKey;

            // Source 2 alias logic only fires for non-env shaders;
            // cs2_environment collapses aliases through its dictionary.
            if (!isEnv)
            {
                string alias = TextureAlias(sourceKey);
                if (alias != null && material.HasProperty(alias))
                    return alias;
            }

            if (isUrpLit)
            {
                string urpProp = MapToUrpLitProperty(sourceKey);
                if (urpProp != null && material.HasProperty(urpProp))
                    return urpProp;
            }

            return null;
        }

        private static string FindImportedTextureAsset(Material material, string relPath)
        {
            if (material == null || string.IsNullOrEmpty(relPath)) return null;

            string materialPath = AssetDatabase.GetAssetPath(material);
            int marker = materialPath.IndexOf("/Materials/", StringComparison.OrdinalIgnoreCase);
            if (marker < 0) return null;

            string mapFolder = materialPath.Substring(0, marker);
            string textureFolder = mapFolder + "/Textures";
            string flatName = relPath.Replace('/', '_').Replace('\\', '_');
            string projectRoot = Directory.GetParent(Application.dataPath).FullName;

            foreach (string ext in TextureExtensions)
            {
                string assetPath = textureFolder + "/" + flatName + ext;
                string absPath = Path.Combine(projectRoot, assetPath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(absPath))
                    return assetPath;
            }

            return null;
        }

        private static void QueuePendingTextureBind(Material material, string property, string assetPath)
        {
            if (material == null || string.IsNullOrEmpty(property) || string.IsNullOrEmpty(assetPath))
                return;

            for (int i = 0; i < s_PendingTextureBinds.Count; i++)
            {
                var pending = s_PendingTextureBinds[i];
                if (pending.Material == material
                    && string.Equals(pending.Property, property, StringComparison.Ordinal)
                    && string.Equals(pending.AssetPath, assetPath, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            s_PendingTextureBinds.Add(new PendingTextureBind
            {
                Material = material,
                Property = property,
                AssetPath = assetPath
            });
        }

        private static void FlushPendingTextureBinds(int maxAttempts, string phase)
        {
            if (s_PendingTextureBinds.Count == 0) return;

            int originalCount = s_PendingTextureBinds.Count;
            var remaining = new List<PendingTextureBind>();

            for (int attempt = 0; attempt < Mathf.Max(1, maxAttempts); attempt++)
            {
                remaining.Clear();
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

                for (int i = 0; i < s_PendingTextureBinds.Count; i++)
                {
                    var pending = s_PendingTextureBinds[i];
                    if (pending.Material == null || string.IsNullOrEmpty(pending.Property))
                        continue;

                    var tex = LoadTextureForBinding(pending.AssetPath);
                    if (tex != null && pending.Material.HasProperty(pending.Property))
                    {
                        pending.Material.SetTexture(pending.Property, tex);
                        EditorUtility.SetDirty(pending.Material);
                    }
                    else
                    {
                        remaining.Add(pending);
                    }
                }

                if (remaining.Count == 0)
                {
                    s_PendingTextureBinds.Clear();
                    S2Log.Info($"[S2MaterialBuilderV2] Rebound {originalCount} delayed texture slot(s) during {phase}.");
                    return;
                }

                foreach (var pending in remaining)
                {
                    if (!string.IsNullOrEmpty(pending.AssetPath))
                        AssetDatabase.ImportAsset(pending.AssetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                }

                s_PendingTextureBinds.Clear();
                s_PendingTextureBinds.AddRange(remaining);
            }
        }

        private static void SchedulePendingTextureBindRetry()
        {
            if (s_PendingTextureBinds.Count == 0 || s_PendingTextureBindRetryScheduled)
                return;

            s_PendingTextureBindRetryScheduled = true;
            EditorApplication.delayCall += () =>
            {
                s_PendingTextureBindRetryScheduled = false;
                FlushPendingTextureBinds(4, "delayed retry");
                if (s_PendingTextureBinds.Count > 0)
                {
                    string sample = string.Join(", ",
                        s_PendingTextureBinds.Take(8).Select(p => $"{p.Property} <- {p.AssetPath}"));
                    S2Log.Warning($"[S2MaterialBuilderV2] {s_PendingTextureBinds.Count} texture slot(s) still could not be rebound. First: {sample}");
                }
                AssetDatabase.SaveAssets();
            };
        }

        private static bool IsTextureProperty(string key)
        {
            // Matches both legacy `TextureColor1` style and modern `g_tColor1` style.
            if (string.IsNullOrEmpty(key)) return false;
            if (key.StartsWith("g_t", StringComparison.Ordinal)) return true;
            if (key.StartsWith("Texture", StringComparison.Ordinal)) return true;
            return false;
        }

        private static bool TexturePathHasToken(string relPath, string token)
        {
            if (string.IsNullOrEmpty(relPath)) return false;
            string name = Path.GetFileNameWithoutExtension(relPath.Replace('\\', '/'));
            if (string.IsNullOrEmpty(name)) return false;

            string[] parts = name.Split(new[] { '_', '-', '.', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                if (string.Equals(parts[i], token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // ----------------------------------------------------------------
        //  Material creation
        // ----------------------------------------------------------------
        private const int MaxTextureBindingWarnings = 20;
        private static int s_TextureBindingWarningCount;
        private static bool s_PendingTextureBindRetryScheduled;
        private static readonly List<PendingTextureBind> s_PendingTextureBinds = new List<PendingTextureBind>();

        private struct PendingTextureBind
        {
            public Material Material;
            public string Property;
            public string AssetPath;
        }

        private static Material CreateMaterialAsset(
            string vmatPath,
            IDictionary<string, object> matData,
            Dictionary<string, string> textureToAssetPath,
            string materialAssetFolder)
        {
            string shaderFamily = (matData.TryGetValue("shader", out var s) ? s as string : "") ?? "";

            // Pick the best-fit shader.  Fall back to URP/Lit if the S2Source
            // shaders aren't in the project (warns once).
            Shader shader = ResolveShader(shaderFamily, matData, vmatPath);
            if (shader == null)
            {
                S2Log.Warning($"[S2MaterialBuilderV2] No suitable shader found for '{vmatPath}' (family='{shaderFamily}'). Skipping.");
                return null;
            }

            string flatName = vmatPath.Replace('/', '_').Replace('\\', '_');
            string assetPath = materialAssetFolder + "/" + flatName + ".mat";
            Material material = AssetDatabase.LoadAssetAtPath<Material>(assetPath);
            if (material == null)
            {
                material = new Material(shader);
                AssetDatabase.CreateAsset(material, assetPath);
            }
            else
            {
                material.shader = shader;
            }

            BindTexturesAndParams(material, matData, textureToAssetPath, vmatPath, materialAssetFolder);
            EditorUtility.SetDirty(material);
            return material;
        }

        private static Shader ResolveShader(string family, IDictionary<string, object> matData, string vmatPath)
        {
            // Adenex Script6:816-847 master-material precedence (in order):
            //   1. base = Surface
            //   2. is_translucent  -> Surface_Translucent  (we use Surface; queue/blend handled per-material)
            //   3. is_overlay      -> Decals               (overrides 1+2; sets is_decal=True)
            //   4. shader-class    -> Foliage/Glass/Water/Multiblend  (overrides 1+2+3)
            //   5. mks_texture     -> MKS                  (overrides everything; we have no MKS shader, fall back to Surface)
            // The order matters — get this wrong and decals become opaque, etc.

            string fam = (family ?? "").ToLowerInvariant();
            string path = (vmatPath ?? "").ToLowerInvariant();

            // (4a) Shader-class overrides for water/glass/multiblend.
            if (WaterShaders.Contains(fam))
                return Shader.Find(WaterShaderName) ?? FallbackSurface(WaterShaderName);
            if (GlassShaders.Contains(fam))
                return Shader.Find(GlassShaderName) ?? FallbackSurface(GlassShaderName);
            if (string.Equals(fam, "multiblend", StringComparison.Ordinal))
                return Shader.Find(BlendShaderName) ?? FallbackSurface(BlendShaderName);
            if (EffectsShaders.Contains(fam))
                return Shader.Find(EffectsShaderName) ?? FallbackSurface(EffectsShaderName);

            // PRECEDENCE: decals win over foliage. CS2 ships overlay decals
            // whose textures live under /overlay/ but reference grass/leaf/
            // ivy assets (e.g. overlay_ground_border_leaves_01). If we let
            // foliage path-hints fire first, those decals route to cs2_foliage
            // - wrong shader, no projection, no transparency.

            // (4a) Overlay/decal — F_OVERLAY flag, overlay-shader name, or path.
            // Now also catches:
            //   - F_DECAL / F_PROJECTED (some CS2 decals use these)
            //   - paths under /overlay/ or /overlays/ (the canonical decal folders)
            //   - basenames containing _decals_ / _decal_ / _overlay_ / _sticker_ / _graffiti_
            bool isOverlay = TruthyFlag(matData, "F_OVERLAY")
                          || TruthyFlag(matData, "F_DECAL")
                          || TruthyFlag(matData, "F_PROJECTED")
                          || OverlayShaders.Contains(fam)
                          || PathContainsAny(path, DecalPathHints);
            if (isOverlay)
                return Shader.Find(DecalShaderName) ?? FallbackSurface(DecalShaderName);

            // (4b) Foliage detection. Adenex's stock map (forinferno.md sec 9
            // SHADER->MASTER table) routes only `csgo_foliage.vfx` to the
            // foliage master. CS2 actually ships a lot of foliage as
            // `csgo_complex` / `csgo_vertexlitgeneric` with `F_ALPHA_TEST=1`
            // and a /grass/ /foliage/ /leaves/ path — Adenex's Surface
            // master handles those by branching on F_ALPHA_TEST internally.
            //
            // Shader families that explicitly drive their own master material
            // (blend / environment / multiblend) must NEVER route to foliage,
            // even if their path contains a foliage hint - inferno ships
            // `inferno_stone_trim_01_grass_blend` (stone+soil blend, the
            // "_grass_" is a regional tag, not a material kind) under
            // `csgo_environment_blend`, and routing it to cs2_foliage gives
            // a flat alpha-tested mess instead of the proper height blend.
            bool isExplicitBlendOrEnv =
                   string.Equals(fam, "csgo_environment_blend",   StringComparison.OrdinalIgnoreCase)
                || string.Equals(fam, "csgo_environment",         StringComparison.OrdinalIgnoreCase)
                || string.Equals(fam, "csgo_lightmappedgeneric",  StringComparison.OrdinalIgnoreCase)
                || string.Equals(fam, "csgo_simple_2way_blend",   StringComparison.OrdinalIgnoreCase)
                || string.Equals(fam, "multiblend",               StringComparison.OrdinalIgnoreCase);

            bool foliageByPath = !isExplicitBlendOrEnv && PathContainsAny(path, FoliagePathHints);
            bool isFoliage = FoliageShaders.Contains(fam)
                          || TruthyFlag(matData, "F_FOLIAGE_TWO_SIDED")
                          || TruthyFlag(matData, "F_TWO_SIDED_FOLIAGE")
                          || TruthyFlag(matData, "F_TRANSLUCENT_FOLIAGE")
                          || (foliageByPath && TruthyFlag(matData, "F_ALPHA_TEST"))
                          || foliageByPath;
            if (isFoliage)
                return Shader.Find(FoliageShaderName) ?? FallbackSurface(FoliageShaderName);

            // Skybox geometry materials (sky_agg* / inferno_skybox_mountain /
            // dust2_skybox / etc) are single-layer self-illum surfaces. Force
            // cs2_surface so they don't fall into cs2_blend on stray L2 keys.
            // Per Adenex source-of-truth doc (forinferno.md sec 9-10): the
            // skybox is geometry, materials are M_A_CSGO2_Surface instances.
            if (path.Contains("/skybox/") || path.Contains("_skybox_") || path.Contains("/sky_"))
                return Shader.Find(SurfaceShaderName) ?? FallbackSurface(SurfaceShaderName);

            // PROP PREFERENCE: if the material path lives under models/, the
            // mesh is a prop FBX that often lacks worldnode vertex paint. Keep
            // single-layer props on cs2_surface, but do not discard authored
            // layer-2 VMATs. CS2 uses model-local multi-layer materials too
            // (window kits, apartment trim, BK trim); forcing those to surface
            // left g_tColor2/g_tNormal2/g_tORM2/g_tHeight2 unbound.
            bool isPropPath = path.StartsWith("models/", StringComparison.Ordinal);
            bool propHasLayer2 = isPropPath && HasBlendLayer2Color(matData);
            if (propHasLayer2 && string.Equals(fam, "csgo_environment_blend", StringComparison.OrdinalIgnoreCase))
                return Shader.Find(EnvBlendShaderName) ?? FallbackSurface(EnvBlendShaderName);
            if (propHasLayer2)
                return Shader.Find(BlendShaderName) ?? FallbackSurface(BlendShaderName);
            if (isPropPath)
                return Shader.Find(SurfaceShaderName) ?? FallbackSurface(SurfaceShaderName);

            // csgo_environment_blend (the new CS2 family used by inferno /
            // cache / anubis / nuke etc.) gets its own dedicated shader -
            // separate from cs2_blend so the legacy 2way_blend +
            // lightmappedgeneric path stays untouched for dust2 / mirage.
            // Spec ref: cstool/adenex_blend_formula.md sec 3-4.
            if (string.Equals(fam, "csgo_environment_blend", StringComparison.OrdinalIgnoreCase))
                return Shader.Find(EnvBlendShaderName) ?? FallbackSurface(EnvBlendShaderName);

            // Multi-layer detection — csgo_lightmappedgeneric is the workhorse
            // multi-layer world shader. Require an authored layer-2 color
            // texture so a stray g_tHeight2 / g_tNormal2 declared but not
            // used doesn't drag a single-layer mat into the blend shader -
            // that was producing gray meshes (cs2_blend rendering layer 2
            // mostly empty over a missing blend mask).
            bool hasLayer2 = HasBlendLayer2Color(matData);
            if (hasLayer2)
                return Shader.Find(BlendShaderName) ?? FallbackSurface(BlendShaderName);

            // Default: surface (covers csgo_vertexlitgeneric, csgo_complex,
            // csgo_lightmappedgeneric without L2, and anything unrecognised).
            return Shader.Find(SurfaceShaderName) ?? FallbackSurface(SurfaceShaderName);
        }

        // Path substrings that indicate a foliage material when the shader
        // family doesn't already say so. CS2 paths use these stems for
        // grass/tree/plant assets across maps.
        private static readonly string[] FoliagePathHints =
        {
            "/foliage/", "/foliages/", "_foliage_", "foliage_",
            "/grass/", "_grass_", "grass_",
            "/plants/", "/plant_", "_plant_",
            "/trees/", "/tree_", "_tree_",
            "/leaves/", "_leaves_", "_leaf_",
            "/bushes/", "_bush_",
            "/weeds/", "_weed_",
            "/flowers/", "_flower_",
            "/vines/", "_vine_",
            "/ivy/", "_ivy_",
        };

        // Path substrings that indicate a decal/overlay material.
        // Includes plural _decals_ which matches `inferno_wood_crate_decals_02`,
        // and bare `/overlay/` (singular folder name CS2 actually ships).
        private static readonly string[] DecalPathHints =
        {
            "/decals/", "/decal/", "/decal_", "_decal_", "_decals_", "decal_", "decals_",
            "/overlays/", "/overlay/", "/overlay_", "_overlay_", "overlay_",
            "/stickers/", "_sticker_",
            "/graffiti/", "_graffiti_",
        };

        private static bool PathContainsAny(string path, string[] needles)
        {
            if (string.IsNullOrEmpty(path) || needles == null) return false;
            for (int i = 0; i < needles.Length; i++)
                if (path.Contains(needles[i])) return true;
            return false;
        }

        // True if a vmat flag is set and non-zero (Adenex treats "1", 1, true
        // as set; missing or 0 as unset).
        private static bool TruthyFlag(IDictionary<string, object> matData, string key)
        {
            if (!matData.TryGetValue(key, out var v) || v == null) return false;
            if (v is bool b) return b;
            if (v is double d) return d != 0;
            if (v is long l) return l != 0;
            if (v is string s) return s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        // True if the material has any g_t*2/Texture*2 texture key.
        private static bool HasLayer2Textures(IDictionary<string, object> matData)
        {
            foreach (var k in matData.Keys)
            {
                if (!IsTextureProperty(k)) continue;
                if (k.EndsWith("2", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static Shader FallbackSurface(string requested)
        {
            Shader s = Shader.Find(SurfaceShaderName);
            if (s != null)
            {
                S2Log.Warning($"[S2MaterialBuilderV2] Shader '{requested}' not in project, falling back to {SurfaceShaderName}. " +
                                 "Right-click the missing shader file in Project view and Reimport, then re-run.");
                return s;
            }
            // Final fallback: stock URP Lit.
            s = Shader.Find("Universal Render Pipeline/Lit");
            if (s != null) return s;
            return Shader.Find("Standard");
        }

        // ----------------------------------------------------------------
        //  Adenex create_materials parameter port (Script6:546-1273).
        //
        //  Strategy: every Adenex shader name matches the S2Source/cs2_*
        //  property identifier 1:1, so binding is mostly direct. The work
        //  in this routine is the bits where Adenex packs/unpacks data:
        //    * blend mode (F_ALPHA_TEST + unlitgeneric F_BLEND_MODE → MASKED)
        //    * UV scale.xy + offset.xy → packed Layer N Scale&Offset float4
        //    * texture aliasing (g_tNormal1 OR g_tNormalRoughness1 → Normal 1)
        //    * Adenex's layer enable rules (Enable Layer 2 if albedo2 OR height2)
        //    * static switches mapped to Unity shader keywords / Toggle props
        //  Foliage / multiblend get their own param subsets.
        // ----------------------------------------------------------------
        private static void BindTexturesAndParams(
            Material material,
            IDictionary<string, object> matData,
            Dictionary<string, string> textureToAssetPath,
            string vmatPath,
            string materialAssetFolder)
        {
            string shaderFamily = (matData.TryGetValue("shader", out var s) ? s as string : "") ?? "";
            string fam = shaderFamily.ToLowerInvariant();
            bool isMultiblend = fam == "multiblend";
            bool isFoliage    = FoliageShaders.Contains(fam)
                              || (material.shader != null && material.shader.name == FoliageShaderName);
            bool isUrpLit     = material.shader != null && material.shader.name.Contains("Universal Render Pipeline");
            // cs2_environment uses Unity-native property names; every VMAT key
            // gets routed through EnvironmentVmatToUnity before hitting the
            // material. Anything not in the map is skipped on env mats so we
            // don't accidentally write into an unrelated slot.
            bool isEnv        = material.shader != null && material.shader.name == EnvironmentShaderName;
            bool isSurface    = material.shader != null && material.shader.name == SurfaceShaderName;
            bool isBlend      = material.shader != null && material.shader.name == BlendShaderName;
            bool isEnvBlend   = material.shader != null && material.shader.name == EnvBlendShaderName;
            bool isEffects    = material.shader != null && material.shader.name == EffectsShaderName;
            bool isEnvBlendFam = string.Equals(fam, "csgo_environment_blend", StringComparison.Ordinal);
            int missingRecords = 0;
            int failedLoads = 0;
            int boundTextures = 0;

            // 1. Blend mode (Script6:923-927). MASKED for F_ALPHA_TEST or
            //    unlitgeneric+F_BLEND_MODE==1; ADDITIVE for F_ADDITIVE_BLEND.
            ApplyBlendMode(material, matData, fam, isEnv);
            ApplyDecalBlendMode(material, matData, vmatPath, materialAssetFolder);
            ApplyEffectsDefaults(material, matData, isEffects);
            ApplyInstanceTintResponseDefaults(material, materialAssetFolder);

            // 2. Direct-bind every texture / scalar / vector by source name
            //    (works because the shaders declare g_t*/g_v*/g_fl*/F_* directly).
            foreach (var kv in matData)
            {
                if (string.IsNullOrEmpty(kv.Key)) continue;

                // Resolve the Unity-side property name. For cs2_environment we
                // translate Source 2 keys to the underscore-PascalCase shader
                // names; for every other shader the VMAT key IS the prop name.
                string targetKey = kv.Key;
                if (isEnv)
                {
                    if (EnvironmentVmatToUnity.TryGetValue(kv.Key, out var translated))
                        targetKey = translated;
                    // else: leave targetKey as-is so HasProperty falls through
                    // (handles incidental Unity-named keys + the UV pack pass).
                }
                else if ((isBlend || isEnvBlend) && isEnvBlendFam
                         && CsgoEnvBlendToCs2Blend.TryGetValue(kv.Key, out var blendTarget))
                {
                    // csgo_environment_blend "2"-suffixed keys -> un-suffixed
                    // shader property names. Both cs2_blend (legacy fallback)
                    // and cs2_envblend (new dedicated shader) declare the
                    // un-suffixed names, so the same rename table serves
                    // both. Without this, Adenex-authored blend softness /
                    // border tint values silently miss the shader.
                    targetKey = blendTarget;
                }

                if (IsTextureProperty(kv.Key) && kv.Value is string relPath && !string.IsNullOrEmpty(relPath))
                {
                    string bindProp = ResolveTextureBindProperty(material, kv.Key, targetKey, isEnv, isUrpLit);
                    if (bindProp == null)
                        continue;

                    if (!textureToAssetPath.TryGetValue(relPath, out string assetPath))
                        assetPath = FindImportedTextureAsset(material, relPath);
                    if (string.IsNullOrEmpty(assetPath))
                    {
                        missingRecords++;
                        continue;
                    }
                    var tex = LoadTextureForBinding(assetPath);
                    if (tex == null)
                    {
                        failedLoads++;
                        QueuePendingTextureBind(material, bindProp, assetPath);
                        continue;
                    }

                    material.SetTexture(bindProp, tex);
                    boundTextures++;
                    continue;
                }

                // Float / int parameters.
                if (kv.Value is double dv && material.HasProperty(targetKey))
                {
                    material.SetFloat(targetKey, (float)dv);
                    continue;
                }
                if (kv.Value is long lv && material.HasProperty(targetKey))
                {
                    material.SetFloat(targetKey, lv);
                    continue;
                }
                if (kv.Value is bool bv && material.HasProperty(targetKey))
                {
                    material.SetFloat(targetKey, bv ? 1f : 0f);
                    continue;
                }

                // Vector / color: 3- or 4-element list bound as Color.
                if (kv.Value is IList<object> arr && material.HasProperty(targetKey))
                {
                    if (arr.Count >= 3)
                    {
                        float r = ToFloat(arr[0]);
                        float g = ToFloat(arr[1]);
                        float b = ToFloat(arr[2]);
                        float a = arr.Count >= 4 ? ToFloat(arr[3]) : 1f;
                        material.SetColor(targetKey, new Color(r, g, b, a));
                    }
                    continue;
                }

                // Boolean truthy → Toggle prop = 1.0 (mirrors UE static switch).
                if (kv.Key.StartsWith("F_", StringComparison.Ordinal)
                    && material.HasProperty(targetKey) && IsTruthyValue(kv.Value))
                {
                    material.SetFloat(targetKey, 1f);
                }
            }

            // 3. UV scale + offset packing (Script6:1242-1258).
            //    Adenex packs `g_vTexCoordScale*.xy` + `g_vTexCoordOffset*.xy`
            //    into a Layer N Scale&Offset float4. cs2_envblend.shader
            //    declares these as `_Layer1ScaleOffset` / `_Layer2ScaleOffset`;
            //    PackUvScaleOffset's HasProperty guard makes it a no-op on
            //    shaders that don't declare them (e.g. cs2_blend), so this is
            //    safe to apply universally.
            PackUvScaleOffset(material, matData,
                "g_vTexCoordScale",  "g_vTexCoordOffset",  "_Layer1ScaleOffset", "Layer 1 UVs");
            PackUvScaleOffset(material, matData,
                "g_vTexCoordScale1", "g_vTexCoordOffset1", "_Layer1ScaleOffset", "Layer 1 UVs");
            PackUvScaleOffset(material, matData,
                "g_vTexCoordScale2", "g_vTexCoordOffset2", "_Layer2ScaleOffset", "Layer 2 UVs");
            PackUvScaleOffset(material, matData,
                "g_vTex2CoordScale", "g_vTex2CoordOffset", "_Layer2ScaleOffset", "Layer 2 UVs");
            PackUvScaleOffset(material, matData,
                "g_vNormalTexCoordScale",  "g_vNormalTexCoordOffset",
                "Normal 1 Scale&Offset", "Layer 1 Separate Normal UVs");
            PackUvScaleOffset(material, matData,
                "g_vNormalTexCoordScale1", "g_vNormalTexCoordOffset1",
                "Normal 1 Scale&Offset", "Layer 1 Separate Normal UVs");
            PackUvScaleOffset(material, matData,
                "g_vNormalTexCoordScale2", "g_vNormalTexCoordOffset2",
                "Normal 2 Scale&Offset", "Layer 2 Separate Normal UVs");
            PackUvScaleOffset(material, matData,
                "g_vDetailTexCoordScale",  "g_vDetailTexCoordOffset",
                "Detail 1 Scale&Offset", "Detail 1 UVs");
            PackUvScaleOffset(material, matData,
                "g_vOverlayTexCoordScale", "g_vOverlayTexCoordOffset",
                "Overlay Scale&Offset", "Overlay UVs");
            PackUvScaleOffset(material, matData,
                "g_vBlendModulateTexCoordScale", "g_vBlendModulateTexCoordOffset",
                "_BlendMaskScaleOffset", "");

            // cs2_envblend keeps Source-native property names but now also
            // exposes Adenex detail overlay controls. Pack the per-layer
            // detail UV scale/offset and enable only the feature switches
            // whose textures are actually authored by the VMAT.
            if (isEnvBlend)
            {
                PackUvScaleOffset(material, matData,
                    "g_vDetailTexCoordScale1", "g_vDetailTexCoordOffset1", "_DetailUVScale1", "");
                PackUvScaleOffset(material, matData,
                    "g_vDetailTexCoordScale2", "g_vDetailTexCoordOffset2", "_DetailUVScale2", "");
                if (HasTexture(matData, "g_tDetail1") || HasTexture(matData, "g_tDetail2"))
                    SetSwitch(material, "F_DETAIL_TEXTURE", 1f);
                if (HasTexture(matData, "g_tNormalDetail1") || HasTexture(matData, "g_tNormalDetail2"))
                    SetSwitch(material, "F_DETAIL_NORMAL", 1f);
                if (HasTexture(matData, "g_tSharedColorOverlay1"))
                    SetSwitch(material, "F_SHARED_COLOR_OVERLAY", 1f);
            }

            // cs2_surface/cs2_envblend must not decode arbitrary UV2/UV3 as vertex tint
            // unless the VMAT explicitly asks for painted vertex colors.
            // Surface props often carry extra UV streams there, and envblend
            // already uses mesh COLOR for layer blending; treating the packed
            // Source COLOR stream as base-color tint can flood painted blends.
            if ((isSurface || isEnvBlend) && material.HasProperty("g_bUseVertexTint"))
            {
                bool paintVertexColors = AsInt(matData, "F_PAINT_VERTEX_COLORS", 0) != 0
                                      || AsInt(matData, "g_bUseVertexTint", 0) != 0;
                material.SetFloat("g_bUseVertexTint", paintVertexColors ? 1f : 0f);
            }
            if (isSurface && material.HasProperty("g_fTextureNormalContrast1")
                && !HasAnyMaterialKey(matData, "g_fTextureNormalContrast1"))
            {
                material.SetFloat("g_fTextureNormalContrast1", 1.35f);
            }

            // cs2_environment uses Unity-named packed float4 UVs. Keys are
            // intentionally absent from EnvironmentVmatToUnity so the bind
            // loop above doesn't double-write them as raw vectors.
            if (isEnv)
            {
                PackUvScaleOffset(material, matData,
                    "g_vTexCoordScale1", "g_vTexCoordOffset1", "_UVScaleOffset1", "");
                PackUvScaleOffset(material, matData,
                    "g_vTexCoordScale2", "g_vTexCoordOffset2", "_UVScaleOffset2", "");
                PackUvScaleOffset(material, matData,
                    "g_vTexCoordScale3", "g_vTexCoordOffset3", "_UVScaleOffset3", "");
                PackUvScaleOffset(material, matData,
                    "g_vDetailTexCoordScale1", "g_vDetailTexCoordOffset1", "_DetailUVScale1", "");
                PackUvScaleOffset(material, matData,
                    "g_vDetailTexCoordScale2", "g_vDetailTexCoordOffset2", "_DetailUVScale2", "");
                PackUvScaleOffset(material, matData,
                    "g_vDetailTexCoordScale3", "g_vDetailTexCoordOffset3", "_DetailUVScale3", "");
                PackUvScaleOffset(material, matData,
                    "g_vOverlayTexCoordScale", "g_vOverlayTexCoordOffset", "_OverlayUVScale", "");

                // Auto-enable Layer 3 if VMAT carries any L3 texture.
                if (HasTexture(matData, "g_tColor3")
                    || HasTexture(matData, "g_tNormal3")
                    || HasTexture(matData, "g_tHeight3")
                    || HasTexture(matData, "g_tORM3"))
                {
                    SetSwitch(material, "_ENABLE_LAYER_3", 1f);
                }
                // Auto-enable detail normals if VMAT carries any detail map.
                if (HasTexture(matData, "g_tNormalDetail1")
                    || HasTexture(matData, "g_tNormalDetail2")
                    || HasTexture(matData, "g_tNormalDetail3"))
                {
                    SetSwitch(material, "_ENABLE_DETAIL_NORMAL", 1f);
                }
            }

            // 4. Layer-2 / layer-3 auto-enable (Script6:1007-1010).
            //    Enable Layer 2 if color2 OR g_tHeight2 was bound.
            if (HasBlendLayer2Color(matData) || HasTexture(matData, "g_tHeight2"))
                SetSwitch(material, "F_LAYERS", 1f);  // F_LAYERS=1 -> two-layer mode
            if (HasTexture(matData, "g_tColor3") || HasTexture(matData, "g_tHeight3"))
                SetSwitch(material, "F_LAYERS", 2f);  // 2 -> three layers (multiblend territory)

            // 4b. Separate Source 2 mask maps. The importer usually emits
            // packed ORM textures, but some VMATs also author standalone AO,
            // metalness, or decal-overlay maps. Expose and enable those slots
            // when the selected shader supports them so the material asset
            // does not silently drop authored texture records.
            if (HasTexture(matData, "g_tAmbientOcclusion1")
                || HasTexture(matData, "g_tAmbientOcclusion2"))
            {
                SetSwitch(material, "F_SEPARATE_AO", 1f);
            }
            if (HasTexture(matData, "g_tMetalness1")
                || HasTexture(matData, "g_tMetalness2"))
            {
                SetSwitch(material, "F_SEPARATE_METALNESS", 1f);
            }
            if (HasTexture(matData, "g_tDecal1"))
            {
                SetSwitch(material, "F_DECAL_TEXTURE", 1f);
                ApplySurfaceDecalBlendMode(material, matData);
            }

            // 5. Multiblend specific: 4-layer per-color tint binding
            //    (Script6:880-916). Bind g_vColorTint0..3 and g_vColorTintB0..3
            //    to the matching shader slots if present.
            if (isMultiblend)
                BindMultiblendParams(material, matData);

            // 5b. cs2_blend shader-family wiring. Keep the legacy Dust2/Mirage
            //     fancy values authored by the VMATs instead of flattening every
            //     lightmappedgeneric blend to mode 1. Mode 2 matters for the
            //     tuned border tint path in cs2_blend.
            //
            //       csgo_environment_blend  -> F_FANCY=0 fallback, mask path
            //       csgo_simple_2way_blend  -> F_FANCY=0 (blend modulation mask)
            //       csgo_lightmappedgeneric -> VMAT F_FANCY, default 0
            //       multiblend              -> VMAT F_FANCY, default 1
            //
            //     Vertex Channel default = R. blender_script.py decodes Source
            //     2 vertex paint into the exported COLOR attribute, so Unity
            //     feeds it through the mesh COLOR semantic. Alpha is unauthored
            //     - reading it would kill paint-driven blending.
            if (material.shader != null && material.shader.name == BlendShaderName)
            {
                int fancyMode = 0;
                if (fam == "csgo_environment_blend" || fam == "csgo_simple_2way_blend")
                {
                    fancyMode = 0;
                    if (material.HasProperty("F_FANCY_BLENDING"))
                        material.SetFloat("F_FANCY_BLENDING", fancyMode);
                }
                else if (fam == "csgo_lightmappedgeneric")
                {
                    fancyMode = AsInt(matData, "F_FANCY_BLENDING", 0);
                    if (material.HasProperty("F_FANCY_BLENDING"))
                        material.SetFloat("F_FANCY_BLENDING", fancyMode);
                }
                else if (fam == "multiblend")
                {
                    fancyMode = AsInt(matData, "F_FANCY_BLENDING", 1);
                    if (material.HasProperty("F_FANCY_BLENDING"))
                        material.SetFloat("F_FANCY_BLENDING", fancyMode);
                }
                if (material.HasProperty("g_flVertexChannel"))
                    material.SetFloat("g_flVertexChannel", 0f);
                if (material.HasProperty("g_flUseVertexBlend"))
                    material.SetFloat("g_flUseVertexBlend", 1f);
                if (material.HasProperty("g_flVertexPower") && !matData.ContainsKey("g_flVertexPower"))
                    material.SetFloat("g_flVertexPower", fancyMode == 1 ? 4f : 1.5f);
                if (material.HasProperty("g_flBlendSoftness")
                    && !HasAnyMaterialKey(matData, "g_flBlendSoftness", "g_flBlendSoftness2"))
                    material.SetFloat("g_flBlendSoftness", fancyMode == 1 ? 0.5f : 0.12f);
                if (material.HasProperty("g_fTextureNormalContrast1")
                    && !HasAnyMaterialKey(matData, "g_fTextureNormalContrast1"))
                    material.SetFloat("g_fTextureNormalContrast1", 1.35f);
                if (material.HasProperty("g_fTextureNormalContrast2")
                    && !HasAnyMaterialKey(matData, "g_fTextureNormalContrast2"))
                    material.SetFloat("g_fTextureNormalContrast2", 1.35f);
                if (material.HasProperty("F_DETAIL_TEXTURE")
                    && (AsInt(matData, "F_DETAIL_TEXTURE", 0) != 0
                        || AsInt(matData, "F_DETAILTEXTURE", 0) != 0
                        || HasTexture(matData, "g_tDetail")
                        || HasTexture(matData, "g_tDetail1")))
                    SetSwitch(material, "F_DETAIL_TEXTURE", 1f);
                BindVec4Prop(material, matData, "g_vDetailScale1", "g_vDetailTexCoordScale");
            }

            // 5c. Keep cs2_blend on the legacy paint+mask fancy-blending path.
            //     Dust2/Mirage-era materials can still author height textures,
            //     but using them as the newer height-driven environment blend
            //     breaks old wall/ground transitions. cs2_envblend owns the
            //     height-driven path for newer environment materials.
            if (material.shader != null && material.shader.name == BlendShaderName
                && material.HasProperty("g_bUseHeightBlend"))
            {
                material.SetFloat("g_bUseHeightBlend", 0f);
                if (material.HasProperty("g_bInvertHeightBlend"))
                    material.SetFloat("g_bInvertHeightBlend", 0f);
            }

            // 5d. Auto-correct heightmap zero-point per texture (2026-05-12).
            //     CS2's heightmaps are encoded with a compressed/biased range -
            //     e.g. inferno_soil_04_height has min=167 max=209 mean=188 (in
            //     0..255). The shader's default g_flHeightMapZeroPoint=0.5 is
            //     wrong for those when using the centered height-delta path:
            //     every pixel reads as a fixed positive or negative baseline,
            //     and the layer comparison can flip/tint the wrong side of a
            //     painted wall. Fill unauthored ZP1/ZP2 with each texture's
            //     actual mean so heightmap variation is centered around 0.
            //
            //     Apply to cs2_envblend only, and keep explicit VMAT-authored
            //     zero-points. Heightmaps are linear single-channel grayscale,
            //     mean is robust.
            if (isEnvBlend)
            {
                if (!HasAnyMaterialKey(matData, "g_flHeightMapZeroPoint1"))
                    ApplyHeightmapZeroPointCorrection(material, "g_tHeight1", "g_flHeightMapZeroPoint1");
                if (!HasAnyMaterialKey(matData, "g_flHeightMapZeroPoint2"))
                    ApplyHeightmapZeroPointCorrection(material, "g_tHeight2", "g_flHeightMapZeroPoint2");
            }

            // 5e. Fill missing cs2_envblend controls. Height blend contrast
            //     intentionally imports at 0.8 for Inferno parity; higher
            //     values let height bias overpower vertex paint.
            if (isEnvBlend)
                ApplyEnvBlendAdenexDefaults(material, matData, vmatPath);

            // 5f. cs2_surface / cs2_envblend F_MATERIAL_TINT auto-enable.
            //     Adenex's SharedMaterialTint is luma-preserving (per
            //     forinferno.md sec 3, lines 517-541). With the shader's
            //     default white tint AND F_MATERIAL_TINT ON, the formula
            //     `tintColor * (baseLuma / tintLuma)` collapses to gray -
            //     desaturating the material. So we keep F_MATERIAL_TINT
            //     OFF by default and enable it ONLY when VMAT authors a
            //     non-white g_vColorTint or g_vLayer2Tint. This makes the
            //     per-VMAT color tints actually fire across the map.
            if ((isSurface || isEnvBlend) && material.HasProperty("F_MATERIAL_TINT"))
            {
                bool tintAuthored = HasNonWhiteColor(matData, "g_vColorTint")
                                 || HasNonWhiteColor(matData, "g_vLayer2Tint");
                material.SetFloat("F_MATERIAL_TINT", tintAuthored ? 1f : 0f);
            }

            // 6. Foliage extras (Script6:1080-1091).
            if (isFoliage)
                BindFoliageParams(material, matData);

            // 7. Material slot tints (Script6:1194-1213).
            BindColor(material, matData, "g_vColorTint",      "g_vColorTint");
            BindColor(material, matData, "g_vTextureColorTint1", "g_vTextureColorTint1");
            BindColor(material, matData, "g_vTextureColorTint2", "g_vTextureColorTint2");
            BindColor(material, matData, "g_vLayerBorderTint", "g_vLayerBorderTint");
            BindColor(material, matData, "g_vSelfIllumTint",  "g_vSelfIllumTint");
            ApplyInfernoMultiplyDecalStrength(material, materialAssetFolder);
            ApplyInfernoAlphaDecalLightingFloor(material, materialAssetFolder);

            if ((missingRecords > 0 || failedLoads > 0 || boundTextures == 0)
                && HasAnyTexture(matData)
                && s_TextureBindingWarningCount < MaxTextureBindingWarnings)
            {
                s_TextureBindingWarningCount++;
                S2Log.Warning($"[S2MaterialBuilderV2] Texture binding incomplete for '{vmatPath}': " +
                              $"bound={boundTextures}, missingRecords={missingRecords}, failedLoads={failedLoads}, " +
                              $"shader='{(material.shader != null ? material.shader.name : "<null>")}'.");
            }
        }

        // F_ALPHA_TEST → MASKED, F_ADDITIVE_BLEND → ADDITIVE
        // (Script6:923-927 via set_blendmode).
        private static void ApplyBlendMode(Material material, IDictionary<string, object> matData, string fam, bool isEnv)
        {
            // cs2_environment renames F_ALPHA_TEST -> _ALPHA_TEST and
            // g_flAlphaTestReference -> _AlphaCutoff.
            string alphaProp  = isEnv ? "_ALPHA_TEST" : "F_ALPHA_TEST";
            string cutoffProp = isEnv ? "_AlphaCutoff" : "g_flAlphaTestReference";

            if (matData.TryGetValue("F_ALPHA_TEST", out var alphaTest) && alphaTest != null
                && !IsOverlayShader(matData))
            {
                material.SetFloat(alphaProp, 1f);
                if (matData.TryGetValue("g_flAlphaTestReference", out var cutoff))
                    material.SetFloat(cutoffProp, ToFloat(cutoff));
                material.SetOverrideTag("RenderType", "TransparentCutout");
                material.renderQueue = 2450;
            }
            if (fam == "unlitgeneric" && AsInt(matData, "F_BLEND_MODE", 0) == 1)
            {
                material.SetFloat(alphaProp, 1f);
                material.SetOverrideTag("RenderType", "TransparentCutout");
                material.renderQueue = 2450;
            }
            if (matData.TryGetValue("F_ADDITIVE_BLEND", out _))
            {
                if (material.HasProperty("_SrcBlend")) material.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (material.HasProperty("_DstBlend")) material.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.One);
                if (material.HasProperty("_ZWrite"))   material.SetFloat("_ZWrite", 0f);
                material.SetOverrideTag("RenderType", "Transparent");
                material.renderQueue = 3000;
            }
        }

        private static void ApplyEffectsDefaults(Material material, IDictionary<string, object> matData, bool isEffects)
        {
            if (!isEffects || material == null)
                return;

            bool additive = TruthyFlag(matData, "F_ADDITIVE_BLEND");
            material.SetOverrideTag("RenderType", "Transparent");
            if (material.HasProperty("_SrcBlend"))
                material.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            if (material.HasProperty("_DstBlend"))
                material.SetFloat("_DstBlend", additive
                    ? (float)UnityEngine.Rendering.BlendMode.One
                    : (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            if (material.HasProperty("_ZWrite"))
                material.SetFloat("_ZWrite", 0f);
            if (material.HasProperty("_CullMode"))
                material.SetFloat("_CullMode", (float)UnityEngine.Rendering.CullMode.Off);
            if (material.HasProperty("F_ADDITIVE_BLEND"))
                material.SetFloat("F_ADDITIVE_BLEND", additive ? 1f : 0f);

            material.renderQueue = additive ? 3050 : 3000;
        }

        private static void ApplyDecalBlendMode(Material material, IDictionary<string, object> matData, string vmatPath, string materialAssetFolder)
        {
            if (material.shader == null || material.shader.name != DecalShaderName)
                return;

            int decalMode = 2; // 0=alpha, 1=additive, 2=multiply
            bool alphaTest = TruthyFlag(matData, "F_ALPHA_TEST");
            bool isInferno = IsMapMaterialFolder(materialAssetFolder, "de_inferno");
            string normalizedPath = (vmatPath ?? "").Replace('\\', '/').ToLowerInvariant();
            bool infernoColorDecalPath = isInferno &&
                (normalizedPath.Contains("/decals/") || normalizedPath.Contains("_decals_") ||
                 normalizedPath.Contains("/decal/") || normalizedPath.Contains("_decal_"));

            if (matData.ContainsKey("F_DECAL_BLEND_MODE"))
            {
                switch (AsInt(matData, "F_DECAL_BLEND_MODE", 0))
                {
                    case 1:
                        decalMode = 0; // explicit alpha
                        break;
                    case 2:
                        decalMode = 1; // additive
                        break;
                    case 3:
                        decalMode = 2; // explicit multiply
                        break;
                    default:
                        decalMode = 2; // default/no-explicit is multiply
                        break;
                }
            }
            else if (matData.ContainsKey("F_BLEND_MODE"))
            {
                // csgo_static_overlay uses Source-side F_BLEND_MODE values:
                //   1 = translucent overlay art/signage/graffiti
                //   2 = masked alpha/cutout overlay with g_flAlphaTestReference
                //   3 = modulate/multiply grime and transition overlays
                //   4 = additive/transadd-style overlays
                switch (AsInt(matData, "F_BLEND_MODE", 1))
                {
                    case 1:
                        decalMode = 0;
                        break;
                    case 2:
                        // Inferno uses the authored mask as alpha/cutout. Keep
                        // the established legacy heuristic for every other map.
                        decalMode = isInferno ? 0 : (DecalPathLooksLikeAlphaArt(vmatPath) ? 0 : 2);
                        alphaTest = true;
                        break;
                    case 3:
                        decalMode = 2;
                        break;
                    case 4:
                        decalMode = 1;
                        break;
                    default:
                        decalMode = 2;
                        break;
                }
            }
            else if (isInferno && (TruthyFlag(matData, "F_TRANSLUCENT") || alphaTest || infernoColorDecalPath))
            {
                decalMode = 0;
            }
            else
            {
                decalMode = DecalPathLooksLikeAlphaArt(vmatPath) ? 0 : 2;
            }

            if (TruthyFlag(matData, "F_ADDITIVE_BLEND"))
                decalMode = 1;

            if (material.HasProperty("_DecalBlendMode"))
                material.SetFloat("_DecalBlendMode", decalMode);
            if (material.HasProperty("_ZWrite"))
                material.SetFloat("_ZWrite", 0f);

            if (decalMode == 1)
            {
                if (material.HasProperty("_SrcBlend")) material.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (material.HasProperty("_DstBlend")) material.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.One);
            }
            else if (decalMode == 2)
            {
                if (material.HasProperty("_SrcBlend")) material.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.DstColor);
                if (material.HasProperty("_DstBlend")) material.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.Zero);
            }
            else
            {
                if (material.HasProperty("_SrcBlend")) material.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (material.HasProperty("_DstBlend")) material.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            }

            if (material.HasProperty("F_ALPHA_TEST"))
                material.SetFloat("F_ALPHA_TEST", alphaTest ? 1f : 0f);
            if (alphaTest && material.HasProperty("g_flAlphaTestReference"))
            {
                object cutoff;
                if (matData.TryGetValue("g_flAlphaTestReference", out cutoff) ||
                    (isInferno && matData.TryGetValue("g_flAlphaTestReference1", out cutoff)))
                    material.SetFloat("g_flAlphaTestReference", ToFloat(cutoff));
            }

            material.SetOverrideTag("RenderType", alphaTest ? "TransparentCutout" : "Transparent");
            material.renderQueue = -1;
        }

        private static void ApplyInfernoMultiplyDecalStrength(Material material, string materialAssetFolder)
        {
            if (material == null || material.shader == null || material.shader.name != DecalShaderName)
                return;
            if (!IsMapMaterialFolder(materialAssetFolder, "de_inferno"))
                return;
            if (!material.HasProperty("_DecalBlendMode") || material.GetFloat("_DecalBlendMode") < 1.5f)
                return;
            if (!material.HasProperty("g_flOpacityScale"))
                return;

            const float maxInfernoMultiplyOpacity = 0.92f;
            if (material.GetFloat("g_flOpacityScale") > maxInfernoMultiplyOpacity)
                material.SetFloat("g_flOpacityScale", maxInfernoMultiplyOpacity);
        }

        private static void ApplyInfernoAlphaDecalLightingFloor(Material material, string materialAssetFolder)
        {
            const string lightingFloorProperty = "g_flOverlayLightingFloor";
            if (material == null || material.shader == null || material.shader.name != DecalShaderName ||
                !material.HasProperty(lightingFloorProperty) ||
                !IsMapMaterialFolder(materialAssetFolder, "de_inferno"))
                return;

            // Inferno's Source static-overlay art authors an albedo fill but no
            // masked self-illum flag. Give only that map/path a bounded floor
            // instead of changing Dust2 or making the overlay emissive.
            material.SetFloat(lightingFloorProperty, 0f);
            if (!material.HasProperty("_DecalBlendMode") || material.GetFloat("_DecalBlendMode") >= 0.5f)
                return;
            if (material.HasProperty("F_SELF_ILLUM") && material.GetFloat("F_SELF_ILLUM") > 0.5f)
                return;
            if (!material.HasProperty("g_flSelfIllumAlbedoFactor") ||
                material.GetFloat("g_flSelfIllumAlbedoFactor") <= 0f)
                return;

            material.SetFloat(lightingFloorProperty, 0.35f);
        }

        private static bool DecalPathLooksLikeAlphaArt(string vmatPath)
        {
            string path = (vmatPath ?? "").Replace('\\', '/').ToLowerInvariant();
            if (string.IsNullOrEmpty(path)) return false;
            return path.Contains("/sign") || path.Contains("_sign")
                || path.Contains("/graffiti") || path.Contains("_graffiti")
                || path.Contains("/sticker") || path.Contains("_sticker")
                || path.Contains("/poster") || path.Contains("_poster")
                || path.Contains("/logo") || path.Contains("_logo")
                || path.Contains("/letters") || path.Contains("_letters")
                || path.Contains("/letter") || path.Contains("_letter")
                || path.Contains("/number") || path.Contains("_number")
                || path.Contains("/arrow") || path.Contains("_arrow")
                || path.Contains("/bombsite") || path.Contains("_bombsite")
                || path.Contains("joke")
                || path.Contains("chicken")
                || path.Contains("tenuta")
                || path.Contains("vino")
                || path.Contains("vehicule")
                || path.Contains("vehicle");
        }

        private static void ApplySurfaceDecalBlendMode(Material material, IDictionary<string, object> matData)
        {
            if (material == null || material.shader == null || material.shader.name != SurfaceShaderName)
                return;
            if (!material.HasProperty("F_DECAL_BLEND_MODE"))
                return;

            int mode = AsInt(matData, "F_DECAL_BLEND_MODE", 3);
            bool secondaryUvDecal = TruthyFlag(matData, "F_FORCE_UV2")
                || TruthyFlag(matData, "g_bUseSecondaryUvForDecal");

            // CS2 D2/Mirage prop overlays use secondary UV decal masks with
            // F_DECAL_BLEND_MODE=1, but visually they are modulate/multiply
            // dirt/paint overlays. Writing mode 3 keeps saved .mat files
            // explicit and avoids alpha-replacing the base material.
            if (mode == 1 && secondaryUvDecal)
                mode = 3;

            material.SetFloat("F_DECAL_BLEND_MODE", mode);
        }

        private static bool IsOverlayShader(IDictionary<string, object> matData)
        {
            if (TruthyFlag(matData, "F_OVERLAY")) return true;
            if (matData.TryGetValue("shader", out var s) && s is string ss && OverlayShaders.Contains(ss))
                return true;
            return false;
        }

        // Pack g_v*Scale (xy) + g_v*Offset (xy) into a single float4 prop
        // and enable the corresponding UV switch.
        private static void PackUvScaleOffset(Material material, IDictionary<string, object> matData,
                                              string scaleKey, string offsetKey,
                                              string packedProp, string switchProp)
        {
            object rawScale  = matData.TryGetValue(scaleKey,  out var sv) ? sv : null;
            object rawOffset = matData.TryGetValue(offsetKey, out var ov) ? ov : null;
            if (rawScale == null && rawOffset == null) return;

            float sx = 1f, sy = 1f, ox = 0f, oy = 0f;
            if (rawScale is IList<object> sa && sa.Count >= 2) { sx = ToFloat(sa[0]); sy = ToFloat(sa[1]); }
            if (rawOffset is IList<object> oa && oa.Count >= 2) { ox = ToFloat(oa[0]); oy = ToFloat(oa[1]); }

            if (sx == 1f && sy == 1f && ox == 0f && oy == 0f) return;
            if (material.HasProperty(packedProp))
                material.SetVector(packedProp, new Vector4(sx, sy, ox, oy));
            SetSwitch(material, switchProp, 1f);
        }

        private static void BindMultiblendParams(Material material, IDictionary<string, object> matData)
        {
            // Multiblend has up to four sets of layer params. Adenex names
            // them g_vColorTint0..3 and g_vColorTintB0..3 (Script6:907-915).
            for (int i = 0; i < 4; i++)
            {
                BindColor(material, matData, $"g_vColorTint{i}",  $"g_vColorTint{i}");
                BindColor(material, matData, $"g_vColorTintB{i}", $"g_vColorTintB{i}");
                BindFloatProp(material, matData, $"g_flTexCoordRotate{i}", $"g_flTexCoordRotate{i}");
                BindFloatProp(material, matData, $"g_flTexCoordScale{i}",  $"g_flTexCoordScale{i}");
                BindVec4Prop(material, matData, $"g_vTexCoordOffset{i}",   $"g_vTexCoordOffset{i}");
                BindVec4Prop(material, matData, $"g_vTexCoordScroll{i}",   $"g_vTexCoordScroll{i}");
            }
            if (AsInt(matData, "F_TINT_MASK",  0) == 1) SetSwitch(material, "F_TINT_MASK",  1f);
            if (AsInt(matData, "F_NORMAL_MAP", 0) == 1) SetSwitch(material, "F_NORMAL_MAP", 1f);

            // Adenex's pattern (cstool/source_code/adenexlib.py vmat_parser):
            // VMAT values flow through unchanged; the master material owns the
            // defaults. The direct-bind loop in BindTexturesAndParams already
            // passes any g_fl* / F_* the VMAT specifies into the matching
            // shader property — so we don't override here. The shader's
            // Properties block carries the calibrated defaults for VertexChannel,
            // VertexPower, BlendModulate R/G Contrast, UseVertexBlend, FlipLayers,
            // TintSaturation, TintStrength.
            //
            // The single exception: F_FANCY_BLENDING. CS2 VMATs frequently omit
            // it on blend3 materials, but the cs2_blend shader's fancy-blend
            // helpers (S2_ComputeRawBlend / S2_BorderWeight / S2_ApplyBorderTint)
            // gate on it — without it, blend3 collapses to a uniform mix. Force
            // it on for the multiblend family if the VMAT didn't set it higher.
            float fancy = AsInt(matData, "F_FANCY_BLENDING", 0);
            if (fancy < 1f) fancy = 1f;
            SetSwitch(material, "F_FANCY_BLENDING", fancy);
        }

        private static void BindFoliageParams(Material material, IDictionary<string, object> matData)
        {
            // Foliage extras (Script6:1080-1091)
            if (AsInt(matData, "F_USE_ALBEDO_FOR_TRANSMISSIVE", 0) == 1)
                SetSwitch(material, "F_USE_ALBEDO_FOR_TRANSMISSIVE", 1f);

            // Wind: default ON (Adenex's foliage shader is wind-on by
            // default; matData carries F_ENABLE_WIND only when the vmat
            // explicitly disables it). Drives our [Toggle(F_ENABLE_WIND)]
            // property `g_bEnableWind`, which Unity uses to toggle the
            // shader keyword automatically.
            int windOn = AsInt(matData, "F_ENABLE_WIND", 1);
            SetSwitch(material, "g_bEnableWind", windOn != 0 ? 1f : 0f);
            if (windOn != 0) material.EnableKeyword("F_ENABLE_WIND");
            else             material.DisableKeyword("F_ENABLE_WIND");

            BindFloatProp(material, matData, "g_flWindFlexibility",       "g_flWindFlexibility");
            BindFloatProp(material, matData, "g_flWindHighFrequencyEffects", "g_flWindHighFrequencyEffects");
        }

        private static bool HasTexture(IDictionary<string, object> matData, string key)
            => matData.TryGetValue(key, out var v) && v is string s && !string.IsNullOrEmpty(s);

        private static bool HasBlendLayer2Color(IDictionary<string, object> matData)
            => HasTexture(matData, "g_tColor2") || HasTexture(matData, "TextureColor2");

        private static bool HasAnyTexture(IDictionary<string, object> matData)
        {
            foreach (var kv in matData)
            {
                if (IsTextureProperty(kv.Key) && kv.Value is string s && !string.IsNullOrEmpty(s))
                    return true;
            }
            return false;
        }

        // True iff VMAT authors a non-white color at this key. Used to gate
        // F_MATERIAL_TINT so the luma-preserving SharedMaterialTint doesn't
        // collapse non-tinted materials to grayscale.
        private static bool HasNonWhiteColor(IDictionary<string, object> matData, string key)
        {
            if (!matData.TryGetValue(key, out var v) || !(v is IList<object> arr)) return false;
            if (arr.Count < 3) return false;
            float r = ToFloat(arr[0]);
            float g = ToFloat(arr[1]);
            float b = ToFloat(arr[2]);
            const float eps = 0.001f;
            return !(Mathf.Abs(r - 1f) < eps && Mathf.Abs(g - 1f) < eps && Mathf.Abs(b - 1f) < eps);
        }

        // Source 2 texture-key aliases. The shaders expose stable g_t* slots,
        // but some VMATs use legacy Texture* names. Bind those into the same
        // shader slots instead of leaving the Inspector texture empty.
        private static string TextureAlias(string sourceKey)
        {
            if (sourceKey == "TextureColor")        return "g_tColor1";
            if (sourceKey == "TextureColor1")       return "g_tColor1";
            if (sourceKey == "TextureColor2")       return "g_tColor2";
            if (sourceKey == "TextureNormal")       return "g_tNormalRoughness1";
            if (sourceKey == "TextureNormal1")      return "g_tNormalRoughness1";
            if (sourceKey == "TextureNormal2")      return "g_tNormalRoughness2";
            if (sourceKey == "TextureSelfIllumMask")  return "g_tSelfIllumMask";
            if (sourceKey == "TextureSelfIllumMask1") return "g_tSelfIllumMask";
            if (sourceKey == "TextureTintMask")     return "g_tTintMask";
            if (sourceKey == "TextureTintMask1")    return "g_tTintMask";
            if (sourceKey == "TextureTranslucency") return "g_tTranslucency";
            if (sourceKey == "TextureTranslucency1") return "g_tTranslucency";
            if (sourceKey == "g_tSelfIllumMask1")    return "g_tSelfIllumMask";
            if (sourceKey == "g_tSelfIllumMask2")    return "g_tSelfIllumMask";
            if (sourceKey == "g_tTintMask1")         return "g_tTintMask";
            if (sourceKey == "g_tTintMask2")         return "g_tTintMask";
            if (sourceKey == "g_tTintMask3")         return "g_tTintMask";
            if (sourceKey == "g_tDetail1")           return "g_tDetail";
            if (sourceKey == "g_tSkyTexture1")       return "g_tColor1";
            if (sourceKey == "g_tGlassDust1")        return "g_tDetail";
            if (sourceKey == "g_tGlassTintColor1")   return "g_tColor1";
            if (sourceKey == "g_tNormalRoughness1") return "g_tNormal1";
            if (sourceKey == "g_tNormalRoughness2") return "g_tNormal2";
            if (sourceKey == "g_tNormal1")          return "g_tNormalRoughness1";
            if (sourceKey == "g_tNormal2")          return "g_tNormalRoughness2";
            if (sourceKey == "g_tBlendModulation")  return "g_tMask1";
            if (sourceKey == "g_tMask1")            return "g_tBlendModulation";
            return null;
        }

        private static void SetSwitch(Material material, string prop, float value)
        {
            if (material.HasProperty(prop))
                material.SetFloat(prop, value);
        }

        private static void ApplyInstanceTintResponseDefaults(Material material, string materialAssetFolder)
        {
            SetFloatIfPresent(material, "g_flInstanceTintDarkAmountScale", 0.6f);
            SetFloatIfPresent(material, "g_flInstanceTintBrightAmountScale", 0.45f);
            if (material != null && material.shader != null
                && material.shader.name == SurfaceShaderName)
            {
                bool useDust2Response = IsMapMaterialFolder(materialAssetFolder, "de_dust2")
                    || IsMapMaterialFolder(materialAssetFolder, "de_mirage");
                SetFloatIfPresent(material, "g_flSurfaceInstanceTintMode", useDust2Response ? 1f : 0f);
                SetFloatIfPresent(material, "g_flTintStrength", 1f);
                SetFloatIfPresent(material, "g_flTintSaturation", 1f);
            }
        }

        private static bool IsMapMaterialFolder(string materialAssetFolder, string mapName)
        {
            if (string.IsNullOrEmpty(materialAssetFolder) || string.IsNullOrEmpty(mapName))
                return false;

            string normalized = materialAssetFolder.Replace('\\', '/').TrimEnd('/');
            return normalized.EndsWith("/" + mapName + "/Materials", StringComparison.OrdinalIgnoreCase);
        }

        private static void ApplyEnvBlendAdenexDefaults(Material material, IDictionary<string, object> matData,
                                                        string vmatPath)
        {
            SetFloatDefaultIfUnauthored(material, matData, "g_flBlendSoftness", 0.1f,
                "g_flBlendSoftness", "g_flBlendSoftness2");
            SetFloatIfPresent(material, "g_flHeightBlendContrast", 0.8f);
            SetFloatDefaultIfUnauthored(material, matData, "g_flLayer1BlendSharpness", 2.5f,
                "g_flLayer1BlendSharpness", "g_flLayer1BlendSharpness2", "g_flBlendSharpness1");
            SetFloatDefaultIfUnauthored(material, matData, "g_flLayer2BlendSharpness", 2.5f,
                "g_flLayer2BlendSharpness", "g_flLayer2BlendSharpness2", "g_flBlendSharpness2");
            ApplyEnvBlendModelTintGateDefaults(material, matData, vmatPath);
            SetFloatDefaultIfUnauthored(material, matData, "g_flVertexPower", 2.2f,
                "g_flVertexPower");
            SetFloatDefaultIfUnauthored(material, matData, "g_bInvertHeightBlend", 1f,
                "g_bInvertHeightBlend", "F_INVERT_HEIGHT_BLEND", "F_INVERT_HEIGHT");
            SetFloatDefaultIfUnauthored(material, matData, "g_flVertexChannel", 0f,
                "g_flVertexChannel");
            SetFloatDefaultIfUnauthored(material, matData, "g_flUseVertexBlend", 1f,
                "g_flUseVertexBlend");
            SetFloatDefaultIfUnauthored(material, matData, "g_flNoVertexBlendValue", 0f,
                "g_flNoVertexBlendValue");
            SetFloatDefaultIfUnauthored(material, matData, "g_flAOStrength", 1f,
                "g_flAOStrength");
            SetFloatDefaultIfUnauthored(material, matData, "g_flHeightMapScale1Boost", 1f,
                "g_flHeightMapScale1Boost");
            SetFloatDefaultIfUnauthored(material, matData, "g_flHeightMapScale2Boost", 1f,
                "g_flHeightMapScale2Boost");
            SetFloatDefaultIfUnauthored(material, matData, "g_flBlendSoftnessBoost", 1f,
                "g_flBlendSoftnessBoost");
            SetFloatDefaultIfUnauthored(material, matData, "g_flVertexPowerBoost", 1f,
                "g_flVertexPowerBoost");

            ApplyKnownEnvBlendMaterialOverrides(material, vmatPath);
        }

        private static void ApplyEnvBlendAdenexDefaults(Material material)
        {
            // Existing .mat repair has no VMAT context, but height blend
            // contrast is now a project import baseline rather than a VMAT
            // pass-through default.
            SetFloatIfPresent(material, "g_flHeightBlendContrast", 0.8f);
            SetFloatIfPresent(material, "g_flLayer1BlendSharpness", 2.5f);
            SetFloatIfPresent(material, "g_flLayer2BlendSharpness", 2.5f);
            SetFloatIfPresent(material, "g_flAOStrength", 1f);
            SetFloatIfPresent(material, "g_flHeightMapScale1Boost", 1f);
            SetFloatIfPresent(material, "g_flHeightMapScale2Boost", 1f);
            SetFloatIfPresent(material, "g_flBlendSoftnessBoost", 1f);
            SetFloatIfPresent(material, "g_flVertexPowerBoost", 1f);
        }

        private static void ApplyEnvBlendModelTintGateDefaults(Material material,
                                                               IDictionary<string, object> matData,
                                                               string vmatPath)
        {
            bool hasTint1 = HasAnyMaterialKey(matData, "g_bModelTint1");
            bool hasTint2 = HasAnyMaterialKey(matData, "g_bModelTint2");

            if (!hasTint1)
                SetFloatIfPresent(material, "g_bModelTint1", 1f);
            if (!hasTint2)
            {
                float defaultL2 = (!hasTint1 && EnvBlendLayer2IsVariantReveal(matData, vmatPath)) ? 0f : 1f;
                SetFloatIfPresent(material, "g_bModelTint2", defaultL2);
            }
        }

        private static bool EnvBlendLayer2IsVariantReveal(IDictionary<string, object> matData, string vmatPath)
        {
            string layer1 = LayerLeaf(matData, "layer_name_1");
            string layer2 = LayerLeaf(matData, "layer_name_2");
            if (string.IsNullOrEmpty(layer1) || string.IsNullOrEmpty(layer2))
                return false;

            if (layer2 == layer1 + "b" || layer2 == layer1 + "c")
                return true;

            string pathLeaf = Path.GetFileNameWithoutExtension((vmatPath ?? "").Replace('\\', '/')).ToLowerInvariant();
            return pathLeaf.Contains("facade_01_basic")
                && layer1 == "inferno_plaster_facade_01"
                && layer2 == "inferno_plaster_facade_01b";
        }

        private static void ApplyKnownEnvBlendMaterialOverrides(Material material, string vmatPath)
        {
            string path = (vmatPath ?? "").Replace('\\', '/').Trim().ToLowerInvariant();
            if (path.EndsWith(".vmat", StringComparison.Ordinal))
                path = path.Substring(0, path.Length - 5);

            if (path == "materials/trim/inferno_stone_trim_01_grass_blend")
            {
                // This trim/soil aggregate blend matches CS2 with a sharper
                // paint curve and default soil zero point. The generic height
                // texture mean centering over-biases the soil layer here.
                SetFloatIfPresent(material, "g_flHeightMapZeroPoint2", 0.5f);
                SetFloatIfPresent(material, "g_flVertexPower", 2.5f);
            }

            if (path == "materials/de_inferno/soil/inferno_soil_trail_01")
            {
                // Layer 1 is mossy soil_04; layer 2 is the beige trail soil_03.
                // Keep the imported Source height settings intact, but reduce
                // layer-2 visibility so the moss stays visible on painted trails.
                SetFloatIfPresent(material, "g_flLayer2Visibility", 0.8f);
            }

            if (path == "materials/de_inferno/trim/inferno_trim_plywood01_plywood02_blend")
            {
                // Used by agg_2efd5e_0/1. This material needs authored
                // height influence for the paint transition; forcing Scale1
                // to zero makes the plywood blend look wrong.
                SetFloatIfPresent(material, "g_flHeightMapScale1", 0.2f);
                SetFloatIfPresent(material, "g_flHeightMapScale2", 2f);
            }

            if (path == "materials/de_inferno/ground/inferno_tile_floor_02_blend"
                || path == "materials/de_inferno/ground/inferno_tile_floor_03_blend")
            {
                // These floor blends use a light border tint in Source 2 data,
                // but on the URP blend shader it shows up as a white painted edge.
                SetFloatIfPresent(material, "g_flLayerBorderStrength", 0f);
            }

        }

        private static string LayerLeaf(IDictionary<string, object> matData, string key)
        {
            if (matData == null || !matData.TryGetValue(key, out var raw) || raw == null)
                return "";
            string value = raw.ToString().Replace('\\', '/').Trim();
            if (value.EndsWith(".vmat", StringComparison.OrdinalIgnoreCase))
                value = value.Substring(0, value.Length - 5);
            int slash = value.LastIndexOf('/');
            if (slash >= 0)
                value = value.Substring(slash + 1);
            return value.ToLowerInvariant();
        }

        private static bool HasAnyMaterialKey(IDictionary<string, object> matData, params string[] keys)
        {
            if (matData == null || keys == null) return false;
            foreach (string key in keys)
            {
                if (string.IsNullOrEmpty(key)) continue;
                if (!matData.TryGetValue(key, out var value) || value == null)
                    continue;
                if (value is string s && string.IsNullOrWhiteSpace(s))
                    continue;
                return true;
            }
            return false;
        }

        private static void SetFloatIfPresent(Material material, string prop, float value)
        {
            if (material != null && material.HasProperty(prop))
                material.SetFloat(prop, value);
        }

        private static void SetFloatDefaultIfUnauthored(Material material, IDictionary<string, object> matData,
                                                        string prop, float value, params string[] sourceKeys)
        {
            if (!HasAnyMaterialKey(matData, sourceKeys))
                SetFloatIfPresent(material, prop, value);
        }

        private static void BindFloatProp(Material material, IDictionary<string, object> matData, string srcKey, string prop)
        {
            if (!matData.TryGetValue(srcKey, out var v) || v == null) return;
            if (!material.HasProperty(prop)) return;
            try { material.SetFloat(prop, (float)Convert.ToDouble(v)); } catch { }
        }

        private static void BindVec4Prop(Material material, IDictionary<string, object> matData, string srcKey, string prop)
        {
            if (!matData.TryGetValue(srcKey, out var v) || !(v is IList<object> arr)) return;
            if (!material.HasProperty(prop)) return;
            float x = arr.Count > 0 ? ToFloat(arr[0]) : 0f;
            float y = arr.Count > 1 ? ToFloat(arr[1]) : 0f;
            float z = arr.Count > 2 ? ToFloat(arr[2]) : 0f;
            float w = arr.Count > 3 ? ToFloat(arr[3]) : 0f;
            material.SetVector(prop, new Vector4(x, y, z, w));
        }

        private static void BindColor(Material material, IDictionary<string, object> matData, string srcKey, string prop)
        {
            if (!matData.TryGetValue(srcKey, out var v) || !(v is IList<object> arr)) return;
            if (arr.Count < 3 || !material.HasProperty(prop)) return;
            float r = ToFloat(arr[0]);
            float g = ToFloat(arr[1]);
            float b = ToFloat(arr[2]);
            float a = arr.Count >= 4 ? ToFloat(arr[3]) : 1f;
            material.SetColor(prop, new Color(r, g, b, a));
        }

        private static int AsInt(IDictionary<string, object> matData, string key, int fallback)
        {
            if (!matData.TryGetValue(key, out var v) || v == null) return fallback;
            try { return Convert.ToInt32(v); } catch { return fallback; }
        }

        private static bool IsTruthyValue(object v)
        {
            if (v == null) return false;
            if (v is bool b) return b;
            if (v is double d) return d != 0;
            if (v is long l) return l != 0;
            if (v is string s) return s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        private static string MapToUrpLitProperty(string sourceKey)
        {
            if (sourceKey.StartsWith("g_tColor", StringComparison.Ordinal) ||
                sourceKey.StartsWith("TextureColor", StringComparison.Ordinal)) return "_BaseMap";
            if (sourceKey.StartsWith("g_tNormal", StringComparison.Ordinal) ||
                sourceKey.StartsWith("TextureNormal", StringComparison.Ordinal)) return "_BumpMap";
            if (sourceKey.StartsWith("g_tORM", StringComparison.Ordinal) ||
                sourceKey.StartsWith("g_tMask", StringComparison.Ordinal)) return "_MetallicGlossMap";
            if (sourceKey.StartsWith("g_tAmbientOcclusion", StringComparison.Ordinal)) return "_OcclusionMap";
            return null;
        }

        // ----------------------------------------------------------------
        //  Helpers
        // ----------------------------------------------------------------
        private static float ToFloat(object o)
        {
            if (o == null) return 0f;
            try { return (float)Convert.ToDouble(o); } catch { return 0f; }
        }

        // Cache so we only read each heightmap texture once per import, even
        // when 50+ materials share the same texture. Lifetime is one
        // BuildMaterials() call - static field reset on assembly reload.
        private static Dictionary<string, float> s_HeightmapMeanCache;

        // Read the heightmap texture for `texProp` on `material`, compute the
        // mean of its R channel (in 0..1), and set `zpProp` on the material to
        // that value. Heightmaps are marked Readable during ImportTexture so
        // sampling here is cheap and reentrancy-safe. Silent on any failure -
        // the shader's compile-time default (0.5) remains the fallback.
        private static void ApplyHeightmapZeroPointCorrection(Material material, string texProp, string zpProp)
        {
            if (!material.HasProperty(texProp)) return;
            if (!material.HasProperty(zpProp))  return;

            var tex = material.GetTexture(texProp) as Texture2D;
            if (tex == null) return;
            string path = AssetDatabase.GetAssetPath(tex);
            if (string.IsNullOrEmpty(path)) return;

            if (s_HeightmapMeanCache == null)
                s_HeightmapMeanCache = new Dictionary<string, float>(StringComparer.Ordinal);

            if (!s_HeightmapMeanCache.TryGetValue(path, out float mean))
            {
                mean = SampleTextureRChannelMean(tex);
                s_HeightmapMeanCache[path] = mean;
            }

            material.SetFloat(zpProp, mean);
        }

        // Strided sample of the R channel across the texture. We don't need
        // every pixel - 4096 evenly-spaced samples are enough for mean within
        // ~1% of the true value on a 512x512 heightmap.
        private static float SampleTextureRChannelMean(Texture2D tex)
        {
            try
            {
                var pixels = tex.GetPixels32();
                int n = pixels.Length;
                if (n == 0) return 0.5f;
                int stride = System.Math.Max(1, n / 4096);
                long sum = 0;
                int counted = 0;
                for (int i = 0; i < n; i += stride)
                {
                    sum += pixels[i].r;
                    counted++;
                }
                return (float)((sum / (double)counted) / 255.0);
            }
            catch
            {
                return 0.5f;
            }
        }

        private static void EnsureAssetFolder(string assetPath)
        {
            if (AssetDatabase.IsValidFolder(assetPath)) return;
            string parent = Path.GetDirectoryName(assetPath).Replace('\\', '/');
            string leaf = Path.GetFileName(assetPath);
            if (!AssetDatabase.IsValidFolder(parent)) EnsureAssetFolder(parent);
            AssetDatabase.CreateFolder(parent, leaf);
        }
    }
}
