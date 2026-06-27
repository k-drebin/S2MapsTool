using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using S2Bridge;

public static class URPSetup
{
    private const string SettingsFolder = "Assets/Settings";
    private const string RendererPath   = SettingsFolder + "/URP_ForwardRenderer.asset";
    private const string PipelinePath   = SettingsFolder + "/URP_PipelineAsset.asset";

    // Invoked from the Setup tab of the S2 Bridge window. The standalone
    // [MenuItem] entry was removed in v1.0 — there's a single window now
    // that hosts URP setup, the map picker, and the foliage wind toggles.
    public static void Setup()
    {
        if (!AssetDatabase.IsValidFolder(SettingsFolder))
            AssetDatabase.CreateFolder("Assets", "Settings");

        var rendererData = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(RendererPath);
        if (rendererData == null)
        {
            rendererData = ScriptableObject.CreateInstance<UniversalRendererData>();
            AssetDatabase.CreateAsset(rendererData, RendererPath);
        }

        var pipelineAsset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(PipelinePath);
        if (pipelineAsset == null)
        {
            pipelineAsset = ScriptableObject.CreateInstance<UniversalRenderPipelineAsset>();
            AssetDatabase.CreateAsset(pipelineAsset, PipelinePath);

            var rpSo = new SerializedObject(pipelineAsset);
            var rendererList = rpSo.FindProperty("m_RendererDataList");
            rendererList.arraySize = 1;
            rendererList.GetArrayElementAtIndex(0).objectReferenceValue = rendererData;
            var defaultIndex = rpSo.FindProperty("m_DefaultRendererIndex");
            if (defaultIndex != null) defaultIndex.intValue = 0;
            rpSo.ApplyModifiedPropertiesWithoutUndo();
        }

        ConfigureRenderer(rendererData);
        ConfigurePipeline(pipelineAsset);
        S2BridgeImporter.EnsureScreenSpaceAmbientOcclusion();
        ConfigurePlayerSettings();

        EditorUtility.SetDirty(pipelineAsset);
        EditorUtility.SetDirty(rendererData);

        GraphicsSettings.defaultRenderPipeline = pipelineAsset;
        QualitySettings.renderPipeline = pipelineAsset;

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        S2Log.Info("[S2 Bridge] URP pipeline configured: Forward+, per-object cap 8, HDR on, additional light shadows on, Linear color space.");
        EditorUtility.DisplayDialog("URP Setup Complete",
            "URP pipeline configured for CS2 maps:\n" +
            "  - Rendering Path: Forward+\n" +
            "  - Per-Object Light Limit: 8\n" +
            "  - Additional Light Shadows: enabled\n" +
            "  - HDR: enabled\n" +
            "  - Color Space: Linear\n\n" +
            "Next: Tools > S2 Bridge > Import Map Folder...", "OK");
    }

    // Forward+ removes URP's per-object light cap by switching to tile-based
    // light culling — the only sane mode for a 30+ light CS2 map. Setting via
    // SerializedObject runs URP's internal migration so tile-binning state
    // gets initialized properly (raw YAML edits skip that and produce a
    // half-configured renderer that can't bind any lights).
    private static void ConfigureRenderer(UniversalRendererData rendererData)
    {
        var so = new SerializedObject(rendererData);
        var renderingMode = so.FindProperty("m_RenderingMode");
        if (renderingMode != null)
            renderingMode.enumValueIndex = (int)RenderingMode.ForwardPlus;
        var shadowTransparent = so.FindProperty("m_ShadowTransparentReceive");
        if (shadowTransparent != null)
            shadowTransparent.boolValue = true;
        // Post-processing must be enabled on the renderer for the per-map
        // VolumeProfile (ACES tonemap, post-exposure, contrast, saturation,
        // bloom, vignette) to actually run. Without this it's all silently
        // bypassed and the map renders as raw albedo + sun light only.
        // URP renamed this field 14 -> 17 (Unity 6): from `m_PostProcessData`
        // to `postProcessData` (no `m_` prefix). Try the new name first,
        // fall back to the old one so the bridge still works on 2022 LTS.
        var postProc = so.FindProperty("postProcessData") ?? so.FindProperty("m_PostProcessData");
        if (postProc != null && postProc.objectReferenceValue == null)
        {
            // Locate URP's stock PostProcessData asset shipped with the
            // package - this carries the LUT / shader references the post
            // stack needs at runtime. GUID lookup is cheaper than string
            // search and survives URP version bumps.
            var guids = AssetDatabase.FindAssets("t:PostProcessData");
            foreach (var g in guids)
            {
                var p = AssetDatabase.GUIDToAssetPath(g);
                var asset = AssetDatabase.LoadMainAssetAtPath(p);
                if (asset != null && asset.GetType().Name == "PostProcessData")
                {
                    postProc.objectReferenceValue = asset;
                    break;
                }
            }
        }
        so.ApplyModifiedPropertiesWithoutUndo();
    }

