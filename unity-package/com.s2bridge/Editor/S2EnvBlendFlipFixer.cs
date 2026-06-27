using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace S2Bridge
{
    // Live one-shot fixers for the layer-ordering bug on csgo_environment_blend
    // materials, no map re-import required. Each menu item walks every
    // cs2_envblend material asset in the project, applies a rule, and saves.
    //
    // Hypothesis under test: VMAT keys g_nVertexColorMode1/2 mark the "primary"
    // layer when set to 2 (undocumented in cstool but empirically consistent
    // across stonefloor07/tile_floor_04/metal_trim_weathered_rust). Materials
    // where either layer is mode 2 need their height blend inverted so the
    // primary shows in unpainted areas.
    internal static class S2EnvBlendFlipFixer
    {
        private const string EnvBlendShader = "S2Source/cs2_envblend";

        // MenuItems removed 2026-05-16 — invoke from code if needed.
        public static void ApplyMode2Invert() => Apply(setInvert: true, setFlip: false);
        public static void ApplyMode2Flip() => Apply(setInvert: false, setFlip: true);
        public static void ResetAll() => Apply(setInvert: false, setFlip: false, reset: true);

        // Color correction is gated behind g_nColorCorrectionMode > 0.5 in the
        // shader. CS2 ships ~all inferno envblends with Mode=0 (dormant data),
        // so the authored Brightness/Contrast/Saturation/Tint values do not
        // apply. Forcing Mode=1 globally made walls/trim go vibrant. This pass
        // is narrower: only floor/ground/tile/soil materials get the activation,
        // which is where the warm Mediterranean cast is supposed to live.
        private static readonly string[] FloorFamilyMarkers =
            { "/ground", "/tile/", "/soil", "/floor", "stonefloor", "tile_floor" };

        // MenuItems removed 2026-05-16 — invoke from code if needed.
        public static void ActivateFloorColorCorrection() => ApplyColorCorrection(setOn: true, floorsOnly: true);
        public static void ActivateAllColorCorrection() => ApplyColorCorrection(setOn: true, floorsOnly: false);
        public static void ResetColorCorrection() => ApplyColorCorrection(setOn: false, floorsOnly: false);

        // Re-read the source <map>_materials.json and push the authored
        // g_vTextureColorTint1/2 (and brightness/contrast/saturation) back
        // into the .mat files. Necessary after the Strip menu was used as a
        // test - it permanently wiped the data on disk. Live, no re-import.
        // MenuItem removed 2026-05-16 — invoke from code if needed.
        public static void RestoreColorCorrectionFromSource()
        {
            var sb = new StringBuilder();
            string sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            string mapName = sceneName;
            string srcJson = $"C:/Users/TUF/Desktop/Decumpile/maps/{mapName}/{mapName}_materials.json";
            if (!System.IO.File.Exists(srcJson))
            {
                EditorUtility.DisplayDialog("S2 Bridge",
                    $"Source materials.json not found:\n{srcJson}", "OK");
                return;
            }
            string raw = System.IO.File.ReadAllText(srcJson);
            var root = MiniJson.Deserialize(raw) as IDictionary<string, object>;
            if (root == null)
            {
                EditorUtility.DisplayDialog("S2 Bridge", "Failed to parse materials.json", "OK");
                return;
            }

            int total = 0, touched = 0;
            foreach (var kv in root)
            {
                string vmatKey = kv.Key;
                if (!(kv.Value is IDictionary<string, object> matData)) continue;
                string shader = matData.TryGetValue("shader", out var s) ? s as string : null;
                if (shader != "csgo_environment_blend") continue;

                // Convert vmat key (e.g. "materials/de_inferno/tile/foo") to
                // the Unity .mat filename the binder uses.
                string flat = vmatKey.Replace('/', '_').Replace('\\', '_');
                string assetPath = $"Assets/CSGO/Maps/{mapName}/Materials/{flat}.mat";
                var mat = AssetDatabase.LoadAssetAtPath<Material>(assetPath);
                if (mat == null) continue;
                total++;

                bool changed = false;
                // Float values
                foreach (string k in new[] {
                    "g_fTextureColorBrightness1", "g_fTextureColorBrightness2",
                    "g_fTextureColorContrast1",   "g_fTextureColorContrast2",
                    "g_fTextureColorSaturation1", "g_fTextureColorSaturation2",
                    "g_flHueShift1", "g_flHueShift2",
                })
                {
                    if (!matData.TryGetValue(k, out var v)) continue;
                    if (!mat.HasProperty(k)) continue;
                    float fv = System.Convert.ToSingle(v);
                    if (mat.GetFloat(k) != fv) { mat.SetFloat(k, fv); changed = true; }
                }
                // Color values
                foreach (string k in new[] { "g_vTextureColorTint1", "g_vTextureColorTint2" })
                {
                    if (!(matData.TryGetValue(k, out var v) && v is IList<object> arr && arr.Count >= 3)) continue;
                    if (!mat.HasProperty(k)) continue;
                    float r = System.Convert.ToSingle(arr[0]);
                    float g = System.Convert.ToSingle(arr[1]);
                    float b = System.Convert.ToSingle(arr[2]);
                    float a = arr.Count >= 4 ? System.Convert.ToSingle(arr[3]) : 1f;
                    var newC = new Color(r, g, b, a);
                    if (mat.GetColor(k) != newC) { mat.SetColor(k, newC); changed = true; }
                }
                if (changed) { EditorUtility.SetDirty(mat); touched++; }
            }
            AssetDatabase.SaveAssets();

            sb.AppendLine($"Source: {srcJson}");
            sb.AppendLine($"envblend mats matched in scene: {total}");
            sb.AppendLine($"materials updated:               {touched}");
            EditorUtility.DisplayDialog("S2 Bridge — Restore From Source", sb.ToString(), "OK");
        }

        // Strip every per-layer color-correction VMAT value back to shader
        // identity defaults (brightness=1, contrast=1, saturation=1, tint=
        // white, hueshift=0, mode=0). Tests the claim that Adenex never
        // applies these values: with Mode=0 the shader already skips them,
        // so this strip should produce no visible change. With Mode=1 forced
        // on, stripping makes the chain a no-op, so the scene goes from
        // "vibrant/dark" back to "raw albedo" - proves the values were the
        // cause.
        // MenuItem removed 2026-05-16 — invoke from code if needed.
        public static void StripColorCorrectionValues()
        {
            var sb = new StringBuilder();
            int total = 0, touched = 0;
            var examples = new List<string>();

            string[] floatKeysToOne = new[]
            {
                "g_fTextureColorBrightness1", "g_fTextureColorBrightness2",
                "g_fTextureColorContrast1",   "g_fTextureColorContrast2",
                "g_fTextureColorSaturation1", "g_fTextureColorSaturation2",
            };
            string[] floatKeysToZero = new[]
            {
                "g_flHueShift1", "g_flHueShift2",
                "g_nColorCorrectionMode1", "g_nColorCorrectionMode2",
            };
            string[] colorKeysToWhite = new[]
            {
                "g_vTextureColorTint1", "g_vTextureColorTint2",
            };

            foreach (var guid in AssetDatabase.FindAssets("t:Material"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (mat == null || mat.shader == null) continue;
                if (mat.shader.name != EnvBlendShader) continue;
                total++;

                bool changed = false;
                foreach (var k in floatKeysToOne)
                {
                    if (mat.HasProperty(k) && mat.GetFloat(k) != 1f)
                    { mat.SetFloat(k, 1f); changed = true; }
                }
                foreach (var k in floatKeysToZero)
                {
                    if (mat.HasProperty(k) && mat.GetFloat(k) != 0f)
                    { mat.SetFloat(k, 0f); changed = true; }
                }
                foreach (var k in colorKeysToWhite)
                {
                    if (mat.HasProperty(k))
                    {
                        var c = mat.GetColor(k);
                        if (c.r != 1f || c.g != 1f || c.b != 1f || c.a != 1f)
                        { mat.SetColor(k, Color.white); changed = true; }
                    }
                }
                if (changed)
                {
                    EditorUtility.SetDirty(mat);
                    touched++;
                    if (examples.Count < 8)
                        examples.Add(System.IO.Path.GetFileNameWithoutExtension(path).Replace("materials_de_inferno_", ""));
                }
            }
            AssetDatabase.SaveAssets();

            sb.AppendLine($"cs2_envblend materials scanned: {total}");
            sb.AppendLine($"materials touched:               {touched}");
            sb.AppendLine();
            sb.AppendLine("Values reset to identity:");
            sb.AppendLine("  brightness/contrast/saturation = 1");
            sb.AppendLine("  hueshift / mode = 0");
            sb.AppendLine("  tint = white");
            sb.AppendLine();
            sb.AppendLine("Test prediction: with Mode=0 the shader already");
            sb.AppendLine("skips this chain, so the scene should look identical");
            sb.AppendLine("to the pre-strip state. If it DOES change visibly,");
            sb.AppendLine("the chain was firing - claim was wrong.");
            if (examples.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Examples touched:");
                foreach (var e in examples) sb.AppendLine($"  {e}");
            }

            EditorUtility.DisplayDialog("S2 Bridge — Color Correction Strip", sb.ToString(), "Copy to Clipboard");
            EditorGUIUtility.systemCopyBuffer = sb.ToString();
        }

        private static void ApplyColorCorrection(bool setOn, bool floorsOnly)
        {
            var sb = new StringBuilder();
            int total = 0, touched = 0;
            var examples = new List<string>();

            foreach (var guid in AssetDatabase.FindAssets("t:Material"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (mat == null || mat.shader == null) continue;
                if (mat.shader.name != EnvBlendShader) continue;
                total++;

                bool matchFamily = !floorsOnly;
                if (floorsOnly)
                {
                    string lo = path.ToLowerInvariant();
                    foreach (var marker in FloorFamilyMarkers)
                    {
                        if (lo.Contains(marker)) { matchFamily = true; break; }
                    }
                }
                if (!matchFamily) continue;

                float target = setOn ? 1f : 0f;
                bool changed = false;
                if (mat.HasProperty("g_nColorCorrectionMode1") && mat.GetFloat("g_nColorCorrectionMode1") != target)
                {
                    mat.SetFloat("g_nColorCorrectionMode1", target); changed = true;
                }
                if (mat.HasProperty("g_nColorCorrectionMode2") && mat.GetFloat("g_nColorCorrectionMode2") != target)
                {
                    mat.SetFloat("g_nColorCorrectionMode2", target); changed = true;
                }
                if (changed)
                {
                    EditorUtility.SetDirty(mat);
                    touched++;
                    if (examples.Count < 6)
                        examples.Add(System.IO.Path.GetFileNameWithoutExtension(path).Replace("materials_de_inferno_", ""));
                }
            }
            AssetDatabase.SaveAssets();

            sb.AppendLine($"cs2_envblend materials scanned: {total}");
            sb.AppendLine($"materials touched:               {touched}");
            sb.AppendLine($"Action: g_nColorCorrectionMode1/2 = {(setOn ? "1 (on)" : "0 (off)")}");
            if (floorsOnly) sb.AppendLine($"Filter: floor/ground/tile/soil family only");
            if (examples.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Examples touched:");
                foreach (var e in examples) sb.AppendLine($"  {e}");
            }

            EditorUtility.DisplayDialog("S2 Bridge — Color Correction Fixer", sb.ToString(), "Copy to Clipboard");
            EditorGUIUtility.systemCopyBuffer = sb.ToString();
        }

        private static void Apply(bool setInvert, bool setFlip, bool reset = false)
        {
            var sb = new StringBuilder();
            int total = 0, touched = 0;
            var byPair = new Dictionary<(int, int), int>();

            foreach (var guid in AssetDatabase.FindAssets("t:Material"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (mat == null || mat.shader == null) continue;
                if (mat.shader.name != EnvBlendShader) continue;
                total++;

                int m1 = mat.HasProperty("g_nVertexColorMode1") ? Mathf.RoundToInt(mat.GetFloat("g_nVertexColorMode1")) : 0;
                int m2 = mat.HasProperty("g_nVertexColorMode2") ? Mathf.RoundToInt(mat.GetFloat("g_nVertexColorMode2")) : 0;
                var key = (m1, m2);
                if (!byPair.ContainsKey(key)) byPair[key] = 0;
                byPair[key]++;

                bool isMode2 = (m1 == 2) || (m2 == 2);
                if (reset)
                {
                    if (mat.HasProperty("g_bInvertHeightBlend")) mat.SetFloat("g_bInvertHeightBlend", 0f);
                    if (mat.HasProperty("g_flFlipLayers"))       mat.SetFloat("g_flFlipLayers",       0f);
                    EditorUtility.SetDirty(mat);
                    touched++;
                }
                else if (isMode2)
                {
                    if (setInvert && mat.HasProperty("g_bInvertHeightBlend"))
                        mat.SetFloat("g_bInvertHeightBlend", 1f);
                    if (setFlip && mat.HasProperty("g_flFlipLayers"))
                        mat.SetFloat("g_flFlipLayers", 1f);
                    if (setInvert || setFlip)
                    {
                        EditorUtility.SetDirty(mat);
                        touched++;
                    }
                }
            }
            AssetDatabase.SaveAssets();

            sb.AppendLine($"cs2_envblend materials scanned: {total}");
            sb.AppendLine($"materials touched:               {touched}");
            sb.AppendLine();
            sb.AppendLine("Mode pair distribution:");
            foreach (var kv in byPair.OrderByDescending(p => p.Value))
                sb.AppendLine($"  (Mode1={kv.Key.Item1}, Mode2={kv.Key.Item2}): {kv.Value}");
            string action = reset ? "Reset Flip+Invert to 0"
                                   : (setInvert ? "Set g_bInvertHeightBlend=1 on Mode-2 mats"
                                                : "Set g_flFlipLayers=1 on Mode-2 mats");
            sb.AppendLine();
            sb.AppendLine($"Action: {action}");

            EditorUtility.DisplayDialog("S2 Bridge — Envblend Flip Fixer", sb.ToString(), "Copy to Clipboard");
            EditorGUIUtility.systemCopyBuffer = sb.ToString();
        }
    }
}
