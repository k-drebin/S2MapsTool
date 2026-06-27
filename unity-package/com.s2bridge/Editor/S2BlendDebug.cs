using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace S2Bridge
{
    // Blend-pipeline verifier - the sibling of S2TintDebug. Diagnoses why
    // csgo_environment_blend meshes (inferno agg_* floors etc.) show as a
    // single flat layer instead of the height-mixed result.
    //
    // The blend math reads from three independent sources, any of which
    // could be uniform/missing and produce the "flat" symptom:
    //   1. Vertex paint (input.color in the shader) - drives which layer
    //      wins per-vertex. If constant per mesh, no within-mesh variation.
    //   2. Height1/Height2 textures - drive per-pixel variation within a
    //      mesh. If not bound or low-contrast, blend collapses.
    //   3. Per-material blend params (HeightMapScale1/2, BlendSoftness,
    //      VertexPower). If still at shader defaults the *2-suffixed alias
    //      rename pass dropped them.
    //
    // The report writes one line per check so you can paste it back into
    // the conversation and we triangulate without another import cycle.
    internal static class S2BlendDebug
    {
        internal enum EnvBlendDebugView
        {
            Normal = 0,
            RawAlbedo = 1,
            VertexPaint = 2,
            BlendMask = 3,
            NoLighting = 4,
            CompensatedAlbedo = 5
        }

        private const string EnvBlendShaderName = "S2Source/cs2_envblend";
        private const string DebugViewProperty = "_S2DebugView";

        public static void SetEnvBlendDebugView(EnvBlendDebugView view)
        {
            int changed = 0;
            int scanned = 0;
            float value = (float)view;
            var touched = new HashSet<Material>();

            foreach (var guid in AssetDatabase.FindAssets("t:Material", new[] { "Assets/CSGO" }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var material = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (!IsEnvBlendDebugMaterial(material))
                    continue;

                scanned++;
                if (ApplyDebugView(material, value, touched))
                    changed++;
            }

            foreach (var renderer in Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Include))
            {
                foreach (var material in renderer.sharedMaterials)
                {
                    if (!IsEnvBlendDebugMaterial(material))
                        continue;

                    scanned++;
                    if (ApplyDebugView(material, value, touched))
                        changed++;
                }
            }

            AssetDatabase.SaveAssets();
            SceneView.RepaintAll();

            string label = GetDebugViewLabel(view);
            string message = $"Envblend debug view: {label}\nMaterials scanned: {scanned}\nMaterials changed: {changed}";
            if (view != EnvBlendDebugView.Normal)
                message += "\n\nUse NORMAL to restore the regular shader view.";

            S2Log.Info("[S2 Bridge] " + message.Replace("\n", " "));
            EditorUtility.DisplayDialog("S2 Bridge - Envblend Debug", message, "OK");
        }

        // MenuItem removed 2026-05-16 — invoke from code if needed.
        public static void Verify()
        {
            var sb = new StringBuilder();

            const string envBlendShader = "S2Source/cs2_envblend";
            const string blendShader    = "S2Source/cs2_blend";

            // --- 1. Live shader resolution -----------------------------
            var envShader = Shader.Find(envBlendShader);
            var legacyBlendShader = Shader.Find(blendShader);
            sb.AppendLine($"Shader {envBlendShader}: {(envShader != null ? "OK" : "MISSING")}");
            sb.AppendLine($"Shader {blendShader}: {(legacyBlendShader != null ? "OK" : "MISSING")}");
            if (envShader == null)
            {
                sb.AppendLine(">>> cs2_envblend shader missing - compile error in shader file.");
                Show(sb); return;
            }
            sb.AppendLine();

            // --- 2. Scene census ---------------------------------------
            // Prefer the user's Hierarchy selection so they can target a
            // SPECIFIC suspect mesh. Falls back to first-found if nothing
            // is selected or the selection isn't an envblend renderer.
            int rendererCount = 0;
            int envBlendRenderers = 0;
            int legacyBlendRenderers = 0;
            var envBlendMaterials = new HashSet<Material>();
            MeshRenderer firstFoundRenderer = null;
            Material   firstFoundMat       = null;
            foreach (var r in Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Include))
            {
                rendererCount++;
                bool isEnv = false, isLegacy = false;
                foreach (var m in r.sharedMaterials)
                {
                    if (m == null || m.shader == null) continue;
                    if (m.shader.name == envBlendShader)
                    {
                        isEnv = true;
                        envBlendMaterials.Add(m);
                        if (firstFoundRenderer == null) { firstFoundRenderer = r; firstFoundMat = m; }
                    }
                    else if (m.shader.name == blendShader)
                    {
                        isLegacy = true;
                    }
                }
                if (isEnv) envBlendRenderers++;
                if (isLegacy) legacyBlendRenderers++;
            }
            sb.AppendLine($"Scene renderers: total={rendererCount}");
            sb.AppendLine($"  cs2_envblend renderers: {envBlendRenderers}  unique mats: {envBlendMaterials.Count}");
            sb.AppendLine($"  cs2_blend renderers:    {legacyBlendRenderers}");
            sb.AppendLine();

            // Resolve the sample: Hierarchy selection takes priority.
            MeshRenderer sampleEnvRenderer = null;
            Material sampleEnvMat = null;
            string sampleSource = "first-found";
            if (Selection.activeGameObject != null)
            {
                var selR = Selection.activeGameObject.GetComponent<MeshRenderer>();
                if (selR != null)
                {
                    foreach (var m in selR.sharedMaterials)
                    {
                        if (m == null || m.shader == null) continue;
                        if (m.shader.name == envBlendShader)
                        {
                            sampleEnvRenderer = selR;
                            sampleEnvMat = m;
                            sampleSource = "hierarchy selection";
                            break;
                        }
                    }
                    if (sampleEnvMat == null)
                        sb.AppendLine($"NOTE: selected '{Selection.activeGameObject.name}' has no cs2_envblend material - falling back to first-found.");
                }
            }
            if (sampleEnvMat == null)
            {
                sampleEnvRenderer = firstFoundRenderer;
                sampleEnvMat = firstFoundMat;
            }

            if (sampleEnvMat == null)
            {
                sb.AppendLine(">>> No cs2_envblend renderer in scene. Cannot continue diagnosis.");
                Show(sb); return;
            }
            sb.AppendLine($"Sample source: {sampleSource}");
            sb.AppendLine();

            // --- 3. Sample material parameter audit --------------------
            string sampleMatPath = AssetDatabase.GetAssetPath(sampleEnvMat);
            sb.AppendLine($"Sample envblend material: {Path.GetFileName(sampleMatPath)}");
            sb.AppendLine($"  renderer: {sampleEnvRenderer.gameObject.name}");
            ReportTex(sb, sampleEnvMat, "g_tColor1");
            ReportTex(sb, sampleEnvMat, "g_tColor2");
            ReportTex(sb, sampleEnvMat, "g_tHeight1");
            ReportTex(sb, sampleEnvMat, "g_tHeight2");
            ReportTex(sb, sampleEnvMat, "g_tNormalRoughness1");
            ReportTex(sb, sampleEnvMat, "g_tNormalRoughness2");
            ReportTex(sb, sampleEnvMat, "g_tORM1");
            ReportTex(sb, sampleEnvMat, "g_tORM2");
            ReportFloat(sb, sampleEnvMat, "g_flHeightMapScale1", 1f, "shader default");
            ReportFloat(sb, sampleEnvMat, "g_flHeightMapScale2", 1f, "shader default");
            ReportFloat(sb, sampleEnvMat, "g_flHeightMapZeroPoint1", 0.5f, "shader default");
            ReportFloat(sb, sampleEnvMat, "g_flHeightMapZeroPoint2", 0.5f, "shader default");
            ReportFloat(sb, sampleEnvMat, "g_flBlendSoftness", 0.1f, "Unity 6 parity baseline");
            ReportFloat(sb, sampleEnvMat, "g_flHeightBlendContrast", 0.8f, "Inferno import baseline");
            ReportFloat(sb, sampleEnvMat, "g_flLayer1BlendSharpness", 2.5f, "master fallback");
            ReportFloat(sb, sampleEnvMat, "g_flLayer2BlendSharpness", 2.5f, "master fallback");
            ReportFloat(sb, sampleEnvMat, "g_flVertexPower", 2.2f, "shader default");
            ReportFloat(sb, sampleEnvMat, "g_flVertexChannel", 0f, "shader default = R");
            ReportFloat(sb, sampleEnvMat, "g_flFlipLayers", 0f, "shader default");
            ReportFloat(sb, sampleEnvMat, "g_bInvertHeightBlend", 0f, "shader default");
            ReportFloat(sb, sampleEnvMat, "g_nColorCorrectionMode1", 0f, "shader default = off");
            ReportFloat(sb, sampleEnvMat, "g_nColorCorrectionMode2", 0f, "shader default = off");
            ReportFloat(sb, sampleEnvMat, "g_flLayerBorderStrength", 0f, "shader default = off");
            ReportFloat(sb, sampleEnvMat, "F_PARALLAX", 1f, "shader default = on");
            ReportFloat(sb, sampleEnvMat, "g_flParallaxStrength", 0.04f, "shader default");
            sb.AppendLine();

            // --- 4. Mesh vertex color stats ----------------------------
            //   The shader reads input.color.r (after the channel pick) and
            //   raises it to VertexPower to drive the blend. If the mesh
            //   has NO color array or all R values are identical, the blend
            //   collapses to a single layer across the entire mesh - the
            //   "flat" symptom the user reports. Stats reveal which.
            var mf = sampleEnvRenderer.GetComponent<MeshFilter>();
            Mesh mesh = mf != null ? mf.sharedMesh : null;
            if (mesh == null)
            {
                sb.AppendLine("Sample renderer has no MeshFilter / shared mesh - skipping vertex color stats.");
            }
            else
            {
                sb.AppendLine($"Sample mesh: {mesh.name}  vertices={mesh.vertexCount}");
                Color32[] colors32 = mesh.colors32;
                if (colors32 == null || colors32.Length == 0)
                {
                    sb.AppendLine(">>> Mesh has NO vertex color array. FBX import dropped it or");
                    sb.AppendLine("    Blender export didn't include decoded paint in COLOR. Blend has no");
                    sb.AppendLine("    paint to drive it - every fragment sees input.color = (1,1,1,1).");
                }
                else
                {
                    int n = colors32.Length;
                    int rMin=255, rMax=0, gMin=255, gMax=0, bMin=255, bMax=0, aMin=255, aMax=0;
                    long rSum=0, gSum=0, bSum=0, aSum=0;
                    int rUniqueLow=0, rUniqueMid=0, rUniqueHigh=0;
                    for (int i = 0; i < n; i++)
                    {
                        var c = colors32[i];
                        rMin = System.Math.Min(rMin, c.r); rMax = System.Math.Max(rMax, c.r); rSum += c.r;
                        gMin = System.Math.Min(gMin, c.g); gMax = System.Math.Max(gMax, c.g); gSum += c.g;
                        bMin = System.Math.Min(bMin, c.b); bMax = System.Math.Max(bMax, c.b); bSum += c.b;
                        aMin = System.Math.Min(aMin, c.a); aMax = System.Math.Max(aMax, c.a); aSum += c.a;
                        // Histogram into thirds so we can see if paint is
                        // binary (only low+high) or actually continuous.
                        if      (c.r < 85)  rUniqueLow++;
                        else if (c.r < 170) rUniqueMid++;
                        else                rUniqueHigh++;
                    }
                    sb.AppendLine($"  vertex.r range=[{rMin}..{rMax}] mean={(rSum/(double)n):F1}  hist(low/mid/high)={rUniqueLow}/{rUniqueMid}/{rUniqueHigh}");
                    sb.AppendLine($"  vertex.g range=[{gMin}..{gMax}] mean={(gSum/(double)n):F1}");
                    sb.AppendLine($"  vertex.b range=[{bMin}..{bMax}] mean={(bSum/(double)n):F1}");
                    sb.AppendLine($"  vertex.a range=[{aMin}..{aMax}] mean={(aSum/(double)n):F1}");
                    int rSpread = rMax - rMin;
                    if (rSpread == 0)
                        sb.AppendLine($">>> VERTEX PAINT IS CONSTANT (R={rMin}/255 everywhere). No within-mesh blending possible.");
                    else if (rSpread < 20)
                        sb.AppendLine($">>> Vertex paint barely varies (spread={rSpread}/255). Blend will look near-uniform.");
                    else if (rUniqueMid < n / 20)
                        sb.AppendLine($">>> Vertex paint is BINARY (no mid values). Heightmap is the only source of soft transitions.");
                    else
                        sb.AppendLine("    Vertex paint varies across the mesh - good. If still flat, look at heightmaps.");
                }
            }
            sb.AppendLine();

            // --- 4b. Vertex tint UV channels (TEXCOORD2/3 = UV2/UV3) ----
            //   cs2_envblend reads per-vertex tint from these slots and
            //   routes it through S2_SharedMaterialTint. If both streams
            //   are all-zero or all-white-encoded, S2_DecodeVertexTint
            //   returns (1,1,1,1) and the gray-bug guard inside
            //   SharedMaterialTint no-ops the call - floor stays at the
            //   base color with no per-mesh variation. Decode here uses
            //   the same formula as the shader: (uv6.x, 1-uv6.y, uv7.x, uv7.y).
            if (mesh != null)
            {
                var uv2 = new List<Vector2>();
                var uv3 = new List<Vector2>();
                mesh.GetUVs(2, uv2);
                mesh.GetUVs(3, uv3);
                sb.AppendLine($"Vertex tint UVs: uv2.count={uv2.Count}  uv3.count={uv3.Count}");
                if (uv2.Count == 0 && uv3.Count == 0)
                {
                    sb.AppendLine(">>> Mesh has NO UV2 / UV3 streams. FBX missing TEXCOORD_6/_7");
                    sb.AppendLine("    or Blender reorder pass dropped them. Vertex tint cannot fire.");
                }
                else if (uv2.Count == 0 || uv3.Count == 0)
                {
                    sb.AppendLine(">>> Only one of UV2 / UV3 is populated - decode will be partial.");
                }
                else
                {
                    Vector4 dMin = new Vector4( 1e9f,  1e9f,  1e9f,  1e9f);
                    Vector4 dMax = new Vector4(-1e9f, -1e9f, -1e9f, -1e9f);
                    Vector4 dSum = Vector4.zero;
                    int n = Mathf.Min(uv2.Count, uv3.Count);
                    for (int i = 0; i < n; i++)
                    {
                        Vector4 d = new Vector4(uv2[i].x, 1f - uv2[i].y, uv3[i].x, uv3[i].y);
                        dMin.x = Mathf.Min(dMin.x, d.x); dMin.y = Mathf.Min(dMin.y, d.y);
                        dMin.z = Mathf.Min(dMin.z, d.z); dMin.w = Mathf.Min(dMin.w, d.w);
                        dMax.x = Mathf.Max(dMax.x, d.x); dMax.y = Mathf.Max(dMax.y, d.y);
                        dMax.z = Mathf.Max(dMax.z, d.z); dMax.w = Mathf.Max(dMax.w, d.w);
                        dSum += d;
                    }
                    Vector4 dMean = n > 0 ? dSum / n : Vector4.zero;
                    sb.AppendLine($"  raw uv2: x[{uv2.Min(v=>v.x):F3}..{uv2.Max(v=>v.x):F3}] y[{uv2.Min(v=>v.y):F3}..{uv2.Max(v=>v.y):F3}]");
                    sb.AppendLine($"  raw uv3: x[{uv3.Min(v=>v.x):F3}..{uv3.Max(v=>v.x):F3}] y[{uv3.Min(v=>v.y):F3}..{uv3.Max(v=>v.y):F3}]");
                    sb.AppendLine($"  decoded vtint.r: min={dMin.x:F3} max={dMax.x:F3} mean={dMean.x:F3}");
                    sb.AppendLine($"  decoded vtint.g: min={dMin.y:F3} max={dMax.y:F3} mean={dMean.y:F3}");
                    sb.AppendLine($"  decoded vtint.b: min={dMin.z:F3} max={dMax.z:F3} mean={dMean.z:F3}");
                    sb.AppendLine($"  decoded vtint.a: min={dMin.w:F3} max={dMax.w:F3} mean={dMean.w:F3}");

                    float spreadRGB = (dMax.x - dMin.x) + (dMax.y - dMin.y) + (dMax.z - dMin.z);
                    float meanDistFromWhite = Mathf.Abs(dMean.x - 1f) + Mathf.Abs(dMean.y - 1f) + Mathf.Abs(dMean.z - 1f);
                    if (spreadRGB < 0.01f && meanDistFromWhite < 0.01f)
                    {
                        sb.AppendLine(">>> Decoded vertex tint is ~white everywhere. Gray-bug guard");
                        sb.AppendLine("    inside S2_SharedMaterialTint no-ops the call - floor stays");
                        sb.AppendLine("    at base color (matches the missing-tint symptom). Fix upstream.");
                    }
                    else if (spreadRGB < 0.03f)
                    {
                        sb.AppendLine(">>> Decoded vertex tint barely varies across the mesh.");
                        sb.AppendLine("    Won't drive visible per-mesh variation.");
                    }
                    else
                    {
                        sb.AppendLine("    Decoded vertex tint varies across the mesh - data IS present.");
                        sb.AppendLine("    If the floor is still gray, the issue is shader-side.");
                    }
                }
            }
            sb.AppendLine();

            // --- 5. Height texture content sanity ----------------------
            //   Re-import-time check: are the height textures actually
            //   non-uniform? A constant gray height tex (Source2Viewer
            //   sometimes exports those for shaders that ship a default
            //   T_white_mask) makes the blend collapse to "paint only",
            //   which - given paint is often constant per mesh - is flat.
            ReportTexContent(sb, sampleEnvMat, "g_tHeight1");
            ReportTexContent(sb, sampleEnvMat, "g_tHeight2");

            Show(sb);
        }

        private static void ReportTex(StringBuilder sb, Material m, string prop)
        {
            if (!m.HasProperty(prop)) { sb.AppendLine($"  {prop}: <shader has no property>"); return; }
            var t = m.GetTexture(prop);
            sb.AppendLine($"  {prop}: {(t != null ? t.name : "<NULL>")}");
        }

        private static void ReportFloat(StringBuilder sb, Material m, string prop, float defaultVal, string defaultMsg)
        {
            if (!m.HasProperty(prop)) { sb.AppendLine($"  {prop}: <shader has no property>"); return; }
            float v = m.GetFloat(prop);
            string tag = System.Math.Abs(v - defaultVal) < 1e-4f ? $" [{defaultMsg}]" : "";
            sb.AppendLine($"  {prop}={v:F4}{tag}");
        }

        // Read a texture's actual pixel data and report luma range. Forces
        // the importer to mark it readable so .GetPixels() works - if it
        // wasn't readable already, the importer flag has to be flipped
        // first, then re-run this menu. Reading uncompressed grayscale
        // heightmaps is cheap.
        private static void ReportTexContent(StringBuilder sb, Material m, string prop)
        {
            if (!m.HasProperty(prop)) return;
            var t = m.GetTexture(prop) as Texture2D;
            if (t == null) { sb.AppendLine($"  {prop} content: <not a Texture2D>"); return; }
            string p = AssetDatabase.GetAssetPath(t);
            var imp = AssetImporter.GetAtPath(p) as TextureImporter;
            if (imp == null) { sb.AppendLine($"  {prop} content: <no TextureImporter at {p}>"); return; }
            if (!imp.isReadable)
            {
                sb.AppendLine($"  {prop} content: <not readable - mark Read/Write on {Path.GetFileName(p)} and re-run>");
                return;
            }
            try
            {
                var pix = t.GetPixels32();
                int n = pix.Length;
                if (n == 0) { sb.AppendLine($"  {prop} content: <empty>"); return; }
                int min = 255, max = 0; long sum = 0;
                int sampleStride = System.Math.Max(1, n / 4096);
                int counted = 0;
                for (int i = 0; i < n; i += sampleStride)
                {
                    int r = pix[i].r;
                    min = System.Math.Min(min, r);
                    max = System.Math.Max(max, r);
                    sum += r;
                    counted++;
                }
                int spread = max - min;
                string verdict = spread < 10 ? " <<< FLAT (constant gray)" :
                                 spread < 40 ? " <<< low contrast" : "";
                sb.AppendLine($"  {prop} content (R): min={min} max={max} mean={(sum/(double)counted):F1} spread={spread}{verdict}");
            }
            catch (System.Exception ex)
            {
                sb.AppendLine($"  {prop} content: <read failed: {ex.Message}>");
            }
        }

        private static void Show(StringBuilder sb)
        {
            EditorUtility.DisplayDialog("S2 Bridge - Blend Pipeline Verification",
                                        sb.ToString(), "Copy to Clipboard");
            EditorGUIUtility.systemCopyBuffer = sb.ToString();
        }

        private static bool IsEnvBlendDebugMaterial(Material material)
        {
            return material != null
                && material.shader != null
                && material.shader.name == EnvBlendShaderName
                && material.HasProperty(DebugViewProperty);
        }

        private static bool ApplyDebugView(Material material, float value, HashSet<Material> touched)
        {
            if (!touched.Add(material))
                return false;

            if (Mathf.Abs(material.GetFloat(DebugViewProperty) - value) < 0.001f)
                return false;

            material.SetFloat(DebugViewProperty, value);
            EditorUtility.SetDirty(material);
            return true;
        }

        private static string GetDebugViewLabel(EnvBlendDebugView view)
        {
            switch (view)
            {
                case EnvBlendDebugView.RawAlbedo:
                    return "Raw Albedo";
                case EnvBlendDebugView.VertexPaint:
                    return "Vertex Paint";
                case EnvBlendDebugView.BlendMask:
                    return "Blend Mask";
                case EnvBlendDebugView.NoLighting:
                    return "No Lighting";
                case EnvBlendDebugView.CompensatedAlbedo:
                    return "Compensated Albedo";
                default:
                    return "Normal";
            }
        }
    }
}
