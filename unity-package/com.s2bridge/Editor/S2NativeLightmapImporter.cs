using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace S2Bridge
{
    internal static class S2NativeLightmapImporter
    {
        private const float DefaultAdenexScale = 2.3f;
        private const int MaxChunkVertices = 120000;
        private const string NativeFolderName = "s2_native_lightmaps";
        private const string NativeRootName = "CS2_NativeBake";
        private const string ShaderName = "S2Source/cs2_native_lightmap";
        internal const string EnableVisibleOverlayPref = "S2Bridge.EnableVisibleNativeBakeOverlay";

        public static void ImportFromMapDir(string mapDir)
        {
            ImportFromMapDirInternal(mapDir, showDialog: true);
        }

        public static void ImportFromCommandLine()
        {
            string mapDir = GetCommandLineArg("-s2MapDir");
            int chunks = ImportFromMapDirInternal(mapDir, showDialog: false);
            if (chunks <= 0)
                throw new InvalidOperationException("Native CS2 bake import produced no chunks.");
        }

        private static int ImportFromMapDirInternal(string mapDir, bool showDialog)
        {
            if (string.IsNullOrEmpty(mapDir) || !Directory.Exists(mapDir))
            {
                string message = "Pick a decompiled map folder first.";
                if (showDialog) EditorUtility.DisplayDialog("S2 Bridge", message, "OK");
                else throw new ArgumentException(message);
                return 0;
            }

            string mapName = Path.GetFileName(mapDir.TrimEnd(Path.DirectorySeparatorChar, '/'));
            string mapAssetFolder = "Assets/CSGO/Maps/" + SanitizeAssetSegment(mapName);
            string scenePath = $"{mapAssetFolder}/Scenes/{SanitizeAssetSegment(mapName)}.unity";

            Scene scene = EditorSceneManager.GetActiveScene();
            if (!string.Equals(scene.name, mapName, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(AssetPathToAbsolute(scenePath)))
            {
                scene = EditorSceneManager.OpenScene(scenePath);
            }

            var mapRoot = FindRootInScene(scene, mapName);
            if (mapRoot == null)
            {
                string message = $"Open or import {mapName} first. Could not find a scene root named '{mapName}'.";
                if (showDialog) EditorUtility.DisplayDialog("S2 Bridge", message, "OK");
                else throw new InvalidOperationException(message);
                return 0;
            }

            int chunks = 0;
            try
            {
                chunks = ImportNativeBake(
                    mapDir,
                    mapAssetFolder,
                    mapName,
                    DefaultAdenexScale / 100f,
                    mapRoot.transform,
                    showProgress: true);

                if (chunks > 0)
                {
                    EditorSceneManager.MarkSceneDirty(scene);
                    EditorSceneManager.SaveScene(scene);
                    AssetDatabase.SaveAssets();
                    if (showDialog)
                    {
                        EditorUtility.DisplayDialog(
                            "S2 Bridge",
                            $"Native CS2 bake imported for {mapName}.\n\nChunks: {chunks}\nRoot: {NativeRootName}\n\nThe overlay is disabled by default because it can z-fight with map geometry.",
                            "OK");
                    }
                }
                else
                {
                    if (showDialog)
                    {
                        EditorUtility.DisplayDialog(
                            "S2 Bridge",
                            $"No native CS2 bake manifest was found for {mapName}.\n\nRun the standalone map pipeline again so it extracts {NativeFolderName}/manifest.json.",
                            "OK");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                S2Log.Warning("[S2 Bridge] Native CS2 bake import cancelled.");
                if (!showDialog) throw;
            }
            catch (Exception ex)
            {
                S2Log.Error($"[S2 Bridge] Native CS2 bake import failed: {ex}");
                if (showDialog) EditorUtility.DisplayDialog("S2 Bridge", "Native CS2 bake import failed. Check the Console.", "OK");
                else throw;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
            return chunks;
        }

        internal static int ImportNativeBake(string mapDir, string mapAssetFolder, string mapName,
                                             float unityScale, Transform mapRoot,
                                             bool showProgress = false)
        {
            string nativeDir = Path.Combine(mapDir, NativeFolderName);
            string manifestPath = Path.Combine(nativeDir, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                S2Log.Info($"[S2 Bridge] Native CS2 bake skipped for {mapName}: manifest missing at {manifestPath}");
                return 0;
            }

            var manifest = MiniJson.Deserialize(File.ReadAllText(manifestPath)) as IDictionary<string, object>;
            if (manifest == null)
            {
                S2Log.Warning($"[S2 Bridge] Native CS2 bake manifest is not valid JSON: {manifestPath}");
                return 0;
            }

            string manifestDir = Path.GetDirectoryName(manifestPath) ?? nativeDir;
            var query = AsDict(manifest, "query");
            string verticesPath = ResolveManifestPath(manifestDir, AsString(query, "vertices", ""));
            string indicesPath = ResolveManifestPath(manifestDir, AsString(query, "indices", ""));
            long vertexCount = AsLong(manifest, "vertex_count", 0);
            long indexCount = AsLong(manifest, "index_count", 0);
            if (!File.Exists(verticesPath) || !File.Exists(indicesPath) || vertexCount <= 0 || indexCount <= 0)
            {
                S2Log.Warning($"[S2 Bridge] Native CS2 bake skipped for {mapName}: query binaries missing or invalid.");
                return 0;
            }
            if (new FileInfo(verticesPath).Length != vertexCount * 16 ||
                new FileInfo(indicesPath).Length != indexCount * 4)
            {
                S2Log.Warning($"[S2 Bridge] Native CS2 bake skipped for {mapName}: query binary sizes do not match manifest.");
                return 0;
            }

            string bakeAssetFolder = $"{mapAssetFolder}/NativeBake";
            string textureFolder = $"{bakeAssetFolder}/Textures";
            string meshFolder = $"{bakeAssetFolder}/Meshes";
            EnsureAssetFolder(bakeAssetFolder);
            EnsureAssetFolder(textureFolder);

            var textures = AsDict(manifest, "textures");
            Texture2D irradiance = CopyTexture(nativeDir, textures, "irradiance", textureFolder, srgb: false, maxSize: 4096);
            Texture2D direct = CopyTexture(nativeDir, textures, "direct_shadows", textureFolder, srgb: false, maxSize: 8192);
            Texture2D directional = CopyTexture(nativeDir, textures, "directional_irradiance", textureFolder, srgb: false, maxSize: 4096);
            if (irradiance == null && direct == null && directional == null)
            {
                S2Log.Warning($"[S2 Bridge] Native CS2 bake skipped for {mapName}: no decoded atlas textures found.");
                return 0;
            }

            var material = CreateOrUpdateMaterial(bakeAssetFolder, irradiance, direct, directional);
            if (material == null) return 0;

            var oldRoot = mapRoot.Find(NativeRootName);
            if (oldRoot != null)
                UnityEngine.Object.DestroyImmediate(oldRoot.gameObject);

            if (AssetDatabase.IsValidFolder(meshFolder))
                AssetDatabase.DeleteAsset(meshFolder);
            EnsureAssetFolder(meshFolder);

            var nativeRoot = new GameObject(NativeRootName);
            nativeRoot.transform.SetParent(mapRoot, false);
            nativeRoot.transform.localPosition = Vector3.zero;
            nativeRoot.transform.localRotation = Quaternion.identity;
            nativeRoot.transform.localScale = Vector3.one;

            int chunks = BuildChunks(verticesPath, indicesPath, vertexCount, indexCount, unityScale,
                                     meshFolder, material, nativeRoot.transform, showProgress);
            nativeRoot.SetActive(EditorPrefs.GetBool(EnableVisibleOverlayPref, false));
            EditorUtility.SetDirty(nativeRoot);
            AssetDatabase.SaveAssets();
            S2Log.Info($"[S2 Bridge] Native CS2 bake imported for {mapName}: " +
                       $"{vertexCount:N0} query vertices, {indexCount / 3:N0} triangles, {chunks} chunk(s), " +
                       $"visible={nativeRoot.activeSelf}.");
            return chunks;
        }

        private static int BuildChunks(string verticesPath, string indicesPath, long vertexCount, long indexCount,
                                       float unityScale, string meshFolder, Material material,
                                       Transform parent, bool showProgress)
        {
            byte[] vertexBytes = File.ReadAllBytes(verticesPath);
            long triangleCount = indexCount / 3;
            int chunkIndex = 0;

            var localMap = new Dictionary<int, int>(MaxChunkVertices);
            var positions = new List<Vector3>(MaxChunkVertices);
            var uvs = new List<Vector2>(MaxChunkVertices);
            var triangles = new List<int>(MaxChunkVertices * 2);

            using (var fs = File.OpenRead(indicesPath))
            using (var br = new BinaryReader(fs))
            {
                for (long tri = 0; tri < triangleCount; tri++)
                {
                    uint a = br.ReadUInt32();
                    uint b = br.ReadUInt32();
                    uint c = br.ReadUInt32();

                    int newVertices = CountNewVertices(localMap, a, b, c);
                    if (positions.Count > 0 && positions.Count + newVertices > MaxChunkVertices)
                    {
                        FlushChunk(meshFolder, material, parent, chunkIndex++, positions, uvs, triangles);
                        localMap.Clear();
                        positions.Clear();
                        uvs.Clear();
                        triangles.Clear();
                    }

                    AddIndex(a, vertexBytes, vertexCount, unityScale, localMap, positions, uvs, triangles);
                    AddIndex(b, vertexBytes, vertexCount, unityScale, localMap, positions, uvs, triangles);
                    AddIndex(c, vertexBytes, vertexCount, unityScale, localMap, positions, uvs, triangles);

                    if (showProgress && tri % 10000 == 0)
                    {
                        float p = triangleCount > 0 ? (float)tri / triangleCount : 1f;
                        if (EditorUtility.DisplayCancelableProgressBar(
                                "S2 Bridge",
                                $"Importing native CS2 bake chunks... {tri:N0}/{triangleCount:N0} tris",
                                p))
                            throw new OperationCanceledException();
                    }
                }
            }

            if (positions.Count > 0)
                FlushChunk(meshFolder, material, parent, chunkIndex++, positions, uvs, triangles);

            return chunkIndex;
        }

        private static int CountNewVertices(Dictionary<int, int> localMap, uint a, uint b, uint c)
        {
            int count = 0;
            if (!localMap.ContainsKey((int)a)) count++;
            if (b != a && !localMap.ContainsKey((int)b)) count++;
            if (c != a && c != b && !localMap.ContainsKey((int)c)) count++;
            return count;
        }

        private static void AddIndex(uint globalIndex, byte[] vertexBytes, long vertexCount, float unityScale,
                                     Dictionary<int, int> localMap, List<Vector3> positions,
                                     List<Vector2> uvs, List<int> triangles)
        {
            int key = checked((int)globalIndex);
            if (localMap.TryGetValue(key, out int localIndex))
            {
                triangles.Add(localIndex);
                return;
            }

            if (globalIndex >= vertexCount)
                throw new InvalidDataException($"Native lightmap index {globalIndex} exceeds vertex count {vertexCount}.");
            int offset = checked((int)globalIndex * 16);
            float sx = BitConverter.ToSingle(vertexBytes, offset);
            float sy = BitConverter.ToSingle(vertexBytes, offset + 4);
            float sz = BitConverter.ToSingle(vertexBytes, offset + 8);
            uint packedUv = BitConverter.ToUInt32(vertexBytes, offset + 12);

            var pos = new Vector3(-sx * unityScale, sz * unityScale, -sy * unityScale);
            var uv = new Vector2(
                (packedUv & 0xffffu) / 65535f,
                ((packedUv >> 16) & 0xffffu) / 65535f);

            localIndex = positions.Count;
            localMap[key] = localIndex;
            positions.Add(pos);
            uvs.Add(uv);
            triangles.Add(localIndex);
        }

        private static void FlushChunk(string meshFolder, Material material, Transform parent, int chunkIndex,
                                       List<Vector3> positions, List<Vector2> uvs, List<int> triangles)
        {
            var mesh = new Mesh
            {
                name = $"S2NativeBake_{chunkIndex:000}",
                indexFormat = positions.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16
            };
            mesh.SetVertices(positions);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(triangles, 0, calculateBounds: true);
            mesh.UploadMeshData(false);

            string meshPath = $"{meshFolder}/S2NativeBake_{chunkIndex:000}.asset";
            AssetDatabase.CreateAsset(mesh, meshPath);

            var go = new GameObject($"S2NativeBake_{chunkIndex:000}");
            go.transform.SetParent(parent, false);
            var mf = go.AddComponent<MeshFilter>();
            var mr = go.AddComponent<MeshRenderer>();
            mf.sharedMesh = mesh;
            mr.sharedMaterial = material;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = LightProbeUsage.Off;
            mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
            GameObjectUtility.SetStaticEditorFlags(go, 0);
        }

        private static Material CreateOrUpdateMaterial(string bakeAssetFolder, Texture2D irradiance,
                                                       Texture2D direct, Texture2D directional)
        {
            var shader = Shader.Find(ShaderName);
            if (shader == null)
            {
                S2Log.Error($"[S2 Bridge] Missing shader '{ShaderName}'. Reinstall/update the S2Bridge package.");
                return null;
            }

            string matPath = $"{bakeAssetFolder}/S2NativeBake_Multiply.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            if (mat == null)
            {
                mat = new Material(shader);
                AssetDatabase.CreateAsset(mat, matPath);
            }
            mat.shader = shader;
            if (irradiance != null) mat.SetTexture("_IrradianceTex", irradiance);
            if (direct != null) mat.SetTexture("_DirectShadowTex", direct);
            if (directional != null) mat.SetTexture("_DirectionalIrradianceTex", directional);
            mat.SetFloat("_BakeStrength", 0f);
            mat.SetFloat("_ShadowStrength", 0.75f);
            mat.SetFloat("_Exposure", 1.25f);
            mat.SetFloat("_FlipV", 0f);
            mat.renderQueue = (int)RenderQueue.Transparent + 40;
            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static Texture2D CopyTexture(string nativeDir, IDictionary<string, object> textures,
                                             string key, string textureFolder, bool srgb, int maxSize)
        {
            string rel = AsString(textures, key, "");
            if (string.IsNullOrEmpty(rel)) return null;
            string src = ResolveManifestPath(nativeDir, rel);
            if (!File.Exists(src))
            {
                S2Log.Warning($"[S2 Bridge] Native CS2 bake texture missing: {src}");
                return null;
            }

            string dstAsset = $"{textureFolder}/{SanitizeAssetSegment(Path.GetFileName(src))}";
            string dstAbs = AssetPathToAbsolute(dstAsset);
            Directory.CreateDirectory(Path.GetDirectoryName(dstAbs) ?? AssetPathToAbsolute(textureFolder));

            bool copy = !File.Exists(dstAbs) ||
                        new FileInfo(dstAbs).Length != new FileInfo(src).Length ||
                        File.GetLastWriteTimeUtc(src) > File.GetLastWriteTimeUtc(dstAbs);
            if (copy)
                File.Copy(src, dstAbs, overwrite: true);

            AssetDatabase.ImportAsset(dstAsset, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            if (AssetImporter.GetAtPath(dstAsset) is TextureImporter ti)
            {
                ti.textureType = TextureImporterType.Default;
                ti.sRGBTexture = srgb;
                ti.mipmapEnabled = false;
                ti.wrapMode = TextureWrapMode.Clamp;
                ti.filterMode = FilterMode.Bilinear;
                ti.maxTextureSize = maxSize;
                ti.npotScale = TextureImporterNPOTScale.None;
                ti.textureCompression = TextureImporterCompression.Uncompressed;
                ti.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(dstAsset);
        }

        private static string ResolveManifestPath(string manifestDir, string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            path = path.Replace('/', Path.DirectorySeparatorChar);
            return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(manifestDir, path));
        }

        private static IDictionary<string, object> AsDict(IDictionary<string, object> dict, string key)
        {
            if (dict != null && dict.TryGetValue(key, out var value))
                return value as IDictionary<string, object>;
            return null;
        }

        private static string AsString(IDictionary<string, object> dict, string key, string fallback)
        {
            if (dict == null || !dict.TryGetValue(key, out var value) || value == null)
                return fallback;
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? fallback;
        }

        private static long AsLong(IDictionary<string, object> dict, string key, long fallback)
        {
            if (dict == null || !dict.TryGetValue(key, out var value) || value == null)
                return fallback;
            try { return Convert.ToInt64(value, CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }

        private static GameObject FindRootInScene(Scene scene, string name)
        {
            if (!scene.IsValid() || string.IsNullOrEmpty(name)) return null;
            foreach (var root in scene.GetRootGameObjects())
                if (root != null && string.Equals(root.name, name, StringComparison.OrdinalIgnoreCase))
                    return root;
            return null;
        }

        private static void EnsureAssetFolder(string assetPath)
        {
            if (AssetDatabase.IsValidFolder(assetPath)) return;
            string parent = Path.GetDirectoryName(assetPath)?.Replace('\\', '/') ?? "Assets";
            string name = Path.GetFileName(assetPath);
            if (!AssetDatabase.IsValidFolder(parent)) EnsureAssetFolder(parent);
            AssetDatabase.CreateFolder(parent, name);
        }

        private static string AssetPathToAbsolute(string assetPath)
        {
            return Path.GetFullPath(Path.Combine(Application.dataPath, "..", assetPath));
        }

        private static string SanitizeAssetSegment(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "unnamed";
            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c, '_');
            return s.Replace(' ', '_');
        }

        private static string GetCommandLineArg(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return "";
        }
    }
}
