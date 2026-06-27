"""Native CS2 lightmap extraction for S2Bridge.

This extracts the global Source 2 lightmap resources from a map VPK and
converts ``lightmap_query_data.kv3`` into compact binary arrays that the
Unity package can import as a chunked native-bake mesh.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
import time
from pathlib import Path
from typing import Any, Callable, Dict, Optional


CallbackT = Optional[Callable[[str], None]]

HEX_RE = re.compile(r"\b[0-9A-Fa-f]{2}\b")

TEXTURE_RESOURCES = {
    "direct_shadows": ("direct_light_shadows.vtex_c", "direct_light_shadows.png"),
    "directional_irradiance": ("directional_irradiance.vtex_c", "directional_irradiance.png"),
    "irradiance": ("irradiance.vtex_c", "irradiance.exr"),
    "debug_chart_color": ("debug_chart_color.vtex_c", "debug_chart_color.png"),
}

QUERY_RESOURCE = "lightmap_query_data.kv3"


def _emit(callback: CallbackT, message: str) -> None:
    if callback:
        callback(message)
    else:
        print(message)


def _source2viewer_flags() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0)


def _safe_rel(path: Path, base: Path) -> str:
    try:
        return path.resolve().relative_to(base.resolve()).as_posix()
    except ValueError:
        return str(path)


def _find_output(root: Path, filename: str) -> Optional[Path]:
    if not root.is_dir():
        return None
    direct = root / filename
    if direct.is_file():
        return direct
    for candidate in root.rglob(filename):
        if candidate.is_file():
            return candidate
    return None


def _run_capture(args: list[str], callback: CallbackT, label: str) -> int:
    _emit(callback, f"[V2] Native CS2 lightmaps: {label}")
    proc = subprocess.Popen(
        args,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        creationflags=_source2viewer_flags(),
    )
    tail: list[str] = []
    assert proc.stdout is not None
    for raw in proc.stdout:
        line = raw.rstrip()
        if line:
            tail.append(line)
            if len(tail) > 8:
                tail.pop(0)
    proc.wait()
    if proc.returncode != 0:
        _emit(callback, f"[V2] Native CS2 lightmaps: {label} returned {proc.returncode}")
        for line in tail:
            _emit(callback, f"[source2viewer] {line}")
    return int(proc.returncode or 0)


def _extract_vpk_resource(cli: str, map_vpk: str, out_root: Path, resource_path: str,
                          callback: CallbackT) -> None:
    out_root.mkdir(parents=True, exist_ok=True)
    args = [
        cli,
        "-i", map_vpk,
        "-o", str(out_root),
        "-f", resource_path,
        "--vpk_decompile",
    ]
    _run_capture(args, callback, f"extract {resource_path}")


def _parse_int_assignment(line: str, key: str) -> Optional[int]:
    match = re.search(rf"\b{re.escape(key)}\s*=\s*(\d+)", line)
    if not match:
        return None
    return int(match.group(1))


def _parse_query_dump(cli: str, map_vpk: str, resource_path: str,
                      vertices_path: Path, indices_path: Path,
                      callback: CallbackT) -> tuple[int, int]:
    tmp_vertices = vertices_path.with_suffix(vertices_path.suffix + ".tmp")
    tmp_indices = indices_path.with_suffix(indices_path.suffix + ".tmp")
    for p in (tmp_vertices, tmp_indices):
        if p.exists():
            p.unlink()

    args = [cli, "-i", map_vpk, "-f", resource_path, "-a"]
    _emit(callback, f"[V2] Native CS2 lightmaps: decode {resource_path}")
    proc = subprocess.Popen(
        args,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        creationflags=_source2viewer_flags(),
    )

    vertex_count: Optional[int] = None
    index_count: Optional[int] = None
    vertex_bytes = 0
    index_bytes = 0
    mode: Optional[str] = None
    waiting_for: Optional[str] = None
    last_vertex_report = 0
    last_index_report = 0

    assert proc.stdout is not None
    with open(tmp_vertices, "wb") as vf, open(tmp_indices, "wb") as inf:
        for raw in proc.stdout:
            line = raw.strip()
            parsed_vertices = _parse_int_assignment(line, "vertex_count")
            if parsed_vertices is not None:
                vertex_count = parsed_vertices
            parsed_indices = _parse_int_assignment(line, "index_count")
            if parsed_indices is not None:
                index_count = parsed_indices

            if mode is None:
                if line.startswith("vertices"):
                    waiting_for = "vertices"
                    continue
                if line.startswith("indices"):
                    waiting_for = "indices"
                    continue
                if waiting_for and line == "#[":
                    mode = waiting_for
                    waiting_for = None
                    continue
            else:
                if line == "]":
                    mode = None
                    continue
                tokens = HEX_RE.findall(raw)
                if not tokens:
                    continue
                data = bytes(int(t, 16) for t in tokens)
                if mode == "vertices":
                    vf.write(data)
                    vertex_bytes += len(data)
                    if vertex_count:
                        done = vertex_bytes // 16
                        if done - last_vertex_report >= 250_000:
                            last_vertex_report = done
                            _emit(callback, f"[V2] Native CS2 lightmap vertices: {done:,}/{vertex_count:,}")
                elif mode == "indices":
                    inf.write(data)
                    index_bytes += len(data)
                    if index_count:
                        done = index_bytes // 4
                        if done - last_index_report >= 500_000:
                            last_index_report = done
                            _emit(callback, f"[V2] Native CS2 lightmap indices: {done:,}/{index_count:,}")

    proc.wait()
    if proc.returncode != 0:
        raise RuntimeError(f"Source2Viewer query dump failed with exit code {proc.returncode}")
    if vertex_count is None or index_count is None:
        raise RuntimeError("Source2Viewer query dump did not expose vertex_count/index_count")
    if vertex_bytes != vertex_count * 16:
        raise RuntimeError(
            f"Native lightmap vertex byte count mismatch: {vertex_bytes} != {vertex_count * 16}"
        )
    if index_bytes != index_count * 4:
        raise RuntimeError(
            f"Native lightmap index byte count mismatch: {index_bytes} != {index_count * 4}"
        )

    os.replace(tmp_vertices, vertices_path)
    os.replace(tmp_indices, indices_path)
    return vertex_count, index_count


def _fallback_map_vpk(settings: Dict[str, Any], map_name: str) -> str:
    explicit = settings.get("map_vpk") or ""
    if explicit:
        return explicit
    game_root = settings.get("cs2_game_root") or settings.get("game_folder") or ""
    if not game_root:
        return ""
    return str(Path(game_root) / "game" / "csgo" / "maps" / f"{map_name}.vpk")


def _manifest_valid(manifest_path: Path, out_root: Path) -> bool:
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        query = manifest.get("query", {})
        vertices = out_root / query.get("vertices", "")
        indices = out_root / query.get("indices", "")
        vc = int(manifest.get("vertex_count", 0))
        ic = int(manifest.get("index_count", 0))
        return (
            vc > 0 and ic > 0
            and vertices.is_file() and vertices.stat().st_size == vc * 16
            and indices.is_file() and indices.stat().st_size == ic * 4
        )
    except Exception:
        return False


def extract(settings: Dict[str, Any], map_dir: str, callback: CallbackT = None) -> Dict[str, Any]:
    """Extract native CS2 lightmaps for ``map_dir``.

    The function is intentionally non-fatal for the larger pipeline: callers
    can catch exceptions and continue with the normal texture/FBX import.
    """
    map_name = settings.get("map_name") or Path(map_dir).name
    cli = settings.get("cli_path") or settings.get("decompiler_path") or ""
    map_vpk = _fallback_map_vpk(settings, map_name)

    if not cli or not Path(cli).is_file():
        raise FileNotFoundError(f"Source2Viewer CLI not found: {cli!r}")
    if not map_vpk or not Path(map_vpk).is_file():
        raise FileNotFoundError(f"Map VPK not found: {map_vpk!r}")

    out_root = Path(map_dir) / "s2_native_lightmaps"
    raw_root = out_root / "source2viewer"
    out_root.mkdir(parents=True, exist_ok=True)
    raw_root.mkdir(parents=True, exist_ok=True)

    manifest_path = out_root / "manifest.json"
    if manifest_path.is_file() and _manifest_valid(manifest_path, out_root):
        _emit(callback, f"[V2] Native CS2 lightmaps already decoded: {manifest_path}")
        return json.loads(manifest_path.read_text(encoding="utf-8"))

    resource_dir = f"maps/{map_name}/lightmaps"
    textures: Dict[str, str] = {}
    for key, (resource_name, expected_name) in TEXTURE_RESOURCES.items():
        resource_path = f"{resource_dir}/{resource_name}"
        existing = _find_output(raw_root, expected_name)
        if existing is None:
            _extract_vpk_resource(cli, map_vpk, raw_root, resource_path, callback)
            existing = _find_output(raw_root, expected_name)
        if existing is not None:
            textures[key] = _safe_rel(existing, out_root)
        else:
            _emit(callback, f"[V2] Native CS2 lightmaps: missing decoded texture {expected_name}")

    query_resource_path = f"{resource_dir}/{QUERY_RESOURCE}"
    if _find_output(raw_root, QUERY_RESOURCE) is None:
        _extract_vpk_resource(cli, map_vpk, raw_root, query_resource_path, callback)

    vertices_path = out_root / "query_vertices.bin"
    indices_path = out_root / "query_indices.bin"
    vertex_count, index_count = _parse_query_dump(
        cli, map_vpk, query_resource_path, vertices_path, indices_path, callback
    )

    manifest = {
        "schema": 1,
        "map_name": map_name,
        "source_vpk": map_vpk,
        "resource_dir": resource_dir,
        "generated_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "vertex_count": vertex_count,
        "index_count": index_count,
        "vertex_stride": 16,
        "index_stride": 4,
        "position_format": "float32_source_xyz",
        "uv_format": "uint16_norm_xy_packed_le",
        "query": {
            "vertices": _safe_rel(vertices_path, out_root),
            "indices": _safe_rel(indices_path, out_root),
        },
        "textures": textures,
    }
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    _emit(
        callback,
        f"[V2] Native CS2 lightmaps decoded: {vertex_count:,} vertices, "
        f"{index_count // 3:,} triangles -> {manifest_path}",
    )
    return manifest
