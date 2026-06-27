using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace S2Bridge
{
    /// <summary>
    /// Reset every cs2_envblend .mat in the project to NEUTRAL Adenex
    /// defaults. Recovery utility for the 2026-05-16 universal-force-write
    /// mistake: previous version of this file mass-applied one user's
    /// per-material tuning (Softness 0.641 / Sharpness 0.56/0.31 etc.)
    /// across every envblend material, clobbering VMAT-driven variation.
    /// Neutral defaults let CS2's per-VMAT color correction + blend params
    /// drive the look, matching Adenex's per-material philosophy.
    ///
    /// Per-material Inspector tuning (e.g. agg_56b4b0_0's gravel_blend
    /// values documented in [[project_cs2_inferno_envblend_working_values]])
    /// MUST be re-applied manually after running this if desired.
    ///
    /// Surgical - only touches the 5 Adenex global tuning params; leaves
    /// VMAT-authored data (HeightMapScale, ZeroPoint, color correction,
    /// tints) alone.
    /// </summary>
    internal static class S2EnvBlendApplyDefaults
    {
        private const string EnvBlendShaderName = "S2Source/cs2_envblend";

        // Mass-apply only touches universal params, plus the current
        // project import baseline for HeightBlendContrast and the current
        // master-material sharpness fallback. VMAT-authored Scale/ZeroPoint/
        // VertexPower/VertexChannel/FlipLayers values remain untouched.
        private static readonly (string prop, float value)[] NeutralDefaults =
        {
            ("g_flHeightBlendContrast", 0.8f),
            ("g_flLayer1BlendSharpness", 2.5f),
            ("g_flLayer2BlendSharpness", 2.5f),
            ("g_flAOStrength",           1.0f),
            ("g_flTintColorPower",       1.4f),
            ("g_flTintColorSaturation",  0.5f),
            ("g_bInvertHeightBlend",     0.0f),
        };

        // Temporary MenuItem 2026-05-16 — for quick verification of Adenex
        // default values without a full map re-import. Remove after testing.
        [MenuItem("Tools/Apply Adenex Envblend Defaults (temp)")]
        public static void ApplyToAllEnvblendMaterials()
        {
            string[] guids = AssetDatabase.FindAssets("t:Material");
            var touched = new List<string>();
            int skipped = 0;

            try
            {
                AssetDatabase.StartAssetEditing();
                for (int i = 0; i < guids.Length; i++)
                {
                    string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                    if (i % 25 == 0)
                    {
                        EditorUtility.DisplayProgressBar(
                            "S2 Bridge",
                            "Scanning " + path,
                            (float)i / guids.Length);
                    }

                    var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                    if (mat == null || mat.shader == null) continue;
                    if (mat.shader.name != EnvBlendShaderName) { skipped++; continue; }

                    bool changed = false;
                    foreach (var (prop, value) in NeutralDefaults)
                    {
                        if (!mat.HasProperty(prop)) continue;
                        if (Mathf.Approximately(mat.GetFloat(prop), value)) continue;
                        mat.SetFloat(prop, value);
                        changed = true;
                    }

                    if (changed)
                    {
                        EditorUtility.SetDirty(mat);
                        touched.Add(path);
                    }
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
                EditorUtility.ClearProgressBar();
                AssetDatabase.SaveAssets();
            }

            string summary = "Envblend defaults applied:\n"
                + touched.Count + " materials updated\n"
                + skipped + " non-envblend materials skipped\n"
                + (guids.Length - touched.Count - skipped) + " envblend materials already current";
            UnityEngine.Debug.Log("[S2 Bridge] " + summary);
            EditorUtility.DisplayDialog("S2 Bridge", summary, "OK");
        }
    }
}
