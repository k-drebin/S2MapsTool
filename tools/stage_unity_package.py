"""Snapshot the live S2Bridge package/editor scripts and shaders into a UPM payload.

Run from the repo root:

    python tools/stage_unity_package.py

Output:
    unity-package/com.s2bridge/
        package.json
        README.md
        Editor/
            com.s2bridge.editor.asmdef
            *.cs           (mirrored from the Unity 6 package source)
            *.cs.meta      (GUIDs preserved from the live tree)
            URPSetup.cs
        Shaders/
            S2Source/*.shader (+ .meta)

The PyInstaller spec bundles this folder into the .exe; at runtime the
Settings tab's Install/Update button copies it into
<UnityProject>/Packages/com.s2bridge/.

Re-run after editing any bridge .cs/.shader/.meta - staging is idempotent.
Bump the version in lib/version.py before re-running for a real release;
the sync's version gate will then pick it up on the user's next import.
"""

from __future__ import annotations

import json
import os
import shutil
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
sys.path.insert(0, str(REPO))

from lib.version import __version__  # noqa: E402

def _resolve_live_roots() -> tuple[Path, Path, Path]:
    """Return (Editor, URPSetup.cs, Shaders) source roots for staging.

    Unity 6 fixes live in the UPM package layout under CS2_URP_U64. Prefer
    that package so re-staging cannot accidentally pull stale Unity 2022
    bridge files from the legacy Assets/ tree.
    """
    package_override = os.environ.get("S2BRIDGE_LIVE_PACKAGE")
    if package_override:
        package_root = Path(package_override)
        return package_root / "Editor", package_root / "Editor" / "URPSetup.cs", package_root / "Shaders"

    u64_package = Path.home() / "Desktop" / "CS2_URP_U64" / "Packages" / "com.s2bridge"
    if (u64_package / "Editor").is_dir() and (u64_package / "Shaders").is_dir():
        return u64_package / "Editor", u64_package / "Editor" / "URPSetup.cs", u64_package / "Shaders"

    project_override = os.environ.get("S2BRIDGE_LIVE_PROJECT")
    urp_root = Path(project_override) if project_override else Path.home() / "Desktop" / "CS2_URP"
    return (
        urp_root / "Assets" / "Editor" / "S2Bridge",
        urp_root / "Assets" / "Editor" / "URPSetup.cs",
        urp_root / "Assets" / "Shaders",
    )


LIVE_EDITOR, LIVE_URP_SETUP, LIVE_SHADERS = _resolve_live_roots()

# Output payload root.
PAYLOAD = REPO / "unity-package" / "com.s2bridge"

# Folders within Assets/Shaders/ that ship with the bridge. Only S2Source
# is included — S2MaterialBuilderV2 hardcodes Shader.Find("S2Source/cs2_*")
# lookups; AS2 (Adenex's ShaderGraph stack) and S2Next (an abandoned
# ShaderGraph experiment) are unreferenced and would just bloat the package.
SHADER_SUBDIRS = ("S2Source",)

# Asmdef GUIDs are hardcoded so the user's project keeps the same
# package reference across reinstalls. Generated once with uuid4().hex.
ASMDEF_GUID = "f1c81228d2a44b9e8c0a1cae5a9b1228"
# Shaders/ root folder GUID — Unity auto-generates folder .meta files on
# first import, but baking one into the package makes the import fully
# deterministic and avoids the common "package loaded but Shaders folder
# invisible" symptom on fresh installs that overwrote a broken one.
SHADERS_FOLDER_GUID = "a2c81228b2a4459a8c0a1cae5a9b22a2"


def main() -> int:
    if not LIVE_EDITOR.is_dir():
        print(f"[stage] ERROR: live editor folder missing: {LIVE_EDITOR}")
        return 1
    if not LIVE_SHADERS.is_dir():
        print(f"[stage] ERROR: live shaders folder missing: {LIVE_SHADERS}")
        return 1

    if PAYLOAD.exists():
        shutil.rmtree(PAYLOAD)
    PAYLOAD.mkdir(parents=True)

    _write_package_json()
    _write_readme()
    _write_changelog()
    _stage_editor()
    _stage_shaders()

    print(f"[stage] OK -> {PAYLOAD}  (v{__version__})")
    return 0


def _write_package_json() -> None:
    pkg = {
        "name": "com.s2bridge",
        "version": __version__,
        "displayName": "S2Bridge",
        "description":
            "Unity-side importer for the S2Bridge standalone tool. "
            "Reconstructs CS2 / Source 2 maps in URP from the decompiled "
            "Adenex JSON contract.",
        "unity": "6000.0",
        # URP is a hard dependency: URPSetup.cs and the cs2_* shaders both
        # require it. Declaring it here makes UPM auto-install URP into a
        # fresh project so the package compiles on first import.
        "dependencies": {
            "com.unity.render-pipelines.universal": "17.0.0",
        },
        "author": {
            "name": "K. Drebin",
        },
        "keywords": ["cs2", "source2", "importer", "urp"],
    }
    (PAYLOAD / "package.json").write_text(
        json.dumps(pkg, indent=2) + "\n", encoding="utf-8")


