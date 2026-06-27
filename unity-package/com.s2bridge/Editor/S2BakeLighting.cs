using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

namespace S2Bridge
{
    internal enum S2BakeLightingResult
    {
        BakeStarted,
        PreviewApplied,
        AlreadyRunning,
        MissingMapRoot,
        BakeRejected
    }

    internal enum S2BakeLightingQuality
    {
        Low,
        Medium,
        High
    }

    internal static class S2BakeLighting
    {
        private const float DefaultAdenexScale = 2.3f;
        private const float PreviewShadowDistance = 300f;
        private const int LocalPreviewShadowBudget = 32;
        private const double BakeStallTimeoutSeconds = 12.0 * 60.0;
        private const float BakeProgressEpsilon = 0.0005f;

        private static string s_ActiveBakeMapName;
        private static double s_LastBakeProgressTime;
        private static float s_LastBakeProgress;
        private static bool s_RealtimeRestoreScheduled;
        private static readonly List<GameObject> s_DisabledBakeProbeGroups = new List<GameObject>();

        public static void ShowBakeQualityPopup()
        {
            S2BakeQualityPopup.Open(quality =>
                BakeFromMapDirInternal(null, showDialog: true, out _, quality, allowUnityBake: true));
        }

        public static S2BakeLightingResult ApplyPreviewLightingFromActiveScene()
        {
            return BakeFromMapDirInternal(null, showDialog: true, out _, S2BakeLightingQuality.Low, allowUnityBake: false);
        }

        public static S2BakeLightingResult BakeFromMapDir(string mapDir)
        {
            return BakeFromMapDir(mapDir, S2BakeLightingQuality.Low);
        }

        public static S2BakeLightingResult BakeFromMapDir(string mapDir, S2BakeLightingQuality quality)
        {
            return BakeFromMapDirInternal(mapDir, showDialog: true, out _, quality, allowUnityBake: true);
        }

        public static S2BakeLightingResult BakeFromMapDirQuiet(string mapDir, out string message)
        {
            return BakeFromMapDirInternal(mapDir, showDialog: false, out message, S2BakeLightingQuality.Low, allowUnityBake: false);
        }

        private static S2BakeLightingResult BakeFromMapDirInternal(
            string mapDir,
            bool showDialog,
            out string message,
            S2BakeLightingQuality quality,
            bool allowUnityBake)
        {
            if (Lightmapping.isRunning)
            {
                message = "Unity is already baking lighting.";
                if (showDialog)
                    EditorUtility.DisplayDialog("S2 Bridge", message, "OK");
                return S2BakeLightingResult.AlreadyRunning;
            }

            string mapName = ResolveMapName(mapDir);
            if (!TryResolveSelectedMapScene(mapName, "bake lighting", showDialog, out var scene, out var mapRoot, out _))
            {
                message = $"Imported scene or map root was not found for '{mapName}'.";
                return S2BakeLightingResult.MissingMapRoot;
            }

            string mapAssetFolder = "Assets/CSGO/Maps/" + SanitizeAssetSegment(mapName);
            var uvAudit = AuditLightmapUvState(mapAssetFolder);
            if (uvAudit.TotalModelImporters > 0 &&
                (uvAudit.GeneratedSecondaryUv == 0 || uvAudit.BakeSafeUvLayout < uvAudit.TotalModelImporters))
            {
                S2Log.Warning($"[S2 Bridge] Bake UV preflight for {mapName}: " +
                              $"{uvAudit.TotalModelImporters} FBX importer(s), " +
                              $"{uvAudit.GeneratedSecondaryUv} have Unity-generated secondary UVs, " +
                              $"{uvAudit.BakeSafeUvLayout} have the bake-safe Source UV layout. " +
                              "Unity bake will continue for the explicit Bake Lighting action, but unsafe " +
                              "individual renderers will still be excluded by the pre-bake validator.");
            }

            if (!allowUnityBake)
            {
                string reason = showDialog
                    ? "the Bridge Bake Lighting button now uses the fast preview path while Unity LightBaker support is being fixed."
                    : "the automatic import lighting pass does not start Unity LightBaker.";
                S2Log.Info($"[S2 Bridge] Applying realtime bake-look preview for {mapName}. " +
                           "No Unity LightBaker bake will be started.");
                message = $"Bake-look preview lighting applied for {mapName}; Unity LightBaker was not started.";
                ApplyBakePreviewOnly(scene, mapRoot, mapName, uvAudit,
                    reason,
                    showDialog);
                return S2BakeLightingResult.PreviewApplied;
            }

            var lightingSettings = PrepareLightingSettings(mapAssetFolder, mapName, quality);
            PrepareRenderSettings();
            ApplyBakedSkyboxLook(mapAssetFolder);
            EnsureBakePipelineSettings(quality);
            S2RealtimeLightingCompensation.DisableForBake();
            var bakeCandidates = PrepareStaticRenderers(mapRoot.transform, mapAssetFolder, mapName, quality);
            if (bakeCandidates.Included == 0)
            {
                message = $"Bake-look preview lighting applied for {mapName}; no bake-safe static renderers passed the pre-bake validator.";
                ApplyBakePreviewOnly(scene, mapRoot, mapName, uvAudit,
                    "no bake-safe static renderers passed the pre-bake validator.",
                    showDialog);
                return S2BakeLightingResult.PreviewApplied;
            }
            int disabledProbeGroups = DisableLightProbeGroupsForBake(mapRoot.transform);
            RestoreRealtimeLights(mapRoot.transform, ResolveMapDir(mapDir, mapName), mapName);
            S2BridgeImporter.ApplyMapLightIntensityOverridesPublic(mapRoot.transform, mapName);
            var lightAudit = PrepareLights(mapRoot.transform, quality);

            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);

            Lightmapping.Clear();
            bool started = Lightmapping.BakeAsync();
            if (started)
            {
                StartBakeMonitor(mapName);
                message = $"Lighting bake started for {mapRoot.name} with {GetQualityLabel(quality)} quality.";
                S2Log.Info($"[S2 Bridge] Lighting bake started for {mapRoot.name}: " +
                           $"quality={GetQualityLabel(quality)}, " +
                           $"{bakeCandidates.Included} bake-safe renderer(s), " +
                           $"{bakeCandidates.Excluded} renderer(s) excluded, " +
                           $"{lightAudit.BakedLocal} local light(s) baked, " +
                           $"{lightAudit.Directional} directional light(s), " +
                           $"{disabledProbeGroups} probe group(s) disabled for bake, " +
                           $"lightingSettings={(lightingSettings != null ? lightingSettings.name : "<default>")}, " +
                           $"generatedBakeUV={uvAudit.GeneratedSecondaryUv}/{uvAudit.TotalModelImporters} FBX, " +
                           $"bakeSafeUV={uvAudit.BakeSafeUvLayout}/{uvAudit.TotalModelImporters} FBX, " +
                           "backend=Progressive CPU, packer=Unity, " +
                           "mode=Baked local lights + mixed Shadowmask sun.");
                return S2BakeLightingResult.BakeStarted;
            }

            message = "Unity refused to start the lighting bake. Check the Console for lightmapper errors.";
            ApplyBakePreviewOnly(scene, mapRoot, mapName, uvAudit,
                "Unity refused to start the guarded real bake.",
                showDialog: false);
            if (showDialog)
                EditorUtility.DisplayDialog("S2 Bridge", message, "OK");
            return S2BakeLightingResult.BakeRejected;
        }

        private static void ApplyBakePreviewOnly(Scene scene, GameObject mapRoot, string mapName,
            BakeUvAudit uvAudit, string skipReason, bool showDialog)
        {
            ClearUnityBakeData();
            RestoreDisabledBakeProbeGroups();

            int renderers = ClearBakedRendererState(mapRoot.transform);
            int lights = RestoreRealtimeLights(mapRoot.transform, ResolveMapDir(null, mapName), mapName);
            RestoreImportEnvironment(mapRoot.transform, mapName);
            S2BridgeImporter.ApplyMapLightIntensityOverridesPublic(mapRoot.transform, mapName);
            EnsurePreviewShadowPipelineSettings();
            S2BridgeImporter.EnsureScreenSpaceAmbientOcclusion();
            S2RealtimeLightingCompensation.ApplyGameLike();
            DynamicGI.UpdateEnvironment();

            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);