    // Per-object limit is a Forward fallback (Forward+ ignores it), but
    // setting it to 8 keeps things sane if the user ever flips back. HDR is
    // required so the imported sky EXR doesn't clip; additional light
    // shadows let the 30+ spots/points cast soft shadows for the bake.
    private static void ConfigurePipeline(UniversalRenderPipelineAsset pipelineAsset)
    {
        pipelineAsset.renderScale = 1.0f;
        pipelineAsset.supportsCameraOpaqueTexture = true;
        pipelineAsset.supportsCameraDepthTexture = true;

        var so = new SerializedObject(pipelineAsset);

        var hdr = so.FindProperty("m_SupportsHDR");
        if (hdr != null) hdr.boolValue = true;

        var addPerObjLimit = so.FindProperty("m_AdditionalLightsPerObjectLimit");
        if (addPerObjLimit != null) addPerObjLimit.intValue = 8;

        var addRenderMode = so.FindProperty("m_AdditionalLightsRenderingMode");
        if (addRenderMode != null) addRenderMode.intValue = (int)LightRenderingMode.PerPixel;

        var addShadows = so.FindProperty("m_AdditionalLightShadowsSupported");
        if (addShadows != null) addShadows.boolValue = true;

        var mainShadows = so.FindProperty("m_MainLightShadowsSupported");
        if (mainShadows != null) mainShadows.boolValue = true;

        var anyShadows = so.FindProperty("m_AnyShadowsSupported");
        if (anyShadows != null) anyShadows.boolValue = true;

        var mainShadowResolution = so.FindProperty("m_MainLightShadowmapResolution");
        if (mainShadowResolution != null) mainShadowResolution.intValue = 4096;

        var additionalShadowResolution = so.FindProperty("m_AdditionalLightsShadowmapResolution");
        if (additionalShadowResolution != null) additionalShadowResolution.intValue = 4096;

        var shadowAtlasResolution = so.FindProperty("m_ShadowAtlasResolution");
        if (shadowAtlasResolution != null) shadowAtlasResolution.intValue = 4096;

        var softShadows = so.FindProperty("m_SoftShadowsSupported");
        if (softShadows != null) softShadows.boolValue = true;

        SetBoolIfPresent(so, "m_PrefilteringModeScreenSpaceOcclusion", true);
        SetBoolIfPresent(so, "m_PrefilterSSAODepthNormals", true);
        SetBoolIfPresent(so, "m_PrefilterSSAOSourceDepthHigh", true);
        SetBoolIfPresent(so, "m_PrefilterSSAOBlueNoise", true);
        SetBoolIfPresent(so, "m_PrefilterSSAOSampleCountMedium", true);

        var softShadowQuality = so.FindProperty("m_SoftShadowQuality");
        if (softShadowQuality != null) softShadowQuality.intValue = 3;

        var cascadeCount = so.FindProperty("m_ShadowCascadeCount");
        if (cascadeCount != null) cascadeCount.intValue = 4;

        var shadowDistance = so.FindProperty("m_ShadowDistance");
        if (shadowDistance != null) shadowDistance.floatValue = 500f;

        var shadowDepthBias = so.FindProperty("m_ShadowDepthBias");
        if (shadowDepthBias != null) shadowDepthBias.floatValue = 0.035f;

        var shadowNormalBias = so.FindProperty("m_ShadowNormalBias");
        if (shadowNormalBias != null) shadowNormalBias.floatValue = 0.22f;

        var cascadeBorder = so.FindProperty("m_CascadeBorder");
        if (cascadeBorder != null) cascadeBorder.floatValue = 0.05f;

        // Unity 6 / URP 17 visual-parity-with-U2022 settings.
        // Both default to U6 values that change rendering math compared
        // to U2022/URP 14, so the same materials look subtly off. Force
        // them back to U2022-equivalent behavior.
        //
        //   m_ReflectionProbeAtlas (U6-only, default 1): packs reflection
        //   probes into a single atlas. U2022 had per-probe cubemaps.
        //   Atlas changes specular-probe sampling and reflection probe
        //   blending behavior. Set to 0 for legacy per-probe.
        //
        //   m_PrefilterUseLegacyLightmaps (U6-only, default 0): U6 uses
        //   new lightmap encoding that subtly shifts brightness/gamma
        //   on imported lightmaps. Set to 1 to use U2022 encoding so
        //   maps imported under U2022 keep their original look.
        var probeAtlas = so.FindProperty("m_ReflectionProbeAtlas");
        if (probeAtlas != null) probeAtlas.boolValue = false;
        var legacyLm = so.FindProperty("m_PrefilterUseLegacyLightmaps");
        if (legacyLm != null) legacyLm.boolValue = true;

        so.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void SetBoolIfPresent(SerializedObject so, string propertyName, bool value)
    {
        var prop = so.FindProperty(propertyName);
        if (prop != null && prop.propertyType == SerializedPropertyType.Boolean)
            prop.boolValue = value;
    }

    // Linear color space is required for the imported albedos and the sky
    // EXR to read correctly — Gamma space double-applies sRGB and washes
    // everything out.
    private static void ConfigurePlayerSettings()
    {
        if (PlayerSettings.colorSpace != ColorSpace.Linear)
            PlayerSettings.colorSpace = ColorSpace.Linear;
    }
}
