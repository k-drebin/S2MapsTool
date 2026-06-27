"""Version-gated sync of the bundled S2Bridge UPM payload into a user's
Unity project.

The standalone tool ships its Unity-side scripts and shaders inside the
EXE bundle, then copies them into ``<UnityProject>/Packages/com.s2bridge/``
on demand. Drop-in compatible with UPM (the payload IS a UPM package), so
if we ever publish to a Git registry later, no transform is needed.

Why ``Packages/com.s2bridge/`` and not ``Assets/S2Bridge/``:
  - Unity treats it as a managed package alongside URP / TextMeshPro.
  - Auto-excluded from the user's Assets git history.
  - Asmdef just works (no Editor-only assembly ambiguity).

Sync is **version-gated** by design — never silently overwrite on every
import. Comparison rules:
  - Equal versions: no-op.
  - Bundled > installed: wipe and rewrite.
  - Bundled < installed: no-op + warning (don't downgrade a power user).
  - Missing on disk: fresh install.

User edits to scripts inside ``Packages/com.s2bridge/`` are NOT preserved
across updates. Forks should copy out of the package.
"""

from __future__ import annotations

import json
import os
import shutil
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Callable, Optional

from .version import __version__ as TOOL_VERSION

PACKAGE_NAME = "com.s2bridge"
INSTALLED_DIR_NAME = "Packages"

PayloadCallback = Optional[Callable[[str], None]]


@dataclass
class SyncResult:
    action: str          # "skip" | "install" | "update" | "downgrade-blocked" | "no-payload" | "invalid-project"
    installed: str       # version found at <UnityProject>/Packages/com.s2bridge/, or "" if missing
    bundled: str         # version found in the payload, or "" if no payload
    install_path: str    # absolute path to the package dir we did (or would) write to
    message: str         # one-line human summary

    @property
    def ok(self) -> bool:
        return self.action in ("skip", "install", "update")


# --- Payload discovery ----------------------------------------------------

def payload_root() -> Optional[Path]:
    """Locate the bundled UPM payload. Resolution order:

    1. ``S2BRIDGE_PAYLOAD`` env override (absolute path to the payload root)
    2. PyInstaller frozen: ``<_MEIPASS>/unity-package``
    3. Dev source tree: ``<repo>/unity-package`` (sibling of the ``lib/`` dir)

    Returns the directory that contains ``com.s2bridge/``, or None if no
    payload is staged.
    """
    override = os.environ.get("S2BRIDGE_PAYLOAD")
    if override:
        p = Path(override)
        if (p / PACKAGE_NAME).is_dir():
            return p

    if getattr(sys, "frozen", False):
        meipass = Path(getattr(sys, "_MEIPASS", ""))
        if meipass:
            cand = meipass / "unity-package"
            if (cand / PACKAGE_NAME).is_dir():
                return cand

    repo_root = Path(__file__).resolve().parent.parent
    cand = repo_root / "unity-package"
    if (cand / PACKAGE_NAME).is_dir():
        return cand

    return None


def payload_version() -> str:
    """Read the version field from the bundled package.json. Falls back to
    the tool version if the payload is missing or unreadable."""
    root = payload_root()
    if root is None:
        return ""
    pkg_json = root / PACKAGE_NAME / "package.json"
    return _read_package_version(pkg_json) or TOOL_VERSION


# --- Unity project validation --------------------------------------------

def validate_unity_project(unity_root: str) -> tuple[bool, str]:
    """A real Unity project has both ``Assets/`` and ``Packages/manifest.json``."""
    if not unity_root:
        return False, "Unity Project Root is empty."
    p = Path(unity_root)
    if not p.is_dir():
        return False, f"Path is not a directory: {unity_root}"
    if not (p / "Assets").is_dir():
        return False, "No Assets/ folder found — this doesn't look like a Unity project."
    if not (p / "Packages" / "manifest.json").is_file():
        return False, "No Packages/manifest.json — this doesn't look like a Unity project."
    return True, "OK"


def installed_version(unity_root: str) -> str:
    """Return the version of the currently-installed bridge package, or ""."""
    p = Path(unity_root) / INSTALLED_DIR_NAME / PACKAGE_NAME / "package.json"
    return _read_package_version(p)


# --- Sync ----------------------------------------------------------------

