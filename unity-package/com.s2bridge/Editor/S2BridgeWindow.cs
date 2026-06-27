// Unified S2 Bridge editor window. UIToolkit (UXML + USS) implementation
// so the look matches the standalone PyQt tool's crimson-on-black palette
// without the IMGUI styling limits.
//
// Tabs:
//   Map   - pick a decompiled map from a dropdown and import it.
//   Misc  - bulk Foliage Wind enable/disable.
//   Setup - one-click URP pipeline configuration.
//
// Primary entry point under Tools/S2 Bridge, with a Window menu fallback.

using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

namespace S2Bridge
{
    internal sealed class S2BridgeWindow : EditorWindow
    {
        private const string EditorPrefsKey = "S2Bridge.DecompiledRoot";
        private const float  DefaultScale   = 2.3f;
        private const string Version        = "1.1.0";

        private string _decompiledRoot = "";
        private List<string> _mapDirs  = new List<string>();
        private List<string> _mapNames = new List<string>();

        private TextField     _rootField;
        private DropdownField _mapDropdown;
        private Label         _mapStatus;
        private Label         _mapPath;
        private Label         _miscMapPath;
        private Button        _importBtn;
        private int           _selectedMapIndex = -1;

        private VisualElement _pageMap, _pageMisc, _pageSettings;
        private Button        _tabMap,  _tabMisc,  _tabSettings;

        [MenuItem("Tools/S2 Bridge", false, 2000)]
        public static void Open()
        {
            OpenWindow();
        }

        [MenuItem("Window/S2 Bridge", false, 2000)]
        public static void OpenFromWindowMenu()
        {
            OpenWindow();
        }

        private static void OpenWindow()
        {
            // Force-close any existing instance first. GetWindow<T> would
            // return the existing window with its serialized showMode, so a
            // bridge that was once docked stays docked even after we switch
            // Open() to utility mode. CreateInstance + ShowUtility on a fresh
            // instance every time guarantees the chrome stays minimal: OS
            // title bar + our UXML header, no tab strip.
            //
            // Trade-off: utility windows float above the rest of the Editor.
            // Acceptable because S2 Bridge is a "pick a map, hit import, walk
            // away" tool, not something the user docks beside the Scene view.
            foreach (var existing in Resources.FindObjectsOfTypeAll<S2BridgeWindow>())
            {
                if (existing != null) existing.Close();
            }

            var win = CreateInstance<S2BridgeWindow>();
            win.titleContent = new GUIContent("S2 Bridge");
            win.minSize = new Vector2(560, 400);
            win.ShowUtility();
        }

        private void OnEnable()
        {
            EditorSceneManager.activeSceneChangedInEditMode += OnActiveSceneChangedInEditMode;
        }

        private void OnDisable()
        {
            EditorSceneManager.activeSceneChangedInEditMode -= OnActiveSceneChangedInEditMode;
        }

