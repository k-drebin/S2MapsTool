// Bulk wind enable/disable for cs2_foliage materials.
//
// The shader keyword F_ENABLE_WIND is per-material; flipping wind off
// across an entire imported map otherwise means clicking through every
// foliage material in the inspector. These menu items walk every loaded
// material that uses S2Source/cs2_foliage and toggle the keyword in one
// shot, then re-save them so the change persists.
//
// Invoked from the Misc tab of the S2 Bridge window. The standalone
// [MenuItem] entries were removed in v1.0 — everything is in one window now.

using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace S2Bridge
{
    public static class S2FoliageWindToggle
    {
        private const string FoliageShaderName = "S2Source/cs2_foliage";
        private const string Keyword           = "F_ENABLE_WIND";
        private const string ToggleProperty    = "g_bEnableWind";

        public static void EnableAll()  => SetWindAll(true);
        public static void DisableAll() => SetWindAll(false);

        private static void SetWindAll(bool enable)
        {
            var matched = new List<Material>();
            // FindAssets covers project assets only — that's what we want
            // (skip runtime-only materials).
            foreach (string guid in AssetDatabase.FindAssets("t:Material"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (mat == null || mat.shader == null) continue;
                if (mat.shader.name != FoliageShaderName) continue;

                if (mat.HasProperty(ToggleProperty))
                    mat.SetFloat(ToggleProperty, enable ? 1f : 0f);
                if (enable) mat.EnableKeyword(Keyword);
                else        mat.DisableKeyword(Keyword);

                EditorUtility.SetDirty(mat);
                matched.Add(mat);
            }

            AssetDatabase.SaveAssets();
            S2Log.Info($"[S2 Foliage Wind] {(enable ? "Enabled" : "Disabled")} wind on " +
                      $"{matched.Count} cs2_foliage material(s).");
        }
    }
}
