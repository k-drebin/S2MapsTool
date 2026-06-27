using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace S2Bridge
{
    [InitializeOnLoad]
    internal static class S2GameSunMigration
    {
        private const string MigrationVersion = "v1";
        private static bool s_IsRunning;

        private sealed class MigrationAudit
        {
            public int ScenesScanned;
            public int ScenesChanged;
            public int GeneratedSunsRemoved;
            public int GameSunsAssigned;
            public int Errors;
        }

        static S2GameSunMigration()
        {
            EditorApplication.delayCall += RunPendingMigration;
        }
        private static void RunPendingMigration()
        {
            if (EditorPrefs.GetBool(GetMigrationKey(), false) || s_IsRunning)
                return;

            if (EditorApplication.isCompiling || EditorApplication.isUpdating ||
                EditorApplication.isPlayingOrWillChangePlaymode || Lightmapping.isRunning)
            {
                EditorApplication.delayCall += RunPendingMigration;
                return;
            }

            var audit = ApplyToAllMapScenes();
            if (audit.Errors == 0)
                EditorPrefs.SetBool(GetMigrationKey(), true);
        }

        private static string GetMigrationKey()
            => $"S2Bridge.GameSunMigration.{MigrationVersion}.{PlayerSettings.productGUID}";

        private static MigrationAudit ApplyToAllMapScenes()
        {
            var audit = new MigrationAudit();
            if (s_IsRunning) return audit;

            s_IsRunning = true;
            Scene originalActiveScene = SceneManager.GetActiveScene();
            try
            {
                string[] sceneGuids = AssetDatabase.FindAssets("t:Scene", new[] { "Assets/CSGO/Maps" });
                Array.Sort(sceneGuids, StringComparer.Ordinal);

                foreach (string guid in sceneGuids)
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(path) ||
                        path.IndexOf("/Scenes/", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    Scene scene = SceneManager.GetSceneByPath(path);
                    bool wasLoaded = scene.IsValid() && scene.isLoaded;
                    bool openedForMigration = false;
                    try
                    {
                        if (!wasLoaded)
                        {
                            scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                            openedForMigration = true;
                        }
                        if (!scene.IsValid() || !scene.isLoaded)
                            continue;

                        audit.ScenesScanned++;
                        EditorSceneManager.SetActiveScene(scene);
                        if (ApplyToScene(scene, audit))
                        {
                            audit.ScenesChanged++;
                            EditorSceneManager.MarkSceneDirty(scene);
                            EditorSceneManager.SaveScene(scene);
                        }
                    }
                    catch (Exception ex)
                    {
                        audit.Errors++;
                        Debug.LogError($"[S2 Bridge] Game sun migration failed for {path}: {ex}");
                    }
                    finally
                    {
                        if (openedForMigration && scene.IsValid() && scene.isLoaded)
                            EditorSceneManager.CloseScene(scene, true);
                    }
                }
            }
            finally
            {
                if (originalActiveScene.IsValid() && originalActiveScene.isLoaded)
                    EditorSceneManager.SetActiveScene(originalActiveScene);
                s_IsRunning = false;
            }

            Debug.Log($"[S2 Bridge] Game sun migration: scanned={audit.ScenesScanned}, " +
                      $"changed={audit.ScenesChanged}, removed={audit.GeneratedSunsRemoved}, " +
                      $"assigned={audit.GameSunsAssigned}, errors={audit.Errors}.");
            return audit;
        }

        private static bool ApplyToScene(Scene scene, MigrationAudit audit)
        {
            GameObject mapRoot = null;
            foreach (var root in scene.GetRootGameObjects())
            {
                if (string.Equals(root.name, scene.name, StringComparison.OrdinalIgnoreCase))
                {
                    mapRoot = root;
                    break;
                }
            }
            if (mapRoot == null) return false;

            Transform lightsRoot = mapRoot.transform.Find("Lights");
            if (lightsRoot == null) return false;

            bool changed = false;
            foreach (var child in lightsRoot.GetComponentsInChildren<Transform>(true))
            {
                if (child != null && child != lightsRoot && child.name == "S2_RealtimeSun")
                {
                    UnityEngine.Object.DestroyImmediate(child.gameObject);
                    audit.GeneratedSunsRemoved++;
                    changed = true;
                }
            }

            Light gameSun = null;
            foreach (var light in lightsRoot.GetComponentsInChildren<Light>(true))
            {
                if (light == null || light.type != LightType.Directional || !IsGameSunName(light.name))
                    continue;

                if (gameSun == null || ScoreGameSun(light) > ScoreGameSun(gameSun))
                    gameSun = light;
            }
            if (gameSun == null) return changed;

            foreach (var light in lightsRoot.GetComponentsInChildren<Light>(true))
            {
                if (light == null || light.type != LightType.Directional || light == gameSun)
                    continue;
                if (light.enabled)
                {
                    light.enabled = false;
                    EditorUtility.SetDirty(light);
                    changed = true;
                }
            }

            if (!gameSun.enabled)
            {
                gameSun.enabled = true;
                changed = true;
            }
            if (RenderSettings.sun != gameSun)
            {
                RenderSettings.sun = gameSun;
                changed = true;
            }
            if (changed)
            {
                EditorUtility.SetDirty(gameSun);
                audit.GameSunsAssigned++;
            }
            return changed;
        }

        private static bool IsGameSunName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.StartsWith("sky__", StringComparison.OrdinalIgnoreCase))
                return false;
            return name.StartsWith("light_environment", StringComparison.OrdinalIgnoreCase)
                   || name.StartsWith("light_directional", StringComparison.OrdinalIgnoreCase)
                   || name.StartsWith("ent_dota_lightinfo", StringComparison.OrdinalIgnoreCase);
        }

        private static float ScoreGameSun(Light light)
        {
            float score = light.enabled ? 1000f : 0f;
            if (light.name.StartsWith("light_environment", StringComparison.OrdinalIgnoreCase))
                score += 100f;
            return score + Mathf.Max(0f, light.intensity);
        }
    }
}