def sync(unity_root: str, force: bool = False, callback: PayloadCallback = None) -> SyncResult:
    """Install or update the bundled payload at
    ``<unity_root>/Packages/com.s2bridge/``.

    Set ``force=True`` to overwrite even when versions match (use after
    you've edited scripts inside the live source tree and re-staged but
    haven't bumped the version).
    """
    log = callback or (lambda _msg: None)

    ok, why = validate_unity_project(unity_root)
    if not ok:
        log(f"[sync] {why}")
        return SyncResult(action="invalid-project", installed="", bundled="",
                          install_path="", message=why)

    payload = payload_root()
    if payload is None:
        msg = ("No bundled S2Bridge payload found. Set S2BRIDGE_PAYLOAD or "
               "stage the package via tools/stage_unity_package.py.")
        log(f"[sync] {msg}")
        return SyncResult(action="no-payload", installed=installed_version(unity_root),
                          bundled="", install_path="", message=msg)

    bundled_ver = payload_version()
    install_path = Path(unity_root) / INSTALLED_DIR_NAME / PACKAGE_NAME
    inst_ver = installed_version(unity_root)

    if not inst_ver:
        action, msg = "install", f"Installing S2Bridge {bundled_ver}."
    elif force:
        action, msg = "update", f"Forcing reinstall ({inst_ver} -> {bundled_ver})."
    else:
        cmp = _compare_versions(bundled_ver, inst_ver)
        if cmp == 0:
            log(f"[sync] S2Bridge {inst_ver} already installed; no action.")
            return SyncResult(action="skip", installed=inst_ver, bundled=bundled_ver,
                              install_path=str(install_path),
                              message=f"S2Bridge {inst_ver} already installed.")
        if cmp < 0:
            warn = (f"Installed S2Bridge ({inst_ver}) is newer than bundled "
                    f"({bundled_ver}); refusing to downgrade. Set force=True "
                    "to override.")
            log(f"[sync] {warn}")
            return SyncResult(action="downgrade-blocked", installed=inst_ver,
                              bundled=bundled_ver, install_path=str(install_path),
                              message=warn)
        action, msg = "update", f"Updating S2Bridge ({inst_ver} -> {bundled_ver})."

    log(f"[sync] {msg}")
    src = payload / PACKAGE_NAME
    if install_path.exists():
        shutil.rmtree(install_path)
    install_path.parent.mkdir(parents=True, exist_ok=True)
    shutil.copytree(src, install_path)
    log(f"[sync] Wrote {install_path}")
    # Wipe Unity's per-project package cache so the editor doesn't keep
    # serving stale class definitions from a previous install. Unity
    # rebuilds the cache from Packages/ on next launch. If Unity is open
    # the lock will block the delete — log + carry on; the install_path
    # write still succeeded, user just needs to restart the editor.
    _wipe_package_cache(unity_root, log)
    return SyncResult(action=action, installed=bundled_ver, bundled=bundled_ver,
                      install_path=str(install_path), message=msg)


def _wipe_package_cache(unity_root: str, log: Callable[[str], None]) -> None:
    cache_dir = Path(unity_root) / "Library" / "PackageCache"
    if not cache_dir.is_dir():
        return
    for entry in cache_dir.iterdir():
        if not entry.name.startswith(PACKAGE_NAME):
            continue
        try:
            shutil.rmtree(entry)
            log(f"[sync] Cleared package cache: {entry.name}")
        except OSError as exc:
            log(f"[sync] Could not clear {entry.name} (Unity may be running): {exc}")


# --- Internals -----------------------------------------------------------

def _read_package_version(path: Path) -> str:
    if not path.is_file():
        return ""
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return ""
    v = data.get("version")
    return str(v) if v else ""


def _compare_versions(a: str, b: str) -> int:
    """Naive semver compare: a vs b, returns -1/0/1. Non-numeric segments
    are compared lexically. Good enough for our X.Y.Z release stream."""
    def parts(v: str) -> list:
        out = []
        for chunk in v.split("."):
            try:
                out.append((0, int(chunk)))
            except ValueError:
                out.append((1, chunk))
        return out
    pa, pb = parts(a), parts(b)
    n = max(len(pa), len(pb))
    pa += [(0, 0)] * (n - len(pa))
    pb += [(0, 0)] * (n - len(pb))
    if pa < pb: return -1
    if pa > pb: return 1
    return 0
