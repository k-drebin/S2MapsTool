# Changelog

## 1.1.0 - 2026-06-27

Unity bridge and importer stability release. Existing users should install or
update the bundled S2Bridge package from Settings, then refresh/reimport the
affected map assets in Unity.

### Standalone tool

- Ships the full Unity bridge package source inside the release bundle so
  the Settings tab can install/update `Packages/com.s2bridge` consistently.
- Adds repo hygiene for release builds: generated build folders, local
  settings, virtualenvs, and backup files are ignored.
- Keeps the standalone and bundled bridge version gate at `1.1.0`.

### Unity bridge (`com.s2bridge`)

- Adds Unity 6 / URP 17 package compatibility for clustered light-loop shader
  keywords and reflection-probe variants.
- Hardens texture import for Unity 6 async imports and filename-token
  linear/normal classification.
- Improves CS2 light import by reading modern lumens/candelas before legacy
  brightness values.
- Fixes Inferno decal blend handling so masked/color overlays do not import
  as black multiply decals.
- Adds envblend material debug views and realtime compensation defaults for
  diagnosing albedo, vertex paint, blend masks, and lighting compensation.
- Persists the accepted `agg_c02442_0` Inferno floor fix in the importer:
  keep `floor_03` texture routing and only adjust envblend scalar/color
  values for the `floor_03` vertex-power clone.

## 1.0.1 — 2026-05-03

Lighting + skybox + cable color fixes. Re-import any existing maps after
updating the bundled S2Bridge package via Settings - no re-decompile needed.

### Standalone tool

- `env_sky.skyname` parser (Stage 1+2): strips the `resource_name:"..."`
  wrapper that CS2 emits on some maps. Future decompiles of `de_inferno`,
  `de_cache`, `de_nuke` (and any other map that hit the wrapper form) will
  now produce a clean skyname so the Unity-side skybox import resolves
  correctly. Existing JSONs work without re-decompile because the bridge
  also strips defensively.

### Unity bridge (`com.s2bridge`)

- New `SetupRenderEnvironment` import phase. Every map now gets:
  - Ambient + reflections driven from the env_sky cubemap (when present),
    with a warm trilight fallback when not.
  - Linear desert-haze fog (warm sand color, 80 to 1200 distance).
  - A per-map `VolumeProfile` saved at
    `Assets/CSGO/Maps/<map>/Lighting/<map>_volume.asset` containing
    ACES tonemapping, ColorAdjustments (post-exposure +0.3, contrast +8,
    saturation +5), Bloom (intensity 0.5, threshold 1.1), and Vignette
    (intensity 0.18, smoothness 0.4).
  - A `PostProcessing_Volume` Global Volume parented under the map root.
- Defensive `SanitizeSkyname` in `ApplySkyboxFromEnvSky` strips the
  `resource_name:"..."` wrapper at the C# layer too, so users with
  pre-1.0.1 decompiles get the skybox without re-running Stage 1+2.
- Cable color regression fix. Cables now render at the correct dark grey
  (or per-rope tint) instead of white. Root cause: URP/Lit's `_BaseColor`
  lives inside the SRP-Batcher `UnityPerMaterial` CBUFFER, and
  `MaterialPropertyBlock` writes to that CBUFFER silently no-op on most
  URP versions - every rope was rendering the shared material's default
  white. Fix caches one `Material` per unique resolved color (dust2's 117
  ropes collapse to a single grey material) with the color baked onto
  `_BaseColor` directly.

### Known issues (carried from 1.0.0)

- Lighting parity is close to CS2 but not pixel-perfect; native CS2
  lightmap atlas re-use is not yet wired (no Unity bake required for
  acceptable results - the volume + cubemap + fog combo reads as "lit"
  rather than raw albedo).
- `de_cache` still has multiple post-import issues beyond the skybox
  parser fix; `de_mirage` / `de_dust2` / `de_inferno` / `de_nuke` are
  more reliable.
- `func_*` props occasionally land at world origin instead of their
  entity origin; diagnostic logging in place, will land in a follow-up.
- Vertex tints packed in TEXCOORD_6 / TEXCOORD_7 not unpacked by the
  cs2_* shader family; painted blend variations look flat until that
  lands.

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
