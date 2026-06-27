using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace S2Bridge
{
    // Standalone tint-pipeline verifier.  No console required - pops a
    // dialog with the diagnostic so the user gets unambiguous data even if
    // their Console is filtered or not docked.
    //
    // Run after Import Map.  The dialog answers four hard questions:
    //   1. Did the package compile? (if you can see this menu, yes)
    //   2. How many _Tinted/ clones exist on disk for the active map?
    //   3. How many MeshRenderers in the scene actually point at one of
    //      those clones in any of their material slots?
    //   4. Does the cs2_blend shader expose g_vInstanceTint as a recognised
    //      material property right now?
    //
    // The combination of those numbers tells us where the chain is broken
    // without needing another import round-trip.
    internal static class S2TintDebug
    {
        // Top-level menu path on purpose: nesting under "Tools/S2 Bridge/..."
        // would turn the existing "Tools/S2 Bridge" leaf (which opens the
        // bridge window) into a submenu folder, hiding the Import Map UI.
        // MenuItem removed 2026-05-16 — invoke from code if needed.
        public static void Verify()
        {
            var sb = new StringBuilder();

            // --- 1. Tinted clones on disk ----------------------------------
            int tintedAssets = 0;
            string tintedFolderHit = null;
            var allMatGuids = AssetDatabase.FindAssets("t:Material", new[] { "Assets/CSGO" });
            foreach (var g in allMatGuids)
            {
                var p = AssetDatabase.GUIDToAssetPath(g);
                if (p.Contains("/_Tinted/"))
                {
                    tintedAssets++;
                    if (tintedFolderHit == null) tintedFolderHit = Path.GetDirectoryName(p);
                }
            }
            sb.AppendLine($"Tinted clones on disk: {tintedAssets}");
            if (tintedFolderHit != null)
                sb.AppendLine($"  folder: {tintedFolderHit}");
            sb.AppendLine();

            // --- 2. Sample a clone, check its baked tint values ------------
            string sampleClonePath = null;
            Material sampleClone = null;
            foreach (var g in allMatGuids)
            {
                var p = AssetDatabase.GUIDToAssetPath(g);
                if (!p.Contains("/_Tinted/")) continue;
                sampleClone = AssetDatabase.LoadAssetAtPath<Material>(p);
                if (sampleClone != null) { sampleClonePath = p; break; }
            }
            if (sampleClone != null)
            {
                sb.AppendLine("Sample clone:");
                sb.AppendLine($"  asset: {Path.GetFileName(sampleClonePath)}");
                sb.AppendLine($"  shader: {sampleClone.shader?.name ?? "<null>"}");
                bool hasG  = sampleClone.HasProperty("g_vInstanceTint");
                bool hasUS = sampleClone.HasProperty("_InstanceTint");
                sb.AppendLine($"  HasProperty(g_vInstanceTint)={hasG}  HasProperty(_InstanceTint)={hasUS}");
                if (hasG)
                {
                    Color t = sampleClone.GetColor("g_vInstanceTint");
                    float allow = sampleClone.GetFloat("g_flAllowInstanceTint");
                    sb.AppendLine($"  g_vInstanceTint=({t.r:F3},{t.g:F3},{t.b:F3})  allow={allow:F2}");
                }
                if (hasUS)
                {
                    Color t = sampleClone.GetColor("_InstanceTint");
                    float allow = sampleClone.GetFloat("_AllowInstanceTint");
                    sb.AppendLine($"  _InstanceTint=({t.r:F3},{t.g:F3},{t.b:F3})  allow={allow:F2}");
                }
                sb.AppendLine();
            }

            // --- 3. Scene renderers actually using a tinted clone -----------
            int rendererCount = 0;
            int renderersUsingTinted = 0;
            int slotsUsingTinted = 0;
            int slotsTotal = 0;
            var sample3 = new List<string>();
            foreach (var r in Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Include))
            {
                rendererCount++;
                bool any = false;
                foreach (var m in r.sharedMaterials)
                {
                    slotsTotal++;
                    if (m == null) continue;
                    string p = AssetDatabase.GetAssetPath(m);
                    if (!string.IsNullOrEmpty(p) && p.Contains("/_Tinted/"))
                    {
                        slotsUsingTinted++;
                        any = true;
                        if (sample3.Count < 3) sample3.Add($"{r.gameObject.name}  ->  {Path.GetFileName(p)}");
                    }
                }
                if (any) renderersUsingTinted++;
            }
            sb.AppendLine($"Scene renderers: total={rendererCount}, " +
                          $"usingTintedClone={renderersUsingTinted} ({slotsUsingTinted}/{slotsTotal} slots)");
            foreach (var s in sample3) sb.AppendLine($"  e.g. {s}");
            sb.AppendLine();

            // --- 4. Live shader check on the cs2_blend asset ---------------
            var cs2Blend = Shader.Find("S2Source/cs2_blend");
            if (cs2Blend != null)
            {
                int idx = -1;
                int count = cs2Blend.GetPropertyCount();
                for (int i = 0; i < count; i++)
                {
                    if (cs2Blend.GetPropertyName(i) == "g_vInstanceTint") { idx = i; break; }
                }
                sb.AppendLine($"Shader S2Source/cs2_blend: g_vInstanceTint declared={(idx >= 0)}");
            }
            else
            {
                sb.AppendLine("Shader S2Source/cs2_blend: NOT FOUND (compile error or unloaded)");
            }
            sb.AppendLine();

            // --- 5. Diagnosis -----------------------------------------------
            if (tintedAssets == 0)
                sb.AppendLine(">>> No tinted clones exist. Re-run Import Map.");
            else if (renderersUsingTinted == 0)
                sb.AppendLine(">>> Clones exist but NO renderer in the scene uses them.\n" +
                              "    The renderer.sharedMaterials assignment is being discarded.\n" +
                              "    Likely cause: prefab override didn't stick, or scene was\n" +
                              "    saved before the override registered.  Re-run Import Map\n" +
                              "    on a clean scene (delete the existing map root first).");
            else
                sb.AppendLine($">>> {renderersUsingTinted} renderers correctly point at tinted clones.\n" +
                              "    If you still don't see a tint, the shader is not picking up\n" +
                              "    g_vInstanceTint at draw time.");

            EditorUtility.DisplayDialog("S2 Bridge - Tint Pipeline Verification",
                                        sb.ToString(), "Copy to Clipboard");
            EditorGUIUtility.systemCopyBuffer = sb.ToString();
        }
    }
}
