using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace S2Bridge
{
    internal static class S2RebuildMaterials
    {
        public static void RebuildLast() => RebuildFromMapDir(null);

        // mapDir = full path to <decompiled_root>/maps/<map_name>/, same as
        // what ImportFromMapDir takes. Derives mapName (basename) and
        // decompiledRoot (../..) the same way the import flow does.
        public static void RebuildFromMapDir(string mapDir)
        {
            // Loud entry log — if this line never appears in Console after a
            // button click, the click handler isn't firing (likely a compile
            // error blocking the assembly). Use UnityEngine.Debug directly so
            // it lands in Console regardless of S2Log file-logging state.
            UnityEngine.Debug.Log("[S2 Bridge] Rebuild Materials button fired. mapDir=" + (mapDir ?? "<null>"));

            if (string.IsNullOrEmpty(mapDir) || !Directory.Exists(mapDir))
            {
                // Fallback: try the single map folder under Assets/CSGO/Maps/
                // and pair it with the prefs-stored decompiled root.
                string root = EditorPrefs.GetString("S2Bridge.DecompiledRoot", "");
                string mapsRoot = "Assets/CSGO/Maps";
                if (AssetDatabase.IsValidFolder(mapsRoot)
                    && !string.IsNullOrEmpty(root) && Directory.Exists(root))
                {
                    var sub = AssetDatabase.GetSubFolders(mapsRoot);
                    if (sub != null && sub.Length == 1)
                    {
                        string n = Path.GetFileName(sub[0]);
                        string candidate = Path.Combine(root, "maps", n);
                        if (Directory.Exists(candidate)) mapDir = candidate;
                    }
                }
            }

            if (string.IsNullOrEmpty(mapDir) || !Directory.Exists(mapDir))
            {
                EditorUtility.DisplayDialog("S2 Bridge",
                    "Couldn't determine which map to rebuild. Pick a map in the Map tab dropdown first, then click Rebuild Materials.",
                    "OK");
                return;
            }

            string mapName = Path.GetFileName(mapDir.TrimEnd(Path.DirectorySeparatorChar, '/'));
            string decompiledRoot = Path.GetFullPath(Path.Combine(mapDir, "..", ".."));
            string entitiesJson = Path.Combine(mapDir, mapName + "_entity_data.json");
            string materialsJson = Path.Combine(mapDir, mapName + "_materials.json");
            if (!File.Exists(materialsJson))
            {
                EditorUtility.DisplayDialog("S2 Bridge",
                    "Materials JSON missing: " + materialsJson,
                    "OK");
                return;
            }

            try
            {
                EditorUtility.DisplayProgressBar("S2 Bridge", "Loading materials JSON...", 0.05f);
                var matBlock = S2BridgeImporter.LoadJsonAsDictPublic(materialsJson);
                if (matBlock == null)
                {
                    S2Log.Error("[S2 Bridge] Failed to parse materials JSON.");
                    return;
                }

                string mapAssetFolder = "Assets/CSGO/Maps/" + mapName;
                EditorUtility.DisplayProgressBar("S2 Bridge", "Rebuilding materials...", 0.30f);
                var lookup = S2MaterialBuilderV2.BuildMaterials(matBlock, decompiledRoot, mapAssetFolder);

                // Reapply skybox + ambient + fog + volume so lighting matches
                // the dust2 baseline. Without this the rebuilt materials sit
                // under whatever stale environment was last set.
                if (File.Exists(entitiesJson))
                {
                    EditorUtility.DisplayProgressBar("S2 Bridge", "Reapplying skybox + lighting...", 0.70f);
                    var entities = S2BridgeImporter.LoadJsonAsListPublic(entitiesJson);
                    if (entities != null)
                    {
                        bool skyApplied = S2BridgeImporter.ApplySkyboxFromEnvSkyPublic(
                            entities, matBlock, decompiledRoot, mapAssetFolder);
                        Scene scene = EditorSceneManager.GetActiveScene();
                        Transform sceneRoot = null;
                        foreach (var rootGo in scene.GetRootGameObjects())
                        {
                            if (rootGo.name == mapName) { sceneRoot = rootGo.transform; break; }
                        }
                        S2BridgeImporter.SetupRenderEnvironmentPublic(
                            sceneRoot, skyApplied, mapAssetFolder, mapName, entities);
                        S2BridgeImporter.ApplyMapLightIntensityOverridesPublic(sceneRoot, mapName);
                    }
                }

                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                UnityEngine.Debug.Log("[S2 Bridge] Rebuild done: "
                    + lookup.Count + " materials, mapDir=" + mapDir);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }
    }
}
