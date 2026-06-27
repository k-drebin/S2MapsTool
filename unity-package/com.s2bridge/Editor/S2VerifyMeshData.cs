using System.Text;
using UnityEditor;
using UnityEngine;

namespace S2Bridge
{
    /// <summary>
    /// Diagnostic: dumps vertex color + UV channel state for selected meshes.
    /// Per CS2_Inferno_Map_Import_Complete_Analysis sec 20 items 1+10, the
    /// most common upstream cause of "blends look wrong" is FBX vertex
    /// colors being stripped on import, or UV2/UV3 (per-vertex tint data)
    /// being absent. This utility verifies in one click whether the data
    /// arrived intact.
    ///
    /// Invoke from code: S2VerifyMeshData.DumpSelection();
    /// Or right-click any Mesh asset in the Project window:
    /// </summary>
    internal static class S2VerifyMeshData
    {
        [MenuItem("CONTEXT/Mesh/S2 Bridge - Dump Vertex Data")]
        private static void DumpMeshContext(MenuCommand cmd)
        {
            var mesh = cmd.context as Mesh;
            if (mesh != null) Dump(mesh);
        }

        // Code-callable entry point. Iterates selected GameObjects'
        // MeshFilters and any selected Mesh assets, dumping channel state.
        public static void DumpSelection()
        {
            var sb = new StringBuilder();
            int count = 0;

            foreach (var go in Selection.gameObjects)
            {
                foreach (var mf in go.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (mf.sharedMesh != null)
                    {
                        sb.AppendLine(DescribeMesh(mf.sharedMesh, mf.name));
                        count++;
                    }
                }
            }
            foreach (var obj in Selection.objects)
            {
                if (obj is Mesh m) { sb.AppendLine(DescribeMesh(m, m.name)); count++; }
            }

            if (count == 0)
                sb.AppendLine("Nothing selected. Select a mesh/prefab in the scene or project.");

            string report = sb.ToString();
            UnityEngine.Debug.Log("[S2 Bridge - Vertex Data]\n" + report);
            EditorUtility.DisplayDialog("S2 Bridge - Mesh Vertex Data", report, "OK");
        }

        private static void Dump(Mesh mesh)
        {
            string report = DescribeMesh(mesh, mesh.name);
            UnityEngine.Debug.Log("[S2 Bridge - Vertex Data]\n" + report);
            EditorUtility.DisplayDialog("S2 Bridge - Mesh Vertex Data", report, "OK");
        }

        private static string DescribeMesh(Mesh mesh, string label)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"=== {label} ({mesh.name}) ===");
            sb.AppendLine($"vertex count: {mesh.vertexCount}");

            // input.color in the shader pulls from mesh.colors. Per the
            // analysis doc sec 20 #1, this is the most common failure mode.
            sb.AppendLine($"colors:  count={mesh.colors.Length}" +
                (mesh.colors.Length > 0
                    ? $"  first=({mesh.colors[0].r:F2}, {mesh.colors[0].g:F2}, {mesh.colors[0].b:F2}, {mesh.colors[0].a:F2})"
                    : "  [EMPTY - blends will be uniform!]"));

            // UV2 / UV3 carry per-vertex tint per sec 11. Empty UV3 = no
            // per-mesh color variation (S2_DecodeVertexTint falls to white).
            var uv2 = new System.Collections.Generic.List<Vector2>();
            var uv3 = new System.Collections.Generic.List<Vector2>();
            mesh.GetUVs(2, uv2);
            mesh.GetUVs(3, uv3);
            sb.AppendLine($"UV2:     count={uv2.Count}" +
                (uv2.Count > 0 ? $"  first=({uv2[0].x:F2}, {uv2[0].y:F2})"
                              : "  [EMPTY - no per-vertex tint data]"));
            sb.AppendLine($"UV3:     count={uv3.Count}" +
                (uv3.Count > 0 ? $"  first=({uv3[0].x:F2}, {uv3[0].y:F2})"
                              : "  [EMPTY - no per-vertex tint data]"));
            sb.AppendLine($"UV0:     count={mesh.uv.Length} (primary)");
            sb.AppendLine($"UV1:     count={mesh.uv2.Length} (Source secondary/detail)");

            sb.AppendLine();
            sb.AppendLine("Expected for cs2_envblend (per analysis doc sec 3):");
            sb.AppendLine("  colors non-empty AND varied (RGB values different across vertices)");
            sb.AppendLine("  UV1 non-empty (secondary UV for detail overlays)");
            sb.AppendLine("  UV2 non-empty (per-vertex tint R + 1-G)");
            sb.AppendLine("  UV3 non-empty (per-vertex tint B + A)");
            sb.AppendLine();
            return sb.ToString();
        }
    }
}