        public void CreateGUI()
        {
            // Locate the UXML/USS pair next to this script. Works whether
            // the script lives in a UPM package (Packages/com.s2bridge/...)
            // or in Assets/ during dev — AssetDatabase resolves both.
            var scriptDir = ResolveScriptDir();
            var uxml = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(scriptDir + "/S2BridgeWindow.uxml");
            var uss  = AssetDatabase.LoadAssetAtPath<StyleSheet>     (scriptDir + "/S2BridgeWindow.uss");
            if (uxml == null || uss == null)
            {
                rootVisualElement.Add(new Label(
                    "S2Bridge UI assets missing. Reinstall the package."));
                return;
            }

            uxml.CloneTree(rootVisualElement);
            rootVisualElement.styleSheets.Add(uss);

            _rootField   = rootVisualElement.Q<TextField>("decompiled-root");
            _mapDropdown = rootVisualElement.Q<DropdownField>("map-dropdown");
            _mapStatus   = rootVisualElement.Q<Label>("map-status");
            _mapPath     = rootVisualElement.Q<Label>("map-path");
            _miscMapPath = rootVisualElement.Q<Label>("misc-map-path");
            _importBtn   = rootVisualElement.Q<Button>("import-map");
            _pageMap      = rootVisualElement.Q<VisualElement>("page-map");
            _pageMisc     = rootVisualElement.Q<VisualElement>("page-misc");
            _pageSettings = rootVisualElement.Q<VisualElement>("page-settings");
            _tabMap       = rootVisualElement.Q<Button>("tab-map");
            _tabMisc      = rootVisualElement.Q<Button>("tab-misc");
            _tabSettings  = rootVisualElement.Q<Button>("tab-settings");

            rootVisualElement.Q<Label>("header-version").text = "v" + Version;

            _tabMap.clicked      += () => SwitchTab(0);
            _tabMisc.clicked     += () => SwitchTab(1);
            _tabSettings.clicked += () => SwitchTab(2);

            // ---- Map tab wiring ----
            _decompiledRoot = EditorPrefs.GetString(EditorPrefsKey, "");
            if (string.IsNullOrEmpty(_decompiledRoot) || !Directory.Exists(_decompiledRoot))
                _decompiledRoot = AutoDetectDecompiledRoot();
            _rootField.SetValueWithoutNotify(_decompiledRoot);
            _rootField.RegisterValueChangedCallback(evt =>
            {
                _decompiledRoot = evt.newValue;
                EditorPrefs.SetString(EditorPrefsKey, _decompiledRoot);
                RefreshMapList();
            });

            rootVisualElement.Q<Button>("browse-root").clicked += () =>
            {
                string picked = EditorUtility.OpenFolderPanel(
                    "Select decompiled root (folder containing 'maps/')",
                    string.IsNullOrEmpty(_decompiledRoot) ? "" : _decompiledRoot, "");
                if (!string.IsNullOrEmpty(picked))
                {
                    _decompiledRoot = picked.Replace('/', Path.DirectorySeparatorChar);
                    EditorPrefs.SetString(EditorPrefsKey, _decompiledRoot);
                    _rootField.SetValueWithoutNotify(_decompiledRoot);
                    RefreshMapList();
                }
            };

            rootVisualElement.Q<Button>("refresh-maps").clicked += RefreshMapList;

            _mapDropdown.RegisterValueChangedCallback(_ =>
                SetSelectedMapIndex(_mapDropdown.index));

            _importBtn.clicked += () =>
            {
                string capture = GetSelectedMapDir();
                if (string.IsNullOrEmpty(capture)) return;
                // Defer one frame so the UI repaint completes before the
                // importer opens its progress bar (avoids a layout warning).
                EditorApplication.delayCall += () =>
                    S2BridgeImporter.ImportFromMapDir(capture, DefaultScale);
            };

            // ---- Misc tab wiring ----
            rootVisualElement.Q<Button>("wind-enable").clicked  += S2FoliageWindToggle.EnableAll;
            rootVisualElement.Q<Button>("wind-disable").clicked += S2FoliageWindToggle.DisableAll;
            rootVisualElement.Q<Button>("bake-lighting").clicked += () =>
            {
                S2BakeLighting.ShowBakeQualityPopup();
            };
            rootVisualElement.Q<Button>("restore-realtime-lighting").clicked += () =>
            {
                S2BakeLighting.RestoreRealtimeFromMapDir(null);
            };
            rootVisualElement.Q<Button>("cancel-lighting-bake").clicked += S2BakeLighting.CancelBake;
            rootVisualElement.Q<Button>("debug-env-normal").clicked += () =>
                S2BlendDebug.SetEnvBlendDebugView(S2BlendDebug.EnvBlendDebugView.Normal);
            rootVisualElement.Q<Button>("debug-env-albedo").clicked += () =>
                S2BlendDebug.SetEnvBlendDebugView(S2BlendDebug.EnvBlendDebugView.RawAlbedo);
            rootVisualElement.Q<Button>("debug-env-vertex").clicked += () =>
                S2BlendDebug.SetEnvBlendDebugView(S2BlendDebug.EnvBlendDebugView.VertexPaint);
            rootVisualElement.Q<Button>("debug-env-blend").clicked += () =>
                S2BlendDebug.SetEnvBlendDebugView(S2BlendDebug.EnvBlendDebugView.BlendMask);
            rootVisualElement.Q<Button>("debug-env-unlit").clicked += () =>
                S2BlendDebug.SetEnvBlendDebugView(S2BlendDebug.EnvBlendDebugView.NoLighting);
            rootVisualElement.Q<Button>("debug-env-compensated").clicked += () =>
                S2BlendDebug.SetEnvBlendDebugView(S2BlendDebug.EnvBlendDebugView.CompensatedAlbedo);
            rootVisualElement.Q<Button>("debug-env-report").clicked += S2BlendDebug.Verify;

            // ---- Settings tab wiring ----
            rootVisualElement.Q<Button>("configure-urp").clicked += URPSetup.Setup;

            var fileLogsToggle = rootVisualElement.Q<Toggle>("toggle-file-logs");
            var logPathLabel   = rootVisualElement.Q<Label>("log-file-path");
            fileLogsToggle.SetValueWithoutNotify(S2Log.FileLoggingEnabled);
            logPathLabel.text = "File: " + S2Log.LogFilePath;
            fileLogsToggle.RegisterValueChangedCallback(evt =>
            {
                S2Log.FileLoggingEnabled = evt.newValue;
                logPathLabel.text = "File: " + S2Log.LogFilePath;
            });
            rootVisualElement.Q<Button>("open-log-folder").clicked += S2Log.OpenLogFolder;

            RefreshMapList();
            SwitchTab(0);
        }

