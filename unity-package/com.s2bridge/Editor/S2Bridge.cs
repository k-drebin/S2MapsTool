using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace S2Bridge
{
    /// <summary>
    /// Unity-side import driver that mirrors Adenex Script6's UE5 widget
    /// 1:1 — no manifest layer.  Reads the same on-disk artifacts Adenex's
    /// `run()` reads:
    ///   <decompiled_root>/maps/<map_name>/<map>_models.json
    ///   <decompiled_root>/maps/<map_name>/<map>_materials.json
    ///   <decompiled_root>/maps/<map_name>/<map>_entity_data.json
    ///   <decompiled_root>/maps/<map_name>/fbx/*.fbx
    ///   <decompiled_root>/<vmat-paths>.png/.tga (resolved per-vmat)
    ///
    /// Phases (Script6 order):
    ///   create_materials           -> S2MaterialBuilderV2.BuildMaterials
    ///   import_fbx_files           -> CopyFbxFolder + AssetDatabase.Refresh
    ///   place_meshes_to_level      -> PlaceWorldMeshes
    ///   spawn_vwnod_instances      -> PlaceTransformedInstances
    ///   spawn_entities             -> SpawnEntities  (lights now; cables/sky/probes incremental)
    ///   apply_materials            -> ApplyMaterialsAndTints
    /// </summary>
    internal static class S2BridgeImporter
    {
        // User-facing menu root (used by the Foliage Wind menu and the URP
        // setup helper too). Single shared constant keeps every command
        // grouped under the same submenu so the user only sees one entry
        // in the Tools dropdown.
        public const string MENU_ROOT = "Tools/S2 Bridge";
        private const float DefaultScale = 2.3f;

        // Cached after the most recent import so the bridge's /status
        // endpoint can answer "is there a map loaded?" without scanning
        // every GameObject by name pattern.
        public static string LastImportedMapName = "";

        // CS2's baked lightmaps are extracted but not bound yet because the
        // importer still lacks the per-drawcall atlas UV transform. Until
        // that exists, baked-only Source 2 area lights would leave indoor
        // areas underlit. Approximate them with realtime point/spot lights.
        private static readonly bool UseRealtimeAreaLightFallback = true;
        private const float LocalLightIntensityFromLumens = 0.030f;
        private const float LocalLightMaxIntensity = 30f;
        private const float InfernoUnifiedLightIntensity = 1.9f;
        // Inferno's authored ranges are already Source world units. The
        // generic Adenex /1.7 attenuation calibration makes its fixture
        // lights visibly too short, so cancel that shrink for this map.
        private const float InfernoLocalLightRangeScale = 1.7f;
        private const float RealtimeShadowDistance = 300f;
        private const int LocalRealtimeShadowBudget = 32;
        // Existing imported scenes are normalized by S2GameSunMigration.

        // User-facing toggles from the standalone PyQt tool, set on the
        // S2EditorBridge before each /import call. Defaults match the
        // legacy "spawn everything, 4K textures" behavior so a manual
        // menu-driven import (which doesn't go through the bridge) still
        // produces the same result it always did.
        public static class Options
        {
            public static bool SpawnCables             = true;
            // light_environment / light_directional — the sun.
            public static bool SpawnEnvironmentLight   = true;
            // light_omni / light_omni2 / light_spot / light_rect / light_barn /
            // env_deferred_light_client_only — every per-fixture light.
            public static bool SpawnLightEntities      = true;
            public static int  MaxTextureSize          = 4096;
        }

        // Match Blender's `global_scale = scale / 100` so entity-positioned
        // objects (lights, brushes, props) live in the same coord space
        // as the FBX-baked world geometry.  customScale defaults to 2.3
        // → Unity-meters multiplier = 0.023.  Doc text suggested
        // `0.0254 * customScale = 0.05842` but that contradicts the
        // example C# `ConvertPosition` in the same doc and breaks the
        // alignment with Blender's exports — kept the /100 form.
        private static float ToUnityScale(float adenexScale) => adenexScale / 100f;

        // Public entry the S2EditorBridge calls when the standalone CS2
        // Map Tool POSTs /import. There is intentionally no Editor menu
        // wrapper for this in v1.0 — map imports are driven exclusively
        // from the standalone tool, which gates the four spawn / texture
        // toggles before invoking. The Tools/S2 Bridge submenu
        // contains only Setup URP Pipeline and Foliage Wind enable/disable;
        // every other workflow happens in the desktop UI.
        public static void ImportFromCommandLine()
        {
            string mapDir = GetCommandLineArg("-s2MapDir");
            float scale = GetCommandLineFloat("-s2Scale", DefaultScale);
            if (string.IsNullOrEmpty(mapDir))
            {
                S2Log.Error("[S2 Bridge] -s2MapDir is required for ImportFromCommandLine.");
                return;
            }
            ImportFromMapDir(mapDir, scale);
        }

        public static void RefreshRenderEnvironmentFromCommandLine()
        {
            string mapDir = GetCommandLineArg("-s2MapDir");
            float adenexScale = GetCommandLineFloat("-s2Scale", DefaultScale);
            if (string.IsNullOrEmpty(mapDir))
            {
                S2Log.Error("[S2 Bridge] -s2MapDir is required for RefreshRenderEnvironmentFromCommandLine.");
                return;
            }

            RefreshRenderEnvironmentFromMapDir(mapDir, adenexScale);
        }

        public static void RefreshRenderEnvironmentFromMapDir(string mapDir, float adenexScale = DefaultScale)
        {
            if (string.IsNullOrEmpty(mapDir) || !Directory.Exists(mapDir))
            {
                S2Log.Error($"[S2 Bridge] Map directory not found for render refresh: {mapDir}");
                return;
            }

            mapDir = Path.GetFullPath(mapDir);
            string mapName = new DirectoryInfo(mapDir).Name;
            string scenePath = GetCommandLineArg("-s2ScenePath");
            if (string.IsNullOrEmpty(scenePath))
                scenePath = $"Assets/CSGO/Maps/{mapName}/Scenes/{mapName}.unity";

            var scene = EditorSceneManager.GetActiveScene();
            if (!scene.IsValid() || !string.Equals(scene.name, mapName, StringComparison.OrdinalIgnoreCase))
            {
                string sceneAbs = Path.GetFullPath(Path.Combine(Application.dataPath, "..", scenePath));
                if (File.Exists(sceneAbs))
                    scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            }
            if (!scene.IsValid())
            {
                S2Log.Error($"[S2 Bridge] Scene not found: {scenePath}");
                return;
            }

            string entityJson = Path.Combine(mapDir, $"{mapName}_entity_data.json");
            if (!File.Exists(entityJson))
            {
                S2Log.Error($"[S2 Bridge] Entity JSON not found: {entityJson}");
                return;
            }

            var entities = LoadJsonAsList(entityJson);
            var rootGO = GameObject.Find(mapName);
            if (rootGO == null)
            {
                S2Log.Error($"[S2 Bridge] Scene root not found: {mapName}");
                return;
            }

            string mapAssetFolder = $"Assets/CSGO/Maps/{SanitizeAssetSegment(mapName)}";
            bool skyboxApplied = RenderSettings.skybox != null;
            EnsureRealtimePreviewSun(rootGO.transform, entities, adenexScale);
            SetupRenderEnvironment(rootGO.transform, skyboxApplied, mapAssetFolder, mapName, entities, ToUnityScale(adenexScale));
            ApplyMapLightIntensityOverrides(rootGO.transform, mapName);
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            AssetDatabase.SaveAssets();
            S2Log.Info($"[S2 Bridge] Render environment refreshed for {mapName}.");
        }

        public static void ImportFromMapDir(string mapDir, float adenexScale)
        {
            if (!Directory.Exists(mapDir))
            {
                S2Log.Error($"[S2 Bridge] Map directory not found: {mapDir}");
                return;
            }

            string mapName = Path.GetFileName(mapDir.TrimEnd(Path.DirectorySeparatorChar, '/'));
            string modelsJson    = Path.Combine(mapDir, $"{mapName}_models.json");
            string materialsJson = Path.Combine(mapDir, $"{mapName}_materials.json");
            string entityJson    = Path.Combine(mapDir, $"{mapName}_entity_data.json");
            string fbxDir        = Path.Combine(mapDir, "fbx");
            string progressJson  = Path.Combine(mapDir, "blender_progress.json");

            foreach (var p in new[] { modelsJson, materialsJson, entityJson })
            {
                if (!File.Exists(p))
                {
                    S2Log.Error($"[S2 Bridge] Missing artifact: {p}\nRun the V2 pipeline first.");
                    return;
                }
            }
            if (!Directory.Exists(fbxDir))
            {
                S2Log.Error($"[S2 Bridge] Missing FBX folder: {fbxDir}\nRun Stage 3 (Blender) first.");
                return;
            }
            if (File.Exists(progressJson))
            {
                S2Log.Error($"[S2 Bridge] Blender conversion is still incomplete for {mapName}: {progressJson}\n" +
                            "Resume/finish Stage 3 before importing. Importing raw parsed_data causes missing meshes and gray materials.");
                return;
            }

            // <decompiled_root> is two levels up from <decompiled_root>/maps/<map_name>/.
            string decompiledRoot = Path.GetFullPath(Path.Combine(mapDir, "..", ".."));

            float scale = ToUnityScale(adenexScale);

            // Reset per-import diagnostic counters so the tint summary at
            // the end of ImportMap reflects only this run.
            _tintCallCount = _tintRendererCount = _tintSlotsReplaced =
                _tintSlotsNoProperty = _tintSlotsSuppressedNotint =
                _tintSlotsSuppressedWorldSurface = _tintIdentitySkipped = 0;
            _tintedMaterialCache.Clear();
            _minimumVertexPowerMaterialCache.Clear();
            _tintedMatFolder = null;
            _minimumVertexPowerMatFolder = null;

            try
            {
                EditorUtility.DisplayProgressBar("S2 Bridge", "Loading JSONs...", 0.02f);
                var models     = LoadJsonAsDict(modelsJson);
                var materials  = LoadJsonAsDict(materialsJson);
                var entities   = LoadJsonAsList(entityJson);
                if (models == null || materials == null || entities == null)
                {
                    S2Log.Error("[S2 Bridge] One or more JSONs failed to parse.");
                    return;
                }
                if (!HasAnyMeshData(models))
                {
                    S2Log.Error($"[S2 Bridge] Models JSON has no Blender mesh_data: {modelsJson}\n" +
                                "Run Stage 3 (Blender) again before importing. Raw parsed_data does not contain the final FBX names/material slots.");
                    return;
                }

                // Per-map asset tree: every imported map gets its own
                // dedicated folder under Assets/CSGO/Maps/<map_name>/ with
                // tidy subfolders for FBX, Materials, Skybox, Cables, and
                // the saved scene. Keeps the Project window organized when
                // multiple maps are imported into the same project.
                string mapAssetFolder = $"Assets/CSGO/Maps/{SanitizeAssetSegment(mapName)}";
                EnsureAssetFolder(mapAssetFolder);
                EnsureAssetFolder(mapAssetFolder + "/Scenes");

                EditorUtility.DisplayProgressBar("S2 Bridge", "Copying FBX files...", 0.05f);
                string fbxAssetFolder = mapAssetFolder + "/FBX";
                EnsureAssetFolder(fbxAssetFolder);
                FbxSyncResult fbxSync = SyncFbxAssets(fbxDir, models, fbxAssetFolder);
                if (fbxSync.HasChanges)
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                S2Log.Info($"[S2 Bridge] FBX sync: copied={fbxSync.Copied}, " +
                           $"reused={fbxSync.Reused}, removed={fbxSync.Removed}, " +
                           $"prop sources={fbxSync.PropSources}.");

                EditorUtility.DisplayProgressBar("S2 Bridge", "Building materials...", 0.10f);
                var materialLookup = S2MaterialBuilderV2.BuildMaterials(materials, decompiledRoot, mapAssetFolder);

                EditorUtility.DisplayProgressBar("S2 Bridge", "Remapping FBX materials...", 0.30f);
                RemapAllFbxMaterials(models, mapAssetFolder, materialLookup, materials);

                RemoveExistingMapRoots(mapName);
                ClearSceneBakeDataForRealtimeImport();

                // Hierarchy root takes the map's name verbatim ("de_dust2"
                // etc.) so the Hierarchy window reads naturally without a
                // tool-prefix tag. LastImportedMapName lets the bridge
                // /status check answer without a name-pattern scan.
                var rootGO = new GameObject(mapName);
                LastImportedMapName = mapName;
                Undo.RegisterCreatedObjectUndo(rootGO, "Import CS2 Map");
                var categoryRoots = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);

                // Index every prop_/func_ entity by its model path so the
                // placement phase can apply the entity origin / angles /
                // scales directly (the brush FBX itself has no positional
                // information — vertices are model-local, centered at 0).
                var entityXforms = BuildEntityModelXformMap(entities);

                EditorUtility.DisplayProgressBar("S2 Bridge", "Placing world meshes...", 0.45f);
                int placedWorld = PlaceWorldMeshes(models, mapAssetFolder, scale, rootGO.transform, categoryRoots, materialLookup, materials, entityXforms);

                EditorUtility.DisplayProgressBar("S2 Bridge", "Placing transformed instances...", 0.65f);
                int placedInst = PlaceTransformedInstances(models, mapAssetFolder, scale, rootGO.transform, categoryRoots, materialLookup, materials);

                EditorUtility.DisplayProgressBar("S2 Bridge", "Spawning entities...", 0.85f);
                int litCount = SpawnEntities(entities, scale, rootGO.transform, models, categoryRoots);
                bool gameSunConfigured = EnsureRealtimePreviewSun(rootGO.transform, entities, adenexScale);

                S2Log.Info($"[S2 Bridge] Import summary: world meshes={placedWorld}, " +
                          $"instances={placedInst}, entities={litCount}, " +
                          $"FBX copied/reused={fbxSync.Copied}/{fbxSync.Reused}, " +
                          $"prop FBX sources={fbxSync.PropSources}, entity-bound models={entityXforms.Count}, " +
                          $"game sun={(gameSunConfigured ? "configured" : "unavailable")}.");

                // Tint pipeline diagnostic — if "applied=0" lands in the
                // Console while the JSON clearly carries non-identity tints,
                // the renderer pass is silently skipping every slot. The
                // breakdown below points at the culprit (no-property =
                // shader doesn't expose the tint uniforms, suppressed =
                // F_NOTINT or notint slot name, identitySkipped = the JSON
                // tint is (1,1,1,1) which is a no-op).
                S2Log.Info($"[S2 Bridge] Tint summary: calls={_tintCallCount}, " +
                          $"identitySkipped={_tintIdentitySkipped}, " +
                          $"renderersSeen={_tintRendererCount}, applied={_tintSlotsReplaced}, " +
                          $"noProperty={_tintSlotsNoProperty}, suppressedNotint={_tintSlotsSuppressedNotint}, " +
                          $"suppressedWorldSurface={_tintSlotsSuppressedWorldSurface}, " +
                          $"uniqueClones={_tintedMaterialCache.Count}");

                EditorUtility.DisplayProgressBar("S2 Bridge", "Setting up skybox...", 0.92f);
                bool skyboxApplied = ApplySkyboxFromEnvSky(entities, materials, decompiledRoot, mapAssetFolder);
                // The 3D-skybox geometry (skybox_models / skybox_props_models)
                // is placed at world coords per Adenex's method (no
                // sky_camera transform).  Leave the roots active — the
                // user can move/parent them to a sky-camera setup later.

                EditorUtility.DisplayProgressBar("S2 Bridge", "Configuring render environment...", 0.94f);
                SetupRenderEnvironment(rootGO.transform, skyboxApplied, mapAssetFolder, mapName, entities, scale);
                ApplyMapLightIntensityOverrides(rootGO.transform, mapName);

                // Native CS2 bake overlay import is deliberately opt-in. The
                // query mesh is coplanar with Source world geometry; until the
                // overlay shader/composite is proven per map, importing it
                // visibly can cause z-fighting and atlas-shaped artifacts.
                if (EditorPrefs.GetBool("S2Bridge.AutoImportNativeBakeOverlay", false))
                {
                    try
                    {
                        EditorUtility.DisplayProgressBar("S2 Bridge", "Importing native CS2 bake...", 0.945f);
                        S2NativeLightmapImporter.ImportNativeBake(
                            mapDir, mapAssetFolder, mapName, scale, rootGO.transform, showProgress: true);
                    }
                    catch (Exception ex)
                    {
                        S2Log.Warning($"[S2 Bridge] Native CS2 bake import failed; continuing without it: {ex.Message}");
                    }
                }
                else
                {
                    S2Log.Info("[S2 Bridge] Native CS2 bake overlay auto-import skipped (experimental overlay is opt-in).");
                }

                EditorUtility.DisplayProgressBar("S2 Bridge", "Saving...", 0.95f);
                AssetDatabase.SaveAssets();

                // Persist the imported scene as a .unity asset alongside the
                // rest of the map's content. Without this the user has to
                // remember to "Save As" themselves; doing it here means
                // re-opening Unity (or relauching after a crash) brings the
                // map back exactly where it was.
                EditorUtility.DisplayProgressBar("S2 Bridge", "Saving scene...", 0.97f);
                string scenePath = $"{mapAssetFolder}/Scenes/{SanitizeAssetSegment(mapName)}.unity";
                Scene activeScene = EditorSceneManager.GetActiveScene();
                EditorSceneManager.SaveScene(activeScene, scenePath);
                AssetDatabase.SaveAssets();
                S2Log.Info($"[S2 Bridge] Scene saved: {scenePath}");

                EditorUtility.DisplayProgressBar("S2 Bridge", "Applying bake-look lighting...", 0.99f);
                var bakeResult = S2BakeLighting.BakeFromMapDirQuiet(mapDir, out string bakeMessage);
                S2Log.Info($"[S2 Bridge] Import lighting pass: {bakeResult}. {bakeMessage}");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            S2Log.Info("[S2 Bridge] Import complete.");
        }

        // ----------------------------------------------------------------
        //  JSON loading
        // ----------------------------------------------------------------
        private static IDictionary<string, object> LoadJsonAsDict(string path)
        {
            string raw = File.ReadAllText(path);
            return MiniJson.Deserialize(raw) as IDictionary<string, object>;
        }

        // Public access for the rebuild-materials-only menu (S2RebuildMaterials).
        internal static IDictionary<string, object> LoadJsonAsDictPublic(string path)
            => LoadJsonAsDict(path);

        internal static IList<object> LoadJsonAsListPublic(string path)
            => LoadJsonAsList(path);

        internal static bool ApplySkyboxFromEnvSkyPublic(IList<object> entities,
                                                         IDictionary<string, object> materials,
                                                         string decompiledRoot,
                                                         string mapAssetFolder)
            => ApplySkyboxFromEnvSky(entities, materials, decompiledRoot, mapAssetFolder);

        internal static void SetupRenderEnvironmentPublic(Transform sceneRoot, bool skyboxApplied,
                                                          string mapAssetFolder, string mapName,
                                                          IList<object> entities = null,
                                                          float sourceScale = -1f)
            => SetupRenderEnvironment(sceneRoot, skyboxApplied, mapAssetFolder, mapName, entities,
                sourceScale > 0f ? sourceScale : ToUnityScale(DefaultScale));

        internal static bool RestoreImportedLightPublic(Light light,
                                                        IDictionary<string, object> ent,
                                                        float adenexScale)
        {
            if (light == null || ent == null) return false;
            string klass = AsString(ent, "classname", "");
            if (string.IsNullOrEmpty(klass)) return false;

            light.enabled = true;
            light.bounceIntensity = 1f;
            light.shadowStrength = 1f;
            ConfigureLight(light, ent, klass, ToUnityScale(adenexScale));
            light.lightmapBakeType = LightmapBakeType.Realtime;
            ApplyDirectionalSunShadowDefaults(light);
            return true;
        }

        internal static bool EnsureImportedSunPublic(Transform sceneRoot,
                                                     IDictionary<string, object> ent,
                                                     float adenexScale)
        {
            if (sceneRoot == null || ent == null) return false;
            string klass = AsString(ent, "classname", "");
            if (klass != "light_directional" && klass != "light_environment" &&
                klass != "ent_dota_lightinfo")
                return false;

            float scale = ToUnityScale(adenexScale);
            var lightsRoot = sceneRoot.Find("Lights");
            if (lightsRoot == null)
            {
                var lightsGo = new GameObject("Lights");
                lightsGo.transform.SetParent(sceneRoot, false);
                lightsRoot = lightsGo.transform;
            }
            lightsRoot.gameObject.SetActive(true);

            string entityId = AsString(ent, "entity_id", klass);
            var sunTransform = !string.IsNullOrEmpty(entityId) ? lightsRoot.Find(entityId) : null;
            Light sun = sunTransform != null ? sunTransform.GetComponent<Light>() : null;
            if (sun == null)
            {
                var go = sunTransform != null ? sunTransform.gameObject : new GameObject(entityId);
                go.name = entityId;
                go.transform.SetParent(lightsRoot, false);
                sun = go.GetComponent<Light>();
                if (sun == null)
                    sun = go.AddComponent<Light>();
            }

            var generatedSun = lightsRoot.Find("S2_RealtimeSun");
            if (generatedSun != null && generatedSun != sun.transform)
                UnityEngine.Object.DestroyImmediate(generatedSun.gameObject);

            foreach (var light in sceneRoot.GetComponentsInChildren<Light>(true))
            {
                if (light != null && light.type == LightType.Directional && light != sun)
                {
                    light.enabled = false;
                    EditorUtility.SetDirty(light);
                }
            }

            sun.gameObject.SetActive(true);
            var origin = AsFloatVec(ent, "origin");
            if (origin != null && origin.Count >= 3)
                sun.transform.localPosition = SourceLocationToUnity(origin, scale);
            else
                sun.transform.localPosition = Vector3.zero;

            var angles = AsFloatVec(ent, "angles");
            if (angles == null || angles.Count < 3)
                angles = DefaultSunAngles(ent);
            float pitchOverride = (float)AsDouble(ent, "pitch", float.NaN);
            sun.transform.localRotation = DirectionalAnglesToUnity(angles, pitchOverride);
            sun.enabled = true;
            sun.bounceIntensity = 1f;
            sun.shadowStrength = 1f;
            ConfigureLight(sun, ent, klass, scale);
            sun.lightmapBakeType = LightmapBakeType.Realtime;
            ApplyDirectionalSunShadowDefaults(sun);
            EditorUtility.SetDirty(sun);
            S2Log.Info($"[S2 Bridge] Imported game sun active: {sun.gameObject.name}, " +
                       $"intensity={sun.intensity:F2}, sourceAngles=({angles[0]:F2}, {angles[1]:F2}, {angles[2]:F2}), " +
                       $"rotation={sun.transform.localEulerAngles}, " +
                       $"shadows={sun.shadows}, cullingMask={sun.cullingMask}.");
            return true;
        }

        internal static int ApplyMapLightIntensityOverridesPublic(Transform sceneRoot, string mapName)
            => ApplyMapLightIntensityOverrides(sceneRoot, mapName);

        private static int ApplyMapLightIntensityOverrides(Transform sceneRoot, string mapName)
        {
            if (sceneRoot == null || !IsInfernoMapName(mapName))
                return 0;

            int count = 0;
            foreach (var light in sceneRoot.GetComponentsInChildren<Light>(true))
            {
                if (light == null)
                    continue;

                light.intensity = InfernoUnifiedLightIntensity;
                EditorUtility.SetDirty(light);
                count++;
            }

            if (count > 0)
                S2Log.Info($"[S2 Bridge] Inferno light intensity override: {count} light(s) set to {InfernoUnifiedLightIntensity:F2}.");
            return count;
        }

        private static bool IsInfernoMapName(string mapName)
            => string.Equals(mapName, "de_inferno", StringComparison.OrdinalIgnoreCase);

        private static bool EnsureRealtimePreviewSun(Transform sceneRoot,
                                                     IList<object> entities,
                                                     float adenexScale)
        {
            if (sceneRoot == null || !Options.SpawnEnvironmentLight)
                return false;

            var sunEnt = FindFirstDirectionalLightEntity(entities);
            return sunEnt != null && EnsureImportedSunPublic(sceneRoot, sunEnt, adenexScale);
        }

        private static IDictionary<string, object> FindFirstDirectionalLightEntity(IList<object> entities)
        {
            if (entities == null) return null;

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

        private static bool IsDirectionalLightClass(string klass)
        {
            return klass == "light_directional"
                || klass == "light_environment"
                || klass == "ent_dota_lightinfo";
        }

        private static void ClearSceneBakeDataForRealtimeImport()
        {
            if (Lightmapping.isRunning)
            {
                Lightmapping.Cancel();
                S2Log.Info("[S2 Bridge] Cancelled running Unity bake before realtime import.");
            }

            Lightmapping.Clear();
            LightmapSettings.lightmaps = Array.Empty<LightmapData>();
        }

        private static IList<object> LoadJsonAsList(string path)
        {
            string raw = File.ReadAllText(path);
            return MiniJson.Deserialize(raw) as IList<object>;
        }

        // ----------------------------------------------------------------
        //  Pre-pass: scan entity_data for prop_/func_/env_cs_place/
        //  npc_furniture entries whose model lives under maps/, and
        //  index their origin/angles/scales by vmdl_c_path so the
        //  placement phase can spawn them at the correct location.
        //  Brush geometry in CS2 is model-local (centered at 0,0,0)
        //  and only the entity carries the world placement, so without
        //  this pre-pass the boxes pile up at world origin.
        // ----------------------------------------------------------------
        private sealed class EntityXform
        {
            public IList<float> Origin;
            public IList<float> Angles;
            public IList<float> Scales;
        }

        private static Dictionary<string, EntityXform> BuildEntityModelXformMap(IList<object> entities)
        {
            var map = new Dictionary<string, EntityXform>(StringComparer.OrdinalIgnoreCase);
            if (entities == null) return map;
            foreach (var raw in entities)
            {
                if (!(raw is IDictionary<string, object> ent)) continue;
                string klass = AsString(ent, "classname", "");
                bool isBound = klass.StartsWith("prop_", StringComparison.Ordinal)
                            || klass.StartsWith("func_", StringComparison.Ordinal)
                            || klass == "env_cs_place"
                            || klass == "npc_furniture";
                if (!isBound) continue;

                string model = AsString(ent, "model", null);
                if (string.IsNullOrEmpty(model)) continue;
                model = model.Replace('\\', '/');
                if (!model.StartsWith("maps/", StringComparison.OrdinalIgnoreCase)) continue;

                var origin = AsFloatVec(ent, "origin");
                var angles = AsFloatVec(ent, "angles");
                var scales = AsFloatVec(ent, "scales");
                if (origin == null || origin.Count < 3) origin = new List<float> { 0, 0, 0 };
                if (angles == null || angles.Count < 3) angles = new List<float> { 0, 0, 0 };
                if (scales == null || scales.Count < 3) scales = new List<float> { 1, 1, 1 };

                string key = model + "_c";
                map[key] = new EntityXform { Origin = origin, Angles = angles, Scales = scales };
            }
            return map;
        }

        // ----------------------------------------------------------------
        //  Phase: place_meshes_to_level (Script6:1431-1522)
        //
        //  Walks map_models + skybox_models. Skips entries whose vmdl_c_path
        //  starts with "models/" (those are props handled by the transform
        //  pass) and whose mesh_data has no transform (those are already
        //  baked at world position by the CS2 compiler).
        // ----------------------------------------------------------------
        private static int PlaceWorldMeshes(
            IDictionary<string, object> models,
            string mapAssetFolder,
            float scale,
            Transform sceneRoot,
            Dictionary<string, Transform> categoryRoots,
            Dictionary<string, Material> materialLookup,
            IDictionary<string, object> materialsBlock,
            Dictionary<string, EntityXform> entityXforms)
        {
            int placed = 0;
            int placedAtEntityOrigin = 0;
            foreach (var category in new[] { "map_models", "skybox_models" })
            {
                var list = AsList(models, category);
                if (list == null) continue;
                bool isSkybox = category == "skybox_models";
                foreach (var raw in list)
                {
                    if (!(raw is IDictionary<string, object> model)) continue;
                    string vmdl = AsString(model, "vmdl_c_path", "");
                    if (vmdl.StartsWith("models/", StringComparison.OrdinalIgnoreCase)) continue;

                    int vwnodInstances  = AsInt(model, "vwnod_instances",  0);
                    int entityInstances = AsInt(model, "entity_instances", 0);
                    if (vwnodInstances != 0 || entityInstances != 0) continue;

                    var meshData = GetMeshEntries(model);
                    if (meshData == null) continue;

                    EntityXform xform = null;
                    if (entityXforms != null && entityXforms.TryGetValue(vmdl, out var x)) xform = x;

                    foreach (var mraw in meshData)
                    {
                        if (!(mraw is IDictionary<string, object> mesh)) continue;
                        if (HasTransform(mesh)) continue;

                        var prefab = LoadMeshPrefab(model, mesh, mapAssetFolder, null, false,
                                                    out var meshName, out _);
                        if (prefab == null) continue;

                        if (IsEffectsOrSkydome(mesh, materialLookup)) continue;

                        Transform parent = GetOrCreateCategoryRoot(isSkybox ? "skybox" : "map", sceneRoot, categoryRoots);
                        var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, parent);
                        if (instance == null) continue;
                        instance.name = meshName;

                        if (xform != null)
                        {
                            // Brush / prop_dynamic entity model: geometry is
                            // model-local, so position it via the entity
                            // origin (source units → Unity meters via
                            // SourceLocationToUnity, which already applies
                            // `scale`).  localScale is the raw entity scale
                            // — Blender's `global_scale = scale/100` already
                            // baked the source→meter factor into the FBX
                            // vertices, so multiplying again here would
                            // double-scale.
                            instance.transform.localPosition = SourceLocationToUnity(xform.Origin, scale);
                            instance.transform.localRotation = EntityAnglesToUnity(xform.Angles, meshName);
                            instance.transform.localScale    = new Vector3(
                                xform.Scales[0],
                                xform.Scales[1],
                                xform.Scales[2]);
                            placedAtEntityOrigin++;
                        }
                        else
                        {
                            // Worldspawn / no-transform model: spawn at zero
                            // with identity transform.  FBX is already at
                            // correct Unity scale (Blender bake).
                            instance.transform.localPosition = Vector3.zero;
                            instance.transform.localRotation = Quaternion.identity;
                            instance.transform.localScale    = Vector3.one;
                        }

                        ApplyTintFromMesh(instance, mesh, vwnod: true, materialsBlock,
                                          suppressWorldSurfaceTint: true);
                        placed++;
                    }
                }
            }
            return placed;
        }

        // ----------------------------------------------------------------
        //  Phase: spawn_vwnod_instances (Script6:1526-1808)
        //
        //  Walks every category. For each model whose mesh_data carries
        //  vwnod_transform or entity_transform arrays, spawns one actor per
        //  transform with the correct origin/angles/scales.
        // ----------------------------------------------------------------
        private static int PlaceTransformedInstances(
            IDictionary<string, object> models,
            string mapAssetFolder,
            float scale,
            Transform sceneRoot,
            Dictionary<string, Transform> categoryRoots,
            Dictionary<string, Material> materialLookup,
            IDictionary<string, object> materialsBlock)
        {
            int spawned = 0;
            int catModelsSeen = 0, catModelsWithXform = 0, catPrefabMissing = 0, catSpawnAttempted = 0;
            string lastMissingPath = null;
            foreach (var category in new[] { "map_models", "skybox_models", "map_props_models", "skybox_props_models" })
            {
                var list = AsList(models, category);
                if (list == null) continue;
                bool isSkybox = category == "skybox_models" || category == "skybox_props_models";
                bool isProp   = category == "map_props_models" || category == "skybox_props_models";

                int catStart = spawned;
                int catModels = 0, catModelsWithXformInCat = 0, catPrefabMissingInCat = 0;

                foreach (var raw in list)
                {
                    if (!(raw is IDictionary<string, object> model)) continue;
                    catModels++;
                    var meshData = GetMeshEntries(model);
                    if (meshData == null) continue;

                    string fbxPathDisk = AsString(model, "fbx_path", null);
                    string fbxAssetPath = ResolveFbxAssetPath(model, meshData, fbxPathDisk, mapAssetFolder);

                    foreach (var mraw in meshData)
                    {
                        if (!(mraw is IDictionary<string, object> mesh)) continue;
                        var vwnodTransforms  = AsList(mesh, "vwnod_transform");
                        var entityTransforms = AsList(mesh, "entity_transform");

                        if ((vwnodTransforms == null || vwnodTransforms.Count == 0) &&
                            (entityTransforms == null || entityTransforms.Count == 0))
                            continue;
                        catModelsWithXformInCat++;

                        var prefab = LoadMeshPrefab(model, mesh, mapAssetFolder, fbxAssetPath, isProp,
                                                    out var meshName, out var actualFbxAssetPath);
                        if (prefab == null)
                        {
                            catPrefabMissingInCat++;
                            lastMissingPath = actualFbxAssetPath;
                            continue;
                        }

                        if (IsEffectsOrSkydome(mesh, materialLookup)) continue;

                        var vwnodTints  = AsList(mesh, "vwnod_tint_color");
                        var entityTints = AsList(mesh, "entity_tint_color");

                        // vwnod transforms (Adenex rotation: Rotator(angles[0], -angles[1], -angles[2]))
                        if (vwnodTransforms != null)
                        {
                            for (int i = 0; i < vwnodTransforms.Count; i++)
                            {
                                if (!(vwnodTransforms[i] is IDictionary<string, object> t)) continue;
                                if (TryPlaceInstance(t, prefab, meshName, mesh, i, scale, isSkybox, isProp,
                                                     vwnod: true, sceneRoot, categoryRoots,
                                                     vwnodTints, entityTints, materialsBlock))
                                    spawned++;
                            }
                        }

                        // entity transforms (Adenex rotation: Rotator(angles[2], 360-angles[0], 360-angles[1]))
                        if (entityTransforms != null)
                        {
                            for (int i = 0; i < entityTransforms.Count; i++)
                            {
                                if (!(entityTransforms[i] is IDictionary<string, object> t)) continue;
                                if (TryPlaceInstance(t, prefab, meshName, mesh, i, scale, isSkybox, isProp,
                                                     vwnod: false, sceneRoot, categoryRoots,
                                                     vwnodTints, entityTints, materialsBlock))
                                    spawned++;
                            }
                        }
                    }
                }

                catModelsSeen += catModels;
                catModelsWithXform += catModelsWithXformInCat;
                catPrefabMissing += catPrefabMissingInCat;
                catSpawnAttempted += spawned;
            }
            if (catPrefabMissing > 0)
            {
                S2Log.Warning($"[S2 Bridge] {catPrefabMissing} model(s) had no FBX prefab loadable. " +
                                 $"Last missing path: {lastMissingPath}");
            }
            return spawned;
        }

        // Resolve which FBX a per-prop model is stored under in our Assets folder.
        // For aggregate world meshes this is per-mesh-name; for props it's the
        // model entity name (Adenex's `model_entity_name`).
        private static string ResolveFbxAssetPath(IDictionary<string, object> model,
                                                  IList<object> meshData,
                                                  string fbxPathDisk,
                                                  string mapAssetFolder)
        {
            if (!string.IsNullOrEmpty(fbxPathDisk))
            {
                string baseName = Path.GetFileNameWithoutExtension(fbxPathDisk);
                if (!string.IsNullOrEmpty(baseName))
                    return $"{mapAssetFolder}/FBX/{baseName}.fbx";
            }
            // Fall back to first mesh name.
            foreach (var mraw in meshData)
            {
                if (mraw is IDictionary<string, object> mesh)
                {
                    string n = ResolveMeshName(model, mesh);
                    if (!string.IsNullOrEmpty(n))
                        return $"{mapAssetFolder}/FBX/{n}.fbx";
                }
            }
            return null;
        }

        private static GameObject LoadMeshPrefab(
            IDictionary<string, object> model,
            IDictionary<string, object> mesh,
            string mapAssetFolder,
            string propFbxAssetPath,
            bool isProp,
            out string meshName,
            out string fbxAssetPath)
        {
            meshName = ResolveMeshName(model, mesh);
            fbxAssetPath = null;

            if (isProp && !string.IsNullOrEmpty(propFbxAssetPath))
            {
                fbxAssetPath = propFbxAssetPath;
                var propPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(fbxAssetPath);
                if (propPrefab != null)
                {
                    if (string.IsNullOrEmpty(meshName))
                        meshName = Path.GetFileNameWithoutExtension(fbxAssetPath);
                    return propPrefab;
                }
            }

            foreach (string candidate in MeshNameCandidates(model, mesh))
            {
                if (string.IsNullOrEmpty(candidate)) continue;
                string path = $"{mapAssetFolder}/FBX/{candidate}.fbx";
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null) continue;

                meshName = candidate;
                fbxAssetPath = path;
                return prefab;
            }

            return null;
        }

        private static bool TryPlaceInstance(
            IDictionary<string, object> transform,
            GameObject prefab,
            string meshName,
            IDictionary<string, object> mesh,
            int transformIndex,
            float scale,
            bool isSkybox,
            bool isProp,
            bool vwnod,
            Transform sceneRoot,
            Dictionary<string, Transform> categoryRoots,
            IList<object> vwnodTints,
            IList<object> entityTints,
            IDictionary<string, object> materialsBlock)
        {
            var origin = AsFloatVec(transform, "origin");
            var angles = AsFloatVec(transform, "angles");
            var scales = AsFloatVec(transform, "scales");
            if (origin == null || angles == null || scales == null) return false;

            string categoryLabel = isSkybox
                ? (isProp ? "skybox_props" : "skybox")
                : (isProp ? "map_props"   : "map");
            Transform parent = GetOrCreateCategoryRoot(categoryLabel, sceneRoot, categoryRoots);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, parent);
            if (instance == null) return false;

            instance.transform.localPosition = SourceLocationToUnity(origin, scale);
            instance.transform.localRotation = NeedsInfernoShopFrontGlassYawFix(meshName)
                ? Quaternion.Euler(0f, 90f, 0f)
                : (vwnod ? VwnodAnglesToUnity(angles) : EntityAnglesToUnity(angles));
            // Raw entity scale only — `scale` is already baked into FBX
            // vertices by Blender's `global_scale=scale/100`, so multiplying
            // again would produce a 1/43-size mesh.
            instance.transform.localScale    = new Vector3(scales[0], scales[1], scales[2]);

            string label = isSkybox && !meshName.StartsWith("sky__", StringComparison.Ordinal)
                ? $"sky__{meshName}_{transformIndex}"
                : $"{meshName}_{transformIndex}";
            instance.name = label;

            // Per-instance tint -> MaterialPropertyBlock (mirrors Adenex's
            // `set_editor_property('custom_primitive_data', ...)`).  Skip
            // when the slot opts out via `notint` / `F_NOTINT` (Adenex's
            // apply_materials Script6:2387-2394).
            ApplyTintFromList(instance, vwnod ? vwnodTints : entityTints, transformIndex,
                              mesh, materialsBlock, suppressWorldSurfaceTint: !isProp);
            return true;
        }

        // ----------------------------------------------------------------
        //  Phase: spawn_entities (Script6:1812-2197)
        //  Lights, cables, sky_camera attach+scale, post-process scaffolding.
        //  TODO(Task #6): URP SkyAtmosphere / VolumetricCloud / Fog Volume
        //  components on the directional-light path — Unity has no
        //  one-to-one translation for UE's SkyAtmosphere actor; will need
        //  a Global Volume with PhysicallyBasedSky + Fog overrides.
        // ----------------------------------------------------------------
        private static int SpawnEntities(IList<object> entities, float scale, Transform sceneRoot,
                                         IDictionary<string, object> models,
                                         Dictionary<string, Transform> categoryRoots)
        {
            if (entities == null) return 0;
            var lightRoot = new GameObject("Lights");
            lightRoot.transform.SetParent(sceneRoot, false);
            var cableRoot = new GameObject("Wires");
            cableRoot.transform.SetParent(sceneRoot, false);
            var notesRoot = new GameObject("Notes");
            notesRoot.transform.SetParent(sceneRoot, false);
            var probesRoot = new GameObject("LightProbes");
            probesRoot.transform.SetParent(sceneRoot, false);

            // Sky-camera attach+scale handled after the entity loop.
            IDictionary<string, object> skyCameraEnt = null;
            int totalSpawned = 0;
            int ropesSeen = 0, ropesSpawned = 0;
            // Dedup: every CS2 map ships exactly one light_environment, but
            // the JSON often carries 2-3 (worldspawn + 3D-skybox + spec
            // lighting copy). Spawning all of them stacks the sun and blows
            // out the scene. Track first-seen and skip the rest.
            int sunsSpawned = 0;
            // Per-class point-light dedup by exact origin: some maps have
            // two near-identical light_omni entries at the same world point
            // for redundant lighting passes; one is enough.
            var spawnedPointKeys = new HashSet<string>(StringComparer.Ordinal);
            int duplicateSunsSkipped = 0, duplicatePointsSkipped = 0;
            foreach (var raw in entities)
            {
                if (!(raw is IDictionary<string, object> ent)) continue;
                string klass = AsString(ent, "classname", "");
                if (string.IsNullOrEmpty(klass)) continue;

                bool isPointSource = klass == "light_rect" || klass == "light_barn"
                                     || klass == "light_omni" || klass == "light_omni2"
                                     || klass == "light_spot" || klass == "env_deferred_light_client_only";
                bool isDirectional = klass == "light_directional" || klass == "light_environment"
                                     || klass == "ent_dota_lightinfo";
                bool isRope        = klass.IndexOf("_rope", StringComparison.Ordinal) >= 0;
                bool isSkyCamera   = klass == "sky_camera";
                bool isProbeVol    = klass == "env_combined_light_probe_volume"
                                     || klass == "env_light_probe_volume";
                bool isParticle    = klass.IndexOf("particle_system", StringComparison.Ordinal) >= 0;
                bool isSound       = klass == "env_soundscape" || klass == "snd_event_point";
                // Adenex Script6:2019-2050 — prop_*, func_*, env_cs_place,
                // npc_furniture entities whose model is a "maps/..." path
                // bind to a placed GameObject and overwrite its transform.
                bool isPropOrFunc  = klass.StartsWith("prop_", StringComparison.Ordinal)
                                     || klass.StartsWith("func_", StringComparison.Ordinal)
                                     || klass == "env_cs_place"
                                     || klass == "npc_furniture";

                if (!(isPointSource || isDirectional || isRope || isSkyCamera
                      || isProbeVol || isParticle || isSound || isPropOrFunc))
                    continue;

                if (isPointSource && AsInt(ent, "directlight", 1) == 0) continue;

                // Skip lights that live inside the 3D-skybox prefab; CS2
                // duplicates light_environment for the skybox scene, and
                // spawning the skybox copy puts a second sun in the map.
                // CS2 has tagged this with several keys across versions
                // (sky_entity / is_skybox / in_skybox / sky_layer); accept any.
                if ((isDirectional || isPointSource)
                    && (AsBool(ent, "sky_entity", false)
                        || AsBool(ent, "is_skybox", false)
                        || AsBool(ent, "in_skybox", false)
                        || AsBool(ent, "sky_layer", false)))
                    continue;

                // Belt-and-braces: one sun, period. Whatever the JSON tags
                // are, after the first directional we skip.
                if (isDirectional)
                {
                    if (sunsSpawned >= 1)
                    {
                        duplicateSunsSkipped++;
                        continue;
                    }
                }

                // Ropes dispatch BEFORE the origin/angles gate. CS2
                // move_rope / keyframe_rope entities don't carry `angles`,
                // and some only have pathnodes — gating on both was silently
                // dropping every cable, leaving the `Wires` group empty.
                if (isRope)
                {
                    if (!Options.SpawnCables) continue;
                    ropesSeen++;
                    if (SpawnCable(ent, scale, cableRoot.transform)) { totalSpawned++; ropesSpawned++; }
                    continue;
                }

                // User-facing toggles for the two light classes. The sun
                // (`light_environment` / `light_directional`) is gated
                // separately from per-fixture lights since users often
                // want one without the other (e.g. cinematic renders that
                // bring their own sun).
                if (isDirectional && !Options.SpawnEnvironmentLight) continue;
                if (isPointSource && !Options.SpawnLightEntities)    continue;

                var origin = AsFloatVec(ent, "origin");
                var angles = AsFloatVec(ent, "angles");
                if (isDirectional)
                {
                    if (angles == null || angles.Count < 3)
                        angles = DefaultSunAngles(ent);
                }
                else
                {
                    if (origin == null || angles == null) continue;
                }

                if (isSkyCamera) { skyCameraEnt = ent; continue; }

                if (isPropOrFunc)
                {
                    // Transform already applied at spawn time inside
                    // PlaceWorldMeshes via the entity-xform map; nothing
                    // more to do here.
                    continue;
                }

                if (isProbeVol)
                {
                    if (SpawnLightProbeVolume(ent, scale, probesRoot.transform)) totalSpawned++;
                    continue;
                }

                if (isParticle || isSound)
                {
                    if (SpawnNotePlaceholder(ent, klass, scale, notesRoot.transform, isParticle)) totalSpawned++;
                    continue;
                }

                // Per-class origin-key dedup for point sources. We compare on
                // 4 decimal places (~0.1mm in Source units) so trivial float
                // jitter doesn't defeat the check.
                if (isPointSource)
                {
                    string okey = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0}|{1:F4}|{2:F4}|{3:F4}",
                        klass, origin[0], origin[1], origin.Count > 2 ? origin[2] : 0f);
                    if (!spawnedPointKeys.Add(okey))
                    {
                        duplicatePointsSkipped++;
                        continue;
                    }
                }

                var go = new GameObject(AsString(ent, "entity_id", klass));
                go.transform.SetParent(lightRoot.transform, false);
                go.transform.localPosition = origin != null && origin.Count >= 3
                    ? SourceLocationToUnity(origin, scale)
                    : Vector3.zero;
                // Directional sun uses look-direction angles (pitch+yaw),
                // not the prop-body rotator EntityAnglesToUnity assumes.
                // CS2 light_environment also exposes an optional `pitch`
                // field that overrides angles[0] for the sun direction.
                if (isDirectional)
                {
                    float pitchOverride = (float)AsDouble(ent, "pitch", float.NaN);
                    go.transform.localRotation = DirectionalAnglesToUnity(angles, pitchOverride);
                }
                else
                {
                    go.transform.localRotation = EntityAnglesToUnity(angles);
                }

                var light = go.AddComponent<Light>();
                ConfigureLight(light, ent, klass, scale);
                if (isDirectional) sunsSpawned++;
                totalSpawned++;
            }
            if (duplicateSunsSkipped > 0 || duplicatePointsSkipped > 0)
            {
                S2Log.Info($"[S2 Bridge] Light dedup: skipped {duplicateSunsSkipped} duplicate sun(s) " +
                          $"and {duplicatePointsSkipped} duplicate point light(s).");
            }

            if (skyCameraEnt != null)
                ApplySkyCameraAttachAndScale(skyCameraEnt, scale, sceneRoot, categoryRoots);

            S2Log.Info($"[S2 Bridge] Cables: ropes_seen={ropesSeen} ropes_spawned={ropesSpawned} " +
                      $"(if seen=0 the JSON has no move_rope/keyframe_rope entities; " +
                      $"if seen>0 but spawned=0 every rope had empty pathnodes).");

            return totalSpawned;
        }

        // ----------------------------------------------------------------
        //  prop_*/func_* entity binding — superseded.
        //
        //  We now apply entity origin/angles/scales directly inside
        //  PlaceWorldMeshes via the pre-built entityXforms map.  This
        //  helper is kept as dead code only so future debugging can
        //  re-enable a post-spawn pass if needed; nothing calls it.
        // ----------------------------------------------------------------
        [System.Diagnostics.CodeAnalysis.SuppressMessage("ReSharper", "UnusedMember.Local")]
        private static bool RebindPropOrFunc(IDictionary<string, object> ent,
                                             IList<float> origin, IList<float> angles,
                                             float scale, Transform sceneRoot,
                                             IDictionary<string, object> models)
        {
            string entityModel = AsString(ent, "model", null);
            if (string.IsNullOrEmpty(entityModel)) return false;
            entityModel = entityModel.Replace('\\', '/');
            // Adenex only binds entities whose model lives under maps/.
            // Anything starting with models/ is a regular prop and was
            // already placed by PlaceTransformedInstances.
            if (!entityModel.StartsWith("maps/", StringComparison.OrdinalIgnoreCase))
                return false;

            string targetVmdlC = entityModel + "_c";
            string modelName = null;
            bool modelFound = false;
            bool meshDataEmpty = false;
            foreach (var category in new[] { "map_models", "skybox_models",
                                             "map_props_models", "skybox_props_models" })
            {
                var list = AsList(models, category);
                if (list == null) continue;
                foreach (var raw in list)
                {
                    if (!(raw is IDictionary<string, object> model)) continue;
                    string vmdl = AsString(model, "vmdl_c_path", "");
                    if (!string.Equals(vmdl, targetVmdlC, StringComparison.OrdinalIgnoreCase))
                        continue;
                    modelFound = true;
                    var meshData = GetMeshEntries(model);
                    if (meshData == null || meshData.Count == 0) { meshDataEmpty = true; continue; }
                    foreach (var mraw in meshData)
                    {
                        if (mraw is IDictionary<string, object> mesh)
                        {
                            string n = ResolveMeshName(model, mesh);
                            if (!string.IsNullOrEmpty(n)) { modelName = n; break; }
                        }
                    }
                    if (modelName != null) break;
                }
                if (modelName != null) break;
            }
            if (modelName == null)
            {
                if (!modelFound)
                {
                    S2Log.Warning($"[S2 Bridge] Rebind: no model in JSON for " +
                                     $"classname={AsString(ent, "classname", "?")} " +
                                     $"model='{entityModel}' (looked up '{targetVmdlC}').");
                }
                else if (meshDataEmpty)
                {
                    // Volume-only entities (func_buyzone/bomb_target/clip_vphysics/
                    // nav_markup/env_cs_place): mesh_data empty by design. Quiet.
                }
                else
                {
                    S2Log.Warning($"[S2 Bridge] Rebind: model found but no mesh has a 'name' for " +
                                     $"classname={AsString(ent, "classname", "?")} model='{entityModel}'.");
                }
                return false;
            }

            // Find the GameObject(s) by name.  PlaceWorldMeshes named them
            // exactly `modelName`; PlaceTransformedInstances named them
            // `modelName_<index>`. Adenex tries the exact match first and
            // falls back to the suffixed siblings.
            var scales = AsFloatVec(ent, "scales");
            Vector3 unityPos   = SourceLocationToUnity(origin, scale);
            Quaternion unityRot = EntityAnglesToUnity(angles, modelName);
            Vector3 unityScale = (scales != null && scales.Count >= 3)
                ? new Vector3(scales[0], scales[1], scales[2])
                : Vector3.one;

            int touched = 0;
            foreach (Transform t in sceneRoot.GetComponentsInChildren<Transform>(true))
            {
                if (t == sceneRoot) continue;
                if (string.Equals(t.name, modelName, StringComparison.Ordinal)
                    || t.name.StartsWith(modelName + "_", StringComparison.Ordinal))
                {
                    t.position = unityPos;
                    t.rotation = unityRot;
                    t.localScale = Vector3.Scale(t.localScale, unityScale);
                    touched++;
                }
            }
            if (touched == 0)
            {
                // Diagnostic: actor name mismatch — log once per miss so the
                // user sees which entities aren't binding.  Most likely
                // cause: the actor wasn't placed (filter rejected it in
                // PlaceWorldMeshes/PlaceTransformedInstances) or the name
                // suffix differs from what Rebind expects.
                S2Log.Warning($"[S2 Bridge] Rebind miss: classname={AsString(ent, "classname", "?")} " +
                                 $"model={entityModel} → expected actor name '{modelName}' " +
                                 $"(or '{modelName}_*'); no scene transform matched.");
            }
            return touched > 0;
        }

        // ----------------------------------------------------------------
        //  Light probe volumes — Script6:1966+ light_probe_volume
        //
        //  CS2's env_combined_light_probe_volume defines a 3D extent that
        //  the runtime samples at probe-grid spacing.  Unity's equivalent
        //  is LightProbeGroup with a list of probe positions.  Keep this
        //  sparse; dense probe grids make Unity's Progressive lightmapper
        //  spend hours in the light-probe sky pass on full CS2 maps.
        // ----------------------------------------------------------------
        private static bool SpawnLightProbeVolume(IDictionary<string, object> ent, float scale, Transform parent)
        {
            var origin = AsFloatVec(ent, "origin");
            var scales = AsFloatVec(ent, "scales");
            if (origin == null) return false;

            Vector3 centre = SourceLocationToUnity(origin, scale);
            Vector3 size;
            if (scales != null && scales.Count >= 3)
                size = new Vector3(scales[0] * scale, scales[2] * scale, scales[1] * scale);
            else
                size = Vector3.one * (5f * scale);

            const int LATTICE = 2;
            var positions = new List<Vector3>(LATTICE * LATTICE * LATTICE);
            Vector3 half = size * 0.5f;
            for (int x = 0; x < LATTICE; x++)
            for (int y = 0; y < LATTICE; y++)
            for (int z = 0; z < LATTICE; z++)
            {
                float fx = LATTICE > 1 ? (float)x / (LATTICE - 1) : 0.5f;
                float fy = LATTICE > 1 ? (float)y / (LATTICE - 1) : 0.5f;
                float fz = LATTICE > 1 ? (float)z / (LATTICE - 1) : 0.5f;
                positions.Add(centre + new Vector3(
                    Mathf.Lerp(-half.x, half.x, fx),
                    Mathf.Lerp(-half.y, half.y, fy),
                    Mathf.Lerp(-half.z, half.z, fz)));
            }

            var go = new GameObject(AsString(ent, "entity_id", "light_probe_volume"));
            go.transform.SetParent(parent, false);
            go.transform.position = centre;
            var grp = go.AddComponent<LightProbeGroup>();
            grp.probePositions = positions.ToArray();
            return true;
        }

        // ----------------------------------------------------------------
        //  Particle / sound entity placeholders — Script6:2120-2137
        //
        //  Adenex spawns a unreal.Note actor with the effect/sound name.
        //  Unity has no Note primitive, so we drop a tagged empty GameObject
        //  the user (or a future scripting pass) can replace.
        // ----------------------------------------------------------------
        private static bool SpawnNotePlaceholder(IDictionary<string, object> ent, string klass, float scale,
                                                 Transform parent, bool isParticle)
        {
            var origin = AsFloatVec(ent, "origin");
            var angles = AsFloatVec(ent, "angles");
            if (origin == null) return false;

            string labelText = isParticle
                ? AsString(ent, "effect_name", null)
                : (AsString(ent, "soundname", null) ?? AsString(ent, "soundevent", null));
            if (string.IsNullOrEmpty(labelText)) return false;

            var go = new GameObject($"{klass}::{labelText}");
            go.transform.SetParent(parent, false);
            go.transform.localPosition = SourceLocationToUnity(origin, scale);
            if (angles != null) go.transform.localRotation = EntityAnglesToUnity(angles);
            return true;
        }

        // ----------------------------------------------------------------
        //  Cables — Script6:2052-2118
        //  Each pathnode is a relative offset from the previous node.  Width
        //  = radius * 6.  Color: rope_tint or default [0.107, 0.107, 0.107].
        //  Slack: <= 0 -> length * 0.95; otherwise length * (slack + 1).
        // ----------------------------------------------------------------
        private static bool SpawnCable(IDictionary<string, object> ent, float scale, Transform parent)
        {
            var pathnodes = AsList(ent, "pathnodes");
            if (pathnodes == null || pathnodes.Count == 0) return false;
            // Some rope variants omit `origin` and store absolute world
            // points in pathnodes. Default to (0,0,0) so they still spawn —
            // segments will just be at world origin if neither field exists.
            var origin = AsFloatVec(ent, "origin") ?? new List<float> { 0f, 0f, 0f };

            string entityId = AsString(ent, "entity_id", "rope");
            float rawRadius = (float)AsDouble(ent, "radius", 0.5);
            // V1 calibrated: radius * scale * 2.25, with a 0.012 floor for
            // ropes that ship with radius=0. The earlier `radius * 6f` ran
            // unscaled and produced 3 m wide camera-facing rectangles.
            float radius = Mathf.Max(0.012f, rawRadius > 0f ? rawRadius * scale * 2.25f : 0.018f);
            float? slack = TryGetFloat(ent, "slack");

            // Adenex's color resolution (V1 ResolveCableColor): bright/missing
            // tints become a calibrated dark grey; colored tints get darkened
            // 72 % toward black so cables read as cable-like, not toy-bright.
            Color tint = ResolveCableColor(AsList(ent, "color_tint"));

            // Build the polyline. Pathnodes are relative offsets from origin
            // (Adenex's process_entity already trimmed the redundant 0,0,0
            // anchor that doubles `origin`). Convert each node to Unity
            // world space and chain into a positions array; then sag the
            // mid-points if `slack` is set so the rope hangs naturally.
            Vector3 startWorld = SourceLocationToUnity(origin, scale);
            var positions = new List<Vector3>(pathnodes.Count + 1) { startWorld };
            foreach (var nodeRaw in pathnodes)
            {
                if (!(nodeRaw is IList<object> nodeVec) || nodeVec.Count < 3) continue;
                var nodeOrigin = new List<float> { ToFloat(nodeVec[0]), ToFloat(nodeVec[1]), ToFloat(nodeVec[2]) };
                positions.Add(startWorld + SourceLocationToUnity(nodeOrigin, scale));
            }
            if (positions.Count < 2) return false;

            ApplyCableSlack(positions, slack);

            // Build a 3D hex tube along the polyline (V1's BuildCableTubeMesh).
            // LineRenderer is a camera-facing flat ribbon and reads as a wide
            // rectangle from any side angle — wrong for cables. A real tube
            // mesh has volume from every direction.
            var cableGO = new GameObject(entityId);
            cableGO.transform.SetParent(parent, false);
            cableGO.transform.localPosition = Vector3.zero;

            var mesh = new Mesh { name = $"{entityId}_tube" };
            BuildCableTubeMesh(mesh, positions.ToArray(), radius, closedLoop: false);
            if (mesh.vertexCount == 0) { UnityEngine.Object.DestroyImmediate(cableGO); return false; }

            var mf = cableGO.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = cableGO.AddComponent<MeshRenderer>();
            mr.sharedMaterial = GetOrCreateCableMaterial(tint);
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = true;
            return true;
        }

        // ----------------------------------------------------------------
        //  Live cable resize (called by S2EditorBridge from the standalone
        //  PyQt tool). Walks the existing tube mesh, recovers the polyline
        //  (each ring's center = average of its 6 ring vertices), then
        //  rebuilds the tube at the new radius. Returns the applied radius
        //  on success, or -1 if the cable couldn't be found.
        // ----------------------------------------------------------------
        public static float ResizeCable(string entityName, float newRadius)
        {
            if (string.IsNullOrEmpty(entityName) || newRadius <= 0f) return -1f;
            var wires = GameObject.Find("Wires");
            if (wires == null) return -1f;
            var t = wires.transform.Find(entityName);
            if (t == null) return -1f;
            var mf = t.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null) return -1f;

            const int sides = 6;
            var mesh = mf.sharedMesh;
            int ringCount = mesh.vertexCount / sides;
            if (ringCount < 2) return -1f;

            // Recover ring centers from the existing vertex layout.
            var verts = mesh.vertices;
            var positions = new Vector3[ringCount];
            for (int i = 0; i < ringCount; i++)
            {
                Vector3 c = Vector3.zero;
                for (int s = 0; s < sides; s++) c += verts[i * sides + s];
                positions[i] = c / sides;
            }

            BuildCableTubeMesh(mesh, positions, newRadius, closedLoop: false);
            EditorUtility.SetDirty(mesh);
            EditorUtility.SetDirty(t.gameObject);
            return newRadius;
        }

        // Stretch / compress an existing cable along its chord by a factor.
        // 1.0 = no change, 1.05 = +5% slack (extra sag), 0.95 = -5% (taut).
        // Implementation: recover the existing ring centers, fix the two end
        // anchors, and lerp every interior point toward the chord midline by
        // (1 - newSagWeight) so the cable hugs the chord more (factor<1) or
        // hangs farther below it (factor>1). Cheap visible feedback that the
        // length percentage buttons actually do something.
        public static float ResizeCableLength(string entityName, float factor)
        {
            if (string.IsNullOrEmpty(entityName) || factor <= 0f) return -1f;
            var wires = GameObject.Find("Wires");
            if (wires == null) return -1f;
            var t = wires.transform.Find(entityName);
            if (t == null) return -1f;
            var mf = t.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null) return -1f;

            const int sides = 6;
            var mesh = mf.sharedMesh;
            int ringCount = mesh.vertexCount / sides;
            if (ringCount < 2) return -1f;

            // Recover ring centers + the original tube radius from the
            // existing vertex layout (avg distance from ring center).
            var verts = mesh.vertices;
            var positions = new Vector3[ringCount];
            float radius = 0f;
            int radiusSamples = 0;
            for (int i = 0; i < ringCount; i++)
            {
                Vector3 c = Vector3.zero;
                for (int s = 0; s < sides; s++) c += verts[i * sides + s];
                c /= sides;
                positions[i] = c;
                if (i == 0)
                {
                    for (int s = 0; s < sides; s++)
                    {
                        radius += Vector3.Distance(verts[s], c);
                        radiusSamples++;
                    }
                }
            }
            if (radiusSamples > 0) radius /= radiusSamples;
            if (radius <= 0f) radius = 0.018f;

            // Re-sag along the chord. End anchors fixed; interior points get
            // pushed away from / pulled toward the chord midline by `factor`.
            // Perfectly straight cables (no original sag) get a synthesized
            // dip when factor>1 so the buttons do visible work either way.
            Vector3 a = positions[0];
            Vector3 b = positions[ringCount - 1];
            Vector3 chord = b - a;
            float chordLen = chord.magnitude;
            if (chordLen <= 1e-4f) return factor; // degenerate — nothing to do
            float syntheticSag = chordLen * 0.04f * Mathf.Max(0f, factor - 1f);
            for (int i = 1; i < ringCount - 1; i++)
            {
                float ti = (float)i / (ringCount - 1);
                Vector3 onChord = a + chord * ti;
                Vector3 cur = positions[i];
                Vector3 offChord = cur - onChord;
                // Multiply the existing dip by factor; add a synthetic
                // downward dip when the original was straight.
                Vector3 newOff = offChord * factor;
                if (newOff.magnitude < 1e-4f)
                    newOff = Vector3.down * (4f * ti * (1f - ti) * syntheticSag);
                positions[i] = onChord + newOff;
            }

            BuildCableTubeMesh(mesh, positions, radius, closedLoop: false);
            EditorUtility.SetDirty(mesh);
            EditorUtility.SetDirty(t.gameObject);
            return factor;
        }

        // Adenex slack: <=0 -> length * 0.95 (taut), >0 -> length * (slack+1).
        // Sag happens by dropping the midpoints downward enough to absorb
        // the extra length. Mesh-based cables can actually render the curve
        // unlike LineRenderer.
        private static void ApplyCableSlack(List<Vector3> positions, float? slack)
        {
            if (!slack.HasValue || positions.Count < 2) return;
            float chord = 0f;
            for (int i = 1; i < positions.Count; i++) chord += Vector3.Distance(positions[i - 1], positions[i]);
            if (chord < 1e-4f) return;

            float adjusted = slack.Value <= 0f ? chord * 0.95f : chord * (slack.Value + 1f);
            if (adjusted / chord > 1.30f) adjusted = chord * 1.015f;
            float sag = Mathf.Max(0f, adjusted - chord) * 0.5f;
            if (sag <= 1e-4f) return;

            // Subdivide and sag: insert intermediate points between
            // consecutive positions so the dip looks like a curve, not a V.
            const int subdiv = 8;
            var sagged = new List<Vector3>((positions.Count - 1) * subdiv + 1);
            for (int i = 0; i < positions.Count - 1; i++)
            {
                Vector3 a = positions[i];
                Vector3 b = positions[i + 1];
                for (int s = 0; s < subdiv; s++)
                {
                    float t = s / (float)subdiv;
                    // Catenary-ish quadratic dip: 4*t*(1-t) peaks at t=0.5.
                    float dip = 4f * t * (1f - t) * sag;
                    sagged.Add(Vector3.Lerp(a, b, t) + Vector3.down * dip);
                }
            }
            sagged.Add(positions[positions.Count - 1]);
            positions.Clear();
            positions.AddRange(sagged);
        }

        // Hex-tube along a polyline. Port of V1 BuildCableTubeMesh
        // (S2ManifestImporter.cs:2716). 6 sides is enough for cables —
        // they're always thin and rarely fill a screen pixel.
        private static void BuildCableTubeMesh(Mesh mesh, Vector3[] positions, float radius, bool closedLoop)
        {
            mesh.Clear();
            if (positions == null || positions.Length < 2) return;

            const int sides = 6;
            int ringCount = positions.Length;
            int segmentCount = closedLoop ? ringCount : ringCount - 1;

            var vertices  = new List<Vector3>(ringCount * sides);
            var normals   = new List<Vector3>(ringCount * sides);
            var uvs       = new List<Vector2>(ringCount * sides);
            var triangles = new List<int>(segmentCount * sides * 6);

            float totalLength = 0f;
            var distances = new float[ringCount];
            for (int i = 1; i < ringCount; i++)
            {
                totalLength += Vector3.Distance(positions[i - 1], positions[i]);
                distances[i] = totalLength;
            }
            if (closedLoop) totalLength += Vector3.Distance(positions[ringCount - 1], positions[0]);

            for (int i = 0; i < ringCount; i++)
            {
                Vector3 forward;
                if (i == 0)
                    forward = closedLoop ? (positions[1] - positions[ringCount - 1]).normalized : (positions[1] - positions[0]).normalized;
                else if (i == ringCount - 1)
                    forward = closedLoop ? (positions[0] - positions[i - 1]).normalized : (positions[i] - positions[i - 1]).normalized;
                else
                    forward = ((positions[i + 1] - positions[i]).normalized + (positions[i] - positions[i - 1]).normalized).normalized;
                if (forward.sqrMagnitude < 1e-6f) forward = Vector3.forward;

                Vector3 reference = Mathf.Abs(Vector3.Dot(forward, Vector3.up)) > 0.96f ? Vector3.right : Vector3.up;
                Vector3 right = Vector3.Cross(reference, forward).normalized;
                Vector3 up    = Vector3.Cross(forward, right).normalized;
                float v = totalLength > 1e-5f ? distances[i] / totalLength : 0f;

                for (int side = 0; side < sides; side++)
                {
                    float angle = (side / (float)sides) * Mathf.PI * 2f;
                    Vector3 normal = (right * Mathf.Cos(angle) + up * Mathf.Sin(angle)).normalized;
                    vertices.Add(positions[i] + normal * radius);
                    normals.Add(normal);
                    uvs.Add(new Vector2(side / (float)sides, v));
                }
            }

            for (int i = 0; i < segmentCount; i++)
            {
                int nextRing = (i + 1) % ringCount;
                for (int side = 0; side < sides; side++)
                {
                    int nextSide = (side + 1) % sides;
                    int a = i * sides + side;
                    int b = i * sides + nextSide;
                    int c = nextRing * sides + side;
                    int d = nextRing * sides + nextSide;
                    triangles.Add(a); triangles.Add(c); triangles.Add(b);
                    triangles.Add(b); triangles.Add(c); triangles.Add(d);
                }
            }

            mesh.indexFormat = vertices.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(triangles, 0, true);
            mesh.RecalculateBounds();
        }

        // V1 ResolveCableColor: white/255 tints become dark grey; colored
        // tints get darkened 72% toward black so they read as plausible
        // power-cable / wire colors instead of vivid plastic.
        private static Color ResolveCableColor(IList<object> rawTint)
        {
            if (rawTint == null || rawTint.Count < 3)
                return new Color(0.09f, 0.09f, 0.09f, 1f);

            float r = ToFloat(rawTint[0]);
            float g = ToFloat(rawTint[1]);
            float b = ToFloat(rawTint[2]);
            // Tint may be 0–255 ints or 0–1 floats — normalize either way.
            if (r > 1.5f || g > 1.5f || b > 1.5f) { r /= 255f; g /= 255f; b /= 255f; }
            float maxChannel = Mathf.Max(r, Mathf.Max(g, b));
            if (maxChannel >= 0.95f) return new Color(0.09f, 0.09f, 0.09f, 1f);
            return Color.Lerp(new Color(r, g, b, 1f), Color.black, 0.72f);
        }

        // One material per unique resolved cable color. URP/Lit puts
        // `_BaseColor` inside the SRP-Batcher `UnityPerMaterial` CBUFFER,
        // and MaterialPropertyBlock writes to that cbuffer silently no-op
        // on most URP versions — every cable would render at the shared
        // material's default white. Caching by color sidesteps the issue;
        // dust2's 117 ropes collapse to a single grey material.
        private static readonly Dictionary<int, Material> _cableMaterials = new Dictionary<int, Material>();
        private static Material GetOrCreateCableMaterial(Color tint)
        {
            int key = ColorKey(tint);
            if (_cableMaterials.TryGetValue(key, out var cached) && cached != null) return cached;

            var shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            var mat = new Material(shader) { name = $"CS2_Cable_{key:X8}" };
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", tint);
            if (mat.HasProperty("_Color"))     mat.SetColor("_Color",     tint);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.15f);
            if (mat.HasProperty("_Metallic"))   mat.SetFloat("_Metallic",   0.0f);
            _cableMaterials[key] = mat;
            return mat;
        }

        private static int ColorKey(Color c)
        {
            int r = Mathf.Clamp(Mathf.RoundToInt(c.r * 255f), 0, 255);
            int g = Mathf.Clamp(Mathf.RoundToInt(c.g * 255f), 0, 255);
            int b = Mathf.Clamp(Mathf.RoundToInt(c.b * 255f), 0, 255);
            int a = Mathf.Clamp(Mathf.RoundToInt(c.a * 255f), 0, 255);
            return (r << 24) | (g << 16) | (b << 8) | a;
        }

        // ----------------------------------------------------------------
        //  sky_camera attach + scale — verbatim port of Adenex's UE
        //  blueprint handler (S2_MapsTool_export, sky_camera class).
        //
        //  Adenex's sequence:
        //    1. Spawn sky_camera_actor at sky_camera entity origin.
        //    2. Attach every actor whose label starts with "sky__" using
        //       KEEP_WORLD (Unity: worldPositionStays=true), which freezes
        //       each child's world transform and stores a local offset
        //       relative to sky_camera origin.
        //    3. Set sky_camera_actor's transform to position=0, rotation=
        //       identity, scale=sky_camera.scale (typically 16).
        //    4. Destroy the parent actor; children inherit the transform.
        //
        //  Net effect: every sky mesh's final world position becomes
        //    skyScale × (originalWorldPos - skyCameraOrigin)
        //  — i.e. recentered at world origin and magnified by skyScale.
        //  This is what makes the 3D-skybox scene appear as huge distant
        //  terrain around the main map at game-comparable size.
        // ----------------------------------------------------------------
        private static void ApplySkyCameraAttachAndScale(IDictionary<string, object> ent, float scale,
                                                         Transform sceneRoot,
                                                         Dictionary<string, Transform> categoryRoots)
        {
            float skyScale = (float)AsDouble(ent, "scale", 1.0);
            if (skyScale <= 0f) skyScale = 1.0f;

            var origin = AsFloatVec(ent, "origin");
            Vector3 skyCamOriginUnity = (origin != null && origin.Count >= 3)
                ? SourceLocationToUnity(origin, scale)
                : Vector3.zero;

            // Step 1+2: create Sky root at sky_camera origin (identity
            // scale), then attach children with worldPositionStays=true
            // so their stored local offsets are relative to sky_cam origin.
            var skyRoot = new GameObject("Sky");
            skyRoot.transform.SetParent(sceneRoot, false);
            skyRoot.transform.localPosition = skyCamOriginUnity;
            skyRoot.transform.localRotation = Quaternion.identity;
            skyRoot.transform.localScale    = Vector3.one;

            foreach (var label in new[] { "Skybox", "SkyboxProps" })
            {
                if (!categoryRoots.TryGetValue(label, out var oldRoot) || oldRoot == null) continue;
                var children = new List<Transform>();
                foreach (Transform ch in oldRoot) children.Add(ch);
                foreach (var ch in children)
                    ch.SetParent(skyRoot.transform, worldPositionStays: true);
                UnityEngine.Object.DestroyImmediate(oldRoot.gameObject);
                categoryRoots.Remove(label);
            }

            var leftovers = new List<Transform>();
            foreach (Transform child in sceneRoot.GetComponentsInChildren<Transform>(true))
            {
                if (child == sceneRoot || child == skyRoot.transform) continue;
                if (child.parent == skyRoot.transform) continue;
                if (child.name.StartsWith("sky__", StringComparison.Ordinal))
                    leftovers.Add(child);
            }
            foreach (var ch in leftovers)
                ch.SetParent(skyRoot.transform, worldPositionStays: true);

            // Step 3: move parent to (0,0,0) with localScale = skyScale.
            // Children retain their stored local offsets, so their final
            // world positions become skyScale * (originalWorldPos - skyCamOrigin).
            skyRoot.transform.localPosition = Vector3.zero;
            skyRoot.transform.localScale    = Vector3.one * skyScale;
        }

        // ----------------------------------------------------------------
        //  env_sky -> Unity skybox.
        //
        //  CS2's env_sky entity references a painted-cubemap vmat via the
        //  `skyname` field, e.g. "materials/skybox/sky_de_mirage.vmat".
        //  That vmat is parsed by the V2 pipeline (after the env_sky
        //  pull-in patch in s2_main_importer.py) and lands in the
        //  materials block alongside everything else.  Its texture is a
        //  panoramic (equirectangular) image.
        //
        //  Unity's built-in `Skybox/Panoramic` shader takes one Texture2D
        //  and renders it as a sphere — exactly what CS2 needs.  We
        //  build a Material with that shader, point it at the loaded
        //  texture, and assign to RenderSettings.skybox.
        //
        //  Falls back to a quiet log if any step is missing — the rest
        //  of the import is still usable without a painted sky.
        // ----------------------------------------------------------------
        private static bool ApplySkyboxFromEnvSky(IList<object> entities,
                                                  IDictionary<string, object> materialsBlock,
                                                  string decompiledRoot,
                                                  string mapAssetFolder)
        {
            if (entities == null) return false;

            string skyname = null;
            foreach (var raw in entities)
            {
                if (!(raw is IDictionary<string, object> ent)) continue;
                if (AsString(ent, "classname", "") != "env_sky") continue;
                // Skip env_sky inside the 3D-skybox prefab (sky_entity=True);
                // the world-level env_sky drives the actual rendered sky.
                if (AsBool(ent, "sky_entity", false)) continue;
                skyname = SanitizeSkyname(AsString(ent, "skyname", null));
                if (!string.IsNullOrEmpty(skyname)) break;
            }
            if (string.IsNullOrEmpty(skyname))
            {
                S2Log.Info("[S2 Bridge] No env_sky entity with skyname — skipping skybox.");
                return false;
            }

            // Materials block keys are vmat-paths-without-extension.
            string skyKey = skyname.Replace(".vmat", "")
                                   .Replace('\\', '/')
                                   .TrimStart('/');
            if (!(materialsBlock.TryGetValue(skyKey, out var raw2) && raw2 is IDictionary<string, object> skyMat))
            {
                // Try with leading 'materials/' stripped, since some pipelines
                // index that way.
                string altKey = skyKey.StartsWith("materials/", StringComparison.Ordinal)
                    ? skyKey.Substring("materials/".Length) : "materials/" + skyKey;
                if (materialsBlock.TryGetValue(altKey, out raw2) && raw2 is IDictionary<string, object> alt)
                    skyMat = alt;
                else
                {
                    S2Log.Warning($"[S2 Bridge] Skybox vmat '{skyKey}' not in materials block — " +
                                     "ensure the V2 pipeline pulled env_sky.skyname (rerun Stage 1+2 after the patch).");
                    return false;
                }
            }

            // Hunt for the panoramic texture.  CS2 sky vmats commonly use
            // `SkyTexture`, `g_tSkyTexture`, or just `g_tColor` on the
            // csgo_sky shader.  Prefer those, then any string-valued key
            // whose name contains "tex" or "color".
            string texRel = null;
            string[] preferredKeys = { "SkyTexture", "g_tSkyTexture", "g_tSkyTexture1",
                                        "g_tColor", "g_tColor1", "TextureColor", "g_tCubemap" };
            foreach (var k in preferredKeys)
            {
                if (skyMat.TryGetValue(k, out var v) && v is string s && !string.IsNullOrEmpty(s))
                {
                    texRel = s; break;
                }
            }
            if (texRel == null)
            {
                foreach (var kv in skyMat)
                {
                    if (kv.Value is string s && !string.IsNullOrEmpty(s)
                        && (kv.Key.IndexOf("tex", StringComparison.OrdinalIgnoreCase) >= 0
                            || kv.Key.IndexOf("color", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        if (s.IndexOf("/", StringComparison.Ordinal) >= 0)
                        { texRel = s; break; }
                    }
                }
            }
            if (string.IsNullOrEmpty(texRel))
            {
                S2Log.Warning($"[S2 Bridge] Skybox vmat '{skyKey}' had no texture key — keys present: " +
                                 string.Join(", ", skyMat.Keys));
                return false;
            }

            // Resolve and import the texture.  CS2 sky textures decompile
            // as .png/.tga/.exr (HDR cubemaps) next to the vmat in
            // decompiledRoot.  Some pipelines also write to a `panorama/`
            // sibling or strip the trailing hash suffix.
            string texRelClean = texRel.Replace(".vtex", "").Replace('\\', '/').TrimStart('/');
            string projectRoot = Directory.GetParent(Application.dataPath).FullName;
            string[] exts = { ".exr", ".hdr", ".png", ".tga", ".jpg", ".tif", ".tiff" };
            string srcAbs = null;

            foreach (var e in exts)
            {
                string p = Path.Combine(decompiledRoot, texRelClean + e);
                if (File.Exists(p)) { srcAbs = p; break; }
            }
            // Some sky textures are written into the map's own materials
            // tree, e.g. `<root>/maps/<map>/materials/skybox/...` — search
            // each map subfolder if the top-level lookup missed.
            if (srcAbs == null)
            {
                string mapsRoot = Path.Combine(decompiledRoot, "maps");
                if (Directory.Exists(mapsRoot))
                {
                    foreach (var mapSub in Directory.GetDirectories(mapsRoot))
                    {
                        foreach (var e in exts)
                        {
                            string p = Path.Combine(mapSub, texRelClean + e);
                            if (File.Exists(p)) { srcAbs = p; break; }
                        }
                        if (srcAbs != null) break;
                    }
                }
            }
            if (srcAbs == null)
            {
                S2Log.Warning($"[S2 Bridge] Skybox texture not found on disk for '{texRelClean}'. " +
                                 $"Tried extensions: {string.Join(", ", exts)} under '{decompiledRoot}' " +
                                 "and per-map subfolders.");
                return false;
            }

            string skyAssetFolder = mapAssetFolder + "/Skybox";
            EnsureAssetFolder(skyAssetFolder);
            string texAssetPath = $"{skyAssetFolder}/{Path.GetFileName(srcAbs)}";
            string dstAbs = Path.Combine(projectRoot, texAssetPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dstAbs) ?? "");
            File.Copy(srcAbs, dstAbs, overwrite: true);
            AssetDatabase.ImportAsset(texAssetPath, ImportAssetOptions.ForceUpdate);

            // Panoramic skybox: LDR (.png/.tga/.jpg) wants sRGB; HDR
            // (.exr/.hdr) is linear and must NOT be marked sRGB or the
            // sky will look washed out / over-bright.  Both want Repeat
            // wrap and 4K mips for clean mirror reflections.
            string ext = Path.GetExtension(texAssetPath).ToLowerInvariant();
            bool isHDR = ext == ".exr" || ext == ".hdr";
            if (AssetImporter.GetAtPath(texAssetPath) is TextureImporter ti)
            {
                bool dirty = false;
                if (ti.sRGBTexture != !isHDR)              { ti.sRGBTexture = !isHDR; dirty = true; }
                if (ti.wrapMode != TextureWrapMode.Repeat) { ti.wrapMode = TextureWrapMode.Repeat; dirty = true; }
                int skyCap = Mathf.Clamp(Options.MaxTextureSize, 256, 4096);
                if (ti.maxTextureSize != skyCap)           { ti.maxTextureSize = skyCap; dirty = true; }
                if (dirty) ti.SaveAndReimport();
            }
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(texAssetPath);
            if (tex == null)
            {
                S2Log.Warning($"[S2 Bridge] Skybox texture asset failed to load: {texAssetPath}");
                return false;
            }

            // Build the skybox material using Skybox/Panoramic.
            var shader = Shader.Find("Skybox/Panoramic");
            if (shader == null)
            {
                S2Log.Warning("[S2 Bridge] Built-in 'Skybox/Panoramic' shader missing — " +
                                 "skybox texture imported but not assigned.");
                return false;
            }
            var skyMatAsset = new Material(shader);
            skyMatAsset.SetTexture("_MainTex", tex);
            skyMatAsset.SetFloat("_Mapping", 1);          // 1 = Latitude-Longitude
            skyMatAsset.SetFloat("_ImageType", 0);        // 0 = 360 degrees
            skyMatAsset.SetFloat("_Exposure", 1f);
            string matAssetPath = $"{skyAssetFolder}/Skybox.mat";
            AssetDatabase.CreateAsset(skyMatAsset, matAssetPath);

            RenderSettings.skybox = skyMatAsset;
            DynamicGI.UpdateEnvironment();
            S2Log.Info($"[S2 Bridge] Skybox set from env_sky '{skyname}' -> {texAssetPath}");
            return true;
        }

        // CS2's entity dump occasionally emits skyname as `resource_name:"materials/..."`
        // (with the wrapper and a missing closing quote). Both forms — wrapped and bare —
        // need to resolve to the same vmat path, so strip defensively.
        private static string SanitizeSkyname(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            const string prefix = "resource_name:";
            if (s.StartsWith(prefix, StringComparison.Ordinal))
                s = s.Substring(prefix.Length);
            return s.Trim().Trim('"').Trim();
        }

        private static Material GetOrCreateFallbackSkyboxMaterial(string mapAssetFolder)
        {
            var shader = Shader.Find("Skybox/Procedural");
            if (shader == null)
            {
                S2Log.Warning("[S2 Bridge] Built-in 'Skybox/Procedural' shader missing — using blue ambient fallback.");
                return null;
            }

            string skyAssetFolder = mapAssetFolder + "/Skybox";
            EnsureAssetFolder(skyAssetFolder);
            string matAssetPath = $"{skyAssetFolder}/S2_BlueFallbackSkybox.mat";

            var mat = AssetDatabase.LoadAssetAtPath<Material>(matAssetPath);
            if (mat == null)
            {
                mat = new Material(shader);
                AssetDatabase.CreateAsset(mat, matAssetPath);
            }
            else if (mat.shader != shader)
            {
                mat.shader = shader;
            }

            mat.SetFloat("_SunSize", 0.04f);
            mat.SetFloat("_SunSizeConvergence", 4.5f);
            mat.SetFloat("_AtmosphereThickness", 0.45f);
            mat.SetColor("_SkyTint", new Color(0.74f, 0.82f, 0.92f));
            mat.SetColor("_GroundColor", new Color(0.68f, 0.64f, 0.56f));
            mat.SetFloat("_Exposure", 1.35f);

            EditorUtility.SetDirty(mat);
            AssetDatabase.SaveAssetIfDirty(mat);
            return mat;
        }

        // ----------------------------------------------------------------
        //  Phase: render environment scaffolding.
        //
        //  CS2's bake gives the in-game look its warmth, contrast, and
        //  atmospheric depth. Until we can decode and bind those atlases
        //  natively, this phase fakes the missing pieces well enough that
        //  the scene reads as "lit" instead of raw albedo + sun:
        //    - ambient + reflections drive off the env_sky cubemap
        //    - linear fog mimics CS2's distance haze
        //    - URP Volume profile adds ACES tonemap, mild bloom, vignette,
        //      and a small post-exposure bump
        //  When the actual bake arrives (S2LightmapBinder), this volume
        //  stays — bake supplies bounce; volume supplies look.
        // ----------------------------------------------------------------
        private static void SetupRenderEnvironment(Transform sceneRoot, bool skyboxApplied,
                                                   string mapAssetFolder, string mapName,
                                                   IList<object> entities, float sourceScale)
        {
            var lightEnvironment = FindFirstWorldEntity(entities, "light_environment");
            var fogSettings = ResolveFogSettings(entities, sourceScale);
            var postSettings = ResolvePostProcessSettings(entities);
            ClearGeneratedRenderEnvironmentObjects(sceneRoot);

            if (skyboxApplied)
            {
                ApplyRealtimePreviewAmbient(lightEnvironment);
                RenderSettings.defaultReflectionMode = DefaultReflectionMode.Skybox;
                DynamicGI.UpdateEnvironment();
            }
            else
            {
                // If the CS2 painted sky was not decoded, still keep the
                // viewport usable. A null skybox renders black in Scene/Game
                // view, so use a quiet blue procedural sky and let material
                // compensation handle the missing baked sky bounce.
                var fallbackSkybox = GetOrCreateFallbackSkyboxMaterial(mapAssetFolder);
                if (fallbackSkybox != null)
                {
                    RenderSettings.skybox = fallbackSkybox;
                    ApplyRealtimePreviewAmbient(lightEnvironment);
                    RenderSettings.defaultReflectionMode = DefaultReflectionMode.Skybox;
                    RenderSettings.customReflectionTexture = null;
                }
                else
                {
                    RenderSettings.skybox = null;
                    ApplyRealtimePreviewAmbient(lightEnvironment);
                    RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
                    RenderSettings.customReflectionTexture = null;
                }
                if (sceneRoot != null)
                {
                    Light sunLight = null;
                    foreach (var l in sceneRoot.GetComponentsInChildren<Light>(true))
                    {
                        if (l.type == LightType.Directional)
                        {
                            if (sunLight == null || l.intensity > sunLight.intensity)
                                sunLight = l;
                        }
                    }
                    if (sunLight != null) RenderSettings.sun = sunLight;
                }
                DynamicGI.UpdateEnvironment();
            }

            EnsureRealtimeShadowPipelineSettings();
            int shadowRenderers = ApplyRealtimeShadowSettings(sceneRoot);

            string lightingFolder = $"{mapAssetFolder}/Lighting";
            EnsureAssetFolder(lightingFolder);
            ApplyRenderSettingsFog(fogSettings);
            int fogVolumes = CreateOrUpdateVolumetricFog(sceneRoot, fogSettings, lightingFolder);
            string profilePath = $"{lightingFolder}/{SanitizeAssetSegment(mapName)}_volume.asset";

            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(profilePath);
            if (profile == null)
            {
                profile = ScriptableObject.CreateInstance<VolumeProfile>();
                AssetDatabase.CreateAsset(profile, profilePath);
            }
            else
            {
                foreach (var c in profile.components.ToArray())
                    UnityEngine.Object.DestroyImmediate(c, allowDestroyingAssets: true);
                profile.components.Clear();
            }

            var tone = AddPersistentVolumeComponent<Tonemapping>(profile);
            tone.mode.Override(TonemappingMode.ACES);

            var color = AddPersistentVolumeComponent<ColorAdjustments>(profile);
            color.postExposure.Override(postSettings.PostExposure);
            color.contrast.Override(postSettings.Contrast);
            color.saturation.Override(postSettings.Saturation);

            var bloom = AddPersistentVolumeComponent<Bloom>(profile);
            bloom.intensity.Override(postSettings.BloomIntensity);
            bloom.threshold.Override(postSettings.BloomThreshold);
            bloom.scatter.Override(postSettings.BloomScatter);

            var vignette = AddPersistentVolumeComponent<Vignette>(profile);
            vignette.intensity.Override(postSettings.VignetteIntensity);
            vignette.smoothness.Override(postSettings.VignetteSmoothness);

            EditorUtility.SetDirty(profile);
            AssetDatabase.SaveAssets();
            AssetDatabase.ImportAsset(profilePath, ImportAssetOptions.ForceUpdate);

            var volumeGO = new GameObject("PostProcessing_Volume");
            volumeGO.transform.SetParent(sceneRoot, false);
            var volume = volumeGO.AddComponent<Volume>();
            volume.isGlobal = true;
            volume.priority = 1;
            volume.weight = 1;
            volume.sharedProfile = profile;

            // The volume profile is meaningless until the camera opts in to
            // post-processing. A fresh URP camera defaults
            // renderPostProcessing=false, so without this every map renders
            // raw albedo + sun and the ACES/exposure/contrast/saturation/
            // bloom/vignette chain silently does nothing. Enabling it on
            // every Camera in the scene (Main Camera or otherwise) is the
            // only reliable way to guarantee the post stack actually runs.
            int camsConfigured = 0;
            foreach (var cam in UnityEngine.Object.FindObjectsByType<Camera>())
            {
                var addData = cam.GetUniversalAdditionalCameraData();
                if (addData == null) continue;
                if (!addData.renderPostProcessing)
                {
                    addData.renderPostProcessing = true;
                    EditorUtility.SetDirty(cam);
                    camsConfigured++;
                }
            }

            // Belt-and-braces: also patch the active URP renderer's
            // m_PostProcessData if it's null. Pre-existing renderers from a
            // previous Configure URP click won't have this populated, and
            // without it the camera's renderPostProcessing toggle is a
            // no-op even when set true. Auto-fixing here means the user
            // never needs to click Configure URP a second time after a
            // bridge update.
            FixActivePostProcessData();
            EnsureScreenSpaceAmbientOcclusion();
            S2RealtimeLightingCompensation.ApplyGameLike();

            S2Log.Info($"[S2 Bridge] Render environment configured " +
                       $"(skybox={(skyboxApplied ? "from cubemap" : "blue procedural fallback")}, " +
                       $"fog={fogSettings.Source}[{RenderSettings.fogStartDistance:F0}->{RenderSettings.fogEndDistance:F0}], " +
                       $"volumetric fog shell={fogVolumes}, " +
                       $"realtime shadow renderers={shadowRenderers}, " +
                       $"postExposure={postSettings.PostExposure:F2}, contrast={postSettings.Contrast:F0}, " +
                       $"volume={Path.GetFileName(profilePath)}, " +
                       $"post-processing enabled on {camsConfigured} camera(s)).");
        }

        private sealed class S2FogSettings
        {
            public string Source = "fallback";
            public Color Color = new Color(0.78f, 0.74f, 0.66f);
            public float Start = 80f;
            public float End = 1200f;
            public float Strength = 0.65f;
            public float MaxOpacity = 0.55f;
            public bool HeightFog = true;
            public float HeightStart = 0f;
            public float HeightEnd = 260f;
            public float Falloff = 1f;
            public float HeightFalloff = 1f;
            public float ShellEnd = 1800f;
        }

        private sealed class S2PostProcessSettings
        {
            public float PostExposure = 0f;
            public float Contrast = 14f;
            public float Saturation = 7f;
            public float BloomIntensity = 0.28f;
            public float BloomThreshold = 1.05f;
            public float BloomScatter = 0.65f;
            public float VignetteIntensity = 0.10f;
            public float VignetteSmoothness = 0.45f;
        }

        private static S2PostProcessSettings ResolvePostProcessSettings(IList<object> entities)
        {
            var settings = new S2PostProcessSettings();
            var post = FindFirstWorldEntity(entities, "post_processing_volume");
            if (post == null)
                return settings;

            if (AsBool(post, "enableexposure", false))
            {
                float minExposure = Mathf.Max(0.01f, (float)AsDouble(post, "minexposure", 1.0));
                float maxExposure = Mathf.Max(minExposure, (float)AsDouble(post, "maxexposure", minExposure));
                float targetExposure = Mathf.Sqrt(minExposure * maxExposure);
                settings.PostExposure = Mathf.Clamp(Mathf.Log(targetExposure, 2f), -1.0f, 0.75f);
            }

            string vpost = AsString(post, "postprocessing", "");
            if (vpost.IndexOf("de_inferno", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                settings.Contrast = 16f;
                settings.Saturation = 8f;
                settings.BloomIntensity = 0.24f;
                settings.VignetteIntensity = 0.08f;
            }

            return settings;
        }

        private static S2FogSettings ResolveFogSettings(IList<object> entities, float sourceScale)
        {
            float scale = sourceScale > 0f ? sourceScale : ToUnityScale(DefaultScale);
            var settings = new S2FogSettings();
            var gradient = FindFirstWorldEntity(entities, "env_gradient_fog");
            var cubemap = FindFirstWorldEntity(entities, "env_cubemap_fog");

            if (gradient != null)
            {
                settings.Source = "env_gradient_fog";
                settings.Start = Mathf.Max(0f, (float)AsDouble(gradient, "fogstart", 500.0) * scale);
                settings.End = Mathf.Max(settings.Start + 1f, (float)AsDouble(gradient, "fogend", 15000.0) * scale);
                settings.Color = ReadSourceColor(gradient, "fogcolor", settings.Color);
                settings.Strength = Mathf.Clamp01((float)AsDouble(gradient, "fogstrength", 1.0));
                settings.MaxOpacity = Mathf.Clamp01((float)AsDouble(gradient, "fogmaxopacity", 1.0));
                settings.HeightFog = AsBool(gradient, "heightfog", true);
                settings.HeightStart = (float)AsDouble(gradient, "fogstartheight", 0.0) * scale;
                settings.HeightEnd = Mathf.Max(settings.HeightStart + 1f,
                    (float)AsDouble(gradient, "fogendheight", 10000.0) * scale);
                settings.Falloff = Mathf.Max(0.05f, (float)AsDouble(gradient, "fogfalloffexponent", 1.0));
                settings.HeightFalloff = Mathf.Max(0.05f, (float)AsDouble(gradient, "fogverticalexponent", 1.0));
                settings.ShellEnd = settings.End;
            }

            if (cubemap != null)
            {
                settings.Source = gradient != null ? "env_gradient_fog+env_cubemap_fog" : "env_cubemap_fog";
                float cubeStart = Mathf.Max(0f, (float)AsDouble(cubemap, "cubemapfogstartdistance", settings.Start / scale) * scale);
                float cubeEnd = Mathf.Max(cubeStart + 1f,
                    (float)AsDouble(cubemap, "cubemapfogenddistance", settings.End / scale) * scale);
                settings.ShellEnd = Mathf.Max(settings.ShellEnd, cubeEnd);
                settings.HeightFog |= AsBool(cubemap, "cubemapheightfog", settings.HeightFog);
                settings.HeightStart = Mathf.Min(settings.HeightStart,
                    (float)AsDouble(cubemap, "cubemapfogheightstart", settings.HeightStart / scale) * scale);
                settings.HeightEnd = Mathf.Max(settings.HeightEnd,
                    (float)AsDouble(cubemap, "cubemapfogheightend", settings.HeightEnd / scale) * scale);
                settings.MaxOpacity = Mathf.Max(settings.MaxOpacity,
                    Mathf.Clamp01((float)AsDouble(cubemap, "cubemapfogmaxopacity", settings.MaxOpacity)));
                settings.Falloff = Mathf.Max(0.05f,
                    (float)AsDouble(cubemap, "cubemapfogfalloffexponent", settings.Falloff));
                settings.HeightFalloff = Mathf.Max(0.05f,
                    (float)AsDouble(cubemap, "cubemapfogheightexponent", settings.HeightFalloff));
            }

            return settings;
        }

        private static void ApplyRenderSettingsFog(S2FogSettings fog)
        {
            if (fog == null) return;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogColor = fog.Color;
            RenderSettings.fogStartDistance = Mathf.Max(0f, fog.Start);
            RenderSettings.fogEndDistance = Mathf.Max(RenderSettings.fogStartDistance + 1f, fog.End);
            RenderSettings.fogDensity = Mathf.Clamp(fog.Strength * 0.006f, 0.0001f, 0.02f);
        }

        private static int CreateOrUpdateVolumetricFog(Transform sceneRoot, S2FogSettings fog, string lightingFolder)
        {
            if (sceneRoot == null || fog == null)
                return 0;

            var shader = Shader.Find("S2Source/cs2_height_fog");
            if (shader == null)
            {
                S2Log.Warning("[S2 Bridge] S2Source/cs2_height_fog shader missing; height fog shell was not created.");
                return 0;
            }

            EnsureAssetFolder(lightingFolder);
            string meshPath = $"{lightingFolder}/S2_VolumetricFogCube.asset";
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(meshPath);
            if (mesh == null)
            {
                mesh = BuildUnitCubeMesh();
                AssetDatabase.CreateAsset(mesh, meshPath);
            }

            string matPath = $"{lightingFolder}/S2_VolumetricFog.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            if (mat == null)
            {
                mat = new Material(shader);
                AssetDatabase.CreateAsset(mat, matPath);
            }
            else if (mat.shader != shader)
            {
                mat.shader = shader;
            }

            mat.SetColor("_FogColor", fog.Color);
            mat.SetFloat("_FogStart", Mathf.Max(0f, fog.Start));
            mat.SetFloat("_FogEnd", Mathf.Max(fog.Start + 1f, fog.End));
            mat.SetFloat("_FogHeightStart", fog.HeightStart);
            mat.SetFloat("_FogHeightEnd", Mathf.Max(fog.HeightStart + 1f, fog.HeightEnd));
            mat.SetFloat("_FogStrength", fog.Strength);
            mat.SetFloat("_FogOpacity", fog.MaxOpacity);
            mat.SetFloat("_FogFalloff", fog.Falloff);
            mat.SetFloat("_FogHeightFalloff", fog.HeightFalloff);
            mat.SetFloat("_UseHeightFog", fog.HeightFog ? 1f : 0f);
            EditorUtility.SetDirty(mat);

            Bounds bounds = CalculateSceneFogBounds(sceneRoot);
            float shellExtent = Mathf.Clamp(Mathf.Max(bounds.size.x, bounds.size.z, fog.ShellEnd * 2f), 800f, 16000f);
            float minY = Mathf.Min(bounds.min.y, fog.HeightStart) - 80f;
            float maxY = Mathf.Max(bounds.max.y, fog.HeightEnd) + 120f;
            float height = Mathf.Clamp(maxY - minY, 300f, 6000f);
            Vector3 center = new Vector3(bounds.center.x, minY + height * 0.5f, bounds.center.z);

            var fogGO = new GameObject("S2_VolumetricFog");
            fogGO.transform.SetParent(sceneRoot, false);
            fogGO.transform.position = center;
            fogGO.transform.localScale = new Vector3(shellExtent, height, shellExtent);
            // Keep the map-authored height-fog bounds in the scene without
            // drawing the bounds mesh. The previous translucent cube made the
            // fog volume read as a hard box in Scene/Game view.
            EditorUtility.SetDirty(fogGO);
            return 1;
        }

        private static Mesh BuildUnitCubeMesh()
        {
            var mesh = new Mesh { name = "S2_VolumetricFogCube" };
            mesh.vertices = new[]
            {
                new Vector3(-0.5f, -0.5f, -0.5f), new Vector3(0.5f, -0.5f, -0.5f),
                new Vector3(0.5f, 0.5f, -0.5f), new Vector3(-0.5f, 0.5f, -0.5f),
                new Vector3(-0.5f, -0.5f, 0.5f), new Vector3(0.5f, -0.5f, 0.5f),
                new Vector3(0.5f, 0.5f, 0.5f), new Vector3(-0.5f, 0.5f, 0.5f)
            };
            mesh.triangles = new[]
            {
                0, 2, 1, 0, 3, 2,
                5, 6, 4, 6, 7, 4,
                4, 7, 0, 7, 3, 0,
                1, 2, 5, 2, 6, 5,
                3, 7, 2, 7, 6, 2,
                4, 0, 5, 0, 1, 5
            };
            mesh.RecalculateBounds();
            mesh.RecalculateNormals();
            return mesh;
        }

        private static Bounds CalculateSceneFogBounds(Transform sceneRoot)
        {
            bool hasBounds = false;
            Bounds bounds = new Bounds(Vector3.zero, new Vector3(800f, 300f, 800f));
            foreach (var renderer in sceneRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null || ShouldSkipFogBoundsRenderer(renderer.transform))
                    continue;
                if (!hasBounds)
                {
                    bounds = renderer.bounds;
                    hasBounds = true;
                }
                else
                {
                    bounds.Encapsulate(renderer.bounds);
                }
            }
            if (!hasBounds)
                bounds = new Bounds(sceneRoot.position, new Vector3(1000f, 400f, 1000f));
            return bounds;
        }

        private static bool ShouldSkipFogBoundsRenderer(Transform t)
        {
            while (t != null)
            {
                string n = t.name;
                if (n == "Sky" || n == "Skybox" || n == "SkyboxProps" ||
                    n == "Wires" || n == "Notes" || n == "LightProbes" ||
                    n == "PostProcessing_Volume" || n == "S2_VolumetricFog")
                    return true;
                t = t.parent;
            }
            return false;
        }

        private static void ClearGeneratedRenderEnvironmentObjects(Transform sceneRoot)
        {
            if (sceneRoot == null) return;
            var doomed = new List<GameObject>();
            foreach (var t in sceneRoot.GetComponentsInChildren<Transform>(true))
            {
                if (t == null || t == sceneRoot) continue;
                if (t.name == "PostProcessing_Volume" || t.name == "S2_VolumetricFog")
                    doomed.Add(t.gameObject);
            }
            foreach (var go in doomed)
                UnityEngine.Object.DestroyImmediate(go);
        }

        private static IDictionary<string, object> FindFirstWorldEntity(IList<object> entities, string className)
        {
            if (entities == null || string.IsNullOrEmpty(className))
                return null;

            foreach (var raw in entities)
            {
                if (!(raw is IDictionary<string, object> ent)) continue;
                if (!string.Equals(AsString(ent, "classname", ""), className, StringComparison.Ordinal))
                    continue;
                if (AsBool(ent, "sky_entity", false)
                    || AsBool(ent, "is_skybox", false)
                    || AsBool(ent, "in_skybox", false)
                    || AsBool(ent, "sky_layer", false))
                    continue;
                if (AsBool(ent, "startdisabled", false))
                    continue;
                if (ent.TryGetValue("enabled", out var enabled) && enabled != null
                    && !AsBool(ent, "enabled", true))
                    continue;
                return ent;
            }
            return null;
        }

        private static Color ReadSourceColor(IDictionary<string, object> ent, string key, Color fallback)
        {
            var c = AsFloatVec(ent, key);
            if (c == null || c.Count < 3)
                return fallback;

            float scale = Mathf.Max(c[0], Mathf.Max(c[1], c[2])) > 2f ? 255f : 1f;
            return new Color(
                Mathf.Clamp01(c[0] / scale),
                Mathf.Clamp01(c[1] / scale),
                Mathf.Clamp01(c[2] / scale),
                c.Count >= 4 ? Mathf.Clamp01(c[3] / scale) : 1f);
        }

        private static T AddPersistentVolumeComponent<T>(VolumeProfile profile) where T : VolumeComponent
        {
            var component = profile.Add<T>(overrides: true);
            if (component != null && !EditorUtility.IsPersistent(component))
            {
                component.hideFlags = HideFlags.HideInInspector | HideFlags.HideInHierarchy;
                AssetDatabase.AddObjectToAsset(component, profile);
            }
            EditorUtility.SetDirty(component);
            return component;
        }

        private static void ApplyRealtimePreviewAmbient(IDictionary<string, object> lightEnvironment)
        {
            // CS2 maps expect blue sky fill plus warm low-angle bounce, not
            // a flat grey ambient wash. This keeps the realtime fallback
            // closer to the authored daylight until the native bake is bound.
            Color skyColor = ReadSourceColor(lightEnvironment, "skycolor", new Color(0.56f, 0.76f, 1.0f));
            float skyIntensity = Mathf.Clamp((float)AsDouble(lightEnvironment, "skyintensity", 1.0), 0.25f, 2.0f);
            float ambientScale = Mathf.Clamp(0.95f + skyIntensity * 0.18f, 0.95f, 1.25f);

            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor     = Color.Lerp(new Color(0.62f, 0.72f, 0.84f), skyColor, 0.75f) * ambientScale;
            RenderSettings.ambientEquatorColor = Color.Lerp(new Color(0.76f, 0.64f, 0.48f), skyColor, 0.20f) * ambientScale;
            RenderSettings.ambientGroundColor  = Color.Lerp(new Color(0.38f, 0.30f, 0.21f), skyColor, 0.06f) * ambientScale;
            RenderSettings.ambientIntensity = 0.9f;
            RenderSettings.subtractiveShadowColor = Color.Lerp(new Color(0.42f, 0.46f, 0.52f), skyColor, 0.25f);
        }

        private static int ApplyRealtimeShadowSettings(Transform sceneRoot)
        {
            if (sceneRoot == null) return 0;

            int localShadowBudget = LocalRealtimeShadowBudget;
            var lightsRoot = sceneRoot.Find("Lights");
            var generatedSun = lightsRoot != null ? lightsRoot.Find("S2_RealtimeSun") : null;
            if (generatedSun != null)
                UnityEngine.Object.DestroyImmediate(generatedSun.gameObject);

            Light sunLight = FindGameDirectionalSun(sceneRoot);
            foreach (var light in sceneRoot.GetComponentsInChildren<Light>(true))
            {
                if (light == null) continue;
                light.lightmapBakeType = LightmapBakeType.Realtime;
                if (light.type == LightType.Directional)
                {
                    if (sunLight != null && light != sunLight)
                    {
                        light.enabled = false;
                        EditorUtility.SetDirty(light);
                        continue;
                    }

                    ApplyDirectionalSunShadowDefaults(light);
                }
                else if (light.shadows != LightShadows.None &&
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
                EditorUtility.SetDirty(light);
            }

            if (sunLight != null)
                RenderSettings.sun = sunLight;

            int rendererCount = 0;
            foreach (var renderer in sceneRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null || ShouldSkipRealtimeShadowRenderer(renderer.transform))
                    continue;

                if (IsDecalRenderer(renderer))
                {
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                    EditorUtility.SetDirty(renderer);
                    continue;
                }

                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                renderer.receiveShadows = true;
                renderer.lightProbeUsage = LightProbeUsage.BlendProbes;
                EditorUtility.SetDirty(renderer);
                rendererCount++;
            }
            return rendererCount;
        }

        private static Light FindGameDirectionalSun(Transform sceneRoot)
        {
            if (sceneRoot == null) return null;

            var renderSun = RenderSettings.sun;
            if (renderSun != null && renderSun.type == LightType.Directional &&
                renderSun.gameObject.name != "S2_RealtimeSun" &&
                renderSun.transform.IsChildOf(sceneRoot))
                return renderSun;

            Light strongestSun = null;
            foreach (var light in sceneRoot.GetComponentsInChildren<Light>(true))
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

        private static bool ShouldSkipRealtimeShadowRenderer(Transform t)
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

        private static void ApplyDirectionalSunShadowDefaults(Light light)
        {
            if (light == null || light.type != LightType.Directional) return;

            light.enabled = true;
            light.lightmapBakeType = LightmapBakeType.Realtime;
            light.cullingMask = ~0;
            light.shadows = LightShadows.Soft;
            light.shadowStrength = 1f;
            light.shadowBias = 0.012f;
            light.shadowNormalBias = 0.12f;
            light.shadowNearPlane = 0.05f;
            // Preserve a valid CS2-authored sun intensity. Only rescue
            // zero/near-zero lights that would read as no sun at all.
            if (light.intensity < 0.05f)
                light.intensity = 0.75f;
            if (light.color.maxColorComponent < 0.05f)
                light.color = new Color(1.0f, 0.96f, 0.88f);
            RenderSettings.sun = light;
        }

        private static void EnsureRealtimeShadowPipelineSettings()
        {
            QualitySettings.shadows = UnityEngine.ShadowQuality.All;
            QualitySettings.shadowDistance = RealtimeShadowDistance;
            QualitySettings.shadowResolution = UnityEngine.ShadowResolution.VeryHigh;
            QualitySettings.shadowCascades = 4;
            QualitySettings.shadowProjection = UnityEngine.ShadowProjection.StableFit;

            var pipeline = UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline
                            as UniversalRenderPipelineAsset;
            if (pipeline == null)
                pipeline = QualitySettings.renderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null) return;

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
            SetSerializedFloat(so, "m_CascadeBorder", 0.08f);

            var shadowDistance = so.FindProperty("m_ShadowDistance");
            if (shadowDistance != null && shadowDistance.propertyType == SerializedPropertyType.Float)
                shadowDistance.floatValue = RealtimeShadowDistance;

            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(pipeline);
        }

        internal static void EnsureScreenSpaceAmbientOcclusion()
        {
            var pipeline = UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline
                            as UniversalRenderPipelineAsset;
            if (pipeline == null)
                pipeline = QualitySettings.renderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null) return;

            var pSo = new SerializedObject(pipeline);
            var rendererList = pSo.FindProperty("m_RendererDataList");
            if (rendererList == null || !rendererList.isArray) return;

            for (int i = 0; i < rendererList.arraySize; i++)
            {
                var rendererData = rendererList.GetArrayElementAtIndex(i).objectReferenceValue
                                   as ScriptableRendererData;
                if (rendererData == null) continue;
                if (EnsureRendererSsao(rendererData))
                    S2Log.Info($"[S2 Bridge] Enabled screen-space ambient occlusion on URP renderer '{rendererData.name}'.");
            }
        }

        private static bool EnsureRendererSsao(ScriptableRendererData rendererData)
        {
            if (rendererData == null) return false;

            ScreenSpaceAmbientOcclusion ssao = null;
            foreach (var feature in rendererData.rendererFeatures)
            {
                if (feature is ScreenSpaceAmbientOcclusion existing)
                {
                    ssao = existing;
                    break;
                }
            }

            bool created = false;
            if (ssao == null)
            {
                ssao = ScriptableObject.CreateInstance<ScreenSpaceAmbientOcclusion>();
                ssao.name = "ScreenSpaceAmbientOcclusion";
                ssao.SetActive(true);
                rendererData.rendererFeatures.Add(ssao);
                AssetDatabase.AddObjectToAsset(ssao, rendererData);
                created = true;
            }

            ConfigureSsao(ssao);
            ssao.Create();
            SyncRendererFeatureMap(rendererData);
            rendererData.SetDirty();
            EditorUtility.SetDirty(ssao);
            EditorUtility.SetDirty(rendererData);
            AssetDatabase.SaveAssetIfDirty(rendererData);
            return created;
        }

        private static void SyncRendererFeatureMap(ScriptableRendererData rendererData)
        {
            if (rendererData == null) return;

            var so = new SerializedObject(rendererData);
            var features = so.FindProperty("m_RendererFeatures");
            var featureMap = so.FindProperty("m_RendererFeatureMap");
            if (features == null || featureMap == null || !features.isArray || !featureMap.isArray)
                return;

            featureMap.arraySize = features.arraySize;
            for (int i = 0; i < features.arraySize; i++)
            {
                var feature = features.GetArrayElementAtIndex(i).objectReferenceValue;
                if (feature != null &&
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out _, out long localId))
                {
                    featureMap.GetArrayElementAtIndex(i).longValue = localId;
                }
            }
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void ConfigureSsao(ScreenSpaceAmbientOcclusion ssao)
        {
            if (ssao == null) return;

            var so = new SerializedObject(ssao);
            var settings = so.FindProperty("m_Settings");
            if (settings == null) return;

            SetRelativeInt(settings, "AOMethod", 0);
            SetRelativeBool(settings, "Downsample", false);
            SetRelativeBool(settings, "AfterOpaque", false);
            SetRelativeInt(settings, "Source", 1);
            SetRelativeInt(settings, "NormalSamples", 2);
            SetRelativeFloat(settings, "Intensity", 0.82f);
            SetRelativeFloat(settings, "DirectLightingStrength", 0.18f);
            SetRelativeFloat(settings, "Radius", 0.36f);
            SetRelativeInt(settings, "Samples", 1);
            SetRelativeInt(settings, "BlurQuality", 0);
            SetRelativeFloat(settings, "Falloff", 180f);
            SetRelativeInt(settings, "SampleCount", -1);
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void SetRelativeBool(SerializedProperty root, string propertyName, bool value)
        {
            var p = root.FindPropertyRelative(propertyName);
            if (p != null && p.propertyType == SerializedPropertyType.Boolean)
                p.boolValue = value;
        }

        private static void SetRelativeInt(SerializedProperty root, string propertyName, int value)
        {
            var p = root.FindPropertyRelative(propertyName);
            if (p != null)
                p.intValue = value;
        }

        private static void SetRelativeFloat(SerializedProperty root, string propertyName, float value)
        {
            var p = root.FindPropertyRelative(propertyName);
            if (p != null && p.propertyType == SerializedPropertyType.Float)
                p.floatValue = value;
        }

        private static void SetSerializedBool(SerializedObject so, string propertyName, bool value)
        {
            var p = so.FindProperty(propertyName);
            if (p != null && p.propertyType == SerializedPropertyType.Boolean)
                p.boolValue = value;
        }

        private static void SetSerializedInt(SerializedObject so, string propertyName, int value)
        {
            var p = so.FindProperty(propertyName);
            if (p != null)
                p.intValue = value;
        }

        private static void SetSerializedFloat(SerializedObject so, string propertyName, float value)
        {
            var p = so.FindProperty(propertyName);
            if (p != null && p.propertyType == SerializedPropertyType.Float)
                p.floatValue = value;
        }

        // Locate the active URP renderer asset and ensure m_PostProcessData
        // is set. URPSetup.cs sets this on first run, but pre-existing
        // renderer assets (created by an older URPSetup) leave it null and
        // the camera's renderPostProcessing toggle silently no-ops.
        // Reflection over the SerializedObject keeps us version-tolerant
        // across URP releases that rename the underlying field.
        private static void FixActivePostProcessData()
        {
            var pipeline = UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline
                            as UniversalRenderPipelineAsset;
            if (pipeline == null) return;

            var pSo = new SerializedObject(pipeline);
            var rendererList = pSo.FindProperty("m_RendererDataList");
            if (rendererList == null || !rendererList.isArray) return;

            for (int i = 0; i < rendererList.arraySize; i++)
            {
                var rendererRef = rendererList.GetArrayElementAtIndex(i).objectReferenceValue;
                if (rendererRef == null) continue;
                var rSo = new SerializedObject(rendererRef);
                var ppd = rSo.FindProperty("m_PostProcessData");
                if (ppd == null || ppd.objectReferenceValue != null)
                {
                    rSo.Dispose();
                    continue;
                }
                foreach (var g in AssetDatabase.FindAssets("t:PostProcessData"))
                {
                    var path = AssetDatabase.GUIDToAssetPath(g);
                    var asset = AssetDatabase.LoadMainAssetAtPath(path);
                    if (asset != null && asset.GetType().Name == "PostProcessData")
                    {
                        ppd.objectReferenceValue = asset;
                        rSo.ApplyModifiedPropertiesWithoutUndo();
                        EditorUtility.SetDirty(rendererRef);
                        S2Log.Info($"[S2 Bridge] Patched URP renderer '{rendererRef.name}' with PostProcessData ({Path.GetFileName(path)}).");
                        break;
                    }
                }
            }
        }

        private static bool AsBool(IDictionary<string, object> d, string key, bool fallback)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return fallback;
            if (v is bool b) return b;
            string s = v.ToString().Trim().ToLowerInvariant();
            return s == "true" || s == "1" || s == "yes";
        }


        private static void ConfigureLight(Light light, IDictionary<string, object> ent, string klass, float scale)
        {
            // Type — mirrors Adenex's class -> UE actor type table.
            int shape = AsInt(ent, "shape", -1);
            var sizeParams = AsFloatVec(ent, "size_params");
            light.lightmapBakeType = LightmapBakeType.Realtime;

            switch (klass)
            {
                case "light_directional":
                case "light_environment":
                case "ent_dota_lightinfo":
                    light.type = LightType.Directional;
                    break;
                case "light_spot":
                    light.type = LightType.Spot;
                    light.spotAngle = 70f;
                    light.innerSpotAngle = 40f;
                    break;
                case "light_rect":
                    // Adenex Script6:1886-1893 — rect with shape==0 sets
                    // source_width/_height from size_params.
                    if (UseRealtimeAreaLightFallback)
                    {
                        light.type = LightType.Point;
                        light.lightmapBakeType = LightmapBakeType.Realtime;
                    }
                    else
                    {
                        light.type = LightType.Rectangle;
                        light.lightmapBakeType = LightmapBakeType.Baked;
                        if (shape == 0 && sizeParams != null && sizeParams.Count >= 2)
                            light.areaSize = new Vector2(sizeParams[0] * scale, sizeParams[1] * scale);
                        else
                            light.areaSize = new Vector2(30f * scale, 30f * scale);
                    }
                    break;
                case "light_barn":
                    // Script6:1894-1905 — shape==0 → RectLight, else SpotLight.
                    if (shape == 0)
                    {
                        if (UseRealtimeAreaLightFallback)
                        {
                            light.type = LightType.Spot;
                            light.lightmapBakeType = LightmapBakeType.Realtime;
                            light.spotAngle = 100f;
                            light.innerSpotAngle = 70f;
                        }
                        else
                        {
                            light.type = LightType.Rectangle;
                            light.lightmapBakeType = LightmapBakeType.Baked;
                            if (sizeParams != null && sizeParams.Count >= 2)
                                light.areaSize = new Vector2(sizeParams[0] * scale, sizeParams[1] * scale);
                            else
                                light.areaSize = new Vector2(30f * scale, 30f * scale);
                        }
                    }
                    else
                    {
                        light.type = LightType.Spot;
                        light.lightmapBakeType = LightmapBakeType.Realtime;
                        light.spotAngle = 70f;
                        light.innerSpotAngle = 40f;
                    }
                    break;
                case "light_omni":
                case "light_omni2":
                case "env_deferred_light_client_only":
                default:
                    // Script6:1913-1923 — omni shape==1/2 has source_radius +
                    // source_length and is rotated (90,0,0).  Unity Light has
                    // no source-length concept; we approximate by enlarging
                    // range proportionally.  shape==0 just sets source_radius.
                    light.type = LightType.Point;
                    light.lightmapBakeType = LightmapBakeType.Realtime;
                    if (shape == 1 || shape == 2)
                    {
                        if (sizeParams != null && sizeParams.Count >= 3)
                        {
                            // Local +90 X rotation so the longer axis runs
                            // along Unity's Z (matches UE's source-length axis).
                            light.transform.Rotate(90f, 0f, 0f, Space.Self);
                        }
                    }
                    break;
            }

            // Adenex Script6:1929-1933:
            //   brightness = brightness_legacy or 1
            //   brightness = brightness * 80 / scale / 6
            // `scale` here is the Adenex scale (default 2.3), not the
            // Unity-normalized one — multiply our `scale` (Unity units)
            // by 100 to recover.
            //
            // The /scale/6 division is calibrated for omni/spot/rect point
            // sources and produces ~0.06 on a Directional default — i.e. an
            // invisible sun.  CS2's light_environment carries its own
            // sun intensity in `brightness` (often 4-6) which Unity URP
            // wants as Directional intensity directly.  Keep the omni
            // formula for non-directional, but pass `brightness` straight
            // through for Directional with a 1.0 fallback so the sun is
            // visible even on entries that omit the field.
            if (light.type == LightType.Directional)
            {
                // CS2's authored daylight must dominate the exterior read.
                // The old preview scale (0.25) made Inferno brightness=3
                // become 0.75, weaker than many local lamp proxies. A
                // stronger directional scale plus controlled ambient/post
                // processing matches the in-game sun/bounce balance better
                // while the native bake overlay is unavailable.
                float sun = (float)AsDouble(ent, "brightness", 0.0);
                if (sun <= 0f) sun = (float)AsDouble(ent, "brightness_legacy", 0.0);
                if (sun <= 0f) sun = 2.0f;
                float bScale = (float)AsDouble(ent, "brightnessscale", 1.0);
                light.intensity = Mathf.Clamp(sun * bScale * 0.60f, 0.85f, 3.25f);
            }
            else
            {
                // CS2 entity data carries multiple brightness fields per
                // light, and `brightness_legacy` is the CSGO-era field that
                // is near-zero (0.019531) for modern CS2 lights. The real
                // brightness lives in `brightness_lumens` / `brightness_candelas`.
                // Reading brightness_legacy as the primary value silently
                // dimmed every point/spot to ~0.5 intensity ("lighting is
                // missing" symptom 2026-05-18). Prioritise the modern fields
                // and only fall back to the legacy one when the modern fields
                // are missing or zero.
                double lumens   = AsDouble(ent, "brightness_lumens",   0.0);
                double candelas = AsDouble(ent, "brightness_candelas", 0.0);
                double brightnessLegacy = AsDouble(ent, "brightness_legacy", 0.0);

                double effectiveLumens;
                if (lumens > 0.0)
                    effectiveLumens = lumens;
                else if (candelas > 0.0)
                    effectiveLumens = candelas * 12.56637;  // 4π — shape-blind cd→lm
                else if (brightnessLegacy > 0.0)
                    effectiveLumens = brightnessLegacy * 1000.0;  // legacy×1000 ≈ lumens range
                else
                    effectiveLumens = 30.0;

                // Keep lumens/candelas priority and preserve the realtime
                // fixture proxy gain; shadow quality is handled separately
                // by ApplyRealtimeShadowSettings.
                float brightness = (float)(effectiveLumens * LocalLightIntensityFromLumens);
                light.intensity = Mathf.Min(brightness, LocalLightMaxIntensity);
            }

            // Range: Script6:1939-1942 (CS2 path).  light_barn extra clamp.
            float rangeRaw = (float)AsDouble(ent, "range", 0.0);
            if (rangeRaw > 0f)
            {
                string importedMapName = light.gameObject.scene.IsValid()
                    ? light.gameObject.scene.name
                    : (light.transform.root != null ? light.transform.root.name : "");
                float mapRangeScale = IsInfernoMapName(importedMapName)
                    ? InfernoLocalLightRangeScale
                    : 1f;
                light.range = rangeRaw * scale / 1.7f * mapRangeScale;
                if (klass == "light_barn")
                    light.range = Mathf.Clamp(light.range * 2.5f, light.range, 2500f);
            }

            // Color: 0 -> color/lightcolor RGB, 1 -> color temperature.
            int colormode = AsInt(ent, "colormode", 0);
            if (colormode == 1)
            {
                light.useColorTemperature = true;
                light.colorTemperature = (float)AsDouble(ent, "colortemperature", 6500.0);
                light.color = Color.white;
            }
            else
            {
                var c = AsList(ent, "color") ?? AsList(ent, "lightcolor");
                if (c != null && c.Count >= 3)
                {
                    light.color = new Color(
                        ToFloat(c[0]) / 255f,
                        ToFloat(c[1]) / 255f,
                        ToFloat(c[2]) / 255f);
                }
            }

            light.shadows = AsInt(ent, "castshadows", 1) == 0 ? LightShadows.None : LightShadows.Soft;
            ApplyDirectionalSunShadowDefaults(light);
        }

        // ----------------------------------------------------------------
        //  Material binding — Adenex find_material (Script6:2227-2260)
        // ----------------------------------------------------------------
        private static int _matchExact, _matchPrefix, _matchPositional, _matchSingle, _matchDirect, _matchAny, _matchNone;

        private static void RemapAllFbxMaterials(IDictionary<string, object> models,
                                                 string mapAssetFolder,
                                                 Dictionary<string, Material> materialLookup,
                                                 IDictionary<string, object> materialsBlock)
        {
            if (materialLookup == null || materialLookup.Count == 0)
            {
                S2Log.Warning("[S2 Bridge] RemapAllFbxMaterials skipped — no materials in lookup.");
                return;
            }
            _matchExact = _matchPrefix = _matchPositional = _matchSingle = _matchDirect = _matchAny = _matchNone = 0;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int remappedTotal = 0, slotsTotal = 0, reimportQueued = 0;

            foreach (var category in new[] { "map_models", "skybox_models", "map_props_models", "skybox_props_models" })
            {
                var list = AsList(models, category);
                if (list == null) continue;
                bool isProp = category == "map_props_models" || category == "skybox_props_models";
                foreach (var raw in list)
                {
                    if (!(raw is IDictionary<string, object> model)) continue;
                    var meshData = GetMeshEntries(model);
                    if (meshData == null) continue;

                    // For props, the FBX filename comes from `fbx_path`'s
                    // basename (e.g. `claypot03.fbx`), not from mesh.name
                    // (which is `claypot03_0` with a Blender drawcall
                    // suffix).  Resolve once per model so the material
                    // remap targets the same file PlaceTransformedInstances
                    // loads.
                    string fbxPathDisk = AsString(model, "fbx_path", null);
                    string propFbxAssetPath = isProp
                        ? ResolveFbxAssetPath(model, meshData, fbxPathDisk, mapAssetFolder)
                        : null;

                    foreach (var mraw in meshData)
                    {
                        if (!(mraw is IDictionary<string, object> mesh)) continue;
                        var prefab = LoadMeshPrefab(model, mesh, mapAssetFolder, propFbxAssetPath, isProp,
                                                    out var meshName, out var fbxAssetPath);
                        if (prefab == null || string.IsNullOrEmpty(fbxAssetPath)) continue;
                        if (!seen.Add(fbxAssetPath)) continue;

                        if (!(AssetImporter.GetAtPath(fbxAssetPath) is ModelImporter mi)) continue;

                        // Bake-safe exports include S2_LIGHTMAP_DUMMY as the
                        // second UV layer, then keep Source TEXCOORD_1 later
                        // in the stream for shaders to read from TEXCOORD4.
                        // On those files Unity may safely overwrite UV1 with
                        // generated lightmap unwraps for Shadowmask/Baked GI.
                        // Older exports still store Source TEXCOORD_1 in UV1,
                        // so generated secondary UVs must stay disabled there.
                        bool dirty = false;
                        bool bakeSafeUvLayout = FbxContainsAsciiToken(fbxAssetPath, "S2_LIGHTMAP_DUMMY");
                        if (mi.generateSecondaryUV != bakeSafeUvLayout)
                        {
                            mi.generateSecondaryUV = bakeSafeUvLayout;
                            dirty = true;
                        }
                        if (bakeSafeUvLayout)
                        {
                            if (!Mathf.Approximately(mi.secondaryUVHardAngle, 88f))
                            {
                                mi.secondaryUVHardAngle = 88f;
                                dirty = true;
                            }
                            if (!Mathf.Approximately(mi.secondaryUVMinLightmapResolution, 40f))
                            {
                                mi.secondaryUVMinLightmapResolution = 40f;
                                dirty = true;
                            }
                            if (!Mathf.Approximately(mi.secondaryUVPackMargin, 8f))
                            {
                                mi.secondaryUVPackMargin = 8f;
                                dirty = true;
                            }
                        }
                        if (mi.weldVertices)
                        {
                            mi.weldVertices = false;
                            dirty = true;
                        }
                        if (mi.importNormals != (ModelImporterNormals)0)
                        {
                            mi.importNormals = (ModelImporterNormals)0;
                            dirty = true;
                        }
                        if (mi.importTangents != (ModelImporterTangents)3)
                        {
                            mi.importTangents = (ModelImporterTangents)3;
                            dirty = true;
                        }

                        var vmats = GatherVmatRefsFromMesh(mesh, model);
                        var existingRemaps = mi.GetExternalObjectMap();
                        bool forceReimport = UsesKnownMeshMaterialOverride(meshName);

                        var slotNames = new List<string>();
                        foreach (var r in prefab.GetComponentsInChildren<Renderer>(true))
                            foreach (var sm in r.sharedMaterials)
                                slotNames.Add(sm != null ? sm.name : "");

                        for (int slotIdx = 0; slotIdx < slotNames.Count; slotIdx++)
                        {
                            string slotName = slotNames[slotIdx];
                            if (string.IsNullOrEmpty(slotName)) continue;
                            slotsTotal++;
                            Material chosen = FindMaterial(slotName, vmats, slotIdx, materialLookup);
                            if (chosen == null) { _matchNone++; continue; }
                            string vmatForSlot = slotIdx >= 0 && slotIdx < vmats.Count
                                ? vmats[slotIdx]
                                : (vmats.Count == 1 ? vmats[0] : null);
                            if (ShouldUseMinimumVertexPower(mesh, vmatForSlot, materialsBlock))
                            {
                                var powerMin = GetOrCreateMinimumVertexPowerMaterial(chosen);
                                if (powerMin != null)
                                {
                                    chosen = powerMin;
                                    forceReimport = true;
                                }
                            }
                            var sourceId = new AssetImporter.SourceAssetIdentifier(typeof(Material), slotName);
                            if (!existingRemaps.TryGetValue(sourceId, out var existing) || existing != chosen)
                            {
                                mi.AddRemap(sourceId, chosen);
                                dirty = true;
                            }
                            remappedTotal++;
                        }
                        if (dirty && forceReimport)
                        {
                            // AddRemap alone is not detected reliably by
                            // WriteImportSettingsIfDirty on an existing FBX.
                            // Exact map corrections are rare, so guarantee
                            // persistence by reimporting only that FBX.
                            mi.SaveAndReimport();
                        }
                        else if (dirty && AssetDatabase.WriteImportSettingsIfDirty(fbxAssetPath))
                        {
                            reimportQueued++;
                        }
                    }
                }
            }
            if (reimportQueued > 0)
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            S2Log.Info($"[S2 Bridge] Remapped {remappedTotal}/{slotsTotal} material slots across {seen.Count} FBX. " +
                      $"Queued {reimportQueued} changed FBX importer(s) in one refresh. " +
                      $"Match: exact={_matchExact}, prefix={_matchPrefix}, positional={_matchPositional}, " +
                      $"single={_matchSingle}, direct={_matchDirect}, any={_matchAny}, unmatched={_matchNone}");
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

        // Adenex's `find_material` (Script6:2243-2257): exact basename ->
        // prefix -> positional -> single-element -> direct -> first non-null.
        private static Material FindMaterial(string slotName, List<string> vmats, int slotIndex,
                                             Dictionary<string, Material> lookup)
        {
            if (!string.IsNullOrEmpty(slotName))
            {
                foreach (var v in vmats)
                {
                    if (string.Equals(Path.GetFileNameWithoutExtension(v), slotName, StringComparison.OrdinalIgnoreCase))
                        if (lookup.TryGetValue(v, out var m)) { _matchExact++; return m; }
                }
                foreach (var v in vmats)
                {
                    if (Path.GetFileNameWithoutExtension(v).StartsWith(slotName, StringComparison.OrdinalIgnoreCase))
                        if (lookup.TryGetValue(v, out var m)) { _matchPrefix++; return m; }
                }
            }
            if (slotIndex >= 0 && slotIndex < vmats.Count
                && lookup.TryGetValue(vmats[slotIndex], out var pos)) { _matchPositional++; return pos; }
            if (vmats.Count == 1 && lookup.TryGetValue(vmats[0], out var single)) { _matchSingle++; return single; }
            if (!string.IsNullOrEmpty(slotName) && lookup.TryGetValue(slotName, out var direct)) { _matchDirect++; return direct; }
            foreach (var v in vmats)
                if (lookup.TryGetValue(v, out var any)) { _matchAny++; return any; }
            return null;
        }

        // Pull mesh.material[] first; fall back to model.model_materials[].
        private static List<string> GatherVmatRefsFromMesh(IDictionary<string, object> mesh,
                                                           IDictionary<string, object> model)
        {
            var refs = new List<string>();
            string meshName = ResolveMeshName(model, mesh);
            void Push(IList<object> list)
            {
                if (list == null) return;
                foreach (var v in list)
                    if (v is string s && !string.IsNullOrEmpty(s))
                        refs.Add(ApplyKnownMeshMaterialOverride(meshName, s));
            }
            Push(AsList(mesh, "material"));
            if (refs.Count == 0) Push(AsList(model, "model_materials"));
            return refs;
        }

        private static string ApplyKnownMeshMaterialOverride(string meshName, string vmat)
        {
            string name = meshName ?? "";
            string key = (vmat ?? "").Replace('\\', '/').ToLowerInvariant();


            if (UsesKnownMeshMaterialOverride(name)
                && key == "materials/trim/inferno_stone_trim_01")
            {
                return "materials/trim/inferno_stone_trim_01_base";
            }

            if ((string.Equals(name, "agg_676779_4", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "agg_676779_6", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "agg_676779_29", StringComparison.OrdinalIgnoreCase))
                && key == "materials/de_inferno/plaster/inferno_plaster_facade_01_dirty")
            {
                return "materials/de_inferno/plaster/inferno_plaster_facade_01_basic";
            }


            return vmat;
        }

        private static bool UsesKnownMeshMaterialOverride(string meshName)
        {
            return string.Equals(meshName, "agg_04f33e_0", StringComparison.OrdinalIgnoreCase)
                || string.Equals(meshName, "agg_6d5571_0", StringComparison.OrdinalIgnoreCase)
                || string.Equals(meshName, "agg_2c06ea_0", StringComparison.OrdinalIgnoreCase);
        }

        // ----------------------------------------------------------------
        //  Tint application — Adenex's MaterialPropertyBlock equivalent.
        //
        //  CS2 cs2_* shaders take per-instance tint via g_vInstanceTint
        //  multiplied in by lerp(1, ShapeInstanceTint(g_vInstanceTint),
        //  g_flAllowInstanceTint). We write both the color and the gate
        //  so a per-instance tint actually shows up — leaving the gate at
        //  the shader default (0) silently drops the color.
        //
        //  Earlier code wrote "_CustomPrimitiveData" (UE's equivalent
        //  property name) which no Unity shader exposes — every mesh and
        //  prop tint got dropped on the floor regardless of category.
        //  Affects 4400+ non-identity world-mesh tints on de_nuke alone.
        // ----------------------------------------------------------------
        // Two distinct naming conventions across the cs2_* shader family:
        //   cs2_blend / cs2_surface / cs2_decal: g_vInstanceTint + g_flAllowInstanceTint
        //   cs2_environment (csgo_environment_blend, used by agg_* aggregates):
        //                                       _InstanceTint  + _AllowInstanceTint
        // The earlier code only checked the g_v* names, so every cs2_environment
        // material was silently skipped and aggregates rendered un-tinted.
        private static readonly int InstanceTintID         = Shader.PropertyToID("g_vInstanceTint");
        private static readonly int AllowInstanceTintID    = Shader.PropertyToID("g_flAllowInstanceTint");
        private static readonly int InstanceTintAltID      = Shader.PropertyToID("_InstanceTint");
        private static readonly int AllowInstanceTintAltID = Shader.PropertyToID("_AllowInstanceTint");
        private static readonly int UseVertexBlendID       = Shader.PropertyToID("g_flUseVertexBlend");
        private static readonly int NoVertexBlendValueID   = Shader.PropertyToID("g_flNoVertexBlendValue");
        private static readonly int VertexPowerID          = Shader.PropertyToID("g_flVertexPower");

        private static void ApplyTintFromMesh(GameObject go, IDictionary<string, object> mesh, bool vwnod,
                                              IDictionary<string, object> materialsBlock,
                                              bool suppressWorldSurfaceTint)
        {
            var tintList = AsList(mesh, vwnod ? "vwnod_tint_color" : "entity_tint_color");
            if (tintList == null || tintList.Count == 0) return;
            ApplyTintInner(go, PickTint(tintList, 0), mesh, materialsBlock, suppressWorldSurfaceTint);
        }

        private static void ApplyTintFromList(GameObject go, IList<object> tintList, int idx,
                                              IDictionary<string, object> mesh,
                                              IDictionary<string, object> materialsBlock,
                                              bool suppressWorldSurfaceTint)
        {
            if (tintList == null || tintList.Count == 0) return;
            ApplyTintInner(go, PickTint(tintList, idx), mesh, materialsBlock, suppressWorldSurfaceTint);
        }

        // CS2 stores tints in two distinct shapes:
        //   Flat:    `[r, g, b, a]`        — single tint, list IS the RGBA.
        //   Nested:  `[[r, g, b, a], ...]` — per-mesh tints, list of RGBAs.
        // The CALLER passes `tintList[0]` to NormaliseTint, but:
        //   Flat form, `tintList[0]` is a scalar (r) → NormaliseTint returns
        //   (r, r, r, 1) = wrong-valued gray. Nested form, `tintList[0]` is
        //   itself a list → NormaliseTint correctly extracts RGBA.
        // Distinguishing here keeps the data-shape concern out of NormaliseTint.
        private static Vector4 PickTint(IList<object> tintList, int meshIdx)
        {
            if (tintList == null || tintList.Count == 0)
                return new Vector4(1f, 1f, 1f, 1f);
            object first = tintList[0];
            // Nested: every element is itself a list.
            if (first is IList<object>)
            {
                object t = meshIdx < tintList.Count ? tintList[meshIdx] : tintList[0];
                return NormaliseTint(t);
            }
            // Flat: the list IS the RGBA.
            return NormaliseTint(tintList);
        }

        // Per-instance tint — material clone path. Mirrors apply_materials
        // Script6:2386-2398, but bypasses MaterialPropertyBlock entirely.
        // Why: SRP Batcher silently drops MPB writes to UnityPerMaterial
        // CBUFFER properties on most URP versions (the same root cause the
        // cable code already worked around). Even moving g_vInstanceTint
        // outside the CBUFFER didn't reliably restore MPB writes here.
        // The bulletproof pattern: clone the base material once per unique
        // (base, tint) pair, bake g_vInstanceTint + g_flAllowInstanceTint
        // onto the asset directly, and assign the clone as sharedMaterial.
        // Cache hits make this cheap: inferno has ~750 tinted aggregates
        // but probably only ~50-100 unique tint values, so we end up with
        // a few dozen extra material assets, not 750.
        private static readonly Dictionary<string, Material> _tintedMaterialCache
            = new Dictionary<string, Material>();
        private static readonly Dictionary<string, Material> _minimumVertexPowerMaterialCache
            = new Dictionary<string, Material>();
        private static string _tintedMatFolder;
        private static string _minimumVertexPowerMatFolder;

        // Per-import counters — printed once at the end of ImportMap so the
        // user can verify the tint pipeline actually fired. If "applied=0"
        // shows up in the Console while the map clearly has tints in JSON,
        // we know to look at property names, suppress flags, or routing.
        internal static int _tintCallCount;
        internal static int _tintRendererCount;
        internal static int _tintSlotsReplaced;
        internal static int _tintSlotsNoProperty;
        internal static int _tintSlotsSuppressedNotint;
        internal static int _tintSlotsSuppressedWorldSurface;
        internal static int _tintIdentitySkipped;

        private static void ApplyTintInner(GameObject go, Vector4 rgba,
                                           IDictionary<string, object> mesh,
                                           IDictionary<string, object> materialsBlock,
                                           bool suppressWorldSurfaceTint)
        {
            _tintCallCount++;
            rgba = ResolveKnownWorldTintOverride(mesh, rgba);
            if (rgba == new Vector4(1f, 1f, 1f, 1f)) { _tintIdentitySkipped++; return; }

            var meshVmats = mesh != null ? AsList(mesh, "material") : null;
            foreach (var renderer in go.GetComponentsInChildren<Renderer>(true))
            {
                _tintRendererCount++;
                bool suppress = false;
                int slotIdx = 0;
                foreach (var sm in renderer.sharedMaterials)
                {
                    string slotName = sm != null ? sm.name : "";
                    if (slotName.IndexOf("notint", StringComparison.OrdinalIgnoreCase) >= 0)
                    { suppress = true; break; }

                    string vmat = (meshVmats != null && slotIdx < meshVmats.Count) ? meshVmats[slotIdx] as string : null;
                    if (!string.IsNullOrEmpty(vmat) && materialsBlock != null
                        && materialsBlock.TryGetValue(vmat, out var rawDict)
                        && rawDict is IDictionary<string, object> matDict
                        && AsInt(matDict, "F_NOTINT", 0) == 1)
                    { suppress = true; break; }
                    slotIdx++;
                }
                if (suppress) { _tintSlotsSuppressedNotint++; continue; }

                // Replace each shared material with a tinted clone.
                var sharedMats = renderer.sharedMaterials;
                bool changed = false;
                for (int i = 0; i < sharedMats.Length; i++)
                {
                    var baseMat = sharedMats[i];
                    if (baseMat == null) continue;
                    string vmat = (meshVmats != null && i < meshVmats.Count) ? meshVmats[i] as string : null;
                    if (suppressWorldSurfaceTint && ShouldSuppressWorldSurfaceTint(baseMat, vmat, rgba))
                    {
                        _tintSlotsSuppressedWorldSurface++;
                        continue;
                    }
                    bool hasG  = baseMat.HasProperty(InstanceTintID);
                    bool hasUS = baseMat.HasProperty(InstanceTintAltID);
                    if (!hasG && !hasUS) { _tintSlotsNoProperty++; continue; }
                    var tintedMat = GetOrCreateTintedMaterial(baseMat, rgba);
                    if (tintedMat != null && tintedMat != baseMat)
                    {
                        sharedMats[i] = tintedMat;
                        changed = true;
                        _tintSlotsReplaced++;
                    }
                }
                if (changed)
                {
                    renderer.sharedMaterials = sharedMats;
                    // Renderer is part of a prefab instance - we need Unity
                    // to register the m_Materials change as an instance
                    // override, otherwise the assignment is discarded the
                    // moment the source FBX is touched again (or the scene
                    // is reloaded). RecordPrefabInstancePropertyModifications
                    // is the supported API for this; SetDirty on the
                    // renderer + scene catches the non-prefab-instance case
                    // (e.g. plain GameObject Wires).
                    if (PrefabUtility.IsPartOfPrefabInstance(renderer))
                        PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
                    EditorUtility.SetDirty(renderer);
                }
            }
        }

        private static Vector4 ResolveKnownWorldTintOverride(IDictionary<string, object> mesh, Vector4 tint)
        {
            if (mesh == null)
                return tint;

            string meshName = AsString(mesh, "name", "");
            if (!string.Equals(meshName, "agg_676779_4", StringComparison.OrdinalIgnoreCase))
                return tint;

            var materials = AsList(mesh, "material");
            string vmat = materials != null && materials.Count > 0 ? materials[0] as string : "";
            vmat = (vmat ?? "").Replace('\\', '/');
            if (!string.Equals(vmat, "materials/de_inferno/plaster/inferno_plaster_facade_01_dirty", StringComparison.OrdinalIgnoreCase))
                return tint;

            return new Vector4(240f / 255f, 189f / 255f, 102f / 255f, 1f);
        }
        private static bool ShouldSuppressWorldSurfaceTint(Material mat, string vmat, Vector4 tint)
        {
            string key = (vmat ?? "").Replace('\\', '/').ToLowerInvariant();
            if (string.IsNullOrEmpty(key) && mat != null)
            {
                string assetPath = AssetDatabase.GetAssetPath(mat);
                key = ((assetPath ?? "") + "/" + (mat.name ?? "")).Replace('\\', '/').ToLowerInvariant();
            }
            if (string.IsNullOrEmpty(key)) return false;

            if (key.Contains("materials/models/") || key.Contains("materials_models_") ||
                key.Contains("/models/") || key.Contains("models_"))
                return false;

            if (key.Contains("materials/decals/") || key.Contains("materials_decals_") ||
                key.Contains("/decals/") || key.Contains("_decals_") ||
                key.Contains("materials/overlays/") || key.Contains("materials_overlays_") ||
                key.Contains("/overlays/") || key.Contains("_overlays_") ||
                key.Contains("_decal_") || key.Contains("_overlay_"))
                return false;

            bool mapScoped = key.StartsWith("materials/de_", StringComparison.Ordinal) ||
                             key.StartsWith("materials/cs_", StringComparison.Ordinal) ||
                             key.Contains("/materials/de_") ||
                             key.Contains("/materials/cs_") ||
                             key.Contains("materials_de_") ||
                             key.Contains("materials_cs_");
            if (!mapScoped) return false;

            bool terrainLike = key.Contains("asphalt") ||
                               key.Contains("dirt") ||
                               key.Contains("grass") ||
                               key.Contains("gravel") ||
                               key.Contains("ground") ||
                               key.Contains("road") ||
                               key.Contains("sand");
            if (!terrainLike) return false;

            // Keep the old seam guard only for neutral terrain tints. Colored
            // structural tints, such as Inferno plaster/stone walls, must still
            // create tinted clones or they render gray.
            float max = Mathf.Max(tint.x, Mathf.Max(tint.y, tint.z));
            float min = Mathf.Min(tint.x, Mathf.Min(tint.y, tint.z));
            return (max - min) <= (8f / 255f);
        }

        private static bool ShouldUseMinimumVertexPower(IDictionary<string, object> mesh,
                                                             string vmat,
                                                             IDictionary<string, object> materialsBlock)
        {
            if (!IsSimpleWhiteAggregateMesh(mesh))
                return false;
            return IsZeroVertexPowerEnvBlendMaterial(vmat, materialsBlock);
        }

        private static bool IsSimpleWhiteAggregateMesh(IDictionary<string, object> mesh)
        {
            if (mesh == null)
                return false;
            var refs = AsList(mesh, "material");
            if (refs == null || refs.Count != 1)
                return false;
            if (AsInt(mesh, "object_type_flags", -1) != 1056)
                return false;
            if (!IsIdentityTintList(AsList(mesh, "vwnod_tint_color")))
                return false;
            if (!IsIdentityTintList(AsList(mesh, "entity_tint_color")))
                return false;
            return true;
        }

        private static bool IsIdentityTintList(IList<object> tintList)
        {
            if (tintList == null || tintList.Count == 0)
                return true;
            Vector4 tint = PickTint(tintList, 0);
            return Mathf.Abs(tint.x - 1f) < 0.001f
                && Mathf.Abs(tint.y - 1f) < 0.001f
                && Mathf.Abs(tint.z - 1f) < 0.001f
                && Mathf.Abs(tint.w - 1f) < 0.001f;
        }

        private static bool IsZeroVertexPowerEnvBlendMaterial(string vmat,
                                                            IDictionary<string, object> materialsBlock)
        {
            string key = NormalizeVmatKey(vmat);
            if (!key.StartsWith("materials/de_inferno/ground/inferno_tile_floor_", StringComparison.Ordinal))
                return false;
            if (materialsBlock == null
                || !materialsBlock.TryGetValue(key, out var raw)
                || !(raw is IDictionary<string, object> matData))
                return false;
            if (!string.Equals(AsString(matData, "shader", ""), "csgo_environment_blend", StringComparison.OrdinalIgnoreCase))
                return false;
            string color1 = NormalizeVmatKey(AsString(matData, "g_tColor1", ""));
            string color2 = NormalizeVmatKey(AsString(matData, "g_tColor2", ""));
            if (string.IsNullOrEmpty(color1) || !string.Equals(color1, color2, StringComparison.Ordinal))
                return false;
            string layer1 = NormalizeVmatKey(AsString(matData, "layer_name_1", ""));
            string layer2 = NormalizeVmatKey(AsString(matData, "layer_name_2", ""));
            return !string.IsNullOrEmpty(layer1)
                && (string.Equals(layer2, layer1 + "b", StringComparison.Ordinal)
                    || string.Equals(layer2, layer1 + "c", StringComparison.Ordinal));
        }

        private static string NormalizeVmatKey(string value)
        {
            string key = (value ?? "").Replace('\\', '/').Trim().ToLowerInvariant();
            while (key.Contains("//")) key = key.Replace("//", "/");
            if (key.EndsWith(".vmat", StringComparison.Ordinal))
                key = key.Substring(0, key.Length - 5);
            return key;
        }

        private static Material GetOrCreateMinimumVertexPowerMaterial(Material baseMat)
        {
            if (baseMat == null || !baseMat.HasProperty(VertexPowerID))
                return baseMat;
            if (Mathf.Approximately(baseMat.GetFloat(VertexPowerID), 0.1f))
                return baseMat;

            string basePath = AssetDatabase.GetAssetPath(baseMat).Replace('\\', '/');
            string baseKey = string.IsNullOrEmpty(basePath)
                ? baseMat.GetEntityId().ToString()
                : AssetDatabase.AssetPathToGUID(basePath);
            string cacheKey = baseKey + "_vertexpower0";
            if (_minimumVertexPowerMaterialCache.TryGetValue(cacheKey, out var cached) && cached != null)
                return cached;

            if (string.IsNullOrEmpty(_minimumVertexPowerMatFolder))
            {
                string baseDir = Path.GetDirectoryName(basePath ?? "Assets/VertexPowerMinimum").Replace('\\', '/');
                _minimumVertexPowerMatFolder = string.IsNullOrEmpty(baseDir) ? "Assets" : baseDir + "/_VertexPaint";
            }
            EnsureAssetFolder(_minimumVertexPowerMatFolder);

            string cloneName = baseMat.name + "_vertexpower0.mat";
            string clonePath = _minimumVertexPowerMatFolder + "/" + cloneName;
            var clone = AssetDatabase.LoadAssetAtPath<Material>(clonePath);
            bool isNewClone = clone == null;
            if (isNewClone)
            {
                clone = new Material(baseMat);
                clone.name = baseMat.name + "_vertexpower0";
            }
            else
            {
                RefreshTintedMaterialFromBase(clone, baseMat);
                clone.name = baseMat.name + "_vertexpower0";
            }

            if (clone.HasProperty(UseVertexBlendID))
                clone.SetFloat(UseVertexBlendID, 1f);
            if (clone.HasProperty(NoVertexBlendValueID))
                clone.SetFloat(NoVertexBlendValueID, 0f);
            clone.SetFloat(VertexPowerID, 0.1f);
            ApplyInfernoTileFloor03ColorMatch(clone, baseMat);

            if (isNewClone)
                AssetDatabase.CreateAsset(clone, clonePath);
            else
            {
                EditorUtility.SetDirty(clone);
                AssetDatabase.SaveAssetIfDirty(clone);
            }
            _minimumVertexPowerMaterialCache[cacheKey] = clone;
            return clone;
        }

        private static void ApplyInfernoTileFloor03ColorMatch(Material clone, Material baseMat)
        {
            if (clone == null || baseMat == null)
                return;

            string path = (AssetDatabase.GetAssetPath(baseMat) ?? "").Replace('\\', '/').ToLowerInvariant();
            string name = (baseMat.name ?? "").ToLowerInvariant();
            if (!path.Contains("materials_de_inferno_ground_inferno_tile_floor_03_blend")
                && !name.Contains("materials_de_inferno_ground_inferno_tile_floor_03_blend"))
                return;

            SetMaterialFloatIfPresent(clone, "g_fTextureColorBrightness1", 1.2f);
            SetMaterialFloatIfPresent(clone, "g_fTextureColorBrightness2", 1.05f);
            SetMaterialFloatIfPresent(clone, "g_fTextureColorContrast1", 0.7f);
            SetMaterialFloatIfPresent(clone, "g_fTextureColorContrast2", 1.5f);
            SetMaterialFloatIfPresent(clone, "g_fTextureColorSaturation1", 1f);
            SetMaterialFloatIfPresent(clone, "g_fTextureColorSaturation2", 0.75f);
            SetMaterialFloatIfPresent(clone, "g_flHeightMapScale1", 0.2f);
            SetMaterialFloatIfPresent(clone, "g_flHeightMapScale2", 2f);
            SetMaterialFloatIfPresent(clone, "g_flHeightMapZeroPoint1", 0.5814999f);
            SetMaterialFloatIfPresent(clone, "g_flHeightMapZeroPoint2", 0.5814999f);
            SetMaterialFloatIfPresent(clone, "g_flLayer2Visibility", 0.534f);
            SetMaterialColorIfPresent(clone, "g_vTextureColorTint2", Color.white);
        }

        private static void SetMaterialFloatIfPresent(Material material, string property, float value)
        {
            if (material != null && material.HasProperty(property))
                material.SetFloat(property, value);
        }

        private static void SetMaterialColorIfPresent(Material material, string property, Color value)
        {
            if (material != null && material.HasProperty(property))
                material.SetColor(property, value);
        }


        // Cache key combines base material's asset GUID with the tint as
        // 8-bit-per-channel hex. Two materials with the same base + same
        // tint share a single asset.
        private static Material GetOrCreateTintedMaterial(Material baseMat, Vector4 linearTint)
        {
            baseMat = ResolveUntintedMaterial(baseMat);
            if (baseMat == null) return null;
            int r = Mathf.Clamp(Mathf.RoundToInt(linearTint.x * 255f), 0, 255);
            int g = Mathf.Clamp(Mathf.RoundToInt(linearTint.y * 255f), 0, 255);
            int b = Mathf.Clamp(Mathf.RoundToInt(linearTint.z * 255f), 0, 255);
            int a = Mathf.Clamp(Mathf.RoundToInt(linearTint.w * 255f), 0, 255);
            string basePath = AssetDatabase.GetAssetPath(baseMat);
            string baseKey  = string.IsNullOrEmpty(basePath) ? baseMat.GetEntityId().ToString()
                                                              : AssetDatabase.AssetPathToGUID(basePath);
            string tintHex  = $"{r:X2}{g:X2}{b:X2}{a:X2}";
            string cacheKey = baseKey + "_" + tintHex;
            if (_tintedMaterialCache.TryGetValue(cacheKey, out var cached) && cached != null)
                return cached;

            // Pick a folder for the cloned mats. Same parent as the base
            // material's asset, fall back to project root if base is loose.
            if (string.IsNullOrEmpty(_tintedMatFolder))
            {
                string baseDir = Path.GetDirectoryName(basePath ?? "Assets/Tinted").Replace('\\','/');
                _tintedMatFolder = string.IsNullOrEmpty(baseDir) ? "Assets" : baseDir + "/_Tinted";
            }
            EnsureAssetFolder(_tintedMatFolder);

            string cloneName = $"{baseMat.name}_tint_{tintHex}.mat";
            string clonePath = _tintedMatFolder + "/" + cloneName;
            var clone = AssetDatabase.LoadAssetAtPath<Material>(clonePath);
            bool isNewClone = (clone == null);
            if (isNewClone)
            {
                clone = new Material(baseMat);
                clone.name = $"{baseMat.name}_tint_{tintHex}";
            }
            else
            {
                // Existing tinted clones can outlive the base material rebuild.
                // Refresh them first so stale empty texture slots do not survive
                // after a later import fixes the base material bindings.
                RefreshTintedMaterialFromBase(clone, baseMat);
                clone.name = $"{baseMat.name}_tint_{tintHex}";
            }
            // Write the authored tint values directly. Shader color uniforms
            // receive these floats as-is; gamma-lifting here makes Source
            // rendercolors much paler and reads as a white tint on surface
            // props.
            //
            // Write whichever naming convention this shader exposes - cs2_blend
            // / cs2_surface / cs2_decal use g_v* / g_fl*, cs2_environment uses
            // _InstanceTint / _AllowInstanceTint. Setting both is harmless on
            // a shader that only exposes one (Material.SetX no-ops if absent).
            //
            // IMPORTANT: SetColor MUST happen before CreateAsset for new clones.
            // CreateAsset serializes the in-memory material to disk; any
            // SetColor calls AFTER CreateAsset modify only the in-memory copy
            // and Unity 6 doesn't reliably re-serialize them on SaveAssets()
            // — leaving the on-disk .mat file stuck at the base material's
            // white default. We bake the tint into the Material instance,
            // THEN persist with CreateAsset (new) or SetDirty (existing).
            Color baked = ResolveBakedInstanceTint(baseMat, tintHex, linearTint);
            if (clone.HasProperty(InstanceTintID))
            {
                clone.SetColor(InstanceTintID, baked);
                clone.SetFloat(AllowInstanceTintID, 1f);
            }
            if (clone.HasProperty(InstanceTintAltID))
            {
                clone.SetColor(InstanceTintAltID, baked);
                clone.SetFloat(AllowInstanceTintAltID, 1f);
            }
            ApplyNeutralDarkSurfaceTintMode(clone, linearTint);
            ApplyInfernoMultiplyDecalTintDefaults(clone);
            if (isNewClone)
            {
                AssetDatabase.CreateAsset(clone, clonePath);
            }
            else
            {
                EditorUtility.SetDirty(clone);
                AssetDatabase.SaveAssetIfDirty(clone);
            }
            _tintedMaterialCache[cacheKey] = clone;
            return clone;
        }

        private static Color ResolveBakedInstanceTint(Material baseMat, string tintHex, Vector4 linearTint)
        {
            if (IsInfernoTuscanScaffoldingDarkTint(baseMat, tintHex))
                return new Color(0.42f, 0.42f, 0.42f, linearTint.w);

            return new Color(linearTint.x, linearTint.y, linearTint.z, linearTint.w);
        }

        private static void ApplyNeutralDarkSurfaceTintMode(Material clone, Vector4 tint)
        {
            if (clone == null || clone.shader == null ||
                !string.Equals(clone.shader.name, "S2Source/cs2_surface", StringComparison.Ordinal))
                return;

            float max = Mathf.Max(tint.x, Mathf.Max(tint.y, tint.z));
            float min = Mathf.Min(tint.x, Mathf.Min(tint.y, tint.z));
            float luma = tint.x * 0.299f + tint.y * 0.587f + tint.z * 0.114f;
            bool neutralDark = (max - min) <= (8f / 255f) && luma < 0.55f;
            if (!neutralDark)
                return;

            if (clone.HasProperty("g_flSurfaceInstanceTintMode"))
                clone.SetFloat("g_flSurfaceInstanceTintMode", 1f);
            if (clone.HasProperty("g_flInstanceTintDarkAmountScale"))
                clone.SetFloat("g_flInstanceTintDarkAmountScale", 1f);
            if (clone.HasProperty("g_flTintStrength"))
                clone.SetFloat("g_flTintStrength", 1f);
            if (IsInfernoTuscanScaffoldingDarkTint(clone))
            {
                if (clone.HasProperty("g_flModelTintAmount"))
                    clone.SetFloat("g_flModelTintAmount", 0.70f);
                if (clone.HasProperty("g_flTintStrength"))
                    clone.SetFloat("g_flTintStrength", 0.95f);
            }
        }

        private static void ApplyInfernoMultiplyDecalTintDefaults(Material clone)
        {
            if (clone == null || clone.shader == null ||
                !string.Equals(clone.shader.name, "S2Source/cs2_decal", StringComparison.Ordinal))
                return;

            if (clone.name.IndexOf("materials_de_inferno_decals_", StringComparison.OrdinalIgnoreCase) < 0
                || clone.name.IndexOf("_tint_", StringComparison.OrdinalIgnoreCase) < 0)
                return;

            if (clone.HasProperty("_DecalBlendMode") && clone.GetFloat("_DecalBlendMode") < 1.5f)
                return;

            if (clone.HasProperty(AllowInstanceTintID))
                clone.SetFloat(AllowInstanceTintID, 0f);
            if (clone.HasProperty(AllowInstanceTintAltID))
                clone.SetFloat(AllowInstanceTintAltID, 0f);
        }

        private static bool IsInfernoTuscanScaffoldingDarkTint(Material baseMat, string tintHex)
        {
            if (baseMat == null || string.IsNullOrEmpty(tintHex))
                return false;

            return tintHex.StartsWith("4C4C4C", StringComparison.OrdinalIgnoreCase)
                && baseMat.name.IndexOf("models_de_inferno_scaffoldings_01_tuscan_scaffolding",
                    StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsInfernoTuscanScaffoldingDarkTint(Material clone)
        {
            return clone != null
                && clone.name.IndexOf("models_de_inferno_scaffoldings_01_tuscan_scaffolding_tint_4C4C4C",
                    StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static Material ResolveUntintedMaterial(Material mat)
        {
            if (mat == null) return null;
            string path = AssetDatabase.GetAssetPath(mat).Replace('\\', '/');
            if (string.IsNullOrEmpty(path) || path.IndexOf("/_Tinted/", StringComparison.OrdinalIgnoreCase) < 0)
                return mat;

            int marker = mat.name.LastIndexOf("_tint_", StringComparison.OrdinalIgnoreCase);
            if (marker <= 0) return mat;

            string baseName = mat.name.Substring(0, marker);
            string tintedDir = Path.GetDirectoryName(path).Replace('\\', '/');
            string parentDir = Path.GetDirectoryName(tintedDir).Replace('\\', '/');
            string basePath = parentDir + "/" + baseName + ".mat";
            var source = AssetDatabase.LoadAssetAtPath<Material>(basePath);
            return source != null ? source : mat;
        }

        private static void RefreshTintedMaterialFromBase(Material clone, Material baseMat)
        {
            if (clone == null || baseMat == null) return;
            clone.shader = baseMat.shader;
            clone.CopyPropertiesFromMaterial(baseMat);
            clone.renderQueue = baseMat.renderQueue;
            string renderType = baseMat.GetTag("RenderType", false, "");
            if (!string.IsNullOrEmpty(renderType))
                clone.SetOverrideTag("RenderType", renderType);
            clone.enableInstancing = baseMat.enableInstancing;
            clone.doubleSidedGI = baseMat.doubleSidedGI;
            clone.globalIlluminationFlags = baseMat.globalIlluminationFlags;

            var shader = baseMat.shader;
            if (shader == null) return;
            int propCount = shader.GetPropertyCount();
            for (int i = 0; i < propCount; i++)
            {
                string prop = shader.GetPropertyName(i);
                switch (shader.GetPropertyType(i))
                {
                    case ShaderPropertyType.Texture:
                        clone.SetTexture(prop, baseMat.GetTexture(prop));
                        clone.SetTextureScale(prop, baseMat.GetTextureScale(prop));
                        clone.SetTextureOffset(prop, baseMat.GetTextureOffset(prop));
                        break;
                    case ShaderPropertyType.Color:
                        clone.SetColor(prop, baseMat.GetColor(prop));
                        break;
                    case ShaderPropertyType.Vector:
                        clone.SetVector(prop, baseMat.GetVector(prop));
                        break;
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        clone.SetFloat(prop, baseMat.GetFloat(prop));
                        break;
                }
            }
        }

        private static Vector4 NormaliseTint(object raw)
        {
            // Adenex normalises: scalar -> [s,s,s,1], 3-list -> [r,g,b,1], 4-list -> [r,g,b,a].
            if (raw is double d) { float f = (float)d; return new Vector4(f, f, f, 1f); }
            if (raw is long l)   { float f = l;        return new Vector4(f, f, f, 1f); }
            if (raw is IList<object> arr && arr.Count >= 3)
            {
                float r = ToFloat(arr[0]);
                float g = ToFloat(arr[1]);
                float b = ToFloat(arr[2]);
                float a = arr.Count >= 4 ? ToFloat(arr[3]) : 1f;
                return new Vector4(r, g, b, a);
            }
            return new Vector4(1f, 1f, 1f, 1f);
        }

        // ----------------------------------------------------------------
        //  Skydome destroy rule (Script6:2366-2369). Keep CS2 effects
        //  meshes now: Inferno's visible clouds and sun disc are authored
        //  as skybox_models using materials/effects/*.
        // ----------------------------------------------------------------
        private static bool IsEffectsOrSkydome(IDictionary<string, object> mesh,
                                               Dictionary<string, Material> materialLookup)
        {
            var refs = AsList(mesh, "material");
            if (refs == null) return false;
            foreach (var v in refs)
            {
                if (!(v is string s) || string.IsNullOrEmpty(s)) continue;
                if (s.IndexOf("skydome", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        // ----------------------------------------------------------------
        //  Coordinate conversion (Adenex Script6:123-127, 1641-1643, 1871)
        //
        //  UE5 left-handed Z-up:  Unreal = (x, -y, z) * scale
        //  Unity right-handed Y-up: project_cs2_light_coord_transform memory
        //     says Source -> Unity = (-Sx, Sz, -Sy) * scale.
        //
        //  We chain the two so the FBX-baked frame (UE convention) matches
        //  per-instance transforms (also UE convention).  The Blender FBX
        //  export uses UE forward/up, so we apply Unity's swap on top.
        // ----------------------------------------------------------------
        private static Vector3 SourceLocationToUnity(IList<float> origin, float scale)
        {
            // Source 2 -> Unity per project_cs2_light_coord_transform.md
            // and Adenex's S2_MapsTool_FULL_DOCUMENTATION.md:
            //   Source 2 (right-hand, Z-up): X=forward, Y=left, Z=up
            //   Unity    (left-hand,  Y-up): X=right,   Y=up,   Z=forward
            //   Unity = (-Sx, Sz, -Sy) * scale
            return new Vector3(-origin[0] * scale,
                                origin[2] * scale,
                               -origin[1] * scale);
        }

        // vwnod path: UE Rotator(angles[0], -angles[1], -angles[2])
        // pitch=angles[0], yaw=-angles[1], roll=-angles[2]
        private static Quaternion VwnodAnglesToUnity(IList<float> angles)
            => Quaternion.Euler(angles[0], -angles[1], -angles[2]);

        // entity path: Source body angles [pitch,yaw,roll] through the map
        // transform Unity=(-Sx,Sz,-Sy). Yaw must rotate around Unity Y, not
        // Unity Z; otherwise flat shop-front glass panes roll in place.
        private static Quaternion EntityAnglesToUnity(IList<float> angles)
            => Quaternion.Euler(-angles[0], 270f - angles[1], -angles[2]);

        private static Quaternion EntityAnglesToUnity(IList<float> angles, string meshName)
        {
            return NeedsInfernoShopFrontGlassYawFix(meshName)
                ? Quaternion.Euler(0f, 90f, 0f)
                : EntityAnglesToUnity(angles);
        }

        private static bool NeedsInfernoShopFrontGlassYawFix(string meshName)
        {
            if (string.IsNullOrEmpty(meshName))
                return false;

            return meshName.IndexOf("inferno_shop_front_", StringComparison.OrdinalIgnoreCase) >= 0
                && meshName.IndexOf("_glass_", StringComparison.OrdinalIgnoreCase) >= 0
                && meshName.IndexOf("breakable", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Directional light path. CS2 angles = [pitch, yaw, roll] describe
        // the sun's look direction.  With our world transform `(-Sx, Sz, -Sy)`,
        // a Source forward (cos Y, sin Y, 0) becomes Unity (-cos Y, 0, -sin Y).
        // Solving for Unity Euler that produces the same forward gives:
        //     X (pitch) = source pitch
        //     Y (yaw)   = 270 - source yaw
        //     Z (roll)  = -source roll
        // CS2 also exposes an optional `pitch` keyvalue that overrides
        // angles[0] for sun direction (legacy Source convention).
        private static Quaternion DirectionalAnglesToUnity(IList<float> angles, float pitchOverride)
        {
            float pitch = !float.IsNaN(pitchOverride) ? pitchOverride : angles[0];
            float yaw   = angles[1];
            float roll  = angles[2];
            return Quaternion.Euler(pitch, 270f - yaw, -roll);
        }

        private static List<float> DefaultSunAngles(IDictionary<string, object> ent)
        {
            float pitch = (float)AsDouble(ent, "pitch", -45.0);
            return new List<float> { pitch, 315f, 0f };
        }

        // ----------------------------------------------------------------
        //  Filesystem helpers
        // ----------------------------------------------------------------
        private sealed class FbxSyncResult
        {
            public int Copied;
            public int Reused;
            public int Removed;
            public int PropSources;
            public bool HasChanges => Copied > 0 || Removed > 0;
        }

        private static FbxSyncResult SyncFbxAssets(
            string worldSrcDir,
            IDictionary<string, object> models,
            string assetDirRelative)
        {
            string projectRoot = Directory.GetParent(Application.dataPath).FullName;
            string absDest = Path.Combine(projectRoot, assetDirRelative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(absDest);

            var result = new FbxSyncResult();
            var desired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string fbx in Directory.GetFiles(worldSrcDir, "*.fbx"))
                desired[Path.GetFileName(fbx)] = fbx;

            // Prop FBXes live beside the source vmdl tree rather than in the
            // map's fbx folder. Fold both source sets together before stale
            // cleanup so unchanged prop assets and their Unity metas survive.
            foreach (var category in new[] { "map_props_models", "skybox_props_models" })
            {
                var list = AsList(models, category);
                if (list == null) continue;
                foreach (var raw in list)
                {
                    if (!(raw is IDictionary<string, object> model)) continue;
                    string fbxPath = AsString(model, "fbx_path", null);
                    if (string.IsNullOrEmpty(fbxPath)) continue;
                    if (!File.Exists(fbxPath))
                    {
                        S2Log.Warning($"[S2 Bridge] Prop FBX missing on disk: {fbxPath}");
                        continue;
                    }
                    desired[Path.GetFileName(fbxPath)] = fbxPath;
                    result.PropSources++;
                }
            }

            foreach (string stale in Directory.GetFiles(absDest, "*.fbx"))
            {
                if (desired.ContainsKey(Path.GetFileName(stale))) continue;
                File.Delete(stale);
                string staleMeta = stale + ".meta";
                if (File.Exists(staleMeta)) File.Delete(staleMeta);
                result.Removed++;
            }
            foreach (string staleMeta in Directory.GetFiles(absDest, "*.fbx.meta"))
            {
                string fbxName = Path.GetFileNameWithoutExtension(staleMeta);
                if (!desired.ContainsKey(fbxName)) File.Delete(staleMeta);
            }

            foreach (var pair in desired)
            {
                string src = pair.Value;
                string dst = Path.Combine(absDest, pair.Key);
                if (FbxFilesMatch(src, dst))
                {
                    result.Reused++;
                    continue;
                }
                File.Copy(src, dst, overwrite: true);
                File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(src));
                result.Copied++;
            }
            return result;
        }

        private static bool FbxFilesMatch(string source, string destination)
        {
            if (!File.Exists(destination)) return false;
            var src = new FileInfo(source);
            var dst = new FileInfo(destination);
            return src.Length == dst.Length && src.LastWriteTimeUtc == dst.LastWriteTimeUtc;
        }

        private static void EnsureAssetFolder(string assetPath)
        {
            if (AssetDatabase.IsValidFolder(assetPath)) return;
            string parent = Path.GetDirectoryName(assetPath).Replace('\\', '/');
            string leaf = Path.GetFileName(assetPath);
            if (!AssetDatabase.IsValidFolder(parent)) EnsureAssetFolder(parent);
            AssetDatabase.CreateFolder(parent, leaf);
        }

        private static string SanitizeAssetSegment(string s)
        {
            var bad = Path.GetInvalidFileNameChars();
            var arr = s.ToCharArray();
            for (int i = 0; i < arr.Length; i++) if (Array.IndexOf(bad, arr[i]) >= 0) arr[i] = '_';
            return new string(arr);
        }

        private static string GetCommandLineArg(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return null;
        }

        private static float GetCommandLineFloat(string name, float fallback)
        {
            string value = GetCommandLineArg(name);
            if (string.IsNullOrEmpty(value))
                return fallback;
            return float.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float parsed)
                ? parsed
                : fallback;
        }

        private static Transform GetOrCreateCategoryRoot(string category, Transform sceneRoot,
                                                         Dictionary<string, Transform> cache)
        {
            string label = category switch
            {
                "skybox"        => "Skybox",
                "skybox_props"  => "SkyboxProps",
                "map_props"     => "Props",
                _               => "World",
            };
            if (cache.TryGetValue(label, out var existing)) return existing;
            var go = new GameObject(label);
            go.transform.SetParent(sceneRoot, false);
            cache[label] = go.transform;
            return go.transform;
        }

        // ----------------------------------------------------------------
        //  Dynamic-typed dict helpers (MiniJson returns object trees)
        // ----------------------------------------------------------------
        private static bool HasTransform(IDictionary<string, object> mesh)
        {
            var v = AsList(mesh, "vwnod_transform");
            if (v != null && v.Count > 0) return true;
            var e = AsList(mesh, "entity_transform");
            if (e != null && e.Count > 0) return true;
            return false;
        }

        private static IList<object> GetMeshEntries(IDictionary<string, object> model)
        {
            var meshData = AsList(model, "mesh_data");
            if (meshData != null && meshData.Count > 0) return meshData;
            return AsList(model, "parsed_data");
        }

        private static void RemoveExistingMapRoots(string mapName)
        {
            if (string.IsNullOrEmpty(mapName)) return;

            var activeScene = EditorSceneManager.GetActiveScene();
            foreach (var root in activeScene.GetRootGameObjects())
            {
                if (!string.Equals(root.name, mapName, StringComparison.OrdinalIgnoreCase))
                    continue;
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private static bool HasAnyMeshData(IDictionary<string, object> models)
        {
            if (models == null) return false;
            foreach (var category in new[] { "map_models", "skybox_models", "map_props_models", "skybox_props_models" })
            {
                var list = AsList(models, category);
                if (list == null) continue;
                foreach (var raw in list)
                {
                    if (!(raw is IDictionary<string, object> model)) continue;
                    var meshData = AsList(model, "mesh_data");
                    if (meshData != null && meshData.Count > 0) return true;
                }
            }
            return false;
        }

        private static string ResolveMeshName(IDictionary<string, object> model,
                                              IDictionary<string, object> mesh)
        {
            return MeshNameCandidates(model, mesh).FirstOrDefault();
        }

        private static IEnumerable<string> MeshNameCandidates(IDictionary<string, object> model,
                                                              IDictionary<string, object> mesh)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<string>();
            void Push(string value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                value = Path.GetFileNameWithoutExtension(value.Trim());
                if (!string.IsNullOrEmpty(value) && seen.Add(value))
                    candidates.Add(value);
            }

            Push(AsString(mesh, "name", null));
            Push(AsString(mesh, "mesh_name", null));
            Push(AsString(mesh, "fbx_name", null));

            string hex = AsString(model, "hex", null);
            int drawcall = AsInt(mesh, "drawcall_index", -1);
            if (!string.IsNullOrEmpty(hex) && drawcall >= 0)
            {
                string baseName = ModelBaseName(model);
                string vmdl = AsString(model, "vmdl_c_path", "");
                bool entityLocal = vmdl.IndexOf("/entities/", StringComparison.OrdinalIgnoreCase) >= 0
                                || vmdl.IndexOf("\\entities\\", StringComparison.OrdinalIgnoreCase) >= 0;

                if (entityLocal && !string.IsNullOrEmpty(baseName))
                    Push($"{baseName}_{hex}_{drawcall}");

                Push($"agg_{hex}_{drawcall}");

                if (!entityLocal && !string.IsNullOrEmpty(baseName))
                    Push($"{baseName}_{hex}_{drawcall}");
            }

            return candidates;
        }

        private static string ModelBaseName(IDictionary<string, object> model)
        {
            string vmdl = AsString(model, "vmdl_c_path", "");
            if (string.IsNullOrEmpty(vmdl)) return "";
            string file = Path.GetFileName(vmdl.Replace('\\', '/'));
            if (file.EndsWith(".vmdl_c", StringComparison.OrdinalIgnoreCase))
                return file.Substring(0, file.Length - ".vmdl_c".Length);
            return Path.GetFileNameWithoutExtension(file);
        }

        private static IList<object> AsList(IDictionary<string, object> d, string key)
            => (d != null && d.TryGetValue(key, out var v)) ? v as IList<object> : null;

        private static List<float> AsFloatVec(IDictionary<string, object> d, string key)
        {
            if (d == null || !d.TryGetValue(key, out var raw) || raw == null) return null;

            // Adenex's entity_data.json writes some vectors as a list (color),
            // others as a space-separated string ("x y z" — origin/angles/scales).
            // Accept both shapes so a single helper handles every entity field.
            if (raw is IList<object> lst)
            {
                var f = new List<float>(lst.Count);
                foreach (var x in lst) f.Add(ToFloat(x));
                return f;
            }
            if (raw is string s && !string.IsNullOrEmpty(s))
            {
                var parts = s.Split(new[] { ' ', '\t', ',' }, StringSplitOptions.RemoveEmptyEntries);
                var f = new List<float>(parts.Length);
                foreach (var p in parts)
                {
                    if (float.TryParse(p, System.Globalization.NumberStyles.Float,
                                       System.Globalization.CultureInfo.InvariantCulture, out var v))
                        f.Add(v);
                    else
                        return null;
                }
                return f;
            }
            return null;
        }

        private static string AsString(IDictionary<string, object> d, string key, string fallback)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return fallback;
            return v.ToString();
        }

        private static double AsDouble(IDictionary<string, object> d, string key, double fallback)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return fallback;
            try { return Convert.ToDouble(v); } catch { return fallback; }
        }

        private static int AsInt(IDictionary<string, object> d, string key, int fallback)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return fallback;
            try { return Convert.ToInt32(v); } catch { return fallback; }
        }

        private static float ToFloat(object o)
        {
            if (o == null) return 0f;
            try { return (float)Convert.ToDouble(o); } catch { return 0f; }
        }

        private static float? TryGetFloat(IDictionary<string, object> d, string key)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return null;
            try { return (float)Convert.ToDouble(v); } catch { return null; }
        }

        private static bool IsRoughly255(object o)
        {
            try { return Math.Abs(Convert.ToDouble(o) - 255.0) < 0.5; } catch { return false; }
        }
    }
}
