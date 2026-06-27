# PyInstaller spec for S2 Maps Tool.
#
# Build with:
#     python -m PyInstaller --noconfirm --clean cs2_map_tool.spec
#
# Output:
#     dist/S2MapsTool/S2MapsTool.exe        (single launchable executable)
#     dist/S2MapsTool/...                   (bundled deps + assets)
#
# Mode: --onedir (folder, not single-file). At ~150 MB once PyQt6 is in,
# --onefile would re-extract to %TEMP% on every launch (slow, AV-flaggy).
# A folder zips equally well for distribution and starts instantly.
#
# Settings file: the tool writes settings.json next to the .exe at runtime
# via Path(sys.executable).parent — no Python install needed on the user's
# machine, and moving the folder around just works.

import os
import sys
from pathlib import Path

block_cipher = None

# `cs2_map_tool.spec` is run by PyInstaller from the project root, so
# relative paths resolve from the same folder as this file.
HERE = Path(os.path.abspath(SPECPATH))

# Bundle every runtime data file the app loads at startup. PyInstaller
# packs them into the build folder under their relative tree so the same
# `Path(__file__).parent / "assets"` lookup works whether you're running
# from source or from the frozen .exe.
DATAS = [
    (str(HERE / "assets"),         "assets"),
    (str(HERE / "blender"),        "blender"),
    (str(HERE / "lib"),            "lib"),
    # The staged S2Bridge UPM payload — Editor scripts, shaders, asmdef,
    # and the .meta files that anchor stable GUIDs across reinstalls.
    # The runtime sync (lib/unity_package_sync.py) discovers this folder
    # at <_MEIPASS>/unity-package and copies it into the user's
    # <UnityProject>/Packages/com.s2bridge/ on demand.
    # Re-stage with: python tools/stage_unity_package.py
    (str(HERE / "unity-package"),  "unity-package"),
]

# PyQt6 ships several plugin DLLs that PyInstaller's static analysis
# sometimes misses (notably the SVG and image-format plugins used by the
# logo and tab-bar icons). Listing them as hidden imports makes the bundle
# self-sufficient.
HIDDEN = [
    "PyQt6.sip",
    "PyQt6.QtSvg",
    "PyQt6.QtPrintSupport",
]

a = Analysis(
    ["ui/cs2_map_tool_v2_qt.py"],
    pathex=[str(HERE), str(HERE / "lib")],
    binaries=[],
    datas=DATAS,
    hiddenimports=HIDDEN,
    hookspath=[],
    hooksconfig={},
    runtime_hooks=[],
    excludes=[
        # Keep the bundle lean — exclude things we never import.
        "tkinter",
        "matplotlib",
        "scipy",
        "pytest",
        "test",
        "unittest",
    ],
    win_no_prefer_redirects=False,
    win_private_assemblies=False,
    cipher=block_cipher,
    noarchive=False,
)

pyz = PYZ(a.pure, a.zipped_data, cipher=block_cipher)

exe = EXE(
    pyz,
    a.scripts,
    [],
    exclude_binaries=True,
    name="S2MapsTool",
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=False,                 # UPX compression triggers SmartScreen warnings
    console=False,             # no console window — tool emits its own log pane
    disable_windowed_traceback=False,
    argv_emulation=False,
    target_arch=None,
    codesign_identity=None,
    entitlements_file=None,
    icon=str(HERE / "assets" / "S2MapsTool.ico"),  # native .ico — sharper at every taskbar/Explorer size than the auto-converted PNG
    version_file=None,
)

coll = COLLECT(
    exe,
    a.binaries,
    a.zipfiles,
    a.datas,
    strip=False,
    upx=False,
    upx_exclude=[],
    name="S2MapsTool",
)