        // ============================================================
        // Tab switching
        // ============================================================

        private void SwitchTab(int idx)
        {
            _pageMap.style.display      = idx == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            _pageMisc.style.display     = idx == 1 ? DisplayStyle.Flex : DisplayStyle.None;
            _pageSettings.style.display = idx == 2 ? DisplayStyle.Flex : DisplayStyle.None;
            _tabMap     .EnableInClassList("tab-active", idx == 0);
            _tabMisc    .EnableInClassList("tab-active", idx == 1);
            _tabSettings.EnableInClassList("tab-active", idx == 2);
            UpdateMapPath();
        }

        private void UpdateMapPath()
        {
            string path = GetSelectedMapDir();
            if (_mapPath != null) _mapPath.text = path;
            if (_miscMapPath != null) _miscMapPath.text = GetActiveMapDescription();
        }

        private string GetSelectedMapDir()
        {
            int idx = _selectedMapIndex;
            if (idx < 0 || idx >= _mapDirs.Count)
                idx = _mapDropdown != null ? _mapDropdown.index : -1;
            return (idx >= 0 && idx < _mapDirs.Count) ? _mapDirs[idx] : "";
        }

        private void SetSelectedMapIndex(int idx)
        {
            _selectedMapIndex = (idx >= 0 && idx < _mapDirs.Count) ? idx : -1;
            string value = _selectedMapIndex >= 0 ? _mapNames[_selectedMapIndex] : "";

            if (_mapDropdown != null)
                _mapDropdown.SetValueWithoutNotify(value);

            UpdateMapPath();
        }

        private void OnActiveSceneChangedInEditMode(Scene oldScene, Scene newScene)
        {
            UpdateMapPath();
        }