def _write_readme() -> None:
    body = (
        "# S2Bridge\n\n"
        "Unity-side importer for the S2Bridge standalone tool. Installed\n"
        "automatically by the standalone's Setup tab (Install/Update button)\n"
        "or by an Import Map run. Do not edit files in this package directly\n"
        "- they are overwritten on update. Fork by copying out of\n"
        "`Packages/com.s2bridge/`.\n\n"
        "Open `Tools / S2 Bridge` in the Unity menu to use.\n"
    )
    (PAYLOAD / "README.md").write_text(body, encoding="utf-8")


def _write_changelog() -> None:
    body = (
        "# Changelog\n\n"
        f"## {__version__}\n"
        "- Unity 6 / URP 17 package source: clustered light-loop shader keywords and reflection-probe variants.\n"
        "- Texture import hardened for Unity 6 async import and filename-token linear/normal classification.\n"
        "- `HeightBlendContrast` default kept at 1.0 for Unity 2022 visual parity; higher values can be applied per material.\n"
        "- CS2 light brightness reads modern lumens/candelas before legacy brightness so point/spot lights do not import too dark.\n"
        "\n## 1.0.1\n"
        "- Initial UPM-packaged release.\n"
    )
    (PAYLOAD / "CHANGELOG.md").write_text(body, encoding="utf-8")


def _stage_editor() -> None:
    editor_out = PAYLOAD / "Editor"
    editor_out.mkdir()

    # .cs (scripts), .uxml (UIToolkit layout), .uss (UIToolkit styles).
    # .meta files travel with each so GUIDs stay stable across reinstalls
    # (matters for .cs that other scripts reference by GUID; harmless for
    # .uxml/.uss since the bridge loads them by path, not by GUID).
    for ext in ("*.cs", "*.uxml", "*.uss"):
        for src in sorted(LIVE_EDITOR.glob(ext)):
            shutil.copy2(src, editor_out / src.name)
            meta = src.with_suffix(src.suffix + ".meta")
            if meta.is_file():
                shutil.copy2(meta, editor_out / meta.name)

    if LIVE_URP_SETUP.is_file():
        shutil.copy2(LIVE_URP_SETUP, editor_out / LIVE_URP_SETUP.name)
        meta = LIVE_URP_SETUP.with_suffix(LIVE_URP_SETUP.suffix + ".meta")
        if meta.is_file():
            shutil.copy2(meta, editor_out / meta.name)

    # URPSetup + the foliage / surface scripts call into URP types
    # (UniversalRendererData, UniversalRenderPipelineAsset, etc.). These
    # assemblies are NOT auto-referenced by Unity, so the asmdef has to
    # name them explicitly or the package fails to compile with
    # "missing reference" errors on first import.
    asmdef = {
        "name": "S2Bridge.Editor",
        "rootNamespace": "S2Bridge",
        "references": [
            "Unity.RenderPipelines.Core.Runtime",
            "Unity.RenderPipelines.Universal.Runtime",
            "Unity.RenderPipelines.Universal.Editor",
        ],
        "includePlatforms": ["Editor"],
        "excludePlatforms": [],
        "allowUnsafeCode": False,
        "overrideReferences": False,
        "precompiledReferences": [],
        "autoReferenced": True,
        "defineConstraints": [],
        "versionDefines": [],
        "noEngineReferences": False,
    }
    asm_path = editor_out / "com.s2bridge.editor.asmdef"
    asm_path.write_text(json.dumps(asmdef, indent=4) + "\n", encoding="utf-8")
    _write_asmdef_meta(asm_path, ASMDEF_GUID)


def _stage_shaders() -> None:
    shaders_out = PAYLOAD / "Shaders"
    shaders_out.mkdir()
    _write_folder_meta(shaders_out, SHADERS_FOLDER_GUID)
    for sub in SHADER_SUBDIRS:
        src = LIVE_SHADERS / sub
        if not src.is_dir():
            print(f"[stage] WARNING: shader folder missing: {src}")
            continue
        dst = shaders_out / sub
        dst.mkdir()
        for f in sorted(src.iterdir()):
            if f.suffix.lower() in (".shader", ".hlsl", ".meta"):
                shutil.copy2(f, dst / f.name)
        sub_meta = LIVE_SHADERS / f"{sub}.meta"
        if sub_meta.is_file():
            shutil.copy2(sub_meta, shaders_out / sub_meta.name)


def _write_folder_meta(folder: Path, guid: str) -> None:
    meta = (
        "fileFormatVersion: 2\n"
        f"guid: {guid}\n"
        "folderAsset: yes\n"
        "DefaultImporter:\n"
        "  externalObjects: {}\n"
        "  userData: \n"
        "  assetBundleName: \n"
        "  assetBundleVariant: \n"
    )
    meta_path = folder.parent / (folder.name + ".meta")
    meta_path.write_text(meta, encoding="utf-8")


def _write_asmdef_meta(asm_path: Path, guid: str) -> None:
    meta = (
        "fileFormatVersion: 2\n"
        f"guid: {guid}\n"
        "AssemblyDefinitionImporter:\n"
        "  externalObjects: {}\n"
        "  userData: \n"
        "  assetBundleName: \n"
        "  assetBundleVariant: \n"
    )
    (asm_path.with_suffix(asm_path.suffix + ".meta")).write_text(meta, encoding="utf-8")


if __name__ == "__main__":
    raise SystemExit(main())
