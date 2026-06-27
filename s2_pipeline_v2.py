"""
CS2MapToolV2 — orchestrator script.

Drives Adenex's read-layer pipeline (lib/s2_main_importer.py — verbatim port
of Script4_MainImporter) followed by the Blender FBX conversion stage
(blender/blender_script.py — verbatim Adenex). Exposes a single entrypoint
`run_pipeline(settings, callback=None)` that the V2 PyQt6 UI invokes.

Stage map (1:1 with Adenex's UE5 tool — no manifest layer, the C# importer
reads the same JSON + FBX + materials/ tree Adenex's UE5 widget reads):
  1. Decompile + parse + write models / entity_data / materials JSONs
     -> handled inside `s2_main_importer.run(cfg)`.
  2. Convert vmdl_c -> FBX in Blender
     -> headless Blender subprocess running `blender/blender_script.py`.
  3. Verify the on-disk artifacts the Unity importer needs are all present
     -> `verify_artifacts` confirms <map>_models.json, <map>_materials.json,
        <map>_entity_data.json and the fbx/ folder exist.

This orchestrator is intentionally thin: any data-shaping logic lives in
the ported Adenex modules, not here.
"""

from __future__ import annotations

import os
import subprocess
import sys
import json
from dataclasses import asdict
from pathlib import Path
from typing import Any, Callable, Dict, Optional

# --- Path setup ---------------------------------------------------------
_HERE = Path(__file__).resolve().parent
_LIB = _HERE / "lib"
_BLENDER = _HERE / "blender"
sys.path.insert(0, str(_LIB))

# Importing s2_main_importer triggers Adenex's init log lines on stdout.
# That's intentional — the UI worker forwards stdout to the console pane.
import s2_main_importer as s4  # noqa: E402
import adenexlib as adl  # noqa: E402
import s2_native_lightmaps as s2lm  # noqa: E402

CallbackT = Optional[Callable[[str], None]]


def _emit(callback: CallbackT, msg: str) -> None:
    if callback:
        callback(msg)
    else:
        print(msg)


def _native_lightmap_extract_enabled(settings: Dict[str, Any]) -> bool:
    """Keep the expensive, currently-unused native bake extraction opt-in."""
    return bool(settings.get(
        "extract_native_lightmaps",
        settings.get("enable_native_lightmaps", False),
    ))


# ------------------------------------------------------------------------
#  Stage 1+2: decompile + parse + write JSONs
# ------------------------------------------------------------------------

def run_decompile_and_parse(settings: Dict[str, Any], callback: CallbackT = None) -> Dict[str, str]:
    """Run the Adenex Script4 pipeline against the V2 settings.
    Returns a dict with the three output JSON paths plus map_dir.
    """
    cfg = s4.ScriptConfig(
        game="CS2",
        map_name=settings.get("map_name", ""),
        decompiler_path=settings.get("cli_path", ""),
        game_folder=settings.get("cs2_game_root", ""),
        game_decompiled_folder=settings.get("decompiled_root", ""),
        map_vpk_file=settings.get("map_vpk", ""),
        extended_log=bool(settings.get("extended_log", True)),
        widget_version=2.0,
        force_redecompile_textures=bool(
            settings.get("force_recompile_textures",
                settings.get("force_redecompile_textures", False))
        ),
    )

    _emit(callback, f"[V2] Stage 1+2 starting (map={cfg.map_name})")
    _emit(callback, f"[V2] Config: {asdict(cfg)}")

    # Adenex's run() writes to module globals; ensure they're cleared so a
    # previous run's leftovers don't mask a current failure.
    s4.bp_success = False
    s4.bp_models_filepath = ""
    s4.bp_skybox_vpk_file = ""
    s4.bp_map_dir = ""

    s4.run(cfg)

    if not s4.bp_success:
        raise RuntimeError("Stage 1+2 failed (s2_main_importer.run reported failure). See log.")

    return {
        "models_filepath": s4.bp_models_filepath,
        "map_dir": s4.bp_map_dir,
        "skybox_vpk_file": s4.bp_skybox_vpk_file,
    }


# ------------------------------------------------------------------------
#  Stage 3: Blender FBX conversion
# ------------------------------------------------------------------------

