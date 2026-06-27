using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace S2Bridge
{
    // Surgical rebuild of a corrupted per-map Volume Profile asset. Direct
    // manipulation of the asset file - no scene GameObject creation, no
    // RenderSettings.fog poking. Use after stray script edits left the
    // profile with dead {fileID: 0} component placeholders.
    internal static class S2RebuildVolume
    {
        [InitializeOnLoadMethod]
        private static void ScheduleActiveProfileRepair()
        {
            EditorApplication.delayCall += RepairActiveProfileIfNeeded;
        }

        private static void RepairActiveProfileIfNeeded()
        {
            string sceneName = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(sceneName))
                return;

            string profilePath = $"Assets/CSGO/Maps/{sceneName}/Lighting/{sceneName}_volume.asset";
            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(profilePath);
            if (profile == null || !ProfileNeedsRepair(profile))
                return;

            RebuildProfile(profile, profilePath, out int destroyedAlive, out int clearedDead);
            int volumesFixed = RepointSceneVolumes(profile);
            int camsFixed = EnableCameraPostProcessing();

            var scene = SceneManager.GetActiveScene();
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);

            S2Log.Info($"[S2 Bridge] Repaired corrupted volume profile '{profilePath}' " +
                       $"(alive destroyed={destroyedAlive}, dead cleared={clearedDead}, " +
                       $"volumes fixed={volumesFixed}, cameras fixed={camsFixed}).");
        }

        // MenuItem removed 2026-05-16 — invoke from code if needed.
        public static void RebuildProfileOnly()
        {
            string sceneName = SceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(sceneName))
            {
                EditorUtility.DisplayDialog("S2 Bridge", "Open the inferno scene first.", "OK");
                return;
            }

            string profilePath = $"Assets/CSGO/Maps/{sceneName}/Lighting/{sceneName}_volume.asset";
            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(profilePath);
            if (profile == null)
            {
                EditorUtility.DisplayDialog("S2 Bridge",
                    $"Volume profile not found at:\n{profilePath}", "OK");
                return;
            }

            RebuildProfile(profile, profilePath, out int destroyedAlive, out int clearedDead);

            EditorUtility.DisplayDialog("S2 Bridge",
                $"Profile '{profilePath}' rebuilt.\n" +
                $"  alive components destroyed: {destroyedAlive}\n" +
                $"  dead (null) references cleared: {clearedDead}\n" +
                $"  fresh components added: 4 (Tonemapping/ACES, ColorAdjustments, Bloom, Vignette)\n\n" +
                "If the scene still looks raw, run the cleanup menu next " +
                "to consolidate the duplicate PostProcessing_Volume GameObjects.",
                "OK");
        }

        private static bool ProfileNeedsRepair(VolumeProfile profile)
        {
            if (profile.components == null || profile.components.Count == 0)
                return true;
            foreach (var component in profile.components)
            {
                if (component == null)
                    return true;
            }
            return false;
        }

        private static void RebuildProfile(VolumeProfile profile, string profilePath,
            out int destroyedAlive, out int clearedDead)
        {
            // Wipe all components - alive AND dead (null) references. Doing
            // it manually (not via Remove) so dead fileID=0 entries don't
            // throw NullReferenceException.
            destroyedAlive = 0;
            clearedDead = 0;
            var snapshot = profile.components.ToArray();
            foreach (var c in snapshot)
            {
                if (c == null) { clearedDead++; continue; }
                Object.DestroyImmediate(c, allowDestroyingAssets: true);
                destroyedAlive++;
            }
            profile.components.Clear();

            var tone = AddPersistentVolumeComponent<Tonemapping>(profile);
            tone.mode.Override(TonemappingMode.ACES);

            var color = AddPersistentVolumeComponent<ColorAdjustments>(profile);
            color.postExposure.Override(0.3f);
            color.contrast.Override(8f);
            color.saturation.Override(5f);

            var bloom = AddPersistentVolumeComponent<Bloom>(profile);
            bloom.intensity.Override(0.5f);
            bloom.threshold.Override(1.1f);
            bloom.scatter.Override(0.7f);

            var vignette = AddPersistentVolumeComponent<Vignette>(profile);
            vignette.intensity.Override(0.18f);
            vignette.smoothness.Override(0.4f);

            EditorUtility.SetDirty(profile);
            AssetDatabase.SaveAssets();
            AssetDatabase.ImportAsset(profilePath, ImportAssetOptions.ForceUpdate);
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

        private static int RepointSceneVolumes(VolumeProfile profile)
        {
            int fixedCount = 0;
            foreach (var volume in Object.FindObjectsByType<Volume>())
            {
                if (volume == null || volume.gameObject.name != "PostProcessing_Volume")
                    continue;
                if (volume.sharedProfile != profile)
                {
                    volume.sharedProfile = profile;
                    fixedCount++;
                }
                volume.isGlobal = true;
                volume.priority = 1;
                volume.weight = 1;
                EditorUtility.SetDirty(volume);
            }
            return fixedCount;
        }

        private static int EnableCameraPostProcessing()
        {
            int camsFixed = 0;
            foreach (var cam in Object.FindObjectsByType<Camera>())
            {
                var addData = cam.GetUniversalAdditionalCameraData();
                if (addData != null && !addData.renderPostProcessing)
                {
                    addData.renderPostProcessing = true;
                    EditorUtility.SetDirty(cam);
                    camsFixed++;
                }
            }
            return camsFixed;
        }

        // Removes extra PostProcessing_Volume GameObjects from the active
        // scene, leaving exactly one Global Volume pointing at the per-map
        // profile. Fixes the stacking caused by re-running the import or
        // earlier broken rebuild menu.
        // MenuItem removed 2026-05-16 — invoke from code if needed.
        public static void CleanupVolumes()
        {
            string sceneName = SceneManager.GetActiveScene().name;
            string profilePath = $"Assets/CSGO/Maps/{sceneName}/Lighting/{sceneName}_volume.asset";
            var targetProfile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(profilePath);
            if (targetProfile == null)
            {
                EditorUtility.DisplayDialog("S2 Bridge",
                    $"Target profile not found at:\n{profilePath}", "OK");
                return;
            }

            var volumes = Object.FindObjectsByType<Volume>();
            int destroyed = 0;
            Volume keeper = null;
            foreach (var v in volumes)
            {
                if (v == null) continue;
                if (v.gameObject.name != "PostProcessing_Volume") continue;
                if (keeper == null)
                {
                    keeper = v;
                    keeper.sharedProfile = targetProfile;
                    keeper.isGlobal = true;
                    keeper.priority = 1;
                    keeper.weight = 1;
                    EditorUtility.SetDirty(keeper);
                }
                else
                {
                    Object.DestroyImmediate(v.gameObject);
                    destroyed++;
                }
            }

            // Make sure all cameras have post-processing enabled - the URP
            // Volume framework is silent if the camera doesn't opt in.
            int camsFixed = EnableCameraPostProcessing();

            EditorUtility.DisplayDialog("S2 Bridge",
                $"Kept one PostProcessing_Volume, destroyed {destroyed} duplicates.\n" +
                $"Cameras with post-processing newly enabled: {camsFixed}\n\n" +
                $"Keeper points to: {profilePath}\n" +
                "Save the scene to persist.",
                "OK");
        }
    }
}
