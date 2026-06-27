// Local HTTP bridge so the standalone CS2 Map Tool can drive the Unity
// Editor directly: import a map without the user touching a menu, query
// the current scene selection, and tweak per-entity properties (cable
// width today, more later) live from the PyQt UI.
//
// Design constraints:
//   * HttpListener runs on a background thread (System.Net) — Unity's
//     scene/asset APIs MUST be called on the main thread, so every RPC
//     handler builds a delegate, posts it via EditorApplication.delayCall
//     and waits on a ManualResetEventSlim before responding. The wait is
//     bounded (60 min for /import, 5 s for everything else) so a misbehaving
//     handler can't deadlock the listener thread.
//   * Bound to 127.0.0.1 only. No remote machine can reach this listener,
//     no firewall prompt, no auth required for localhost-only IPC.
//   * [InitializeOnLoad] auto-starts on Editor open and on every domain
//     reload. The listener is recreated cleanly via AssemblyReloadEvents.
//
// Endpoints:
//   GET  /status                 -> {ok, version, scene, has_map}
//   GET  /selection              -> {selected, name, classname, kind, radius?}
//   POST /import   {map_dir, adenex_scale} -> {ok, took_ms}
//   POST /lighting/realtime {map_dir?}     -> {ok}
//   POST /cable/width {name, radius}       -> {ok, applied_radius}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace S2Bridge
{
    [InitializeOnLoad]
    internal static class S2EditorBridge
    {
        public const string Version = "1.1.0";
        public const int Port = 42424;

        private static HttpListener _listener;
        private static Thread _thread;
        private static volatile bool _running;

        // Main-thread dispatch queue. The listener thread enqueues an action,
        // the next EditorApplication.update tick drains it.
        private static readonly ConcurrentQueue<Action> _mainThreadActions = new ConcurrentQueue<Action>();

        static S2EditorBridge()
        {
            EditorApplication.update += DrainMainThreadQueue;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
            Start();
        }

        private static void Start()
        {
            if (_running) return;
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
                _listener.Start();
                _running = true;
                _thread = new Thread(ListenerLoop) { IsBackground = true, Name = "S2EditorBridge" };
                _thread.Start();
                S2Log.Info($"[S2 Bridge] Listening on http://127.0.0.1:{Port}/ (v{Version})");
            }
            catch (Exception ex)
            {
                S2Log.Warning($"[S2 Bridge] Could not bind port {Port}: {ex.Message}. " +
                                 "If another Unity instance is already running, only the first gets the port.");
                _listener = null;
                _running = false;
            }
        }

        private static void Stop()
        {
            _running = false;
            try { _listener?.Stop(); _listener?.Close(); } catch { }
            _listener = null;
            _thread = null;
        }

        private static void ListenerLoop()
        {
            while (_running && _listener != null && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = _listener.GetContext(); }
                catch { break; } // listener stopped

                ThreadPool.QueueUserWorkItem(_ => HandleRequest(ctx));
            }
        }

        private static void HandleRequest(HttpListenerContext ctx)
        {
            string path = ctx.Request.Url.AbsolutePath.TrimEnd('/');
            string method = ctx.Request.HttpMethod;
            try
            {
                string body = "";
                if (ctx.Request.HasEntityBody)
                {
                    using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8))
                        body = reader.ReadToEnd();
                }

                string responseJson;
                int status = 200;
                int timeoutMs = 5000;
                if (path == "/import" && method == "POST")
                {
                    timeoutMs = 3_600_000; // 60 min - full regenerated-map import
                    responseJson = Dispatch(timeoutMs, () => HandleImport(body));
                }
                else if (path == "/cable/width" && method == "POST")
                {
                    responseJson = Dispatch(timeoutMs, () => HandleCableWidth(body));
                }
                else if (path == "/cable/length" && method == "POST")
                {
                    responseJson = Dispatch(timeoutMs, () => HandleCableLength(body));
                }
                else if (path == "/lighting/realtime" && method == "POST")
                {
                    timeoutMs = 60_000;
                    responseJson = Dispatch(timeoutMs, () => HandleRealtimeLighting(body));
                }
                else if (path == "/selection" && method == "GET")
                {
                    responseJson = Dispatch(timeoutMs, HandleSelection);
                }
                else if (path == "/status" && method == "GET")
                {
                    responseJson = Dispatch(timeoutMs, HandleStatus);
                }
                else
                {
                    status = 404;
                    responseJson = "{\"ok\":false,\"error\":\"unknown endpoint\"}";
                }
                WriteResponse(ctx, status, responseJson);
            }
            catch (Exception ex)
            {
                WriteResponse(ctx, 500, $"{{\"ok\":false,\"error\":\"{Escape(ex.Message)}\"}}");
            }
        }

        // Run a Unity-API-touching delegate on the main thread, block the
        // listener thread until it finishes, return its JSON output.
        private static string Dispatch(int timeoutMs, Func<string> mainThreadFn)
        {
            string result = null;
            string err = null;
            using (var done = new ManualResetEventSlim(false))
            {
                _mainThreadActions.Enqueue(() =>
                {
                    try { result = mainThreadFn(); }
                    catch (Exception ex) { err = ex.Message; }
                    finally { done.Set(); }
                });
                if (!done.Wait(timeoutMs))
                    return "{\"ok\":false,\"error\":\"timeout waiting for main thread\"}";
            }
            if (err != null) return $"{{\"ok\":false,\"error\":\"{Escape(err)}\"}}";
            return result ?? "{\"ok\":false,\"error\":\"empty result\"}";
        }

        private static void DrainMainThreadQueue()
        {
            while (_mainThreadActions.TryDequeue(out var act))
            {
                try { act(); } catch (Exception ex) { S2Log.Error($"[S2 Bridge] {ex}"); }
            }
        }

        // ---- Endpoint handlers (run on main thread) -----------------------

        private static string HandleStatus()
        {
            var activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            string scene = activeScene.name;
            // "has_map" = the most recently imported map's root GameObject
            // is still present in the scene. Domain reloads can clear the
            // static map-name cache, so fall back to the active scene root.
            string last = S2BridgeImporter.LastImportedMapName;
            bool hasMap = FindRootInScene(activeScene, last) != null;
            if (!hasMap && !string.IsNullOrEmpty(scene))
            {
                var root = FindRootInScene(activeScene, scene);
                hasMap = root != null;
                if (hasMap) S2BridgeImporter.LastImportedMapName = root.name;
            }
            return $"{{\"ok\":true,\"version\":\"{Version}\",\"scene\":\"{Escape(scene)}\",\"has_map\":{(hasMap ? "true" : "false")}}}";
        }

        private static GameObject FindRootInScene(UnityEngine.SceneManagement.Scene scene, string name)
        {
            if (!scene.IsValid() || string.IsNullOrEmpty(name)) return null;
            foreach (var root in scene.GetRootGameObjects())
                if (root != null && root.name == name)
                    return root;
            return null;
        }

        private static string HandleSelection()
        {
            var go = Selection.activeGameObject;
            if (go == null) return "{\"ok\":true,\"selected\":false}";

            // Walk up to the cable root if a sub-mesh was clicked. Cables
            // are MeshFilter children directly under a GO named for the
            // entity_id (e.g. "path_particle_rope_clientside_42").
            var cableRoot = FindCableAncestor(go.transform);
            string kind;
            float radius = -1f;
            if (cableRoot != null)
            {
                kind = "cable";
                radius = MeasureCableRadius(cableRoot);
                go = cableRoot.gameObject;
            }
            else if (go.GetComponent<Light>() != null) kind = "light";
            else if (go.GetComponent<MeshRenderer>() != null) kind = "mesh";
            else kind = "other";

            string radiusJson = radius >= 0 ? $",\"radius\":{radius.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : "";
            return $"{{\"ok\":true,\"selected\":true,\"name\":\"{Escape(go.name)}\",\"kind\":\"{kind}\"{radiusJson}}}";
        }

        private static string HandleImport(string body)
        {
            string mapDir = ExtractField(body, "map_dir");
            float scale = ExtractFloat(body, "adenex_scale", 2.3f);
            if (string.IsNullOrEmpty(mapDir))
                return "{\"ok\":false,\"error\":\"map_dir required\"}";

            // Mirror the four user-facing toggles into static options the
            // C# importer reads during its spawn / texture phases. Defaults
            // match the historical behavior (everything on, 4K textures)
            // so older clients that don't send these fields keep working.
            S2BridgeImporter.Options.SpawnCables           = ExtractBool(body, "spawn_cables", true);
            S2BridgeImporter.Options.SpawnEnvironmentLight = ExtractBool(body, "spawn_environment_light", true);
            S2BridgeImporter.Options.SpawnLightEntities    = ExtractBool(body, "spawn_light_entities", true);
            S2BridgeImporter.Options.MaxTextureSize        = (int)ExtractFloat(body, "max_texture_size", 4096f);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            S2BridgeImporter.ImportFromMapDir(mapDir, scale);
            sw.Stop();
            return $"{{\"ok\":true,\"took_ms\":{sw.ElapsedMilliseconds}}}";
        }

        private static string HandleRealtimeLighting(string body)
        {
            string mapDir = ExtractField(body, "map_dir");
            if (!S2BakeLighting.RestoreRealtimeFromMapDirQuiet(mapDir, out string message))
                return $"{{\"ok\":false,\"error\":\"{Escape(message)}\"}}";
            return $"{{\"ok\":true,\"message\":\"{Escape(message)}\"}}";
        }

        private static string HandleCableWidth(string body)
        {
            string name = ExtractField(body, "name");
            float radius = ExtractFloat(body, "radius", -1f);
            if (string.IsNullOrEmpty(name) || radius <= 0f)
                return "{\"ok\":false,\"error\":\"name + radius required\"}";

            float applied = S2BridgeImporter.ResizeCable(name, radius);
            if (applied < 0f)
                return $"{{\"ok\":false,\"error\":\"cable not found: {Escape(name)}\"}}";
            return $"{{\"ok\":true,\"applied_radius\":{applied.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}";
        }

        private static string HandleCableLength(string body)
        {
            string name = ExtractField(body, "name");
            float lengthFactor = ExtractFloat(body, "length_factor", -1f);
            if (string.IsNullOrEmpty(name) || lengthFactor <= 0f)
                return "{\"ok\":false,\"error\":\"name + length_factor required\"}";

            float applied = S2BridgeImporter.ResizeCableLength(name, lengthFactor);
            if (applied < 0f)
                return $"{{\"ok\":false,\"error\":\"cable not found: {Escape(name)}\"}}";
            return $"{{\"ok\":true,\"applied_length_factor\":{applied.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}";
        }

        // ---- Helpers ------------------------------------------------------

        private static Transform FindCableAncestor(Transform t)
        {
            // Cable GameObjects sit directly under "Wires" with a
            // MeshFilter+MeshRenderer pair. Walk up until we find one.
            var cur = t;
            while (cur != null)
            {
                if (cur.parent != null && cur.parent.name == "Wires" && cur.GetComponent<MeshFilter>() != null)
                    return cur;
                cur = cur.parent;
            }
            return null;
        }

        // The tube mesh stores radius indirectly — read the bounds extent on
        // the perpendicular axis and divide by 2. Good enough for display.
        private static float MeasureCableRadius(Transform cableRoot)
        {
            var mf = cableRoot.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null) return -1f;
            var b = mf.sharedMesh.bounds;
            // Tube width = 2 * radius on the two short axes; pick the smaller of x/y/z extents.
            return Mathf.Min(b.extents.x, Mathf.Min(b.extents.y, b.extents.z));
        }

        private static void WriteResponse(HttpListenerContext ctx, int status, string json)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.OutputStream.Close();
            }
            catch { }
        }

        // Tiny JSON field extractors — body is small and well-formed (we
        // own both ends), full parser would be overkill.
        private static string ExtractField(string body, string field)
        {
            if (string.IsNullOrEmpty(body)) return null;
            string needle = $"\"{field}\"";
            int i = body.IndexOf(needle, StringComparison.Ordinal);
            if (i < 0) return null;
            int colon = body.IndexOf(':', i + needle.Length);
            if (colon < 0) return null;
            int q1 = body.IndexOf('"', colon);
            if (q1 < 0) return null;
            int q2 = body.IndexOf('"', q1 + 1);
            if (q2 < 0) return null;
            return body.Substring(q1 + 1, q2 - q1 - 1).Replace("\\\\", "\\").Replace("\\\"", "\"");
        }

        // JSON booleans land as the bare literals `true` / `false` in the
        // Python urllib payload — trivial pattern match is enough.
        private static bool ExtractBool(string body, string field, bool fallback)
        {
            if (string.IsNullOrEmpty(body)) return fallback;
            string needle = $"\"{field}\"";
            int i = body.IndexOf(needle, StringComparison.Ordinal);
            if (i < 0) return fallback;
            int colon = body.IndexOf(':', i + needle.Length);
            if (colon < 0) return fallback;
            string slice = body.Substring(colon + 1, Math.Min(8, body.Length - colon - 1)).TrimStart();
            if (slice.StartsWith("true",  StringComparison.OrdinalIgnoreCase)) return true;
            if (slice.StartsWith("false", StringComparison.OrdinalIgnoreCase)) return false;
            return fallback;
        }

        private static float ExtractFloat(string body, string field, float fallback)
        {
            if (string.IsNullOrEmpty(body)) return fallback;
            string needle = $"\"{field}\"";
            int i = body.IndexOf(needle, StringComparison.Ordinal);
            if (i < 0) return fallback;
            int colon = body.IndexOf(':', i + needle.Length);
            if (colon < 0) return fallback;
            int end = colon + 1;
            while (end < body.Length && (char.IsDigit(body[end]) || body[end] == '.' || body[end] == '-' || body[end] == 'e' || body[end] == 'E' || body[end] == '+' || body[end] == ' '))
                end++;
            string slice = body.Substring(colon + 1, end - colon - 1).Trim();
            if (float.TryParse(slice, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
                return v;
            return fallback;
        }

        private static string Escape(string s) =>
            s == null ? "" : s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "");
    }
}
