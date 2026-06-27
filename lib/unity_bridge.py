"""
Tiny HTTP client for the Unity-side S2EditorBridge listener.

The Unity Editor (with S2Bridge installed) auto-starts an HttpListener
on http://127.0.0.1:42424/ via [InitializeOnLoad]. This module is the
PyQt6 tool's side of the wire — calls are short urllib requests with a
~3s default timeout so the UI never blocks on a missing Unity instance.

Endpoints documented in S2EditorBridge.cs.
"""

from __future__ import annotations

import json
import urllib.error
import urllib.request
from typing import Any, Dict, Optional

DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 42424
DEFAULT_TIMEOUT = 3.0
IMPORT_TIMEOUT = 3600.0  # large regenerated CS2 maps can keep Unity busy for 30+ min


class UnityBridgeError(RuntimeError):
    """Raised when the Unity bridge is unreachable or returns an error."""


def _request(method: str, path: str, payload: Optional[Dict[str, Any]] = None,
             timeout: float = DEFAULT_TIMEOUT) -> Dict[str, Any]:
    url = f"http://{DEFAULT_HOST}:{DEFAULT_PORT}{path}"
    data = None
    headers = {"Accept": "application/json"}
    if payload is not None:
        data = json.dumps(payload).encode("utf-8")
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            body = resp.read().decode("utf-8", errors="replace")
    except urllib.error.URLError as exc:
        raise UnityBridgeError(f"Unity bridge unreachable: {exc.reason}") from exc
    except TimeoutError as exc:
        raise UnityBridgeError(f"Unity bridge timed out: {exc}") from exc

    try:
        result = json.loads(body)
    except json.JSONDecodeError as exc:
        raise UnityBridgeError(f"Unity bridge returned non-JSON: {body[:200]}") from exc
    if not result.get("ok", False):
        raise UnityBridgeError(result.get("error", "unknown bridge error"))
    return result


def status() -> Optional[Dict[str, Any]]:
    """Quick reachability check. Returns None if Unity isn't listening,
    otherwise the bridge's status dict (version/scene/has_map)."""
    try:
        return _request("GET", "/status", timeout=1.0)
    except UnityBridgeError:
        return None


def import_map(map_dir: str, adenex_scale: float = 2.3,
               spawn_cables: bool = True,
               spawn_environment_light: bool = True,
               spawn_light_entities: bool = True,
               max_texture_size: int = 4096) -> Dict[str, Any]:
    """Trigger a full map import in Unity. Blocks the calling thread until
    Unity finishes (up to IMPORT_TIMEOUT). Caller should run this from a
    QThread so the UI stays responsive.

    The four toggle args mirror the Map-tab checkboxes + Max Texture Size
    dropdown so the C# importer can skip whole spawn passes (cables, sun,
    fixture lights) and clamp imported texture resolution at the user's cap.
    """
    return _request("POST", "/import",
                    {
                        "map_dir": map_dir,
                        "adenex_scale": adenex_scale,
                        "spawn_cables": bool(spawn_cables),
                        "spawn_environment_light": bool(spawn_environment_light),
                        "spawn_light_entities": bool(spawn_light_entities),
                        "max_texture_size": int(max_texture_size),
                    },
                    timeout=IMPORT_TIMEOUT)


def selection() -> Dict[str, Any]:
    """Returns {selected: bool, name?, kind?, radius?}. `kind` is one of
    'cable', 'light', 'mesh', 'other'. `radius` only present when kind='cable'."""
    return _request("GET", "/selection")


def set_cable_width(name: str, radius: float) -> Dict[str, Any]:
    """Rebuild the named cable's tube mesh at the new radius."""
    return _request("POST", "/cable/width", {"name": name, "radius": radius})


def set_cable_length(name: str, length_factor: float) -> Dict[str, Any]:
    """Resize the named cable's chord by `length_factor` (1.0 = no change,
    1.05 = +5% slack, 0.95 = -5%). Unity rebuilds the polyline keeping the
    end anchors fixed and adding/removing sag along the chord midpoints."""
    return _request("POST", "/cable/length", {"name": name, "length_factor": length_factor})