        private static string GetActiveMapDescription()
        {
            var scene = EditorSceneManager.GetActiveScene();
            if (!scene.IsValid() || string.IsNullOrEmpty(scene.name))
                return "Open an imported map scene before using lighting actions.";

            string path = (scene.path ?? "").Replace('\\', '/');
            if (path.IndexOf("/Assets/CSGO/Maps/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                path.StartsWith("Assets/CSGO/Maps/", StringComparison.OrdinalIgnoreCase))
                return scene.name + "    -    " + path;

            return scene.name + "    -    active scene is not under Assets/CSGO/Maps";
        }

        // ============================================================
        // Map list scan
        // ============================================================

        private void RefreshMapList()
        {
            string previousMapDir = GetSelectedMapDir();
            _mapDirs.Clear();
            _mapNames.Clear();

            if (string.IsNullOrEmpty(_decompiledRoot) || !Directory.Exists(_decompiledRoot))
            {
                _mapStatus.text = "Pick a decompiled root with the Browse button.";
                _mapStatus.RemoveFromClassList("status-ok");
                _mapStatus.AddToClassList("status-warn");
                SetMapDropdownChoices(new List<string>());
                SetSelectedMapIndex(-1);
                _importBtn.SetEnabled(false);
                return;
            }

            var seedDirs = new List<string> { _decompiledRoot };
            string mapsSub = Path.Combine(_decompiledRoot, "maps");
            if (Directory.Exists(mapsSub)) seedDirs.Add(mapsSub);

            var found = new List<(string path, DateTime mtime)>();
            foreach (string seed in seedDirs)
            {
                foreach (string sub in Directory.GetDirectories(seed))
                {
                    if (TryAsDecompiledMap(sub, out var t)) found.Add((sub, t));
                    else
                    {
                        foreach (string nested in Directory.GetDirectories(sub))
                            if (TryAsDecompiledMap(nested, out var t2)) found.Add((nested, t2));
                    }
                }
            }

            var seen = new HashSet<string>();
            found.RemoveAll(x => !seen.Add(x.path));
            found.Sort((a, b) => b.mtime.CompareTo(a.mtime));

            foreach (var (path, mtime) in found)
            {
                string mapName = Path.GetFileName(path.TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                _mapDirs.Add(path);
                _mapNames.Add($"{mapName}    -    decompiled {mtime:yyyy-MM-dd HH:mm}");
            }

            SetMapDropdownChoices(_mapNames);
            if (_mapNames.Count > 0)
            {
                int selected = !string.IsNullOrEmpty(previousMapDir)
                    ? _mapDirs.FindIndex(p => string.Equals(p, previousMapDir, StringComparison.OrdinalIgnoreCase))
                    : -1;
                SetSelectedMapIndex(selected >= 0 ? selected : 0);
                _mapStatus.text = $"Found {_mapNames.Count} decompiled map(s). Newest first.";
                _mapStatus.RemoveFromClassList("status-warn");
                _mapStatus.AddToClassList("status-ok");
                _importBtn.SetEnabled(true);
            }
            else
            {
                SetSelectedMapIndex(-1);
                _mapStatus.text = "No decompiled maps under this root.";
                _mapStatus.RemoveFromClassList("status-ok");
                _mapStatus.AddToClassList("status-warn");
                _importBtn.SetEnabled(false);
            }
            UpdateMapPath();
        }

        private void SetMapDropdownChoices(List<string> choices)
        {
            if (_mapDropdown != null)
                _mapDropdown.choices = choices;
        }

        private static bool TryAsDecompiledMap(string dir, out DateTime mtime)
        {
            mtime = DateTime.MinValue;
            string name = Path.GetFileName(dir.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(name)) return false;
            string models    = Path.Combine(dir, $"{name}_models.json");
            string materials = Path.Combine(dir, $"{name}_materials.json");
            string entities  = Path.Combine(dir, $"{name}_entity_data.json");
            if (!File.Exists(models) || !File.Exists(materials) || !File.Exists(entities))
                return false;

            mtime = File.GetLastWriteTime(models);
            var mat = File.GetLastWriteTime(materials);
            var ent = File.GetLastWriteTime(entities);
            if (mat > mtime) mtime = mat;
            if (ent > mtime) mtime = ent;
            return true;
        }

        private static string AutoDetectDecompiledRoot()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] candidates =
            {
                Path.Combine(home, "Desktop", "Decompiled", "maps"),
                Path.Combine(home, "Desktop", "Decompiled"),
                @"C:\CS2_Decompiled\maps",
                @"C:\CS2_Decompiled",
                @"D:\CS2_Decompiled\maps",
                @"D:\CS2_Decompiled",
            };
            foreach (string c in candidates)
                if (Directory.Exists(c)) return c;
            return "";
        }

        private string ResolveScriptDir()
        {
            var ms = MonoScript.FromScriptableObject(this);
            string path = AssetDatabase.GetAssetPath(ms);
            if (string.IsNullOrEmpty(path))
                return "";
            string dir = Path.GetDirectoryName(path);
            return string.IsNullOrEmpty(dir) ? "" : dir.Replace('\\', '/');
        }
    }
}
