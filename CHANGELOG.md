# Changelog

## 1.0.0 — 2026-05-02 (initial public release)

First public test release. Standalone tool + Unity bridge ship as a single
download; the bridge is bundled inside the .exe and synced into the user's
Unity project on demand.

> **Built on top of [Adenex](https://www.unrealengine.com/marketplace/en-US/profile/Adenex)'s
> S2 Maps Tool (Unreal Engine).** Pipeline architecture, material precedence,
> light calibration, and blend math are all derived from Adenex's work.
> If you're on Unreal, buy the original on the Unreal Marketplace.

### Standalone tool (`S2MapsTool.exe`)

- PyQt6 desktop UI: Map / Misc / Settings tabs, frameless window with
  custom titlebar, crimson-on-black palette, scanline backdrop.
- Three-stage pipeline: Decompile Map → Convert Map and Props → Import
  Map. Each stage is independently re-runnable; per-stage state cached
  in `settings.json`.
- Live link to the Unity bridge (HTTP `127.0.0.1:42424`). Header shows
  `Unity: <SceneName>` when the editor is reachable.
- New **Unity Project Folder** field in Settings for one-button install
  / update of the bundled S2Bridge package into a Unity project.
- Real progress bar replaces the per-mesh console-style status during
  runs; pulses indeterminate, snaps full crimson on success.
- Per-instance Unity project root, version-gated package sync, no manual
  UPM URL needed.

### Unity bridge (`com.s2bridge` UPM package)

- Single menu entry: `Tools → S2 Bridge`. Tabbed UIToolkit window —
  Map / Misc / Settings — matches the standalone's styling.
- Phase order mirrors the Adenex Script6 reference: create materials →
  copy FBXes → remap materials → place world meshes → place transformed
  instances → spawn entities → bind prop / func.
- 5 shaders shipped (`S2Source/cs2_surface`, `cs2_blend`, `cs2_decal`,
  `cs2_water`, `cs2_foliage`). Shader properties default to the
  empirically-calibrated 2026-05-02 values (TintSaturation 0.60,
  TintStrength 0.72, VertexChannel 0).
- URP declared as a UPM dependency; auto-installed on first sync into
  fresh projects. Asmdef references URP's Editor + Runtime + Core
  assemblies so the package compiles without manual setup.
- Diagnostics: all info / warnings route through `S2Log`; Console stays
  clean by default. Toggle in Settings tab writes to
  `<UnityProject>/Logs/S2Bridge/s2bridge.log`.
- Light placement honors the CS2 → Source → SourceIO → FBX → Unity
  coord chain: `(-Sx, Sz, -Sy) * scale`. Calibrated 2026-04-26 multipliers
  (omni 0.67, spot 0.90) and per-class formulas.
- Cables: triple-quoted bezier pathnodes parsed correctly; rendered as
  procedural hex tubes with catenary slack. Live width edit via the
  bridge's `/cable/width` endpoint.
- Skybox: per-map `env_sky.skyname` cubemap import + `sky_camera` scale
  applied verbatim per Adenex's pattern.

### Known issues

- Lighting parity is close but not pixel-perfect; CS2 native lightmap
  atlas re-use is deferred until upstream `world.vrman_c` decode lands.
- `de_cache` has multiple post-import issues; `de_mirage` / `de_dust2` /
  `de_inferno` / `de_nuke` are more reliable.
- Skybox parser misses on a less-common `env_sky` entity form
  (`resource_name:"..."` wrapper); affects `de_nuke`, `de_inferno`,
  `de_cache`. Skybox skipped on those; rest of import unaffected.
- Vertex tints packed in TEXCOORD_6/_7 not unpacked by cs2_* shaders.
