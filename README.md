# S2MapsTool

Decompiles a CS2 (Counter-Strike 2) map VPK and reconstructs it inside Unity URP — meshes, materials, lights, light probes, cables, skybox. The Unity-side importer ships inside the standalone tool; you don't install it separately.

> Status: **v1.0.0** — public testing release. Lighting parity and a few specific maps still rough; see [Known Issues](#known-issues).

> **Built on top of [Adenex](https://www.unrealengine.com/marketplace/en-US/profile/Adenex)'s S2 Maps Tool for Unreal Engine.** This Unity URP port exists only because URP is what I needed for cinematic work — see [Credits](#credits--acknowledgements).

---

## Screenshots

| Standalone tool | Unity bridge |
|---|---|
| ![Map tab](docs/screenshots/standalone-map-tab.png) | ![Bridge window](docs/screenshots/bridge-window.png) |
| ![Settings tab](docs/screenshots/standalone-settings-tab.png) | ![Imported map in Unity](docs/screenshots/imported-map.jpg) |

---

## Install

### Prerequisites

| | |
|---|---|
| **Windows 10 / 11** | x64. Mac and Linux are not supported. |
| **CS2** | Local install. Tool reads VPKs from your Steam library; no game files are redistributed. |
| **Source2Viewer-CLI** | [valveresourceformat.github.io](https://valveresourceformat.github.io/) — decompiles CS2 assets. ~30 MB. |
| **Blender 4.0** with the [SourceIO addon](https://github.com/REDxEYE/SourceIO) | Headless FBX conversion. |
| **Unity 2022.3 LTS+** | URP. URP itself is auto-installed by the bridge package on first sync. |

### Tool

1. Download `S2MapsTool-v1.0.0.zip` from the [Releases page](https://github.com/k-drebin/S2MapsTool/releases/latest).
2. Unzip anywhere — keep the whole `S2MapsTool/` folder together (the `.exe` needs the sibling `_internal/` folder next to it).
3. Double-click `S2MapsTool.exe`. Windows SmartScreen may flag the unsigned binary on first run — click "More info" → "Run anyway".
4. **Settings** tab → fill in:
   - **Blender Executable** — e.g. `C:\Program Files\Blender Foundation\Blender 4.0\blender.exe`
   - **Decompiler Executable** — your `Source2Viewer-CLI.exe`
   - **Game Folder** — your CS2 install (`...\steamapps\common\Counter-Strike Global Offensive`)
   - **Game Decompiled Folder** — where the decompile output goes (any writable folder; defaults work)
   - **Unity Project Folder** — root of the Unity project you want maps imported into

### Bridge (Unity-side importer + shaders)

You install the Unity bridge **from the standalone tool**, not via Unity Package Manager.

1. In the standalone, **Settings** tab → set the **Unity Project Folder** to the project root (the folder containing `Assets/` and `Packages/`).
2. Click **Install / Update S2Bridge** (red button). The dialog confirms the package landed in your Unity project.
3. Open Unity. UPM will auto-resolve the URP dependency on first load (10–30 seconds). When the compile pass finishes, `Tools → S2 Bridge` opens the bridge window.
4. **Settings tab → Configure URP** to apply the recommended URP settings (Forward+, HDR, additional light shadows, Linear color space). One-shot, per project.

Updates: each new release of the standalone bumps the bundled bridge version. The next time you click **Install / Update S2Bridge** (or run a map import), the version-gated sync picks up the newer package and overwrites the installed copy. Equal versions no-op; older bundled refuses to downgrade.

---

## How it works — running an import

The standalone has three stage buttons. **They are NOT one combined run**; click them in order, one at a time.

| Step | Button | What it does |
|---|---|---|
| 1 | **DECOMPILE MAP** | Runs Source2Viewer-CLI on the chosen VPK; parses worldnodes, entities, materials, lights, cables, sky settings. |
| 2 | **CONVERT MAP AND PROPS** | Spawns headless Blender to convert every model referenced by the map into FBX. |
| 3 | **IMPORT MAP** | Syncs the bundled S2Bridge package into your Unity project, then reconstructs the map in the active scene. |

> **Important:** _Import Map_ does **not** re-run Decompile or Convert. It only brings an already-decompiled map into Unity. If the map's data files don't exist on disk yet, you'll get a "Run Decompile Map and Convert Map and Props first" error. This is intentional — re-importing into Unity should be cheap and instant.

The Unity bridge window (`Tools → S2 Bridge`) has its own **IMPORT MAP** button which does the same Unity-side import against any map folder you've already decompiled — handy if you want to re-import without launching the standalone.

### What gets imported

- **Meshes**: every world mesh + entity-bound prop / func placed at its CS2 world position with the right rotation and scale.
- **Materials**: per-VMAT, with Color / Normal / ORM / blend masks bound to the right shader (surface, blend, decal, water, foliage).
- **Textures**: copied with the right import settings (linear vs sRGB, normal-map flag).
- **Lights**: directional (sun) + point + spot + barn lights with CS2-calibrated intensity / range / color.
- **Cables**: ropes as procedural hex-tube meshes with catenary slack.
- **Skybox**: env_sky cubemap + 3D-skybox geometry, scaled per CS2's sky_camera.
- **Scene save**: imported scene auto-saves into your Unity project.

### Live editing

After an import, the bridge stays connected. Select a cable in Unity → its name and radius populate the standalone's **Misc → CABLES** tab. Edit the radius, the cable rebuilds in the scene live (no re-import).

---

## Diagnostics

Console clutter is suppressed by default. Hard errors still print to the Unity Console.

To capture warnings for debugging:

1. Unity → `Tools → S2 Bridge → Settings tab`.
2. Toggle **Save Logs to File** on.
3. **Open Log Folder** to reveal the log directory inside your Unity project.
4. Re-run the import. The file accumulates `[YYYY-MM-DD HH:mm:ss] [LEVEL] message` lines for every importer step.

---

## Known issues

- **Lighting** — directional sun + per-light intensity calibration are close to CS2 but not pixel-perfect. Some maps need a manual exposure tweak in URP's Volume framework after import. CS2 native lightmap atlas re-use is on the roadmap; until then Unity has to bake its own (Window → Rendering → Lighting → Generate Lighting).
- **`de_cache`** — has multiple post-import issues currently (skybox key extraction misses, some props placed at world origin). Other maps (`de_mirage`, `de_dust2`, `de_inferno`, `de_nuke`) are more reliable.
- **Skybox warning on `de_nuke` / `de_inferno` / `de_cache`** — the standalone's env_sky parser trips on a less-common entity form. Skybox is skipped on those maps; rest of the import is unaffected.
- **`func_*` props at map origin** — `func_buyzone` / `func_brush` etc. occasionally land at `(0,0,0)` instead of their entity origin. Will land in a follow-up patch.
- **Vertex colors** — CS2 packs vertex tints into UV channels the shaders don't unpack yet. Painted blend variations look flat until that lands.
- **Windows only** — Mac / Linux are not supported.

---

## Credits & acknowledgements

This project would not exist without **[Adenex](https://www.unrealengine.com/marketplace/en-US/profile/Adenex)** and the **S2 Maps Tool** for Unreal Engine. The decompile / parse / import pipeline implemented here — phase order, material precedence, light calibration, sky_camera attach pattern, vertex-paint blend math, every gotcha that took someone weeks to figure out — is a port of Adenex's work to Unity URP. All credit for the underlying technique belongs to Adenex.

**If you're on Unreal, buy the original on the [Unreal Marketplace](https://www.unrealengine.com/marketplace/en-US/profile/Adenex)** — it's the polished, supported product. This Unity port exists only because Unity URP is what I needed for cinematic work, and is not affiliated with Adenex.

CS2 / Source 2 game assets are © Valve Corporation. This tool does not bundle, redistribute, or extract any Valve assets — it only operates on data the user has decompiled from their own legally-obtained Counter-Strike 2 installation. Not affiliated with or endorsed by Valve.

---

## License

MIT — see [LICENSE](LICENSE).