            S2Log.Info($"[S2 Bridge] Bake-look preview lighting applied for {mapRoot.name}: " +
                       $"{renderers} renderer(s) cleared from baked GI, {lights} realtime preview light(s), " +
                       $"generatedBakeUV={uvAudit.GeneratedSecondaryUv}/{uvAudit.TotalModelImporters} FBX, " +
                       $"bakeSafeUV={uvAudit.BakeSafeUvLayout}/{uvAudit.TotalModelImporters} FBX. " +
                       $"No Unity bake was started because {skipReason}");
            if (showDialog)
                EditorUtility.DisplayDialog("S2 Bridge",
                    $"Game-like preview lighting applied for {mapName}.\n\n" +
                    "The final Unity Shadowmask bake was skipped because " + skipReason + "\n\n" +
                    "Realtime Source lights, sky, fog, post-processing, shadows, and material compensation were applied without starting LightBaker.",
                    "OK");
        }

        public static void CancelBake()
        {
            if (!Lightmapping.isRunning)
            {
                EditorUtility.DisplayDialog("S2 Bridge", "No lighting bake is running.", "OK");
                return;
            }
            Lightmapping.Cancel();
            ScheduleRealtimeRestore("the lighting bake was cancelled.");
            S2Log.Info("[S2 Bridge] Lighting bake cancelled; realtime import lighting will be restored.");
        }

        private static void StartBakeMonitor(string mapName)
        {
            StopBakeMonitor();
            s_ActiveBakeMapName = mapName;
            s_LastBakeProgress = Mathf.Max(0f, Lightmapping.buildProgress);
            s_LastBakeProgressTime = EditorApplication.timeSinceStartup;
            s_RealtimeRestoreScheduled = false;
            Lightmapping.bakeCompleted += OnBakeCompleted;
            Lightmapping.bakeCancelled += OnBakeCancelled;
            EditorApplication.update += MonitorBakeProgress;
        }

        private static void StopBakeMonitor()
        {
            Lightmapping.bakeCompleted -= OnBakeCompleted;
            Lightmapping.bakeCancelled -= OnBakeCancelled;
            EditorApplication.update -= MonitorBakeProgress;
            s_ActiveBakeMapName = null;
        }

        private static void MonitorBakeProgress()
        {
            if (!Lightmapping.isRunning)
                return;

            float progress = Mathf.Max(0f, Lightmapping.buildProgress);
            if (progress > s_LastBakeProgress + BakeProgressEpsilon)
            {
                s_LastBakeProgress = progress;
                s_LastBakeProgressTime = EditorApplication.timeSinceStartup;
                return;
            }

            double stalledFor = EditorApplication.timeSinceStartup - s_LastBakeProgressTime;
            if (stalledFor < BakeStallTimeoutSeconds)
                return;

            string mapName = s_ActiveBakeMapName;
            S2Log.Error($"[S2 Bridge] Lighting bake for {mapName} made no progress for " +
                        $"{BakeStallTimeoutSeconds / 60.0:F0} minutes at {progress:P1}; cancelling it.");
            Lightmapping.Cancel();
            ScheduleRealtimeRestore("the guarded bake watchdog detected a stalled LightBaker job.");
        }

        private static void OnBakeCompleted()
        {
            string mapName = s_ActiveBakeMapName;
            StopBakeMonitor();
            s_RealtimeRestoreScheduled = false;
            int restoredProbeGroups = RestoreDisabledBakeProbeGroups();
            // DisableForBake() is deliberately temporary. Leaving it active
            // after LightBaker finishes replaces the accepted Source-like
            // material/GI response with raw Unity lightmaps. Restore the same
            // bounded compensation used by realtime preview; the baked
            // Shadowmask and lightmaps remain bound and keep their shadows.
            S2RealtimeLightingCompensation.ApplyGameLike();
            S2BridgeImporter.EnsureScreenSpaceAmbientOcclusion();
            QualitySettings.shadowmaskMode = ShadowmaskMode.DistanceShadowmask;
            DynamicGI.UpdateEnvironment();
            Scene scene = EditorSceneManager.GetActiveScene();
            if (scene.IsValid())
            {
                EditorSceneManager.MarkSceneDirty(scene);
                EditorSceneManager.SaveScene(scene);
            }
            S2Log.Info($"[S2 Bridge] Lighting bake completed for {mapName}; " +
                       $"{restoredProbeGroups} probe group(s) restored; " +
                       "game-look compensation restored with baked Shadowmask retained.");
        }

        private static void ApplyBakedRuntimePerformanceState(Scene scene)
        {
            if (!scene.IsValid())
                return;

            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var light in root.GetComponentsInChildren<Light>(true))
                {
                    if (light == null) continue;
                    if (light.type == LightType.Directional)
                    {
                        light.shadowStrength = Mathf.Clamp(light.shadowStrength > 0f ? light.shadowStrength : 0.72f, 0.62f, 0.78f);
                        light.shadowBias = 0.018f;
                        light.shadowNormalBias = 0.18f;
                        light.shadowNearPlane = 0.1f;
                    }
                    else
                    {
                        light.lightmapBakeType = LightmapBakeType.Baked;
                        light.shadows = LightShadows.None;
                        light.shadowStrength = 0f;
                    }
                    EditorUtility.SetDirty(light);
                }
            }

            ApplyBakedRuntimePipelineSettings();
        }

        private static void ApplyBakedRuntimePipelineSettings()
        {
            QualitySettings.shadows = UnityEngine.ShadowQuality.All;
            QualitySettings.shadowDistance = Mathf.Min(QualitySettings.shadowDistance, 220f);
            QualitySettings.shadowResolution = UnityEngine.ShadowResolution.High;
            QualitySettings.shadowCascades = Mathf.Min(QualitySettings.shadowCascades, 2);
            QualitySettings.shadowProjection = UnityEngine.ShadowProjection.StableFit;

            var pipeline = GraphicsSettings.defaultRenderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null)
                pipeline = QualitySettings.renderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null)
                return;

            var so = new SerializedObject(pipeline);
            SetSerializedBool(so, "m_MainLightShadowsSupported", true);
            SetSerializedBool(so, "m_AdditionalLightShadowsSupported", false);
            SetSerializedBool(so, "m_AnyShadowsSupported", true);
            SetSerializedBool(so, "m_SoftShadowsSupported", true);
            SetSerializedInt(so, "m_MainLightShadowmapResolution", 2048);
            SetSerializedInt(so, "m_AdditionalLightsShadowmapResolution", 1024);
            SetSerializedInt(so, "m_ShadowAtlasResolution", 2048);
            SetSerializedInt(so, "m_ShadowCascadeCount", 2);
            SetSerializedInt(so, "m_SoftShadowQuality", 1);
            SetSerializedFloat(so, "m_ShadowDepthBias", 0.035f);
            SetSerializedFloat(so, "m_ShadowNormalBias", 0.22f);
            SetSerializedFloat(so, "m_CascadeBorder", 0.05f);

            var shadowDistance = so.FindProperty("m_ShadowDistance");
            if (shadowDistance != null && shadowDistance.propertyType == SerializedPropertyType.Float)
                shadowDistance.floatValue = Mathf.Min(shadowDistance.floatValue, 220f);

            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(pipeline);
        }

        private static void OnBakeCancelled()
        {
            StopBakeMonitor();
            ScheduleRealtimeRestore("Unity cancelled the lighting bake.");
        }

        private static void ScheduleRealtimeRestore(string reason)
        {
            if (s_RealtimeRestoreScheduled)
                return;

            s_RealtimeRestoreScheduled = true;
            EditorApplication.delayCall += () =>
            {
                if (Lightmapping.isRunning)
                {
                    s_RealtimeRestoreScheduled = false;
                    ScheduleRealtimeRestore(reason);
                    return;
                }

                s_RealtimeRestoreScheduled = false;
                if (!RestoreRealtimeFromMapDirInternal(null, showDialog: false, out string restoreMessage))
                {
                    S2Log.Warning($"[S2 Bridge] Could not restore realtime lighting after {reason}");
                    return;
                }

                S2Log.Warning($"[S2 Bridge] {reason} {restoreMessage}");
            };
        }

        public static void RestoreRealtimeFromMapDir(string mapDir)
        {
            RestoreRealtimeFromMapDirInternal(mapDir, showDialog: true, out _);
        }

        public static bool RestoreRealtimeFromMapDirQuiet(string mapDir, out string message)
        {
            return RestoreRealtimeFromMapDirInternal(mapDir, showDialog: false, out message);
        }

        private static bool RestoreRealtimeFromMapDirInternal(string mapDir, bool showDialog, out string message)
        {
            string mapName = ResolveMapName(mapDir);
            StopBakeMonitor();
            if (Lightmapping.isRunning)
            {
                Lightmapping.Cancel();
                S2Log.Info("[S2 Bridge] Cancelled running bake before restoring realtime import lighting.");
            }

            if (!TryResolveSelectedMapScene(mapName, "restore realtime lighting", showDialog, out var scene, out var mapRoot, out message))
                return false;

            ClearUnityBakeData();
            RestoreDisabledBakeProbeGroups();

            string resolvedMapDir = ResolveMapDir(mapDir, mapName);
            int renderers = ClearBakedRendererState(mapRoot.transform);
            int lights = RestoreRealtimeLights(mapRoot.transform, resolvedMapDir, mapName);
            RestoreImportEnvironment(mapRoot.transform, mapName);
            S2BridgeImporter.ApplyMapLightIntensityOverridesPublic(mapRoot.transform, mapName);
            EnsurePreviewShadowPipelineSettings();
            S2BridgeImporter.EnsureScreenSpaceAmbientOcclusion();
            S2RealtimeLightingCompensation.ApplyGameLike();
            DynamicGI.UpdateEnvironment();
            int envBlendMaterials = S2MaterialBuilderV2.ApplyEnvBlendAdenexDefaultsInFolder(
                "Assets/CSGO/Maps/" + mapName);

            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);

            S2Log.Info($"[S2 Bridge] Realtime import lighting restored for {mapRoot.name}: " +
                       $"{lights} light(s), {renderers} renderer(s), " +
                       $"{envBlendMaterials} envblend material(s) reset, Unity bake data cleared.");
            message = $"Realtime import lighting restored for {mapRoot.name}. Lights={lights}, renderers={renderers}, envblendMaterials={envBlendMaterials}.";
            if (showDialog)
                EditorUtility.DisplayDialog("S2 Bridge",
                    $"Realtime import lighting restored for {mapRoot.name}.\n\n" +
                    $"Lights: {lights}\nRenderers cleared from baked GI: {renderers}\n" +
                    $"Envblend materials reset: {envBlendMaterials}\n\n" +
                    "Texture slots were not changed. Realtime material compensation is enabled.",
                    "OK");
            return true;
        }

        private static void ClearUnityBakeData()
        {
            if (Lightmapping.isRunning)
                Lightmapping.Cancel();

            Lightmapping.Clear();
            LightmapSettings.lightmaps = Array.Empty<LightmapData>();
        }

        private static string ResolveMapName(string mapDir)
        {
            if (!string.IsNullOrEmpty(mapDir) && Directory.Exists(mapDir))
                return Path.GetFileName(mapDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var scene = EditorSceneManager.GetActiveScene();
            return string.IsNullOrEmpty(scene.name) ? S2BridgeImporter.LastImportedMapName : scene.name;
        }

        private static GameObject FindMapRoot(Scene scene, string mapName)
        {
            foreach (var root in scene.GetRootGameObjects())
            {
                if (!string.IsNullOrEmpty(mapName) &&
                    string.Equals(root.name, mapName, StringComparison.OrdinalIgnoreCase))
                    return root;
            }
            if (!string.IsNullOrEmpty(mapName))
                return null;
            foreach (var root in scene.GetRootGameObjects())
            {
                if (root.transform.Find("Map") != null || root.transform.Find("Lights") != null)
                    return root;
            }
            return null;
        }

        private static bool TryResolveSelectedMapScene(
            string mapName,
            string action,
            bool showDialog,
            out Scene scene,
            out GameObject mapRoot,
            out string message)
        {
            scene = EditorSceneManager.GetActiveScene();
            mapRoot = FindMapRoot(scene, mapName);
            if (mapRoot != null)
            {
                message = "";
                return true;
            }

            if (string.IsNullOrEmpty(mapName))
            {
                message = $"No map is selected for {action}.";
                if (showDialog)
                    EditorUtility.DisplayDialog("S2 Bridge", message, "OK");
                return false;
            }

            string scenePath = GetImportedSceneAssetPath(mapName);
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(scenePath) == null)
            {
                message = $"Selected map '{mapName}' has no imported scene. Import it first, then {action}.";
                if (showDialog)
                    EditorUtility.DisplayDialog("S2 Bridge", message, "OK");
                return false;
            }

            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                message = $"Cancelled {action} before opening {mapName}.";
                return false;
            }

            scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            mapRoot = FindMapRoot(scene, mapName);
            if (mapRoot != null)
            {
                message = "";
                S2Log.Info($"[S2 Bridge] Opened selected map scene for {action}: {scenePath}");
                return true;
            }

            message = $"Imported scene for '{mapName}' opened, but its map root was not found.";
            if (showDialog)
                EditorUtility.DisplayDialog("S2 Bridge", message, "OK");
            return false;
        }

        private static string GetImportedSceneAssetPath(string mapName)
        {
            string safeName = SanitizeAssetSegment(mapName);
            return $"Assets/CSGO/Maps/{safeName}/Scenes/{safeName}.unity";
        }

        private static string ResolveMapDir(string mapDir, string mapName)
        {
            if (!string.IsNullOrEmpty(mapDir) && Directory.Exists(mapDir))
                return mapDir;

            string root = EditorPrefs.GetString("S2Bridge.DecompiledRoot", "");
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(mapName))
                return null;

            string candidate = Path.Combine(root, "maps", mapName);
            if (Directory.Exists(candidate)) return candidate;

            candidate = Path.Combine(root, mapName);
            return Directory.Exists(candidate) ? candidate : null;
        }

        private sealed class BakeCandidateAudit
        {
            public int Total;
            public int Included;
            public int Excluded;
            public int PolicyExcluded;
            public int Decals;
            public int SkippedHierarchy;
            public readonly List<string> Exclusions = new List<string>();
        }

        private sealed class BakeLightAudit
        {
            public int Total;
            public int Directional;
            public int DisabledDuplicateDirectional;
            public int BakedLocal;
        }

        private static BakeCandidateAudit PrepareStaticRenderers(
            Transform mapRoot,
            string mapAssetFolder,
            string mapName,
            S2BakeLightingQuality quality)
        {
            var audit = new BakeCandidateAudit();
            foreach (var renderer in mapRoot.GetComponentsInChildren<MeshRenderer>(true))
            {
                audit.Total++;
                if (ShouldSkipRenderer(renderer.transform))
                {
                    audit.SkippedHierarchy++;
                    ExcludeRendererFromBake(renderer, false);
                    continue;
                }
                if (IsDecalRenderer(renderer))
                {
                    audit.Decals++;
                    ExcludeRendererFromBake(renderer, true);
                    continue;
                }

                if (!ShouldBakeRendererByPolicy(renderer, out string policyReason))
                {
                    audit.PolicyExcluded++;
                    audit.Exclusions.Add($"{policyReason} | {DescribeRenderer(renderer, GetRendererMesh(renderer))}");
                    ExcludeRendererFromBake(renderer, false);
                    continue;
                }

                if (!TryValidateBakeCandidate(renderer, out string reason, out string details))
                {
                    audit.Excluded++;
                    audit.Exclusions.Add($"{reason} | {details}");
                    ExcludeRendererFromBake(renderer, false);
                    continue;
                }

                ClearRendererLightmapState(renderer);
                renderer.scaleInLightmap = GetRendererScaleInLightmap(quality);
                renderer.stitchLightmapSeams = false;
                renderer.receiveGI = ReceiveGI.Lightmaps;
                renderer.shadowCastingMode = ShadowCastingMode.On;
                renderer.receiveShadows = true;
                var flags = GameObjectUtility.GetStaticEditorFlags(renderer.gameObject);
                flags |= StaticEditorFlags.ContributeGI;
                flags |= StaticEditorFlags.ReflectionProbeStatic;
                GameObjectUtility.SetStaticEditorFlags(renderer.gameObject, flags);
                EditorUtility.SetDirty(renderer);
                audit.Included++;
            }

            WriteBakeCandidateAudit(mapAssetFolder, mapName, audit);
            S2Log.Info($"[S2 Bridge] Bake candidate preflight for {mapName}: " +
                       $"{audit.Included}/{audit.Total} renderer(s) accepted, " +
                       $"{audit.Excluded} invalid excluded, {audit.PolicyExcluded} policy excluded, " +
                       $"{audit.Decals} decal(s) excluded, " +
                       $"{audit.SkippedHierarchy} renderer(s) skipped by hierarchy.");

            if (audit.Exclusions.Count > 0)
            {
                int preview = Mathf.Min(audit.Exclusions.Count, 20);
                for (int i = 0; i < preview; i++)
                    S2Log.Warning("[S2 Bridge] Bake candidate excluded: " + audit.Exclusions[i]);
                if (audit.Exclusions.Count > preview)
                    S2Log.Warning($"[S2 Bridge] {audit.Exclusions.Count - preview} more bake candidate exclusion(s) " +
                                  "were written to the bake candidate audit file.");
            }
            return audit;
        }

        private static float GetRendererScaleInLightmap(S2BakeLightingQuality quality)
        {
            switch (quality)
            {
                case S2BakeLightingQuality.High:
                    return 0.75f;
                case S2BakeLightingQuality.Medium:
                    return 0.40f;
                default:
                    return 0.20f;
            }
        }

        private static bool ShouldBakeRendererByPolicy(MeshRenderer renderer, out string reason)
        {
            reason = "";
            if (renderer == null)
            {
                reason = "renderer is null";
                return false;
            }

            string path = GetHierarchyPath(renderer.transform);

            if (PathContains(path, "/Lights/") ||
                PathContains(path, "/LightProbes/") ||
                PathContains(path, "/Sky/") ||
                PathContains(path, "/Skybox/") ||
                PathContains(path, "/SkyboxProps/") ||
                PathContains(path, "/Wires/"))
            {
                reason = "excluded by fast-bake policy: non-world hierarchy";
                return false;
            }

            if (PathContains(path, "/World/") || path.EndsWith("/World", StringComparison.Ordinal))
                return true;

            reason = "excluded by fast-bake policy: renderer is outside World hierarchy";
            return false;
        }

        private static Mesh GetRendererMesh(MeshRenderer renderer)
        {
            if (renderer == null) return null;
            var filter = renderer.GetComponent<MeshFilter>();
            return filter != null ? filter.sharedMesh : null;
        }

        private static bool PathContains(string path, string token)
        {
            return !string.IsNullOrEmpty(path) &&
                   path.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool TryValidateBakeCandidate(MeshRenderer renderer, out string reason, out string details)
        {
            reason = "";
            details = DescribeRenderer(renderer, null);

            if (renderer == null)
            {
                reason = "renderer is null";
                return false;
            }
            if (!renderer.enabled || !renderer.gameObject.activeInHierarchy || renderer.forceRenderingOff)
            {
                reason = "renderer is disabled or inactive";
                details = DescribeRenderer(renderer, null);
                return false;
            }
            if (!HasSaneTransform(renderer.transform))
            {
                reason = "renderer transform has a zero, mirrored, or non-finite world scale";
                details = DescribeRenderer(renderer, null);
                return false;
            }

            var filter = renderer.GetComponent<MeshFilter>();
            if (filter == null)
            {
                reason = "missing MeshFilter";
                details = DescribeRenderer(renderer, null);
                return false;
            }

            var mesh = filter.sharedMesh;
            details = DescribeRenderer(renderer, mesh);
            if (mesh == null)
            {
                reason = "missing sharedMesh";
                return false;
            }

            int vertexCount = mesh.vertexCount;
            if (vertexCount < 3)
            {
                reason = $"mesh has too few vertices ({vertexCount})";
                return false;
            }
            if (mesh.subMeshCount <= 0 || TotalIndexCount(mesh) < 3)
            {
                reason = "mesh has no renderable triangle indices";
                return false;
            }
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                if (mesh.GetTopology(i) != MeshTopology.Triangles)
                {
                    reason = $"submesh {i} is not triangle topology";
                    return false;
                }
            }
            if (!HasSaneBounds(mesh.bounds) || !HasSaneBounds(renderer.bounds))
            {
                reason = "mesh or renderer bounds are invalid";
                return false;
            }
            if (Mathf.Max(renderer.bounds.size.x,
                          Mathf.Max(renderer.bounds.size.y, renderer.bounds.size.z)) < 0.25f)
            {
                reason = "renderer is too small for the static lightmap atlas";
                return false;
            }

            var materials = renderer.sharedMaterials;
            if (materials == null || materials.Length < mesh.subMeshCount)
            {
                reason = $"renderer has {materials?.Length ?? 0} material slot(s) for {mesh.subMeshCount} submesh(es)";
                return false;
            }
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                if (!IsBakeMaterialSupported(materials[i], out string materialReason))
                {
                    reason = $"submesh {i} material is not bake-safe: {materialReason}";
                    return false;
                }
            }

            string assetPath = AssetDatabase.GetAssetPath(mesh);
            if (string.IsNullOrEmpty(assetPath))
            {
                reason = "mesh has no asset path";
                return false;
            }
            if (!(AssetImporter.GetAtPath(assetPath) is ModelImporter importer))
            {
                reason = "mesh asset has no ModelImporter";
                return false;
            }
            if (!FbxContainsAsciiToken(assetPath, "S2_LIGHTMAP_DUMMY"))
            {
                reason = "FBX does not use the bake-safe Source UV layout";
                return false;
            }
            if (!importer.generateSecondaryUV)
            {
                reason = "ModelImporter does not generate secondary lightmap UVs";
                return false;
            }

            if (!mesh.HasVertexAttribute(VertexAttribute.TexCoord1) ||
                mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord1) < 2)
            {
                reason = "mesh is missing UV2/lightmap coordinates";
                return false;
            }

            if (mesh.isReadable)
            {
                var uv2 = new List<Vector2>();
                mesh.GetUVs(1, uv2);
                if (uv2.Count != vertexCount)
                {
                    reason = $"UV2 count {uv2.Count} does not match vertex count {vertexCount}";
                    return false;
                }
                for (int i = 0; i < uv2.Count; i++)
                {
                    if (!IsFinite(uv2[i].x) || !IsFinite(uv2[i].y))
                    {
                        reason = $"UV2 contains non-finite value at vertex {i}";
                        return false;
                    }
                }
            }

            return true;
        }

        private static bool HasSaneTransform(Transform transform)
        {
            if (transform == null)
                return false;

            Vector3 scale = transform.lossyScale;
            if (!IsFinite(scale.x) || !IsFinite(scale.y) || !IsFinite(scale.z))
                return false;
            if (Mathf.Abs(scale.x) < 0.00001f ||
                Mathf.Abs(scale.y) < 0.00001f ||
                Mathf.Abs(scale.z) < 0.00001f)
                return false;

            return scale.x * scale.y * scale.z > 0f;
        }

        private static bool IsBakeMaterialSupported(Material material, out string reason)
        {
            reason = "";
            if (material == null)
            {
                reason = "material is null";
                return false;
            }
            if (material.shader == null)
            {
                reason = "shader is null";
                return false;
            }

            string shaderName = material.shader.name ?? "";
            if (shaderName == "S2Source/cs2_decal" ||
                shaderName == "S2Source/cs2_glass" ||
                shaderName == "S2Source/cs2_water" ||
                shaderName == "S2Source/cs2_foliage" ||
                shaderName == "S2Source/cs2_effects" ||
                material.renderQueue >= (int)RenderQueue.Transparent)
            {
                reason = $"transparent or non-static shader '{shaderName}'";
                return false;
            }

            return true;
        }

        private static void ClearRendererLightmapState(Renderer renderer)
        {
            renderer.lightmapIndex = -1;
            renderer.lightmapScaleOffset = new Vector4(1f, 1f, 0f, 0f);
            renderer.realtimeLightmapIndex = -1;
            renderer.realtimeLightmapScaleOffset = new Vector4(1f, 1f, 0f, 0f);
        }

        private static void ExcludeRendererFromBake(MeshRenderer renderer, bool decal)
        {
            if (renderer == null) return;

            ClearRendererLightmapState(renderer);
            renderer.receiveGI = ReceiveGI.LightProbes;
            if (decal)
            {
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
            }

            var flags = GameObjectUtility.GetStaticEditorFlags(renderer.gameObject);
            flags &= ~StaticEditorFlags.ContributeGI;
            GameObjectUtility.SetStaticEditorFlags(renderer.gameObject, flags);
            EditorUtility.SetDirty(renderer);
        }

        private static ulong TotalIndexCount(Mesh mesh)
        {
            ulong total = 0;
            if (mesh == null) return total;
            for (int i = 0; i < mesh.subMeshCount; i++)
                total += mesh.GetIndexCount(i);
            return total;
        }

        private static bool HasSaneBounds(Bounds bounds)
        {
            return IsFinite(bounds.center.x) && IsFinite(bounds.center.y) && IsFinite(bounds.center.z) &&
                   IsFinite(bounds.size.x) && IsFinite(bounds.size.y) && IsFinite(bounds.size.z) &&
                   bounds.size.sqrMagnitude > 0.000001f &&
                   Mathf.Abs(bounds.size.x) < 10000000f &&
                   Mathf.Abs(bounds.size.y) < 10000000f &&
                   Mathf.Abs(bounds.size.z) < 10000000f;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static string DescribeRenderer(Renderer renderer, Mesh mesh)
        {
            string rendererPath = renderer != null ? GetHierarchyPath(renderer.transform) : "<null>";
            string meshName = mesh != null ? mesh.name : "<none>";
            string assetPath = mesh != null ? AssetDatabase.GetAssetPath(mesh) : "";
            string guid = string.IsNullOrEmpty(assetPath) ? "" : AssetDatabase.AssetPathToGUID(assetPath);
            return $"renderer={rendererPath}, mesh={meshName}, asset={assetPath}, guid={guid}";
        }

        private static string GetHierarchyPath(Transform transform)
        {
            if (transform == null) return "<null>";
            var parts = new List<string>();
            while (transform != null)
            {
                parts.Add(transform.name);
                transform = transform.parent;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        private static void WriteBakeCandidateAudit(string mapAssetFolder, string mapName, BakeCandidateAudit audit)
        {
            if (audit == null || string.IsNullOrEmpty(mapAssetFolder))
                return;

            string lightingFolder = mapAssetFolder + "/Lighting";
            EnsureAssetFolder(lightingFolder);
            string auditAssetPath = $"{lightingFolder}/{SanitizeAssetSegment(mapName)}_bake_candidate_audit.txt";
            var lines = new List<string>
            {
                $"Map: {mapName}",
                $"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                $"Total renderers scanned: {audit.Total}",
                $"Bake-safe renderers accepted: {audit.Included}",
                $"Invalid renderers excluded: {audit.Excluded}",
                $"Fast-bake policy renderers excluded: {audit.PolicyExcluded}",
                $"Decal renderers excluded: {audit.Decals}",
                $"Hierarchy-skipped renderers excluded: {audit.SkippedHierarchy}",
                "",
                "Excluded candidates:"
            };
            lines.AddRange(audit.Exclusions);

            try
            {
                string fullPath = Path.GetFullPath(auditAssetPath);
                File.WriteAllLines(fullPath, lines);
                AssetDatabase.ImportAsset(auditAssetPath);
                S2Log.Info($"[S2 Bridge] Bake candidate audit written: {auditAssetPath}");
            }
            catch (Exception ex)
            {
                S2Log.Warning($"[S2 Bridge] Failed to write bake candidate audit {auditAssetPath}: {ex.Message}");
            }
        }

        private struct BakeUvAudit
        {
            public int TotalModelImporters;
            public int GeneratedSecondaryUv;
            public int BakeSafeUvLayout;
        }

        private static BakeUvAudit AuditLightmapUvState(string mapAssetFolder)
        {
            var audit = new BakeUvAudit();
            string fbxFolder = (mapAssetFolder + "/FBX").Replace('\\', '/');
            if (!AssetDatabase.IsValidFolder(fbxFolder))
                return audit;

            string[] guids = AssetDatabase.FindAssets("t:Model", new[] { fbxFolder });
            foreach (string guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || !path.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!(AssetImporter.GetAtPath(path) is ModelImporter mi))
                    continue;
                audit.TotalModelImporters++;
                if (mi.generateSecondaryUV)
                    audit.GeneratedSecondaryUv++;
                if (FbxContainsAsciiToken(path, "S2_LIGHTMAP_DUMMY"))
                    audit.BakeSafeUvLayout++;
            }
            return audit;
        }

        private static bool FbxContainsAsciiToken(string assetPath, string token)
        {
            if (string.IsNullOrEmpty(assetPath) || string.IsNullOrEmpty(token))
                return false;

            string fullPath = Path.GetFullPath(assetPath);
            if (!File.Exists(fullPath))
                return false;

            byte[] data;
            try { data = File.ReadAllBytes(fullPath); }
            catch { return false; }

            byte[] needle = System.Text.Encoding.ASCII.GetBytes(token);
            if (needle.Length == 0 || data.Length < needle.Length)
                return false;

            for (int i = 0; i <= data.Length - needle.Length; i++)
            {
                int j = 0;
                for (; j < needle.Length; j++)
                {
                    if (data[i + j] != needle[j])
                        break;
                }
                if (j == needle.Length)
                    return true;
            }
            return false;
        }

        private sealed class BakeQualityProfile
        {
            public string Label;
            public float BakeResolution;
            public int AtlasSize;
            public int Padding;
            public int Bounces;
            public int DirectSamples;
            public int IndirectSamples;
            public int EnvironmentSamples;
            public int EnvironmentReferencePoints;
            public bool AmbientOcclusion;
            public float AoMaxDistance;
            public float AoExponent;
            public float IndirectOutputScale;
            public float AlbedoBoost;
            public bool DirectionalLightmaps;
            public LightShadows LocalBakedShadows;
        }

        private static LightingSettings PrepareLightingSettings(string mapAssetFolder, string mapName, S2BakeLightingQuality quality)
        {
            string lightingFolder = mapAssetFolder + "/Lighting";
            EnsureAssetFolder(lightingFolder);

            string path = $"{lightingFolder}/{SanitizeAssetSegment(mapName)}_lighting.asset";
            var settings = AssetDatabase.LoadAssetAtPath<LightingSettings>(path);
            if (settings == null)
            {
                settings = new LightingSettings();
                settings.name = SanitizeAssetSegment(mapName) + "_lighting";
                AssetDatabase.CreateAsset(settings, path);
            }

            ConfigureLightingSettings(settings, quality);
            AssignActiveLightingSettings(settings);
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssetIfDirty(settings);
            return settings;
        }

        private static void ConfigureLightingSettings(LightingSettings settings, S2BakeLightingQuality quality)
        {
            if (settings == null) return;

            var profile = GetQualityProfile(quality);
            settings.lightmapper = LightingSettings.Lightmapper.ProgressiveCPU;
            settings.mixedBakeMode = MixedLightingMode.Shadowmask;
            settings.lightmapPackingMode = LightingSettings.LightmapPackingMode.Custom;
            settings.lightmapPackingMethod = LightingSettings.LightmapPackingMethod.Unity;
            settings.repackUnderutilizedLightmaps = false;
            settings.bruteForcePacking = false;
            settings.blockAlignedPacking = false;
            settings.packingAttempts = 64;

            var so = new SerializedObject(settings);

            SetBoolIfPresent(so, true,
                "m_BakedGI", "m_EnableBakedLightmaps", "m_EnabledBakedGI");
            SetBoolIfPresent(so, false,
                "m_RealtimeGI", "m_EnableRealtimeLightmaps", "m_EnabledRealtimeGI",
                "m_EnableWorkerProcessBaking", "m_PVRCulling",
                "m_XAtlasBruteForce", "m_XAtlasBlockAlign",
                "m_XAtlasRepackUnderutilizedLightmaps");
            SetIntIfPresent(so, 1,
                "m_BakeBackend");
            SetIntIfPresent(so, 1,
                "m_LightmapPackingMode");
            SetIntIfPresent(so, 0,
                "m_LightmapPackingMethod");
            SetIntIfPresent(so, 64,
                "m_XAtlasPackingAttempts");

            SetIntIfPresent(so, (int)MixedLightingMode.Shadowmask,
                "m_MixedBakeMode");
            SetEnumIfPresent(so, "Shadowmask",
                "m_MixedBakeMode", "m_MixedLightingMode");
            SetIntIfPresent(so, profile.DirectionalLightmaps ? 1 : 0,
                "m_DirectionalMode", "m_LightmapsMode", "m_LightmapsBakeMode");
            SetEnumIfPresent(so, profile.DirectionalLightmaps ? "Directional" : "NonDirectional",
                "m_DirectionalMode", "m_LightmapsMode", "m_LightmapsBakeMode");

            SetFloatIfPresent(so, profile.BakeResolution,
                "m_BakeResolution", "m_LightmapResolution");
            SetIntIfPresent(so, profile.AtlasSize,
                "m_AtlasSize", "m_LightmapMaxSize", "m_MaxAtlasSize");
            SetIntIfPresent(so, profile.Padding,
                "m_Padding", "m_LightmapPadding");

            SetIntIfPresent(so, profile.Bounces,
                "m_Bounces", "m_MaxBounces", "m_PVRBounces", "m_PVRMinBounces");
            SetFloatIfPresent(so, profile.IndirectOutputScale,
                "m_IndirectOutputScale", "m_IndirectScale");
            SetFloatIfPresent(so, profile.AlbedoBoost,
                "m_AlbedoBoost");

            SetBoolIfPresent(so, profile.AmbientOcclusion,
                "m_AO", "m_CompAO");
            SetFloatIfPresent(so, profile.AoMaxDistance,
                "m_AOMaxDistance", "m_AoMaxDistance");
            SetFloatIfPresent(so, profile.AoExponent,
                "m_AOExponentIndirect", "m_AOExponent", "m_AO");

            SetIntIfPresent(so, profile.DirectSamples,
                "m_DirectSampleCount", "m_PVRDirectSampleCount");
            SetIntIfPresent(so, profile.IndirectSamples,
                "m_IndirectSampleCount", "m_PVRSampleCount");
            SetIntIfPresent(so, profile.EnvironmentSamples,
                "m_EnvironmentSampleCount", "m_PVREnvironmentSampleCount");
            SetIntIfPresent(so, profile.EnvironmentReferencePoints,
                "m_EnvironmentReferencePointCount", "m_PVREnvironmentReferencePointCount");
            SetIntIfPresent(so, 1,
                "m_LightProbeSampleCountMultiplier");
            SetFloatIfPresent(so, 1f,
                "m_LightProbeSampleCountMultiplier");
            SetBoolIfPresent(so, true,
                "m_UsingShadowmask");
            SetIntIfPresent(so, 1,
                "m_UsingShadowmask");

            so.ApplyModifiedPropertiesWithoutUndo();
            QualitySettings.shadowmaskMode = ShadowmaskMode.DistanceShadowmask;
            S2Log.Info($"[S2 Bridge] Lighting settings configured for {profile.Label} quality: " +
                       $"resolution={profile.BakeResolution}, atlas={profile.AtlasSize}, " +
                       $"padding={profile.Padding}, bounces={profile.Bounces}, " +
                       $"samples={profile.DirectSamples}/{profile.IndirectSamples}/{profile.EnvironmentSamples}, " +
                       $"ao={profile.AmbientOcclusion}, directional={profile.DirectionalLightmaps}, " +
                       "backend=ProgressiveCPU, packer=Unity, workerProcess=false.");
        }

        private static BakeQualityProfile GetQualityProfile(S2BakeLightingQuality quality)
        {
            switch (quality)
            {
                case S2BakeLightingQuality.High:
                    return new BakeQualityProfile
                    {
                        Label = "High",
                        BakeResolution = 8f,
                        AtlasSize = 2048,
                        Padding = 4,
                        Bounces = 2,
                        DirectSamples = 64,
                        IndirectSamples = 128,
                        EnvironmentSamples = 64,
                        EnvironmentReferencePoints = 64,
                        AmbientOcclusion = false,
                        AoMaxDistance = 0.25f,
                        AoExponent = 0.15f,
                        IndirectOutputScale = 1.35f,
                        AlbedoBoost = 1.0f,
                        DirectionalLightmaps = true,
                        LocalBakedShadows = LightShadows.Soft
                    };
                case S2BakeLightingQuality.Medium:
                    return new BakeQualityProfile
                    {
                        Label = "Medium",
                        BakeResolution = 4f,
                        AtlasSize = 1024,
                        Padding = 3,
                        Bounces = 2,
                        DirectSamples = 24,
                        IndirectSamples = 64,
                        EnvironmentSamples = 32,
                        EnvironmentReferencePoints = 32,
                        AmbientOcclusion = false,
                        AoMaxDistance = 0.22f,
                        AoExponent = 0.12f,
                        IndirectOutputScale = 1.35f,
                        AlbedoBoost = 1.0f,
                        DirectionalLightmaps = true,
                        LocalBakedShadows = LightShadows.Soft
                    };
                default:
                    return new BakeQualityProfile
                    {
                        Label = "Low",
                        BakeResolution = 2f,
                        AtlasSize = 1024,
                        Padding = 2,
                        Bounces = 1,
                        DirectSamples = 8,
                        IndirectSamples = 16,
                        EnvironmentSamples = 8,
                        EnvironmentReferencePoints = 16,
                        AmbientOcclusion = false,
                        AoMaxDistance = 0.18f,
                        AoExponent = 0.1f,
                        IndirectOutputScale = 1.35f,
                        AlbedoBoost = 1.0f,
                        DirectionalLightmaps = true,
                        LocalBakedShadows = LightShadows.Hard
                    };
            }
        }
        private static string GetQualityLabel(S2BakeLightingQuality quality)
        {
            return GetQualityProfile(quality).Label;
        }

        private static void AssignActiveLightingSettings(LightingSettings settings)
        {
            if (settings == null) return;

            var prop = typeof(Lightmapping).GetProperty(
                "lightingSettings",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (prop != null && prop.CanWrite)
                prop.SetValue(null, settings, null);
        }

        private static void SetBoolIfPresent(SerializedObject so, bool value, params string[] names)
        {
            foreach (string name in names)
            {
                var prop = so.FindProperty(name);
                if (prop != null && prop.propertyType == SerializedPropertyType.Boolean)
                    prop.boolValue = value;
            }
        }

        private static void SetIntIfPresent(SerializedObject so, int value, params string[] names)
        {
            foreach (string name in names)
            {
                var prop = so.FindProperty(name);
                if (prop != null && prop.propertyType == SerializedPropertyType.Integer)
                    prop.intValue = value;
            }
        }

        private static void SetFloatIfPresent(SerializedObject so, float value, params string[] names)
        {
            foreach (string name in names)
            {
                var prop = so.FindProperty(name);
                if (prop != null && prop.propertyType == SerializedPropertyType.Float)
                    prop.floatValue = value;
            }
        }

        private static void SetEnumIfPresent(SerializedObject so, string enumName, params string[] names)
        {
            foreach (string name in names)
            {
                var prop = so.FindProperty(name);
                if (prop == null || prop.propertyType != SerializedPropertyType.Enum)
                    continue;

                for (int i = 0; i < prop.enumDisplayNames.Length; i++)
                {
                    string display = NormalizeEnumToken(prop.enumDisplayNames[i]);
                    string value = NormalizeEnumToken(prop.enumNames[i]);
                    string target = NormalizeEnumToken(enumName);
                    if (string.Equals(display, enumName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(value, enumName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(display, target, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(value, target, StringComparison.OrdinalIgnoreCase))
                    {
                        prop.enumValueIndex = i;
                        break;
                    }
                }
            }
        }

        private static string NormalizeEnumToken(string value)
        {
            return string.IsNullOrEmpty(value)
                ? ""
                : value.Replace(" ", "").Replace("-", "").Replace("_", "");
        }

        private static void EnsureAssetFolder(string folder)
        {
            folder = (folder ?? "").Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(folder) || AssetDatabase.IsValidFolder(folder))
                return;

            string[] parts = folder.Split('/');
            string current = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                string next = current + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                    AssetDatabase.CreateFolder(current, parts[i]);
                current = next;
            }
        }

        private static string SanitizeAssetSegment(string value)
        {
            if (string.IsNullOrEmpty(value)) return "map";
            return Regex.Replace(value, @"[^A-Za-z0-9_\-]+", "_").Trim('_');
        }

        private static int ClearBakedRendererState(Transform mapRoot)
        {
            int count = 0;
            foreach (var renderer in mapRoot.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (ShouldSkipRenderer(renderer.transform)) continue;

                renderer.lightmapIndex = -1;
                renderer.lightmapScaleOffset = new Vector4(1f, 1f, 0f, 0f);
                renderer.realtimeLightmapIndex = -1;
                renderer.realtimeLightmapScaleOffset = new Vector4(1f, 1f, 0f, 0f);
                renderer.receiveGI = ReceiveGI.LightProbes;
                if (IsDecalRenderer(renderer))
                {
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                }
                else
                {
                    renderer.shadowCastingMode = ShadowCastingMode.On;
                    renderer.receiveShadows = true;
                }

                var flags = GameObjectUtility.GetStaticEditorFlags(renderer.gameObject);
                flags &= ~StaticEditorFlags.ContributeGI;
                GameObjectUtility.SetStaticEditorFlags(renderer.gameObject, flags);

                EditorUtility.SetDirty(renderer);
                count++;
            }
            return count;
        }

        private static int DisableLightProbeGroupsForBake(Transform mapRoot)
        {
            s_DisabledBakeProbeGroups.Clear();
            int count = 0;
            foreach (var group in mapRoot.GetComponentsInChildren<LightProbeGroup>(true))
            {
                if (group == null || !group.gameObject.activeSelf) continue;

                s_DisabledBakeProbeGroups.Add(group.gameObject);
                group.gameObject.SetActive(false);
                EditorUtility.SetDirty(group.gameObject);
                count++;
            }
            return count;
        }

        private static int RestoreDisabledBakeProbeGroups()
        {
            int count = 0;
            foreach (var probeGroupObject in s_DisabledBakeProbeGroups)
            {
                if (probeGroupObject == null) continue;

                probeGroupObject.SetActive(true);
                EditorUtility.SetDirty(probeGroupObject);
                if (probeGroupObject.scene.IsValid())
                    EditorSceneManager.MarkSceneDirty(probeGroupObject.scene);
                count++;
            }
            s_DisabledBakeProbeGroups.Clear();
            return count;
        }

        private static Light FindPreferredDirectionalSun(Transform mapRoot)
        {
            if (mapRoot == null) return null;

            var renderSun = RenderSettings.sun;
            if (renderSun != null && renderSun.type == LightType.Directional &&
                renderSun.gameObject.name != "S2_RealtimeSun" &&
                renderSun.transform.IsChildOf(mapRoot))
                return renderSun;

            Light strongestSun = null;
            foreach (var light in mapRoot.GetComponentsInChildren<Light>(true))
            {
                if (light == null || light.type != LightType.Directional ||
                    light.gameObject.name == "S2_RealtimeSun")
                    continue;
                if (strongestSun == null ||
                    (light.enabled && !strongestSun.enabled) ||
                    (light.enabled == strongestSun.enabled && light.intensity > strongestSun.intensity))
                    strongestSun = light;
            }
            return strongestSun;
        }

        private static int PreparePreviewLights(Transform mapRoot)
        {
            int count = 0;
            int localShadowBudget = LocalPreviewShadowBudget;
            Light sunLight = FindPreferredDirectionalSun(mapRoot);
            foreach (var light in mapRoot.GetComponentsInChildren<Light>(true))
            {
                light.lightmapBakeType = LightmapBakeType.Realtime;

                if (light.type == LightType.Directional &&
                    (light.gameObject.name == "S2_RealtimeSun" ||
                     (sunLight != null && light != sunLight)))
                {
                    light.enabled = false;
                    light.shadows = LightShadows.None;
                    EditorUtility.SetDirty(light);
                    count++;
                    continue;
                }

                light.enabled = true;

                if (light.type == LightType.Directional)
                {
                    light.bounceIntensity = Mathf.Max(light.bounceIntensity, 1f);
                    light.intensity = Mathf.Max(light.intensity, 1.15f);
                    light.shadows = LightShadows.Soft;
                    light.shadowStrength = 1f;
                    light.shadowBias = 0.012f;
                    light.shadowNormalBias = 0.12f;
                    light.shadowNearPlane = 0.05f;
                    light.cullingMask = ~0;
                }
                else
                {
                    light.bounceIntensity = 1f;
                    if (light.shadows != LightShadows.None &&
                        (light.type == LightType.Spot || light.type == LightType.Point) &&
                        localShadowBudget > 0)
                    {
                        light.shadows = LightShadows.Soft;
                        light.shadowStrength = Mathf.Clamp(light.shadowStrength > 0f ? light.shadowStrength : 0.68f, 0.55f, 0.85f);
                        light.shadowBias = 0.018f;
                        light.shadowNormalBias = 0.18f;
                        light.shadowNearPlane = 0.05f;
                        localShadowBudget--;
                    }
                    else
                    {
                        light.shadows = LightShadows.None;
                        light.shadowStrength = 0.2f;
                    }
                }

                EditorUtility.SetDirty(light);
                count++;
            }
            if (sunLight != null)
                RenderSettings.sun = sunLight;
            return count;
        }

        private static void EnsurePreviewShadowPipelineSettings()
        {
            QualitySettings.shadows = UnityEngine.ShadowQuality.All;
            QualitySettings.shadowDistance = PreviewShadowDistance;
            QualitySettings.shadowResolution = UnityEngine.ShadowResolution.VeryHigh;
            QualitySettings.shadowCascades = 4;
            QualitySettings.shadowProjection = UnityEngine.ShadowProjection.StableFit;

            var pipeline = GraphicsSettings.defaultRenderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null)
                pipeline = QualitySettings.renderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null)
                return;

            var so = new SerializedObject(pipeline);
            SetSerializedBool(so, "m_MainLightShadowsSupported", true);
            SetSerializedBool(so, "m_AdditionalLightShadowsSupported", true);
            SetSerializedBool(so, "m_AnyShadowsSupported", true);
            SetSerializedBool(so, "m_SoftShadowsSupported", true);
            SetSerializedBool(so, "m_PrefilteringModeScreenSpaceOcclusion", true);
            SetSerializedBool(so, "m_PrefilterSSAODepthNormals", true);
            SetSerializedBool(so, "m_PrefilterSSAOSourceDepthHigh", true);
            SetSerializedBool(so, "m_PrefilterSSAOBlueNoise", true);
            SetSerializedBool(so, "m_PrefilterSSAOSampleCountMedium", true);
            SetSerializedInt(so, "m_MainLightShadowmapResolution", 4096);
            SetSerializedInt(so, "m_AdditionalLightsShadowmapResolution", 4096);
            SetSerializedInt(so, "m_ShadowAtlasResolution", 4096);
            SetSerializedInt(so, "m_ShadowCascadeCount", 4);
            SetSerializedInt(so, "m_SoftShadowQuality", 3);
            SetSerializedFloat(so, "m_ShadowDepthBias", 0.018f);
            SetSerializedFloat(so, "m_ShadowNormalBias", 0.14f);
            SetSerializedFloat(so, "m_CascadeBorder", 0.05f);

            var shadowDistance = so.FindProperty("m_ShadowDistance");
            if (shadowDistance != null && shadowDistance.propertyType == SerializedPropertyType.Float)
                shadowDistance.floatValue = PreviewShadowDistance;

            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(pipeline);
        }

        private static void EnsureBakePipelineSettings(S2BakeLightingQuality quality)
        {
            int shadowResolution;
            int cascades;
            int softShadowQuality;
            float shadowDistance;

            switch (quality)
            {
                case S2BakeLightingQuality.High:
                    shadowResolution = 4096;
                    cascades = 4;
                    softShadowQuality = 3;
                    shadowDistance = 500f;
                    break;
                case S2BakeLightingQuality.Medium:
                    shadowResolution = 2048;
                    cascades = 2;
                    softShadowQuality = 2;
                    shadowDistance = 350f;
                    break;
                default:
                    shadowResolution = 1024;
                    cascades = 1;
                    softShadowQuality = 0;
                    shadowDistance = 220f;
                    break;
            }

            QualitySettings.shadows = UnityEngine.ShadowQuality.All;
            QualitySettings.shadowDistance = shadowDistance;

            var pipeline = GraphicsSettings.defaultRenderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null)
                pipeline = QualitySettings.renderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null)
                return;

            var so = new SerializedObject(pipeline);
            SetSerializedBool(so, "m_MainLightShadowsSupported", true);
            SetSerializedBool(so, "m_AdditionalLightShadowsSupported", true);
            SetSerializedBool(so, "m_AnyShadowsSupported", true);
            SetSerializedBool(so, "m_SoftShadowsSupported", quality != S2BakeLightingQuality.Low);
            SetSerializedInt(so, "m_MainLightShadowmapResolution", shadowResolution);
            SetSerializedInt(so, "m_AdditionalLightsShadowmapResolution", shadowResolution);
            SetSerializedInt(so, "m_ShadowAtlasResolution", shadowResolution);
            SetSerializedInt(so, "m_ShadowCascadeCount", cascades);
            SetSerializedInt(so, "m_SoftShadowQuality", softShadowQuality);
            SetSerializedFloat(so, "m_ShadowDepthBias", 0.035f);
            SetSerializedFloat(so, "m_ShadowNormalBias", 0.22f);
            SetSerializedFloat(so, "m_CascadeBorder", 0.05f);

            var shadowDistanceProp = so.FindProperty("m_ShadowDistance");
            if (shadowDistanceProp != null && shadowDistanceProp.propertyType == SerializedPropertyType.Float)
                shadowDistanceProp.floatValue = shadowDistance;

            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(pipeline);
        }

        private static void SetSerializedBool(SerializedObject so, string propertyName, bool value)
        {
            var prop = so.FindProperty(propertyName);
            if (prop != null && prop.propertyType == SerializedPropertyType.Boolean)
                prop.boolValue = value;
        }

        private static void SetSerializedInt(SerializedObject so, string propertyName, int value)
        {
            var prop = so.FindProperty(propertyName);
            if (prop != null)
                prop.intValue = value;
        }

        private static void SetSerializedFloat(SerializedObject so, string propertyName, float value)
        {
            var prop = so.FindProperty(propertyName);
            if (prop != null && prop.propertyType == SerializedPropertyType.Float)
                prop.floatValue = value;
        }

        private static bool ShouldSkipRenderer(Transform t)
        {
            while (t != null)
            {
                string n = t.name;
                if (n == "Sky" || n == "Skybox" || n == "SkyboxProps" ||
                    n == "Wires" || n == "Notes" || n == "LightProbes")
                    return true;
                t = t.parent;
            }
            return false;
        }

        private static bool IsDecalRenderer(Renderer renderer)
        {
            if (renderer == null) return false;
            foreach (var mat in renderer.sharedMaterials)
            {
                if (mat != null && mat.shader != null &&
                    string.Equals(mat.shader.name, "S2Source/cs2_decal", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static BakeLightAudit PrepareLights(Transform mapRoot, S2BakeLightingQuality quality)
        {
            var profile = GetQualityProfile(quality);
            var audit = new BakeLightAudit();
            var localLights = new List<Light>();
            Light sunLight = FindPreferredDirectionalSun(mapRoot);
            foreach (var light in mapRoot.GetComponentsInChildren<Light>(true))
            {
                if (light == null) continue;

                audit.Total++;

                if (light.type == LightType.Directional &&
                    (light.gameObject.name == "S2_RealtimeSun" ||
                     (sunLight != null && light != sunLight)))
                {
                    light.enabled = false;
                    light.lightmapBakeType = LightmapBakeType.Realtime;
                    light.shadows = LightShadows.None;
                    EditorUtility.SetDirty(light);
                    audit.DisabledDuplicateDirectional++;
                    continue;
                }

                light.enabled = true;

                if (light.type == LightType.Directional)
                {
                    audit.Directional++;
                    light.lightmapBakeType = LightmapBakeType.Mixed;
                    light.bounceIntensity = Mathf.Max(light.bounceIntensity, 1f);
                    light.intensity = Mathf.Max(light.intensity, 1.15f);
                    light.shadows = LightShadows.Soft;
                    light.shadowStrength = Mathf.Clamp(light.shadowStrength > 0f ? light.shadowStrength : 0.72f, 0.62f, 0.78f);
                    light.shadowBias = 0.018f;
                    light.shadowNormalBias = 0.18f;
                    light.shadowNearPlane = 0.1f;
                    light.cullingMask = ~0;
                    EditorUtility.SetDirty(light);
                }
                else
                {
                    localLights.Add(light);
                }
            }

            localLights.Sort((left, right) =>
            {
                float leftScore = Mathf.Max(0f, left.intensity) * Mathf.Max(1f, left.range);
                float rightScore = Mathf.Max(0f, right.intensity) * Mathf.Max(1f, right.range);
                int scoreOrder = rightScore.CompareTo(leftScore);
                return scoreOrder != 0
                    ? scoreOrder
                    : string.CompareOrdinal(GetHierarchyPath(left.transform), GetHierarchyPath(right.transform));
            });

            for (int i = 0; i < localLights.Count; i++)
            {
                Light light = localLights[i];
                light.lightmapBakeType = LightmapBakeType.Baked;
                light.bounceIntensity = Mathf.Max(light.bounceIntensity, 1.15f);
                light.shadows = profile.LocalBakedShadows;
                light.shadowStrength = Mathf.Clamp(light.shadowStrength > 0f ? light.shadowStrength : 0.65f, 0.45f, 0.78f);
                light.shadowBias = 0.018f;
                light.shadowNormalBias = 0.18f;
                light.shadowNearPlane = 0.05f;
                audit.BakedLocal++;
                EditorUtility.SetDirty(light);
            }

            if (sunLight != null)
                RenderSettings.sun = sunLight;

            S2Log.Info($"[S2 Bridge] Baked lighting lights: {audit.BakedLocal} local light(s) baked, " +
                       $"{audit.Directional} Mixed directional light(s), " +
                       $"{audit.DisabledDuplicateDirectional} duplicate directional light(s) disabled.");
            return audit;
        }

        private static int RestoreRealtimeLights(Transform mapRoot, string mapDir, string mapName)
        {
            var entitiesById = LoadLightEntitiesById(mapDir, mapName);
            int count = 0;
            foreach (var light in mapRoot.GetComponentsInChildren<Light>(true))
            {
                bool restored = false;
                if (entitiesById != null &&
                    entitiesById.TryGetValue(light.gameObject.name, out var ent))
                {
                    restored = S2BridgeImporter.RestoreImportedLightPublic(
                        light, ent, DefaultAdenexScale);
                }

                if (!restored)
                {
                    light.enabled = true;
                    light.lightmapBakeType = LightmapBakeType.Realtime;
                    light.bounceIntensity = 1f;
                    light.shadowStrength = 1f;
                }

                EditorUtility.SetDirty(light);
                count++;
            }

            var sunEnt = LoadFirstDirectionalLightEntity(mapDir, mapName);
            if (sunEnt != null &&
                S2BridgeImporter.EnsureImportedSunPublic(mapRoot, sunEnt, DefaultAdenexScale))
            {
                bool countedSun = false;
                foreach (var light in mapRoot.GetComponentsInChildren<Light>(true))
                {
                    if (light != null && light.type == LightType.Directional)
                    {
                        countedSun = true;
                        break;
                    }
                }
                if (!countedSun)
                    count++;
            }
            return count;
        }

        private static Dictionary<string, IDictionary<string, object>> LoadLightEntitiesById(string mapDir, string mapName)
        {
            if (string.IsNullOrEmpty(mapDir) || string.IsNullOrEmpty(mapName))
                return null;

            string entityJson = Path.Combine(mapDir, mapName + "_entity_data.json");
            if (!File.Exists(entityJson))
                return null;

            var entities = S2BridgeImporter.LoadJsonAsListPublic(entityJson);
            if (entities == null)
                return null;

            var result = new Dictionary<string, IDictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in entities)
            {
                if (!(raw is IDictionary<string, object> ent)) continue;
                string klass = AsString(ent, "classname", "");
                if (!IsLightClass(klass)) continue;
                string id = AsString(ent, "entity_id", null);
                if (!string.IsNullOrEmpty(id) && !result.ContainsKey(id))
                    result.Add(id, ent);
            }
            return result;
        }

        private static IDictionary<string, object> LoadFirstDirectionalLightEntity(string mapDir, string mapName)
        {
            if (string.IsNullOrEmpty(mapDir) || string.IsNullOrEmpty(mapName))
                return null;

            string entityJson = Path.Combine(mapDir, mapName + "_entity_data.json");
            if (!File.Exists(entityJson))
                return null;

            var entities = S2BridgeImporter.LoadJsonAsListPublic(entityJson);
            if (entities == null)
                return null;

            foreach (var raw in entities)
            {
                if (!(raw is IDictionary<string, object> ent)) continue;
                string klass = AsString(ent, "classname", "");
                if (!IsDirectionalLightClass(klass)) continue;
                if (AsBool(ent, "sky_entity", false)
                    || AsBool(ent, "is_skybox", false)
                    || AsBool(ent, "in_skybox", false)
                    || AsBool(ent, "sky_layer", false))
                    continue;

                return ent;
            }
            return null;
        }

        private static bool IsLightClass(string klass)
        {
            return IsDirectionalLightClass(klass)
                || klass == "light_rect"
                || klass == "light_barn"
                || klass == "light_omni"
                || klass == "light_omni2"
                || klass == "light_spot"
                || klass == "env_deferred_light_client_only";
        }

        private static bool IsDirectionalLightClass(string klass)
        {
            return klass == "light_directional"
                || klass == "light_environment"
                || klass == "ent_dota_lightinfo";
        }

        private static string AsString(IDictionary<string, object> d, string key, string fallback)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return fallback;
            return v.ToString();
        }

        private static bool AsBool(IDictionary<string, object> d, string key, bool fallback)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return fallback;
            if (v is bool b) return b;
            string s = v.ToString().Trim().ToLowerInvariant();
            return s == "true" || s == "1" || s == "yes";
        }

        private static void RestoreImportEnvironment(Transform mapRoot, string mapName)
        {
            string mapAssetFolder = "Assets/CSGO/Maps/" + mapName;
            string skyboxPath = mapAssetFolder + "/Skybox/Skybox.mat";
            var skybox = AssetDatabase.LoadAssetAtPath<Material>(skyboxPath);
            bool skyboxApplied = skybox != null;
            if (skyboxApplied)
                RenderSettings.skybox = skybox;
            else
                RenderSettings.skybox = null;

            IList<object> entities = null;
            string mapDir = ResolveMapDir(null, mapName);
            string entityJson = !string.IsNullOrEmpty(mapDir)
                ? Path.Combine(mapDir, mapName + "_entity_data.json")
                : null;
            if (!string.IsNullOrEmpty(entityJson) && File.Exists(entityJson))
                entities = S2BridgeImporter.LoadJsonAsListPublic(entityJson);

            ClearGeneratedPostVolumes(mapRoot);
            S2BridgeImporter.SetupRenderEnvironmentPublic(
                mapRoot, skyboxApplied, mapAssetFolder, mapName, entities);

            if (!skyboxApplied)
                RenderSettings.ambientIntensity = 1f;

            DynamicGI.UpdateEnvironment();
        }

        private static void ClearGeneratedPostVolumes(Transform mapRoot)
        {
            var doomed = new List<GameObject>();
            foreach (var volume in mapRoot.GetComponentsInChildren<Volume>(true))
            {
                if (volume != null && volume.gameObject.name == "PostProcessing_Volume")
                    doomed.Add(volume.gameObject);
            }

            foreach (var go in doomed)
                UnityEngine.Object.DestroyImmediate(go);
        }

        private static void PrepareRenderSettings()
        {
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor     = new Color(0.90f, 0.86f, 0.78f);
            RenderSettings.ambientEquatorColor = new Color(0.78f, 0.68f, 0.54f);
            RenderSettings.ambientGroundColor  = new Color(0.42f, 0.34f, 0.24f);
            RenderSettings.ambientIntensity = 1.8f;
            // Shadowmask is the intended mixed-lighting path. Keep a dark fallback
            // for Unity projects that temporarily fall back to Subtractive mode.
            RenderSettings.subtractiveShadowColor = new Color(0.40f, 0.37f, 0.32f);
            DynamicGI.UpdateEnvironment();
        }

        private static void ApplyBakedSkyboxLook(string mapAssetFolder)
        {
            if (string.IsNullOrEmpty(mapAssetFolder)) return;

            string skyboxPath = mapAssetFolder + "/Skybox/Skybox.mat";
            var skybox = AssetDatabase.LoadAssetAtPath<Material>(skyboxPath);
            if (skybox != null)
            {
                if (skybox.HasProperty("_Exposure"))
                    skybox.SetFloat("_Exposure", Mathf.Max(skybox.GetFloat("_Exposure"), 1.18f));
                RenderSettings.skybox = skybox;
                EditorUtility.SetDirty(skybox);
                DynamicGI.UpdateEnvironment();
                return;
            }

            string fallbackPath = mapAssetFolder + "/Skybox/S2_BlueFallbackSkybox.mat";
            var fallback = AssetDatabase.LoadAssetAtPath<Material>(fallbackPath);
            if (fallback == null) return;

            if (fallback.HasProperty("_SkyTint"))
                fallback.SetColor("_SkyTint", new Color(0.74f, 0.82f, 0.92f));
            if (fallback.HasProperty("_GroundColor"))
                fallback.SetColor("_GroundColor", new Color(0.68f, 0.64f, 0.56f));
            if (fallback.HasProperty("_AtmosphereThickness"))
                fallback.SetFloat("_AtmosphereThickness", 0.45f);
            if (fallback.HasProperty("_Exposure"))
                fallback.SetFloat("_Exposure", 1.35f);

            RenderSettings.skybox = fallback;
            EditorUtility.SetDirty(fallback);
            AssetDatabase.SaveAssetIfDirty(fallback);
            DynamicGI.UpdateEnvironment();
        }

        private sealed class S2BakeQualityPopup : EditorWindow
        {
            private const string QualityPrefKey = "S2Bridge.BakeQuality";
            private static readonly List<string> QualityChoices = new List<string>
            {
                "LOW - FASTEST TEST BAKE",
                "MEDIUM - BALANCED",
                "HIGH - FINAL QUALITY"
            };

            private Action<S2BakeLightingQuality> _onBake;
            private DropdownField _qualityDropdown;
            private Label _qualityDescription;

            public static void Open(Action<S2BakeLightingQuality> onBake)
            {
                var window = CreateInstance<S2BakeQualityPopup>();
                window._onBake = onBake;
                window.titleContent = new GUIContent("S2 Bridge - Bake Lighting");
                window.minSize = new Vector2(440f, 282f);
                window.maxSize = new Vector2(440f, 282f);
                window.ShowUtility();
                window.Focus();
            }

            public void CreateGUI()
            {
                VisualElement root = rootVisualElement;
                root.Clear();
                root.AddToClassList("root");
                root.AddToClassList("bake-quality-root");

                var bridgeStyle = AssetDatabase.LoadAssetAtPath<StyleSheet>(
                    "Packages/com.s2bridge/Editor/S2BridgeWindow.uss");
                if (bridgeStyle != null)
                    root.styleSheets.Add(bridgeStyle);

                var header = new VisualElement();
                header.AddToClassList("header");
                var accent = new VisualElement();
                accent.AddToClassList("header-accent");
                header.Add(accent);
                var title = new Label("S2 BRIDGE");
                title.AddToClassList("header-title");
                header.Add(title);
                var spacer = new VisualElement();
                spacer.AddToClassList("flex-spacer");
                header.Add(spacer);
                var mode = new Label("LIGHTING BAKE");
                mode.AddToClassList("header-version");
                header.Add(mode);
                root.Add(header);

                var content = new VisualElement();
                content.AddToClassList("content");
                content.AddToClassList("bake-quality-content");

                var section = new Label("BAKE QUALITY");
                section.AddToClassList("section-label");
                content.Add(section);

                int selectedIndex = Mathf.Clamp(EditorPrefs.GetInt(QualityPrefKey, 0), 0, 2);
                _qualityDropdown = new DropdownField(QualityChoices, selectedIndex);
                _qualityDropdown.AddToClassList("dropdown");
                _qualityDropdown.AddToClassList("bake-quality-dropdown");
                _qualityDropdown.RegisterValueChangedCallback(_ =>
                {
                    int index = Mathf.Max(0, QualityChoices.IndexOf(_qualityDropdown.value));
                    EditorPrefs.SetInt(QualityPrefKey, index);
                    UpdateQualityDescription(index);
                });
                content.Add(_qualityDropdown);

                _qualityDescription = new Label();
                _qualityDescription.AddToClassList("help-text");
                _qualityDescription.AddToClassList("bake-quality-description");
                content.Add(_qualityDescription);
                UpdateQualityDescription(selectedIndex);

                var actions = new VisualElement();
                actions.AddToClassList("row");
                actions.AddToClassList("center");
                actions.AddToClassList("bake-quality-actions");

                var start = new Button(StartSelectedBake) { text = "START BAKE" };
                start.AddToClassList("btn-primary");
                start.AddToClassList("bake-quality-start");
                actions.Add(start);

                var cancel = new Button(Close) { text = "CANCEL" };
                cancel.AddToClassList("btn-primary");
                cancel.AddToClassList("btn-secondary-action");
                cancel.AddToClassList("bake-quality-cancel");
                actions.Add(cancel);
                content.Add(actions);
                root.Add(content);
            }

            private void StartSelectedBake()
            {
                int index = _qualityDropdown != null
                    ? Mathf.Max(0, QualityChoices.IndexOf(_qualityDropdown.value))
                    : 0;
                EditorPrefs.SetInt(QualityPrefKey, index);
                StartBake((S2BakeLightingQuality)Mathf.Clamp(index, 0, 2));
            }

            private void UpdateQualityDescription(int index)
            {
                if (_qualityDescription == null) return;
                switch (Mathf.Clamp(index, 0, 2))
                {
                    case 2:
                        _qualityDescription.text =
                            "Highest lightmap resolution, directional lightmaps, soft Shadowmask sun, two bounces, and realtime Source fixture lights.";
                        break;
                    case 1:
                        _qualityDescription.text =
                            "Balanced lightmap resolution with directional lightmaps, soft Shadowmask sun, one bounce, and realtime Source fixture lights.";
                        break;
                    default:
                        _qualityDescription.text =
                            "Fast stability test with low resolution, hard Shadowmask sun, no indirect bounce, and realtime Source fixture lights.";
                        break;
                }
            }

            private void StartBake(S2BakeLightingQuality quality)
            {
                var callback = _onBake;
                Close();
                EditorApplication.delayCall += () => callback?.Invoke(quality);
            }
        }
    }

    [InitializeOnLoad]
    internal static class S2RealtimeLightingCompensation
    {
        private const string PrefPrefix = "S2Bridge.RealtimeCompensation.";

        private const float DefaultEnabled = 1.0f;
        private const float DefaultMinGI = 0.36f;
        private const float DefaultAlbedoGamma = 1.0f;
        private const float DefaultAlbedoBoost = 1.0f;
        private const float DefaultAOInfluence = 0.65f;
        private const float DefaultEmission = 0.0f;

        static S2RealtimeLightingCompensation()
        {
            UpgradeLegacyFlatPreviewPrefs();
            ApplyFromPrefs();
        }

        public static void ApplyGameLike()
        {
            SetAndPersist(DefaultEnabled, DefaultMinGI, DefaultAlbedoGamma,
                          DefaultAlbedoBoost, DefaultAOInfluence, DefaultEmission);
        }

        public static void DisableForBake()
        {
            Apply(0f, DefaultMinGI, 1f, 1f, 1f, 0f);
        }

        private static void ApplyFromPrefs()
        {
            Apply(
                EditorPrefs.GetFloat(PrefPrefix + "Enabled", DefaultEnabled),
                EditorPrefs.GetFloat(PrefPrefix + "MinGI", DefaultMinGI),
                EditorPrefs.GetFloat(PrefPrefix + "AlbedoGamma", DefaultAlbedoGamma),
                EditorPrefs.GetFloat(PrefPrefix + "AlbedoBoost", DefaultAlbedoBoost),
                EditorPrefs.GetFloat(PrefPrefix + "AOInfluence", DefaultAOInfluence),
                EditorPrefs.GetFloat(PrefPrefix + "Emission", DefaultEmission));
        }

        private static void SetAndPersist(float enabled, float minGI, float albedoGamma,
                                          float albedoBoost, float aoInfluence, float emission)
        {
            EditorPrefs.SetFloat(PrefPrefix + "Enabled", enabled);
            EditorPrefs.SetFloat(PrefPrefix + "MinGI", minGI);
            EditorPrefs.SetFloat(PrefPrefix + "AlbedoGamma", albedoGamma);
            EditorPrefs.SetFloat(PrefPrefix + "AlbedoBoost", albedoBoost);
            EditorPrefs.SetFloat(PrefPrefix + "AOInfluence", aoInfluence);
            EditorPrefs.SetFloat(PrefPrefix + "Emission", emission);
            Apply(enabled, minGI, albedoGamma, albedoBoost, aoInfluence, emission);
        }

        private static void UpgradeLegacyFlatPreviewPrefs()
        {
            if (!EditorPrefs.HasKey(PrefPrefix + "Enabled"))
                return;

            bool legacy =
                Nearly(EditorPrefs.GetFloat(PrefPrefix + "Enabled", 1.0f), 1.0f) &&
                Nearly(EditorPrefs.GetFloat(PrefPrefix + "MinGI", 0.42f), 0.42f) &&
                Nearly(EditorPrefs.GetFloat(PrefPrefix + "AlbedoGamma", 0.78f), 0.78f) &&
                Nearly(EditorPrefs.GetFloat(PrefPrefix + "AlbedoBoost", 1.08f), 1.08f) &&
                Nearly(EditorPrefs.GetFloat(PrefPrefix + "AOInfluence", 0.50f), 0.50f) &&
                Nearly(EditorPrefs.GetFloat(PrefPrefix + "Emission", 0.015f), 0.015f);

            bool brightAlbedo =
                EditorPrefs.GetFloat(PrefPrefix + "AlbedoGamma", DefaultAlbedoGamma) < 0.999f ||
                EditorPrefs.GetFloat(PrefPrefix + "AlbedoBoost", DefaultAlbedoBoost) > 1.0001f ||
                EditorPrefs.GetFloat(PrefPrefix + "Emission", DefaultEmission) > 0.0001f;

            bool darkRealtime =
                EditorPrefs.GetFloat(PrefPrefix + "MinGI", DefaultMinGI) < DefaultMinGI - 0.0001f ||
                EditorPrefs.GetFloat(PrefPrefix + "AOInfluence", DefaultAOInfluence) > DefaultAOInfluence + 0.0001f;

            if (legacy || brightAlbedo || darkRealtime)
            {
                SetAndPersist(DefaultEnabled, DefaultMinGI, DefaultAlbedoGamma,
                              DefaultAlbedoBoost, DefaultAOInfluence, DefaultEmission);
            }
        }

        private static bool Nearly(float a, float b)
        {
            return Mathf.Abs(a - b) < 0.0001f;
        }

        private static void Apply(float enabled, float minGI, float albedoGamma,
                                  float albedoBoost, float aoInfluence, float emission)
        {
            Shader.SetGlobalFloat("_S2RealtimeCompensation", enabled);
            Shader.SetGlobalFloat("_S2RealtimeMinGI", minGI);
            Shader.SetGlobalFloat("_S2RealtimeAlbedoGamma", albedoGamma);
            Shader.SetGlobalFloat("_S2RealtimeAlbedoBoost", albedoBoost);
            Shader.SetGlobalFloat("_S2RealtimeAOInfluence", aoInfluence);
            Shader.SetGlobalFloat("_S2RealtimeEmission", emission);
        }
    }
}