def run_blender_conversion(settings: Dict[str, Any], models_filepath: str,
                           callback: CallbackT = None) -> bool:
    """Invoke headless Blender on the Adenex blender_script.py with the
    same argv layout Adenex uses (sys.argv[5..7] = models_filepath, scale,
    decompiled_root). Streams BLENDER_PROGRESS lines to the callback."""
    blender_exe = settings.get("blender_exe", "")
    if not blender_exe or not os.path.isfile(blender_exe):
        raise FileNotFoundError(f"Blender executable not found: {blender_exe!r}")

    blender_script = str(_BLENDER / "blender_script.py")
    scale = settings.get("scale", 2.3)
    decompiled_root = settings.get("decompiled_root", "")

    cmd = [
        blender_exe, "-b", "-P", blender_script,
        "--", models_filepath, str(scale), decompiled_root,
    ]
    _emit(callback, f"[V2] Stage 3 (Blender) starting: {' '.join(cmd)}")

    proc = subprocess.Popen(
        cmd,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    success = False
    assert proc.stdout is not None
    for line in proc.stdout:
        line = line.rstrip("\n")
        if "F I N I S H E D" in line:
            success = True
        if line.startswith("BLENDER_PROGRESS:"):
            _emit(callback, line)
        elif line.strip():
            _emit(callback, f"[blender] {line}")

    proc.wait()
    if not success:
        _emit(callback, "[V2] Blender did not reach FINISHED marker — partial output likely.")
    return success


# ------------------------------------------------------------------------
#  Stage 4: verify on-disk artifacts the Unity importer will read
# ------------------------------------------------------------------------

REQUIRED_JSON_SUFFIXES = ("_models.json", "_materials.json", "_entity_data.json")


def verify_artifacts(settings: Dict[str, Any], map_dir: str,
                     callback: CallbackT = None) -> Dict[str, Any]:
    """Confirm the artifacts S2ImporterV2 reads directly are all present.

    The Unity importer points at `<map_dir>` and consumes the same files
    Adenex's UE5 widget consumes:
      - `<map_dir>/<map_name>_models.json`
      - `<map_dir>/<map_name>_materials.json`
      - `<map_dir>/<map_name>_entity_data.json`
      - `<map_dir>/fbx/`  (FBX files Blender produced)
      - `<decompiled_root>/materials/...` and `<decompiled_root>/<vmat-paths>.png/.tga`
        (resolved per-vmat by the importer, not pre-staged here)
    """
    map_name = settings.get("map_name") or os.path.basename(map_dir)
    report: Dict[str, Any] = {"map_dir": map_dir, "map_name": map_name}

    missing: list[str] = []
    models_path = os.path.join(map_dir, f"{map_name}_models.json")
    for suffix in REQUIRED_JSON_SUFFIXES:
        p = os.path.join(map_dir, f"{map_name}{suffix}")
        report[f"json{suffix}"] = p
        if not os.path.isfile(p):
            missing.append(p)

    fbx_dir = os.path.join(map_dir, "fbx")
    report["fbx_dir"] = fbx_dir
    if not os.path.isdir(fbx_dir):
        missing.append(fbx_dir)
    else:
        report["fbx_count"] = sum(
            1 for f in os.listdir(fbx_dir) if f.lower().endswith(".fbx")
        )

    if missing:
        msg = "Missing artifacts:\n  - " + "\n  - ".join(missing)
        _emit(callback, f"[V2] Stage 4 (verify) FAILED.\n{msg}")
        raise FileNotFoundError(msg)

    progress_path = os.path.join(map_dir, "blender_progress.json")
    if os.path.isfile(progress_path):
        msg = (
            f"Blender conversion is not finished for {map_dir}.\n"
            f"Progress file still exists: {progress_path}\n"
            "Run/Resume Stage 3 (Blender) before importing into Unity."
        )
        _emit(callback, f"[V2] Stage 4 (verify) FAILED.\n{msg}")
        raise RuntimeError(msg)

    try:
        with open(models_path, encoding="utf-8") as f:
            models_data = json.load(f)
    except Exception as exc:
        msg = f"Could not read models JSON after Blender stage: {models_path}\n{exc}"
        _emit(callback, f"[V2] Stage 4 (verify) FAILED.\n{msg}")
        raise RuntimeError(msg) from exc

    mesh_data_count = 0
    for category in ("map_models", "skybox_models", "map_props_models", "skybox_props_models"):
        for model in models_data.get(category, []) or []:
            mesh_data = model.get("mesh_data")
            if isinstance(mesh_data, list) and mesh_data:
                mesh_data_count += 1

    report["mesh_data_models"] = mesh_data_count
    if mesh_data_count == 0:
        msg = (
            f"Models JSON has no Blender mesh_data: {models_path}\n"
            "The Unity bridge needs mesh_data names/material slots from Stage 3; "
            "raw parsed_data imports are incomplete and can produce gray/missing meshes."
        )
        _emit(callback, f"[V2] Stage 4 (verify) FAILED.\n{msg}")
        raise RuntimeError(msg)

    _emit(
        callback,
        f"[V2] Stage 4 (verify) OK. JSONs + {report.get('fbx_count', 0)} FBX "
        f"+ {mesh_data_count} mesh_data model entries present in {map_dir}",
    )
    return report


# ------------------------------------------------------------------------
#  Public entrypoint
# ------------------------------------------------------------------------

def run_pipeline(settings: Dict[str, Any], callback: CallbackT = None) -> Dict[str, Any]:
    """End-to-end V2 pipeline."""
    artifacts = run_decompile_and_parse(settings, callback)
    if _native_lightmap_extract_enabled(settings):
        try:
            artifacts["native_lightmaps"] = s2lm.extract(
                settings, artifacts["map_dir"], callback)
        except Exception as exc:
            _emit(callback, f"[V2] Native CS2 lightmap extraction skipped/failed: {exc}")
    else:
        _emit(callback, "[V2] Native CS2 lightmap extraction disabled (fast path).")
    blender_ok = run_blender_conversion(settings, artifacts["models_filepath"], callback)
    artifacts["blender_ok"] = blender_ok
    if blender_ok:
        artifacts["verify"] = verify_artifacts(settings, artifacts["map_dir"], callback)
    else:
        _emit(callback, "[V2] Skipping Stage 4 (verify) because Blender did not finish.")
    return artifacts


if __name__ == "__main__":
    # Minimal CLI for manual testing: `python s2_pipeline_v2.py <settings.json>`
    import json as _json
    if len(sys.argv) < 2:
        print("usage: python s2_pipeline_v2.py <settings.json>", file=sys.stderr)
        sys.exit(2)
    with open(sys.argv[1], "r", encoding="utf-8") as _f:
        _settings = _json.load(_f)
    result = run_pipeline(_settings)
    print("---")
    print(_json.dumps(result, indent=2))
