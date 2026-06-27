"""
S2 Maps Tool - PyQt6 (CS2 Map Tool V2 build).

Visual layer: byte-for-byte the user's reference design (scanline bg,
crimson palette, custom titlebar, percent buttons, etc.) with the
incremental tweaks already approved (no header logo, light titlebar text,
no red underline, no bottom status bar, smaller uniform-black action
buttons, checkboxes aligned to the input-column start).

The color picker on the Settings tab swaps the entire crimson family at
once: every inline stylesheet captures `C` lazily and is re-applied when
the accent changes, and the ScanlineBg bloom reads from `C` too. So
picking a new color shifts only the things that were already crimson.
"""

import json
import os
import sys
import traceback
from pathlib import Path

from PyQt6.QtWidgets import (
    QApplication, QMainWindow, QWidget, QVBoxLayout, QHBoxLayout,
    QLabel, QLineEdit, QPushButton, QCheckBox, QComboBox,
    QFileDialog, QColorDialog, QMessageBox, QScrollArea, QStackedWidget,
    QFrame, QProgressBar,
)
from PyQt6.QtCore import Qt, QObject, QRunnable, QThread, QThreadPool, QTimer, pyqtSignal
from PyQt6.QtGui import (
    QColor, QPalette, QPainter, QPen, QRadialGradient, QIcon,
    QBrush, QFont, QFontMetrics, QPainterPath, QPolygon,
)
from PyQt6.QtCore import QPoint, QPointF, QRectF

# Make CS2MapToolV2 root importable so `s2_pipeline_v2` resolves.
# In a PyInstaller-frozen build, the entry script's __file__ doesn't point
# to a real disk path — bundled assets live under sys._MEIPASS instead.
# Resolving _ROOT from _MEIPASS makes the icon lookup (and every other
# `_ROOT / "assets" / ...` path) work in both source and frozen runs.
if getattr(sys, "frozen", False):
    _ROOT = Path(getattr(sys, "_MEIPASS", Path(sys.executable).parent))
    _HERE = _ROOT / "ui"
else:
    _HERE = Path(__file__).resolve().parent
    _ROOT = _HERE.parent
sys.path.insert(0, str(_ROOT))
sys.path.insert(0, str(_ROOT / "lib"))

import s2_pipeline_v2 as pipeline  # noqa: E402
import unity_bridge  # noqa: E402
from lib import unity_package_sync  # noqa: E402
from lib.version import __version__ as APP_VERSION  # noqa: E402

# settings.json must live NEXT TO THE EXE (not inside the bundle, which is
# a temp/read-only path), so persistence survives across runs and updates.
if getattr(sys, "frozen", False):
    SETTINGS_PATH = Path(sys.executable).parent / "settings.json"
else:
    SETTINGS_PATH = _ROOT / "settings.json"
ASSETS_DIR = _ROOT / "assets"
LOGO_PATH = ASSETS_DIR / "S2MapsTool_logo.png"
ICO_PATH  = ASSETS_DIR / "S2MapsTool.ico"


# --- Palette --------------------------------------------------------------
DEFAULT_ACCENT = "#c81228"

C = {
    "bg":      "#040405",
    "bg1":     "#080809",
    "bg2":     "#0c0c0e",
    "card":    "#0f0f11",
    "card2":   "#141416",
    "card3":   "#1a1a1d",
    "border":  "#1e1e22",
    "border2": "#2e1018",
    "cr":      "#c81228",
    "cr2":     "#f01e37",
    "cr3":     "#8c0a1c",
    "cr4":     "#ff3246",
    "crdim":   "#3a0810",
    "t1":      "#f0f0f3",
    "t2":      "#808090",
    "t3":      "#353540",
    "white":   "#ffffff",
}


def _hex_from_hsv(h: int, s: int, v: int) -> str:
    h = max(0, min(359, h))
    s = max(0, min(255, s))
    v = max(0, min(255, v))
    return QColor.fromHsv(h, s, v).name()


def derive_accent(base_hex: str) -> dict:
    """Re-derive the entire crimson family from one accent hex. Keeps the
    same deep / bright / hot / dim relationships regardless of hue."""
    base = QColor(base_hex)
    if not base.isValid():
        base = QColor(DEFAULT_ACCENT)
    h, s, v, _ = base.getHsv()
    s = s if s >= 0 else 200
    v = v if v >= 0 else 130
    return {
        "cr":      base.name(),
        "cr2":     _hex_from_hsv(h, max(s - 10, 130), min(v + 50, 255)),
        "cr3":     _hex_from_hsv(h, min(s + 25, 255), max(v - 50, 30)),
        "cr4":     _hex_from_hsv(h, max(s - 35,  90), min(v + 75, 255)),
        "crdim":   _hex_from_hsv(h, min(s + 35, 255), max(v - 110, 18)),
        "border2": _hex_from_hsv(h, min(s + 10, 220), max(v - 130, 12)),
    }


# --- Theming registry (re-applies inline styles on accent change) ---------
_style_themers: list = []      # [(widget, qss_fn)]
_callback_themers: list = []   # [fn() -> None]


def _t(widget, qss_fn):
    """Set widget.setStyleSheet now AND re-apply when the accent changes."""
    widget.setStyleSheet(qss_fn())
    _style_themers.append((widget, qss_fn))
    return widget


def _register_theme_callback(fn):
    """Register an arbitrary callback to run on every theme change."""
    fn()
    _callback_themers.append(fn)


def apply_all_themes():
    dead = []
    for i, (w, fn) in enumerate(_style_themers):
        try:
            w.setStyleSheet(fn())
        except RuntimeError:
            dead.append(i)
    for i in reversed(dead):
        del _style_themers[i]
    for fn in _callback_themers:
        try:
            fn()
        except Exception:
            pass


# --- Settings I/O --------------------------------------------------------
def load_settings() -> dict:
    if SETTINGS_PATH.exists():
        try:
            return json.loads(SETTINGS_PATH.read_text(encoding="utf-8"))
        except Exception:
            return {}
    return {}


def save_settings(s: dict) -> None:
    SETTINGS_PATH.write_text(json.dumps(s, indent=2), encoding="utf-8")


# --- Async dispatch ------------------------------------------------------
# Anything that talks HTTP (the Unity bridge) MUST run off the GUI thread.
# A 500 ms poll that hits a refused connection on Windows can block the GUI
# for 50-500 ms per call, which manifests as constant micro-stutter. This
# helper runs the callable in QThreadPool and delivers the result back on
# the main thread via a queued signal.
class _AsyncDispatcher(QObject):
    done = pyqtSignal(object)


def _async_call(func, on_main, parent: QObject) -> None:
    dispatcher = _AsyncDispatcher(parent)
    dispatcher.done.connect(on_main)

    class _Job(QRunnable):
        def run(_self):
            try:
                value = func()
            except Exception:
                value = None
            dispatcher.done.emit(value)
            dispatcher.deleteLater()

    QThreadPool.globalInstance().start(_Job())


def detect_map_name(vpk_path: str) -> str:
    if not vpk_path:
        return ""
    base = os.path.basename(vpk_path)
    return base.replace("_pak01_dir.vpk", "").replace(".vpk", "")


# --- Worker thread -------------------------------------------------------
class _CallbackStream:
    """File-like wrapper that forwards each completed line to a callback
    AND mirrors to the saved original stream. Used so we can see the
    Adenex pipeline's print() output live (those calls don't go through
    our explicit callback, and on a QThread inside a cmd.exe .bat session
    Python's stdout block-buffers them away)."""

    def __init__(self, callback, mirror=None):
        self._cb = callback
        self._mirror = mirror
        self._buf = ""

    def write(self, s):
        if self._mirror is not None:
            try:
                self._mirror.write(s)
                self._mirror.flush()
            except Exception:
                pass
        try:
            self._buf += s
        except Exception:
            return
        while "\n" in self._buf:
            line, self._buf = self._buf.split("\n", 1)
            try:
                self._cb(line)
            except Exception:
                pass

    def flush(self):
        if self._mirror is not None:
            try:
                self._mirror.flush()
            except Exception:
                pass
        if self._buf:
            try:
                self._cb(self._buf)
            except Exception:
                pass
            self._buf = ""

    def isatty(self):
        return False


class PipelineWorker(QObject):
    log = pyqtSignal(str)
    finished = pyqtSignal(bool, str)

    def __init__(self, settings: dict, mode: str = "all"):
        super().__init__()
        self.settings = settings
        self.mode = mode

    def _emit_log(self, msg: str) -> None:
        self.log.emit(str(msg))

    def _persist_artifacts(self, artifacts: dict) -> None:
        on_disk = load_settings()
        on_disk["_models_filepath"] = artifacts.get("models_filepath", "")
        on_disk["_map_dir"] = artifacts.get("map_dir", "")
        on_disk["_skybox_vpk_file"] = artifacts.get("skybox_vpk_file", "")
        save_settings(on_disk)
        self.settings.update(on_disk)

    def _resolve_map_dir(self) -> str:
        name = self.settings.get("map_name", "")
        cached = self.settings.get("_map_dir", "")
        if cached and os.path.isdir(cached) and (
            not name or os.path.basename(os.path.normpath(cached)) == name
        ):
            return cached
        root = self.settings.get("decompiled_root", "")
        if root and name:
            guess = os.path.join(root, "maps", name)
            if os.path.isdir(guess):
                return guess
        return ""

    def _resolve_models_filepath(self) -> str:
        name = self.settings.get("map_name", "")
        cached = self.settings.get("_models_filepath", "")
        if cached and os.path.isfile(cached) and (
            not name or os.path.basename(cached) == f"{name}_models.json"
        ):
            return cached
        map_dir = self._resolve_map_dir()
        if map_dir and name:
            guess = os.path.join(map_dir, f"{name}_models.json")
            if os.path.isfile(guess):
                return guess
        return ""

    def run(self) -> None:
        old_out, old_err = sys.stdout, sys.stderr
        sys.stdout = _CallbackStream(self._emit_log, mirror=sys.__stdout__)
        sys.stderr = _CallbackStream(self._emit_log, mirror=sys.__stderr__)
        try:
            if self.mode == "all":
                # IMPORT MAP = bring an already-decompiled map into Unity.
                # Does NOT run the pipeline (no decompile, no Blender, no
                # parse). Pre-requisite: the user has previously run
                # Decompile Map + Convert Map and Props for this map.
                map_dir = self._resolve_map_dir()
                if not map_dir:
                    raise RuntimeError(
                        "Map directory not found. Run Decompile Map and "
                        "Convert Map and Props first.")
                # Push the bundled S2Bridge package into the user's Unity
                # project before triggering the import.
                unity_root = self.settings.get("unity_project_root", "")
                if unity_root:
                    sync_result = unity_package_sync.sync(
                        unity_root, force=False, callback=self._emit_log)
                    if not sync_result.ok and sync_result.action != "downgrade-blocked":
                        self._emit_log(
                            "[bridge] S2Bridge package sync failed - "
                            "Unity may be running an older version. "
                            f"({sync_result.message})")
                # Stage 4b (CS2 atlas extract) removed 2026-05-19: identity-UV
                # binding produced visual garbage; Unity bakes its own lightmaps
                # via S2Bridge's Bake Lighting button. See s2_pipeline_v2.py
                # for the rationale comment.

                self._emit_log(f"[bridge] Triggering Unity import for {map_dir}")
                try:
                    scale = float(self.settings.get("scale", 2.3))
                    bridge_result = unity_bridge.import_map(
                        map_dir,
                        adenex_scale=scale,
                        spawn_cables=bool(self.settings.get("spawn_cables", True)),
                        spawn_environment_light=bool(self.settings.get("spawn_environment_light", True)),
                        spawn_light_entities=bool(self.settings.get("spawn_light_entities", True)),
                        max_texture_size=int(self.settings.get("max_texture_size", 4096)),
                    )
                    self._emit_log(f"[bridge] Unity import OK ({bridge_result.get('took_ms', 0)} ms)")
                    self.finished.emit(True, f"Imported into Unity: {map_dir}")
                except unity_bridge.UnityBridgeError as exc:
                    self._emit_log(
                        f"[bridge] Unity import failed: {exc}. "
                        "If Unity says Importing, let it finish; the import "
                        "may still be running in the editor. Otherwise open "
                        "Unity with S2Bridge installed and click Import Map again."
                    )
                    self.finished.emit(False, f"Unity bridge did not finish before timeout. {exc}")
            elif self.mode == "stage12":
                artifacts = pipeline.run_decompile_and_parse(self.settings, callback=self._emit_log)
                self._persist_artifacts(artifacts)
                self.finished.emit(True, "Decompile + parse complete.")
            elif self.mode == "stage3":
                models_filepath = self._resolve_models_filepath()
                if not models_filepath:
                    raise RuntimeError("Models JSON not found. Run Decompile Map first.")
                pipeline.run_blender_conversion(self.settings, models_filepath, callback=self._emit_log)
                self.finished.emit(True, "Convert (Blender) complete.")
            elif self.mode == "stage4":
                map_dir = self._resolve_map_dir()
                if not map_dir:
                    raise RuntimeError("Map directory not found. Run Decompile Map first.")
                report = pipeline.verify_artifacts(self.settings, map_dir, callback=self._emit_log)
                self.finished.emit(True, f"Artifacts verified: {report['map_dir']}")
            else:
                self.finished.emit(False, f"Unknown mode: {self.mode}")
        except SystemExit as e:
            # Adenex's abort() doesn't actually raise outside Unreal, but
            # if any nested code path does, we surface it instead of
            # letting the worker thread die silently.
            self._emit_log(f"[ABORT] SystemExit: {e}")
            self.finished.emit(False, f"Aborted: {e}")
        except Exception as e:
            self._emit_log(f"[ERROR] {e}")
            self._emit_log(traceback.format_exc())
            self.finished.emit(False, str(e))
        finally:
            try:
                sys.stdout.flush()
                sys.stderr.flush()
            except Exception:
                pass
            sys.stdout, sys.stderr = old_out, old_err


# --- Scanline background painter ----------------------------------------
class ScanlineBg(QWidget):
    """Crimson radial bloom + scanline texture. Reads accent from C."""

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setAttribute(Qt.WidgetAttribute.WA_StyledBackground, False)

    def paintEvent(self, event):
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        w, h = self.width(), self.height()

        p.fillRect(0, 0, w, h, QColor(C["bg"]))

        c1 = QColor(C["cr3"]); c1.setAlpha(80)
        c2 = QColor(C["cr3"]); c2.setAlpha(40)
        grad = QRadialGradient(0, 0, w * 0.55)
        grad.setColorAt(0.0, c1)
        grad.setColorAt(0.4, c2)
        grad.setColorAt(1.0, QColor(0, 0, 0, 0))
        p.fillRect(0, 0, w, h, grad)

        c3 = QColor(C["cr3"]); c3.setAlpha(60)
        c4 = QColor(C["cr3"]); c4.setAlpha(25)
        grad2 = QRadialGradient(w, h, w * 0.5)
        grad2.setColorAt(0.0, c3)
        grad2.setColorAt(0.5, c4)
        grad2.setColorAt(1.0, QColor(0, 0, 0, 0))
        p.fillRect(0, 0, w, h, grad2)

        pen = QPen(QColor(0, 0, 0, 55))
        pen.setWidth(1)
        p.setPen(pen)
        y = 0
        while y < h:
            p.drawLine(0, y, w, y)
            y += 3

        p.end()


# --- Custom title bar ---------------------------------------------------
# Per user request: no logo, no red underline, light title text.
class TitleBar(QWidget):
    def __init__(self, parent):
        super().__init__(parent)
        self.parent_win = parent
        self.setFixedHeight(40)
        _t(self, lambda: f"background: {C['bg']}; border: none;")
        self._drag_pos = None

        layout = QHBoxLayout(self)
        layout.setContentsMargins(14, 0, 0, 0)
        layout.setSpacing(0)

        title = QLabel("S2 Maps Tool")
        _t(title, lambda: f"color: {C['t1']}; font-size: 12px; background: transparent; border: none;")
        layout.addWidget(title)
        layout.addStretch()

        # Live Unity-bridge indicator. Polls every 2 s; green dot when the
        # editor is reachable (S2EditorBridge listener is up), grey when not.
        # Lets the user confirm the link before clicking Import Map.
        self.unity_status = QLabel(" Unity: offline ")
        _t(self.unity_status, lambda: f"color: {C['t2']}; font-size: 11px; background: transparent; border: none; padding-right: 10px;")
        layout.addWidget(self.unity_status)
        # Status poll runs OFF the GUI thread (see _async_call) and at 5 s
        # rather than 2 s — the indicator only needs to flip when the user
        # opens or closes the editor, not every keystroke.
        self._unity_timer = QTimer(self)
        self._unity_timer.setInterval(5000)
        self._unity_timer.timeout.connect(self._refresh_unity_status)
        self._unity_timer.start()
        self._refresh_unity_status()

        # Window controls — Windows 11 style: flat, transparent, white
        # glyphs. Min/Max hover with a faint white wash; Close hovers red.
        for action, glyph in [("min", "−"), ("max", "□"), ("close", "×")]:
            btn = QPushButton(glyph)
            btn.setFixedSize(36, 28)
            btn.setCursor(Qt.CursorShape.PointingHandCursor)
            if action == "close":
                _t(btn, lambda: f"""
                    QPushButton {{
                        background: transparent;
                        color: #FFFFFF;
                        border: none; border-radius: 0;
                        font-size: 12px; font-weight: 500;
                        padding: 0;
                    }}
                    QPushButton:hover {{ background: {C['cr']}; color: #FFFFFF; }}
                """)
                btn.clicked.connect(parent.close)
            else:
                _t(btn, lambda: """
                    QPushButton {
                        background: transparent;
                        color: #FFFFFF;
                        border: none; border-radius: 0;
                        font-size: 12px; font-weight: 500;
                        padding: 0;
                    }
                    QPushButton:hover { background: rgba(255,255,255,0.08); }
                """)
                if action == "min":
                    btn.clicked.connect(parent.showMinimized)
                else:
                    btn.clicked.connect(lambda: parent.showNormal() if parent.isMaximized() else parent.showMaximized())
            layout.addWidget(btn)

    def mousePressEvent(self, e):
        if e.button() == Qt.MouseButton.LeftButton:
            self._drag_pos = e.globalPosition().toPoint() - self.parent_win.frameGeometry().topLeft()

    def mouseMoveEvent(self, e):
        if self._drag_pos and e.buttons() == Qt.MouseButton.LeftButton:
            self.parent_win.move(e.globalPosition().toPoint() - self._drag_pos)

    def mouseReleaseEvent(self, e):
        self._drag_pos = None

    def _refresh_unity_status(self):
        _async_call(unity_bridge.status, self._apply_unity_status, self)

    def _apply_unity_status(self, s):
        if not s:
            self.unity_status.setText(" Unity: offline ")
            _t(self.unity_status, lambda: f"color: {C['t2']}; font-size: 11px; background: transparent; border: none; padding-right: 10px;")
        else:
            scene = (s.get("scene") or "").strip() or "Untitled"
            self.unity_status.setText(f" Unity: {scene} ")
            _t(self.unity_status, lambda: f"color: {C['cr2']}; font-size: 11px; background: transparent; border: none; padding-right: 10px;")


# --- Top tab bar --------------------------------------------------------
class TabBar(QWidget):
    def __init__(self, labels, on_change):
        super().__init__()
        self.setFixedHeight(46)
        self._active = 0
        self._on_change = on_change
        self._btns = []

        layout = QHBoxLayout(self)
        layout.setContentsMargins(0, 0, 0, 0)
        layout.setSpacing(0)
        _t(self, lambda: f"background: {C['bg']};")

        for i, lbl in enumerate(labels):
            btn = QPushButton(lbl.upper())
            btn.setFixedHeight(46)
            btn.setCursor(Qt.CursorShape.PointingHandCursor)
            btn.clicked.connect(lambda _, idx=i: self._set(idx))
            self._btns.append(btn)
            layout.addWidget(btn, 1)

        _register_theme_callback(self._refresh)

    def _set(self, idx):
        self._active = idx
        self._refresh()
        self._on_change(idx)

    def _refresh(self):
        for i, btn in enumerate(self._btns):
            if i == self._active:
                btn.setStyleSheet(f"""
                    QPushButton {{
                        background: {C['bg1']};
                        color: {C['t1']};
                        border: none;
                        border-bottom: 2px solid {C['cr']};
                        font-size: 12px;
                        font-weight: bold;
                        letter-spacing: 1px;
                    }}
                """)
            else:
                btn.setStyleSheet(f"""
                    QPushButton {{
                        background: {C['bg']};
                        color: {C['t3']};
                        border: none;
                        border-bottom: 1px solid {C['border']};
                        font-size: 12px;
                        font-weight: bold;
                        letter-spacing: 1px;
                    }}
                    QPushButton:hover {{
                        color: {C['t2']};
                        background: {C['bg2']};
                    }}
                """)


# --- Shared helpers (each registers its stylesheet for re-application) --
def section_hdr(text):
    w = QWidget()
    w.setFixedHeight(32)
    _t(w, lambda: f"background: {C['bg']}; border-bottom: 1px solid {C['border2']};")
    h = QHBoxLayout(w)
    h.setContentsMargins(16, 0, 16, 0)
    bar = QLabel()
    bar.setFixedSize(3, 14)
    _t(bar, lambda: f"background: {C['cr']}; border-radius: 1px;")
    h.addWidget(bar)
    h.addSpacing(8)
    lbl = QLabel(text.upper())
    _t(lbl, lambda: f"color: {C['t3']}; font-size: 10px; font-weight: bold; letter-spacing: 2px; background: transparent;")
    h.addWidget(lbl)
    h.addStretch()
    return w


def field_input(text="", placeholder=""):
    f = QLineEdit(text)
    f.setPlaceholderText(placeholder)
    f.setFixedHeight(30)
    _t(f, lambda: f"""
        QLineEdit {{
            background: {C['card2']};
            color: {C['t1']};
            border: 1px solid {C['border']};
            border-left: 2px solid {C['cr3']};
            border-radius: 4px;
            padding: 0 10px;
            font-size: 11px;
            selection-background-color: {C['cr3']};
        }}
        QLineEdit:focus {{
            border: 1px solid {C['cr3']};
            border-left: 2px solid {C['cr']};
        }}
    """)
    return f


def browse_btn():
    b = QPushButton("...")
    b.setFixedSize(32, 30)
    b.setCursor(Qt.CursorShape.PointingHandCursor)
    _t(b, lambda: f"""
        QPushButton {{
            background: {C['card2']};
            color: {C['t2']};
            border: 1px solid {C['border']};
            border-radius: 4px;
            font-size: 11px;
        }}
        QPushButton:hover {{
            background: {C['card3']};
            color: {C['t1']};
            border-color: {C['cr3']};
        }}
    """)
    return b


def reset_btn():
    b = QPushButton("□")
    b.setFixedSize(22, 22)
    b.setCursor(Qt.CursorShape.PointingHandCursor)
    _t(b, lambda: f"""
        QPushButton {{
            background: transparent;
            color: {C['t3']};
            border: 1px solid {C['border']};
            border-radius: 3px;
            font-size: 10px;
        }}
        QPushButton:hover {{
            color: {C['t2']};
            border-color: {C['border2']};
        }}
    """)
    return b


class TickCheck(QCheckBox):
    """Compact tick-style checkbox: 18×18 rounded square. Empty when off,
    accent-filled with a white check mark when on. Backed by QCheckBox
    state so existing persistence/toggle wiring keeps working."""

    SIZE = 18

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setFixedSize(self.SIZE, self.SIZE)
        self.setCursor(Qt.CursorShape.PointingHandCursor)
        self.setStyleSheet("background: transparent;")
        self.toggled.connect(lambda _: self.update())

    def hitButton(self, pos):
        return self.rect().contains(pos)

    def paintEvent(self, _event):
        from PyQt6.QtGui import QBrush
        painter = QPainter(self)
        painter.setRenderHint(QPainter.RenderHint.Antialiasing)
        w, h = self.width(), self.height()
        checked = self.isChecked()

        # Adenex / UE-editor style: accent-colored border, near-black fill
        # in BOTH states. The tick mark is what indicates checked.
        border_c = QColor(C['cr'])
        fill     = QColor("#0a0a0c")
        painter.setPen(QPen(border_c, 1))
        painter.setBrush(QBrush(fill))
        painter.drawRoundedRect(0, 0, w - 1, h - 1, 2, 2)

        if checked:
            pen = QPen(QColor("#ffffff"), 2)
            pen.setCapStyle(Qt.PenCapStyle.RoundCap)
            pen.setJoinStyle(Qt.PenJoinStyle.RoundJoin)
            painter.setPen(pen)
            # Two-segment ✓ inside the 18×18 box.
            painter.drawLine(4, 9, 8, 13)
            painter.drawLine(8, 13, 14, 5)


def tick_check(checked=False):
    t = TickCheck()
    t.setChecked(checked)
    _register_theme_callback(t.update)
    return t


# Backwards-compat alias so existing call sites don't need to change.
def crimson_checkbox(checked=False):
    return tick_check(checked)


def make_row(label_text, widget, show_browse=False, browse_cb=None,
             show_reset=False, reset_cb=None):
    row = QWidget()
    row.setFixedHeight(46)
    _t(row, lambda: f"""
        QWidget {{ background: {C['bg1']}; border-bottom: 1px solid {C['border']}; }}
        QWidget:hover {{ background: {C['bg2']}; }}
    """)
    h = QHBoxLayout(row)
    h.setContentsMargins(24, 0, 14, 0)
    h.setSpacing(8)

    lbl = QLabel(label_text)
    lbl.setFixedWidth(285)
    lbl.setAlignment(Qt.AlignmentFlag.AlignLeft | Qt.AlignmentFlag.AlignVCenter)
    _t(lbl, lambda: f"color: {C['t2']}; font-size: 12px; background: transparent; border: none;")
    h.addWidget(lbl)

    if isinstance(widget, QCheckBox):
        h.addWidget(widget, 0, Qt.AlignmentFlag.AlignLeft | Qt.AlignmentFlag.AlignVCenter)
        h.addStretch(1)
    else:
        h.addWidget(widget, 1)

    if show_browse:
        bb = browse_btn()
        if browse_cb:
            bb.clicked.connect(browse_cb)
        h.addWidget(bb)

    if show_reset:
        rb = reset_btn()
        if reset_cb:
            rb.clicked.connect(reset_cb)
        h.addWidget(rb)

    return row


# --- Tactical-HUD action button -----------------------------------------
# Chamfered rectangle (notched corners), icon + label centered, with three
# visual states: idle (thin grey edge), hover (lighter edge), active
# (crimson glow + dot-matrix wash). The "active" state is set by the main
# window when its corresponding pipeline mode is running, so the user can
# see at a glance which step the tool is executing.
class BeveledActionButton(QPushButton):
    NOTCH = 14   # length of the diagonal corner cut, px (TL + BR only)
    H = 48       # button height — slightly slimmer per 2026-05-02 redesign

    def __init__(self, label: str, glyph: str = ""):
        super().__init__(label)
        self._glyph = glyph
        self._active = False
        self.setFixedHeight(self.H)
        self.setCursor(Qt.CursorShape.PointingHandCursor)
        # Disable the default QPushButton chrome — we paint everything.
        self.setFlat(True)
        self.setAttribute(Qt.WidgetAttribute.WA_Hover, True)
        # Empty stylesheet so QSS doesn't fight the custom paint pass.
        self.setStyleSheet("background: transparent; border: none;")

    def setActive(self, active: bool):
        if self._active == active:
            return
        self._active = active
        self.update()

    def paintEvent(self, event):
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing, True)
        w, h = self.width(), self.height()
        n = self.NOTCH

        # Asymmetric chamfer per redesign screenshot: only the TOP-LEFT
        # and BOTTOM-RIGHT corners are notched (classic tactical-HUD diagonal
        # flow). The other two corners stay perfectly square — gives the
        # button a "leaning forward" look without the over-styled, fully-
        # octagonal version it had before.
        path = QPainterPath()
        path.moveTo(n, 0)            # start of top edge (after TL chamfer)
        path.lineTo(w, 0)            # top-right (square corner)
        path.lineTo(w, h - n)        # right edge down to BR chamfer start
        path.lineTo(w - n, h)        # BR diagonal cut
        path.lineTo(0, h)            # bottom-left (square corner)
        path.lineTo(0, n)            # left edge up to TL chamfer start
        path.closeSubpath()          # closes via TL diagonal back to (n, 0)

        is_hover = self.underMouse() and self.isEnabled()

        # 1. Body fill — near-black, slight gradient for depth.
        if self._active:
            grad = QRadialGradient(w * 0.5, h * 0.5, w * 0.7)
            grad.setColorAt(0.0, QColor(40, 8, 14))
            grad.setColorAt(1.0, QColor(8, 4, 6))
            p.fillPath(path, QBrush(grad))
        else:
            grad = QRadialGradient(w * 0.5, h * 0.5, w * 0.7)
            grad.setColorAt(0.0, QColor(18, 18, 21))
            grad.setColorAt(1.0, QColor(8, 8, 10))
            p.fillPath(path, QBrush(grad))

        # 2. Dot-matrix wash on the active button — thin sparse pattern, only
        #    in the side gutters so it doesn't muddy the icon/label.
        if self._active:
            p.save()
            p.setClipPath(path)
            dot = QColor(C["cr3"])
            dot.setAlpha(70)
            p.setPen(Qt.PenStyle.NoPen)
            p.setBrush(dot)
            step = 4
            text_left = int(w * 0.30)
            text_right = int(w * 0.70)
            for y in range(2, h - 2, step):
                for x in range(2, w - 2, step):
                    if text_left < x < text_right:
                        continue
                    p.drawRect(x, y, 1, 1)
            p.restore()

        # 3. Outer glow for the active state — three offset stroked passes
        #    with decreasing alpha give a soft crimson halo without needing
        #    a real shadow effect.
        if self._active:
            for width_px, alpha in [(6, 40), (4, 70), (2, 130)]:
                glow = QColor(C["cr"])
                glow.setAlpha(alpha)
                pen = QPen(glow, width_px)
                pen.setJoinStyle(Qt.PenJoinStyle.MiterJoin)
                p.setPen(pen)
                p.drawPath(path)

        # 4. Edge stroke — crimson if active, grey-on-hover-lift otherwise.
        if self._active:
            edge = QColor(C["cr"])
        elif is_hover:
            edge = QColor(0x55, 0x55, 0x5e)
        else:
            edge = QColor(0x2a, 0x2a, 0x2f)
        pen = QPen(edge, 1.2)
        pen.setJoinStyle(Qt.PenJoinStyle.MiterJoin)
        p.setPen(pen)
        p.drawPath(path)

        # 5. Icon + label centered together. We measure the label first so
        #    the icon-and-text pair stays optically centered as the label
        #    length changes ("IMPORT MAP" vs "CONVERT MAP AND PROPS").
        font = QFont(self.font())
        font.setPixelSize(13)
        font.setLetterSpacing(QFont.SpacingType.AbsoluteSpacing, 1.5)
        font.setBold(True)
        p.setFont(font)
        fm = QFontMetrics(font)
        label = self.text()
        text_w = fm.horizontalAdvance(label)
        gap = 10
        icon_size = 14
        total_w = icon_size + gap + text_w
        x0 = (w - total_w) // 2
        icon_rect = QRectF(x0, (h - icon_size) / 2, icon_size, icon_size)
        text_x = x0 + icon_size + gap
        text_y = (h + fm.ascent() - fm.descent()) // 2

        text_color = QColor(C["cr2"]) if self._active else QColor(C["t1"])
        self._draw_glyph(p, icon_rect, text_color)
        p.setPen(text_color)
        p.drawText(int(text_x), int(text_y), label)
        p.end()

    def _draw_glyph(self, p: QPainter, r: QRectF, col: QColor):
        # Each glyph is a small wireframe — drawn line-art so it matches the
        # chamfered-edge / HUD aesthetic of the buttons. Pen width 1.6 px.
        pen = QPen(col, 1.6)
        pen.setJoinStyle(Qt.PenJoinStyle.MiterJoin)
        pen.setCapStyle(Qt.PenCapStyle.FlatCap)
        p.setPen(pen)
        p.setBrush(Qt.BrushStyle.NoBrush)
        cx, cy = r.center().x(), r.center().y()
        s = r.width() / 2

        if self._glyph == "cube":
            # Isometric box outline + lid lines (Decompile Map).
            top = QPolygon([
                QPoint(int(cx - s),     int(cy - s * 0.5)),
                QPoint(int(cx),         int(cy - s)),
                QPoint(int(cx + s),     int(cy - s * 0.5)),
                QPoint(int(cx),         int(cy)),
            ])
            p.drawPolygon(top)
            p.drawLine(int(cx - s), int(cy - s * 0.5), int(cx - s), int(cy + s * 0.5))
            p.drawLine(int(cx + s), int(cy - s * 0.5), int(cx + s), int(cy + s * 0.5))
            p.drawLine(int(cx),     int(cy),           int(cx),     int(cy + s))
            p.drawLine(int(cx - s), int(cy + s * 0.5), int(cx),     int(cy + s))
            p.drawLine(int(cx + s), int(cy + s * 0.5), int(cx),     int(cy + s))

        elif self._glyph == "convert":
            # Two arrows chasing each other (Convert Map and Props).
            #   ↻ rendered as two semi-circular arcs with arrowheads.
            outer = QRectF(cx - s, cy - s, 2 * s, 2 * s)
            p.drawArc(outer, 30 * 16, 200 * 16)
            p.drawArc(outer, 210 * 16, 200 * 16)
            # Arrowhead 1 (top-right).
            ax1 = cx + s * 0.85
            ay1 = cy - s * 0.5
            p.drawLine(int(ax1), int(ay1), int(ax1 - 4), int(ay1 - 4))
            p.drawLine(int(ax1), int(ay1), int(ax1 + 3), int(ay1 - 4))
            # Arrowhead 2 (bottom-left).
            ax2 = cx - s * 0.85
            ay2 = cy + s * 0.5
            p.drawLine(int(ax2), int(ay2), int(ax2 + 4), int(ay2 + 4))
            p.drawLine(int(ax2), int(ay2), int(ax2 - 3), int(ay2 + 4))

        elif self._glyph == "import":
            # Down-arrow into a tray (Import Map).
            top_y = cy - s * 0.85
            mid_y = cy + s * 0.10
            tray_y = cy + s * 0.85
            p.drawLine(int(cx), int(top_y), int(cx), int(mid_y))
            # Arrowhead.
            p.drawLine(int(cx), int(mid_y), int(cx - s * 0.45), int(mid_y - s * 0.45))
            p.drawLine(int(cx), int(mid_y), int(cx + s * 0.45), int(mid_y - s * 0.45))
            # Tray.
            p.drawLine(int(cx - s * 0.85), int(tray_y), int(cx + s * 0.85), int(tray_y))
            p.drawLine(int(cx - s * 0.85), int(tray_y), int(cx - s * 0.85), int(tray_y - s * 0.30))
            p.drawLine(int(cx + s * 0.85), int(tray_y), int(cx + s * 0.85), int(tray_y - s * 0.30))


# --- MAP TAB ------------------------------------------------------------
class MapTab(QWidget):
    def __init__(self):
        super().__init__()
        self.setStyleSheet("background: transparent;")
        outer = QVBoxLayout(self)
        outer.setContentsMargins(0, 0, 0, 0)
        outer.setSpacing(0)

        scroll = QScrollArea()
        scroll.setWidgetResizable(True)
        scroll.setFrameShape(QFrame.Shape.NoFrame)
        scroll.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        _t(scroll, lambda: f"""
            QScrollArea {{ background: transparent; border: none; }}
            QScrollBar:vertical {{
                background: {C['bg']}; width: 4px; border: none;
            }}
            QScrollBar::handle:vertical {{
                background: {C['cr3']}; border-radius: 2px; min-height: 20px;
            }}
            QScrollBar::add-line:vertical, QScrollBar::sub-line:vertical {{ height: 0; }}
        """)

        content = QWidget()
        content.setStyleSheet("background: transparent;")
        vbox = QVBoxLayout(content)
        vbox.setContentsMargins(0, 0, 0, 0)
        vbox.setSpacing(0)

        vbox.addWidget(section_hdr("Map Settings"))

        self.vpk = field_input("")
        self.vpk.setPlaceholderText("Select .vpk map file...")
        vbox.addWidget(make_row("Map VPK File", self.vpk,
                                show_browse=True, browse_cb=self._browse_vpk,
                                show_reset=True,  reset_cb=lambda: self.vpk.clear()))

        self.map_name = field_input("de_mirage")
        vbox.addWidget(make_row("Map Name", self.map_name,
                                show_reset=True, reset_cb=lambda: self.map_name.clear()))

        self.scale = field_input("2.3")
        vbox.addWidget(make_row("Map Scale", self.scale,
                                show_reset=True, reset_cb=lambda: self.scale.setText("2.3")))

        checks = [
            ("Spawn Cables",             True),
            ("Spawn Environment Light",  True),
            ("Spawn Light Entities",     True),
            ("Force Recompile Textures", False),
        ]
        self.checkboxes = {}
        for label, val in checks:
            chk = crimson_checkbox(val)
            self.checkboxes[label] = chk
            vbox.addWidget(make_row(label, chk))

        self.tex_size = QComboBox()
        # Capped at 4K — 8K imports balloon Unity's atlas memory with no
        # visible quality gain at typical CS2 viewing distances. Default
        # stays 4096 (full quality up to source resolution).
        self.tex_size.addItems(["512", "1024", "2048", "4096"])
        self.tex_size.setCurrentText("4096")
        self.tex_size.setFixedHeight(30)
        _t(self.tex_size, lambda: f"""
            QComboBox {{
                background: {C['card2']};
                color: {C['t1']};
                border: 1px solid {C['border']};
                border-left: 2px solid {C['cr3']};
                border-radius: 4px;
                padding: 0 10px;
                font-size: 11px;
            }}
            QComboBox::drop-down {{ border: none; width: 24px; }}
            QComboBox::down-arrow {{
                width: 0; height: 0;
                border-left: 5px solid transparent;
                border-right: 5px solid transparent;
                border-top: 6px solid {C['cr2']};
                margin-right: 8px;
            }}
            QComboBox QAbstractItemView {{
                background: {C['card3']};
                color: {C['t1']};
                border: 1px solid {C['border2']};
                selection-background-color: {C['cr3']};
                outline: none;
            }}
        """)
        vbox.addWidget(make_row("Max Texture Size", self.tex_size,
                                show_reset=True, reset_cb=lambda: self.tex_size.setCurrentText("4096")))

        vbox.addStretch()

        scroll.setWidget(content)
        outer.addWidget(scroll, 1)

        # Progress widget: small status line above a thin crimson bar.
        # Replaces the old console-style log scroller — the latest
        # activity (e.g. mesh name during Blender conversion) is shown as
        # the bar's caption and the bar pulses indeterminate while a
        # run is in progress.
        progress_wrap = QWidget()
        _t(progress_wrap, lambda: f"background: {C['bg']}; border-top: 1px solid {C['border']};")
        pv = QVBoxLayout(progress_wrap)
        pv.setContentsMargins(16, 8, 16, 10)
        pv.setSpacing(6)

        self.status_label = QLabel("Ready.")
        self.status_label.setFixedHeight(14)
        self.status_label.setAlignment(Qt.AlignmentFlag.AlignVCenter | Qt.AlignmentFlag.AlignLeft)
        _t(self.status_label, lambda: f"""
            color: {C['t2']}; font-size: 10px;
            background: transparent; border: none;
            letter-spacing: 0.5px;
        """)
        pv.addWidget(self.status_label)

        self.progress = QProgressBar()
        self.progress.setFixedHeight(6)
        self.progress.setRange(0, 100)
        self.progress.setValue(0)
        self.progress.setTextVisible(False)
        _t(self.progress, lambda: f"""
            QProgressBar {{
                background: {C['card2']};
                border: none;
                border-radius: 3px;
            }}
            QProgressBar::chunk {{
                background: {C['cr']};
                border-radius: 3px;
            }}
        """)
        pv.addWidget(self.progress)

        outer.addWidget(progress_wrap)

        # Bottom action buttons — chamfered "tactical HUD" style per
        # 2026-05-02 redesign: notched-corner rectangles, icon + label
        # centered, idle uses a thin grey edge, the currently-running
        # action lights up in crimson with a faint dot-matrix wash and an
        # outer glow.
        btn_bar = QWidget()
        _t(btn_bar, lambda: f"background: {C['bg']}; border-top: 1px solid {C['border2']};")
        bv = QVBoxLayout(btn_bar)
        bv.setContentsMargins(12, 10, 12, 12)
        bv.setSpacing(8)

        self.action_buttons = {}
        for label, key, glyph in [
            ("DECOMPILE MAP",          "stage12", "cube"),
            ("CONVERT MAP AND PROPS",  "stage3",  "convert"),
            ("IMPORT MAP",             "all",     "import"),
        ]:
            b = BeveledActionButton(label, glyph)
            self.action_buttons[key] = b
            bv.addWidget(b)

        outer.addWidget(btn_bar)

    def _browse_vpk(self):
        p, _ = QFileDialog.getOpenFileName(self, "Select VPK", self.vpk.text() or "",
                                           "VPK (*.vpk);;All (*)")
        if p:
            self.vpk.setText(p.replace("/", os.sep))
            # Programmatic setText doesn't emit editingFinished, so fire it
            # manually so the auto-detect / persist hooks run.
            self.vpk.editingFinished.emit()


# --- MISC TAB -----------------------------------------------------------
class MiscTab(QWidget):
    def __init__(self):
        super().__init__()
        self.setStyleSheet("background: transparent;")
        outer = QVBoxLayout(self)
        outer.setContentsMargins(0, 0, 0, 0)
        outer.setSpacing(0)

        self._sub_btns = []
        self._sub_active = 0
        sub_strip = QWidget()
        sub_strip.setFixedHeight(40)
        _t(sub_strip, lambda: f"background: {C['bg']}; border-bottom: 1px solid {C['border']};")
        sh = QHBoxLayout(sub_strip)
        sh.setContentsMargins(0, 0, 0, 0)
        sh.setSpacing(0)

        for i, name in enumerate(["CABLES", "LIGHT"]):
            b = QPushButton(name)
            b.setFixedHeight(40)
            b.setCursor(Qt.CursorShape.PointingHandCursor)
            b.clicked.connect(lambda _, idx=i: self._switch(idx))
            self._sub_btns.append(b)
            sh.addWidget(b, 1)

        outer.addWidget(sub_strip)

        nav = QWidget()
        nav.setFixedHeight(50)
        _t(nav, lambda: f"background: {C['bg1']}; border-bottom: 1px solid {C['border']};")
        nh = QHBoxLayout(nav)
        nh.setContentsMargins(10, 8, 10, 8)
        nh.setSpacing(8)

        def nav_btn(text, primary=False):
            b = QPushButton(text)
            b.setCursor(Qt.CursorShape.PointingHandCursor)
            if primary:
                _t(b, lambda: f"""
                    QPushButton {{
                        background: {C['cr3']};
                        color: {C['white']};
                        border: 1px solid {C['cr']};
                        border-radius: 5px;
                        font-size: 12px;
                        font-weight: bold;
                        padding: 6px 20px;
                    }}
                    QPushButton:hover {{ background: {C['cr']}; }}
                """)
            else:
                _t(b, lambda: f"""
                    QPushButton {{
                        background: {C['card2']};
                        color: {C['t2']};
                        border: 1px solid {C['border']};
                        border-radius: 5px;
                        font-size: 12px;
                        padding: 6px 16px;
                    }}
                    QPushButton:hover {{
                        background: {C['card3']};
                        color: {C['t1']};
                        border-color: {C['cr3']};
                    }}
                """)
            return b

        self.btn_prev = nav_btn("◁◁")
        self.btn_sel  = nav_btn("[ ]", primary=True)
        self.btn_next = nav_btn("▷▷")
        nh.addWidget(self.btn_prev, 2)
        nh.addWidget(self.btn_sel,  1)
        nh.addWidget(self.btn_next, 2)
        outer.addWidget(nav)

        self.stack = QStackedWidget()
        self.stack.setStyleSheet("background: transparent;")
        self.stack.addWidget(self._cables_page())
        self.stack.addWidget(self._light_page())
        outer.addWidget(self.stack, 1)

        _register_theme_callback(self._restyle_subs)
        self._switch(0)

        # Live link to Unity: poll the bridge for the user's current
        # selection. When a cable is selected, the cable_name + cable_width
        # fields populate from Unity, and edits push back via the bridge.
        # 1 s + off-GUI-thread dispatch via _async_call — the previous 500 ms
        # interval ran urllib.urlopen synchronously on the GUI thread and
        # produced visible micro-stutter whenever Unity wasn't listening.
        self._selected_cable_name: str = ""
        self._selected_cable_length: float = 0.0
        self._suppress_cable_push = False  # set while we mirror Unity state
        self._link_timer = QTimer(self)
        self._link_timer.setInterval(1000)
        self._link_timer.timeout.connect(self._poll_unity_selection)
        self._link_timer.start()
        self.cable_length.editingFinished.connect(self._push_cable_length_if_selected)

    def _switch(self, idx):
        self._sub_active = idx
        self.stack.setCurrentIndex(idx)
        self._restyle_subs()

    def _restyle_subs(self):
        for i, b in enumerate(self._sub_btns):
            if i == self._sub_active:
                b.setStyleSheet(f"""
                    QPushButton {{
                        background: {C['bg1']};
                        color: {C['t1']};
                        border: none;
                        border-bottom: 2px solid {C['cr']};
                        font-size: 11px; font-weight: bold; letter-spacing: 2px;
                    }}
                """)
            else:
                b.setStyleSheet(f"""
                    QPushButton {{
                        background: {C['bg']};
                        color: {C['t3']};
                        border: none;
                        border-bottom: 1px solid {C['border']};
                        font-size: 11px; letter-spacing: 2px;
                    }}
                    QPushButton:hover {{ color: {C['t2']}; background: {C['bg2']}; }}
                """)

    def _cables_page(self):
        page = QWidget()
        page.setStyleSheet("background: transparent;")
        v = QVBoxLayout(page)
        v.setContentsMargins(0, 0, 0, 0)
        v.setSpacing(0)

        v.addWidget(section_hdr("Cable"))

        self.cable_name   = field_input()
        self.cable_length = field_input("0.0")

        v.addWidget(make_row("Cable Name",   self.cable_name))
        v.addWidget(make_row("Cable Length", self.cable_length))

        ctrl = QWidget()
        ctrl.setStyleSheet("background: transparent;")
        cv = QVBoxLayout(ctrl)
        cv.setContentsMargins(12, 14, 12, 14)
        cv.setSpacing(12)

        lbl_len = QLabel("Cable length")
        _t(lbl_len, lambda: f"color: {C['t1']}; font-size: 13px; font-weight: bold; background: transparent;")
        cv.addWidget(lbl_len)

        row_pos = QHBoxLayout()
        row_pos.setSpacing(4)
        for pct in ["+1%", "+5%", "+25%", "+50%"]:
            row_pos.addWidget(self._pct_btn(pct, pos=True, target=lambda: self.cable_length))
        cv.addLayout(row_pos)

        row_neg = QHBoxLayout()
        row_neg.setSpacing(4)
        for pct in ["-1%", "-5%", "-25%", "-50%"]:
            row_neg.addWidget(self._pct_btn(pct, pos=False, target=lambda: self.cable_length))
        cv.addLayout(row_neg)

        cv.addStretch()
        v.addWidget(ctrl, 1)
        return page

    def _light_page(self):
        page = QWidget()
        page.setStyleSheet("background: transparent;")
        v = QVBoxLayout(page)
        v.setContentsMargins(0, 0, 0, 0)
        v.setSpacing(0)

        v.addWidget(section_hdr("Light"))

        self.light_name      = field_input()
        self.light_intensity = field_input("1.0")
        self.light_radius    = field_input("0.0")

        v.addWidget(make_row("Light Name",  self.light_name))
        v.addWidget(make_row("Intensity",   self.light_intensity))
        v.addWidget(make_row("Radius",      self.light_radius))

        ctrl = QWidget()
        ctrl.setStyleSheet("background: transparent;")
        cv = QVBoxLayout(ctrl)
        cv.setContentsMargins(12, 14, 12, 14)
        cv.setSpacing(12)

        lbl = QLabel("Light intensity")
        _t(lbl, lambda: f"color: {C['t1']}; font-size: 13px; font-weight: bold; background: transparent;")
        cv.addWidget(lbl)

        rp = QHBoxLayout(); rp.setSpacing(4)
        rn = QHBoxLayout(); rn.setSpacing(4)
        for pct in ["+1%", "+5%", "+25%", "+50%"]:
            rp.addWidget(self._pct_btn(pct, True,  lambda: self.light_intensity))
        for pct in ["-1%", "-5%", "-25%", "-50%"]:
            rn.addWidget(self._pct_btn(pct, False, lambda: self.light_intensity))
        cv.addLayout(rp)
        cv.addLayout(rn)
        cv.addStretch()
        v.addWidget(ctrl, 1)
        return page

    def _pct_btn(self, text, pos, target):
        b = QPushButton(text)
        b.setFixedHeight(46)
        b.setCursor(Qt.CursorShape.PointingHandCursor)
        if pos:
            _t(b, lambda: f"""
                QPushButton {{
                    background: {C['card2']};
                    color: {C['t1']};
                    border: 1px solid {C['border2']};
                    border-radius: 6px;
                    font-size: 13px; font-weight: bold;
                }}
                QPushButton:hover {{ background: {C['card3']}; border-color: {C['cr3']}; }}
                QPushButton:pressed {{ background: {C['crdim']}; color: {C['cr4']}; }}
            """)
        else:
            _t(b, lambda: f"""
                QPushButton {{
                    background: {C['cr3']};
                    color: {C['t1']};
                    border: 1px solid {C['cr']};
                    border-radius: 6px;
                    font-size: 13px; font-weight: bold;
                }}
                QPushButton:hover {{ background: {C['cr']}; }}
                QPushButton:pressed {{ background: {C['crdim']}; }}
            """)
        b.clicked.connect(lambda: self._adj_pct(target(), text))
        return b

    def _adj_pct(self, field, pct_str):
        try:
            val = float(field.text() or "0")
            pct = float(pct_str.replace("%", "")) / 100.0
            field.setText(f"{val * (1 + pct):.2f}")
        except ValueError:
            return
        if field is self.cable_length:
            self._push_cable_length_if_selected()

    def _adj_abs(self, field, delta):
        try:
            val = float(field.text() or "0")
            field.setText(f"{round(val + delta, 2):.1f}")
        except ValueError:
            return
        if field is self.cable_length:
            self._push_cable_length_if_selected()

    # --- Unity bridge polling ---------------------------------------------
    def _poll_unity_selection(self):
        # Only poll while the Cables sub-tab is visible AND the Misc tab is
        # actually onscreen. Avoids hammering the bridge from a hidden page
        # and skips the QThreadPool dispatch entirely for the common idle case.
        if self._sub_active != 0 or not self.isVisible():
            return

        def _safe_call():
            try:
                return unity_bridge.selection()
            except unity_bridge.UnityBridgeError:
                return None

        _async_call(_safe_call, self._apply_unity_selection, self)

    def _apply_unity_selection(self, info):
        if info is None:
            # Unity not running — clear the cable name so accidental edits
            # don't try to push to a dead listener.
            if self._selected_cable_name:
                self._selected_cable_name = ""
            return

        if not info.get("selected") or info.get("kind") != "cable":
            self._selected_cable_name = ""
            return

        name = info.get("name", "")
        if name and name != self._selected_cable_name:
            self._selected_cable_name = name
            self._suppress_cable_push = True
            try:
                self.cable_name.setText(name)
                # Length value is a multiplier baseline of 1.00 - the user
                # then clicks +/- percentage buttons to nudge from there.
                self.cable_length.setText("1.00")
                self._selected_cable_length = 1.0
            finally:
                self._suppress_cable_push = False

    def _push_cable_length_if_selected(self):
        if self._suppress_cable_push:
            return
        if not self._selected_cable_name:
            return
        try:
            length_factor = float(self.cable_length.text() or "0")
        except ValueError:
            return
        if length_factor <= 0:
            return
        try:
            unity_bridge.set_cable_length(self._selected_cable_name, length_factor)
        except unity_bridge.UnityBridgeError:
            # Silent fail — the next poll will clear state if Unity died.
            pass


# --- SETTINGS TAB -------------------------------------------------------
class SettingsTab(QWidget):
    def __init__(self, on_pick_color):
        super().__init__()
        self._on_pick_color = on_pick_color
        self.setStyleSheet("background: transparent;")
        outer = QVBoxLayout(self)
        outer.setContentsMargins(0, 0, 0, 0)
        outer.setSpacing(0)

        scroll = QScrollArea()
        scroll.setWidgetResizable(True)
        scroll.setFrameShape(QFrame.Shape.NoFrame)
        scroll.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        _t(scroll, lambda: f"""
            QScrollArea {{ background: transparent; border: none; }}
            QScrollBar:vertical {{ background: {C['bg']}; width: 4px; border: none; }}
            QScrollBar::handle:vertical {{ background: {C['cr3']}; border-radius: 2px; min-height: 20px; }}
            QScrollBar::add-line:vertical, QScrollBar::sub-line:vertical {{ height: 0; }}
        """)

        content = QWidget()
        content.setStyleSheet("background: transparent;")
        vbox = QVBoxLayout(content)
        vbox.setContentsMargins(0, 0, 0, 0)
        vbox.setSpacing(0)

        vbox.addWidget(section_hdr("Tool Settings"))

        self.game = QComboBox()
        self.game.addItems(["CS2", "CS:GO", "Dota 2", "Half-Life: Alyx"])
        self.game.setCurrentText("CS2")
        self.game.setFixedHeight(30)
        _t(self.game, lambda: f"""
            QComboBox {{
                background: {C['card2']};
                color: {C['t1']};
                border: 1px solid {C['border']};
                border-left: 2px solid {C['cr3']};
                border-radius: 4px;
                padding: 0 10px;
                font-size: 11px;
                min-width: 160px;
            }}
            QComboBox::drop-down {{ border: none; width: 28px; }}
            QComboBox::down-arrow {{
                width: 0; height: 0;
                border-left: 5px solid transparent;
                border-right: 5px solid transparent;
                border-top: 6px solid {C['cr2']};
                margin-right: 8px;
            }}
            QComboBox QAbstractItemView {{
                background: {C['card3']}; color: {C['t1']};
                border: 1px solid {C['border2']};
                selection-background-color: {C['cr3']}; outline: none;
            }}
        """)
        vbox.addWidget(make_row("Game", self.game))

        paths = [
            ("Blender Executable",     r"C:/Program Files/Blender Foundation/Blender 4.0/blender.exe"),
            ("Decompiler Executable",  r"C:/Users/TUF/Desktop/cli-windows-x64/Source2Viewer-CLI.exe"),
            ("Game Folder",            r"D:/SteamLibrary/steamapps/common/Counter-Strike Global Offensive"),
            ("Game Decompiled Folder", r"E:/Games_Assets/Decompile Data/materials"),
            ("Unity Project Folder",   ""),
        ]
        self._path_fields = {}
        for label, default in paths:
            f = field_input(default)
            self._path_fields[label] = f
            vbox.addWidget(make_row(
                label, f,
                show_browse=True, browse_cb=self._make_browse(f, label),
                show_reset=True,  reset_cb=self._make_reset(f, default),
            ))

        # Install / Update S2Bridge row — sits directly beneath the Unity
        # Project Folder field so the relationship is visually obvious.
        # The button reads the current folder text (not the persisted one)
        # so the user can validate a freshly typed path without a save round-trip.
        vbox.addWidget(self._build_bridge_install_row())

        self.chk_log = crimson_checkbox(False)
        vbox.addWidget(make_row("Extended Log", self.chk_log))

        # Color swatch row: swatch (live solid accent) + Default button
        swatch_row = QWidget()
        swatch_row.setFixedHeight(46)
        _t(swatch_row, lambda: f"""
            QWidget {{ background: {C['bg1']}; border-bottom: 1px solid {C['border']}; }}
            QWidget:hover {{ background: {C['bg2']}; }}
        """)
        srl = QHBoxLayout(swatch_row)
        srl.setContentsMargins(24, 0, 14, 0)
        srl.setSpacing(8)

        srl_lbl = QLabel("Buttons Color")
        srl_lbl.setFixedWidth(285)
        srl_lbl.setAlignment(Qt.AlignmentFlag.AlignLeft | Qt.AlignmentFlag.AlignVCenter)
        _t(srl_lbl, lambda: f"color: {C['t2']}; font-size: 12px; background: transparent; border: none;")
        srl.addWidget(srl_lbl)

        self.color_swatch = QPushButton("")
        self.color_swatch.setFixedSize(100, 26)
        self.color_swatch.setCursor(Qt.CursorShape.PointingHandCursor)
        _t(self.color_swatch, lambda: f"""
            QPushButton {{
                background: {C['cr']};
                border: 1px solid {C['border']};
                border-radius: 4px;
            }}
            QPushButton:hover {{ border: 1px solid {C['cr2']}; }}
        """)
        self.color_swatch.clicked.connect(lambda: self._on_pick_color(reset=False))
        srl.addWidget(self.color_swatch, 0, Qt.AlignmentFlag.AlignLeft | Qt.AlignmentFlag.AlignVCenter)
        srl.addStretch(1)

        self.default_btn = QPushButton("Default")
        self.default_btn.setFixedSize(80, 26)
        self.default_btn.setCursor(Qt.CursorShape.PointingHandCursor)
        _t(self.default_btn, lambda: f"""
            QPushButton {{
                background: {C['card2']};
                color: {C['t1']};
                border: 1px solid {C['border']};
                border-radius: 4px;
                font-size: 11px;
            }}
            QPushButton:hover {{ background: {C['card3']}; }}
            QPushButton:pressed {{ background: {C['crdim']}; color: {C['cr4']}; }}
        """)
        self.default_btn.clicked.connect(lambda: self._on_pick_color(reset=True))
        srl.addWidget(self.default_btn)

        vbox.addWidget(swatch_row)

        # Plain version label (no box, no border).
        ver_lbl = QLabel(f"S2 Maps Tool — v{APP_VERSION}")
        ver_lbl.setAlignment(Qt.AlignmentFlag.AlignCenter)
        ver_lbl.setFixedHeight(28)
        _t(ver_lbl, lambda: f"""
            color: {C['t3']}; font-size: 10px;
            background: transparent; border: none;
            letter-spacing: 0.5px;
        """)
        vbox.addWidget(ver_lbl)

        vbox.addStretch()
        scroll.setWidget(content)
        outer.addWidget(scroll, 1)

    def _make_browse(self, field, label):
        def cb():
            if "Folder" in label:
                p = QFileDialog.getExistingDirectory(self, f"Select {label}", field.text() or "")
            else:
                p, _ = QFileDialog.getOpenFileName(self, f"Select {label}", field.text() or "",
                                                   "Executables (*.exe);;All (*)")
            if p:
                field.setText(p.replace("/", os.sep))
        return cb

    def _make_reset(self, field, default):
        return lambda: field.setText(default)

    # ---- bridge install/update --------------------------------------------
    def _build_bridge_install_row(self) -> QWidget:
        row = QWidget()
        row.setFixedHeight(46)
        _t(row, lambda: f"""
            QWidget {{ background: {C['bg1']}; border-bottom: 1px solid {C['border']}; }}
            QWidget:hover {{ background: {C['bg2']}; }}
        """)
        h = QHBoxLayout(row)
        h.setContentsMargins(24, 0, 14, 0)
        h.setSpacing(8)

        lbl = QLabel("S2Bridge Package")
        lbl.setFixedWidth(285)
        lbl.setAlignment(Qt.AlignmentFlag.AlignLeft | Qt.AlignmentFlag.AlignVCenter)
        _t(lbl, lambda: f"color: {C['t2']}; font-size: 12px; background: transparent; border: none;")
        h.addWidget(lbl)

        self.bridge_status = QLabel("")
        _t(self.bridge_status, lambda: f"color: {C['t3']}; font-size: 11px; background: transparent; border: none;")
        h.addWidget(self.bridge_status, 1)

        self.bridge_install_btn = QPushButton("Install / Update S2Bridge")
        self.bridge_install_btn.setFixedHeight(28)
        self.bridge_install_btn.setCursor(Qt.CursorShape.PointingHandCursor)
        _t(self.bridge_install_btn, lambda: f"""
            QPushButton {{
                background: {C['cr']};
                color: #ffffff;
                border: none;
                border-radius: 4px;
                padding: 0 14px;
                font-size: 11px;
                font-weight: bold;
                letter-spacing: 0.5px;
            }}
            QPushButton:hover {{ background: {C['cr2']}; }}
            QPushButton:pressed {{ background: {C['cr3']}; }}
            QPushButton:disabled {{ background: {C['card2']}; color: {C['t3']}; }}
        """)
        self.bridge_install_btn.clicked.connect(self._on_install_bridge_clicked)
        h.addWidget(self.bridge_install_btn)

        # Initial status reflects whatever's already at the persisted path.
        self._refresh_bridge_status()
        return row

    def _refresh_bridge_status(self) -> None:
        unity_root = self._path_fields.get("Unity Project Folder").text().strip() \
            if self._path_fields.get("Unity Project Folder") else ""
        bundled = unity_package_sync.payload_version() or "(none staged)"
        installed = unity_package_sync.installed_version(unity_root) if unity_root else ""
        if not unity_root:
            self.bridge_status.setText(f"Bundled v{bundled}  -  pick a Unity project above")
        elif not installed:
            self.bridge_status.setText(f"Bundled v{bundled}  -  not installed")
        else:
            self.bridge_status.setText(f"Installed v{installed}  -  Bundled v{bundled}")

    def _on_install_bridge_clicked(self) -> None:
        unity_root = self._path_fields["Unity Project Folder"].text().strip()
        # force=True because the manual button is the user explicitly asking
        # for a write — they shouldn't have to bump the version to push their
        # local edits in dev.
        result = unity_package_sync.sync(unity_root, force=True, callback=print)
        self._refresh_bridge_status()

        box = QMessageBox(self)
        box.setWindowTitle("S2Bridge Install")
        if result.ok:
            box.setIcon(QMessageBox.Icon.Information)
            box.setText(result.message)
            box.setDetailedText(f"Installed at: {result.install_path}")
        else:
            box.setIcon(QMessageBox.Icon.Warning)
            box.setText(result.message)
        box.setStandardButtons(QMessageBox.StandardButton.Ok)
        box.exec()


# --- MAIN WINDOW --------------------------------------------------------
class S2MapsWindow(QMainWindow):
    def __init__(self):
        super().__init__()
        self.setWindowTitle("S2 Maps Tool")
        self.setMinimumSize(900, 760)
        self.resize(1007, 880)
        self.setWindowFlags(Qt.WindowType.FramelessWindowHint)
        self.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground, False)

        # Prefer the .ico for window-icon (Windows uses ICO for the
        # taskbar / Alt-Tab thumb at the right resolution); fall back to
        # the PNG logo if for some reason the ICO is missing.
        if ICO_PATH.exists():
            self.setWindowIcon(QIcon(str(ICO_PATH)))
        elif LOGO_PATH.exists():
            self.setWindowIcon(QIcon(str(LOGO_PATH)))

        self.settings = load_settings()
        accent = self.settings.get("accent_color")
        if accent:
            C.update(derive_accent(accent))

        self._worker_thread: QThread | None = None
        self._worker: PipelineWorker | None = None
        self._suppress_save = False
        self._log_buffer: list[str] = []

        # Sequential stage gating — decompile -> convert -> import. Each
        # flag flips only when its stage finishes successfully in *this
        # session*. Switching map (via _gated_map_name comparison) resets
        # both. Disk state is intentionally ignored: a previously-decompiled
        # map should still require an explicit decompile click before
        # downstream buttons unlock, so the user always knows what's fresh.
        self._session_stage12_done = False
        self._session_stage3_done = False
        self._active_mode: str | None = None
        self._gated_map_name: str = ""

        self.scanline_bg = ScanlineBg(self)
        self.setCentralWidget(self.scanline_bg)

        main = QVBoxLayout(self.scanline_bg)
        main.setContentsMargins(0, 0, 0, 0)
        main.setSpacing(0)

        main.addWidget(TitleBar(self))

        self.stack = QStackedWidget()
        self.stack.setStyleSheet("background: transparent;")
        tab_bar = TabBar(["Map", "Misc", "Settings"],
                         lambda i: self.stack.setCurrentIndex(i))
        main.addWidget(tab_bar)

        self.map_tab      = MapTab()
        self.misc_tab     = MiscTab()
        self.settings_tab = SettingsTab(on_pick_color=self._open_color_picker)
        self.stack.addWidget(self.map_tab)
        self.stack.addWidget(self.misc_tab)
        self.stack.addWidget(self.settings_tab)
        main.addWidget(self.stack, 1)

        # Initial theme apply (covers persisted accent on first launch)
        apply_all_themes()
        self.scanline_bg.update()

        self._populate_from_settings()
        self._wire_persistence()
        self._wire_actions()
        # Status label was built before settings were loaded — refresh now
        # so it reflects the persisted Unity project root, not a blank.
        self.settings_tab._refresh_bridge_status()
        # Initial gate: lock convert / import until decompile / convert are
        # done on disk for the current map.
        self._update_action_button_gating()

    def mousePressEvent(self, e):
        if e.button() == Qt.MouseButton.LeftButton:
            self._drag = e.globalPosition().toPoint() - self.frameGeometry().topLeft()

    def mouseMoveEvent(self, e):
        if hasattr(self, '_drag') and e.buttons() == Qt.MouseButton.LeftButton:
            self.move(e.globalPosition().toPoint() - self._drag)

    # ---- theming -------------------------------------------------------
    def _open_color_picker(self, reset: bool = False):
        if reset:
            new_hex = DEFAULT_ACCENT
        else:
            initial = QColor(C["cr"])
            chosen = QColorDialog.getColor(initial, self, "Pick accent color")
            if not chosen.isValid():
                return
            new_hex = chosen.name()
        C.update(derive_accent(new_hex))
        self.settings["accent_color"] = new_hex
        save_settings(self.settings)
        apply_all_themes()
        self.scanline_bg.update()

    # ---- field <-> settings binding -----------------------------------
    def _field_map(self) -> dict:
        m = self.map_tab
        s = self.settings_tab
        return {
            "map_vpk":                  m.vpk,
            "map_name":                 m.map_name,
            "scale":                    m.scale,
            "spawn_cables":             m.checkboxes["Spawn Cables"],
            "spawn_environment_light":  m.checkboxes["Spawn Environment Light"],
            "spawn_light_entities":     m.checkboxes["Spawn Light Entities"],
            "force_recompile_textures": m.checkboxes["Force Recompile Textures"],
            "max_texture_size":         m.tex_size,
            "game":                     s.game,
            "blender_exe":              s._path_fields["Blender Executable"],
            "cli_path":                 s._path_fields["Decompiler Executable"],
            "cs2_game_root":            s._path_fields["Game Folder"],
            "decompiled_root":          s._path_fields["Game Decompiled Folder"],
            "unity_project_root":       s._path_fields["Unity Project Folder"],
            "extended_log":             s.chk_log,
        }

    def _populate_from_settings(self):
        self._suppress_save = True
        try:
            for key, w in self._field_map().items():
                val = self.settings.get(key)
                if val is None:
                    continue
                if isinstance(w, QLineEdit):
                    w.setText(str(val))
                elif isinstance(w, QCheckBox):
                    w.setChecked(bool(val))
                elif isinstance(w, QComboBox):
                    target = str(val)
                    idx = w.findText(target)
                    if idx >= 0:
                        w.setCurrentIndex(idx)
                    else:
                        w.setCurrentText(target)
        finally:
            self._suppress_save = False

    def _save_settings_now(self):
        if self._suppress_save:
            return
        for key, w in self._field_map().items():
            if isinstance(w, QLineEdit):
                v = w.text().strip()
                if key == "scale":
                    try:
                        self.settings[key] = float(v) if v else 2.3
                    except ValueError:
                        self.settings[key] = 2.3
                else:
                    self.settings[key] = v
            elif isinstance(w, QCheckBox):
                self.settings[key] = w.isChecked()
            elif isinstance(w, QComboBox):
                v = w.currentText().strip()
                if key == "max_texture_size":
                    try:
                        self.settings[key] = int(v) if v else 4096
                    except ValueError:
                        self.settings[key] = 4096
                else:
                    self.settings[key] = v
        save_settings(self.settings)

    def _wire_persistence(self):
        for w in self._field_map().values():
            if isinstance(w, QLineEdit):
                w.editingFinished.connect(self._save_settings_now)
            elif isinstance(w, QCheckBox):
                w.toggled.connect(self._save_settings_now)
            elif isinstance(w, QComboBox):
                w.currentTextChanged.connect(lambda _: self._save_settings_now())

        self.map_tab.vpk.editingFinished.connect(self._auto_detect_map_name)
        # Manual edits to Map Name should also re-evaluate the chain: the
        # map-change reset lives inside _update_action_button_gating, so
        # any path that updates settings has to ping it.
        self.map_tab.map_name.editingFinished.connect(self._update_action_button_gating)
        self.settings_tab._path_fields["Unity Project Folder"].editingFinished.connect(
            self.settings_tab._refresh_bridge_status)

    def _auto_detect_map_name(self):
        vpk = self.map_tab.vpk.text().strip()
        detected = detect_map_name(vpk)
        if not detected:
            self._update_action_button_gating()
            return
        # Always sync Map Name to the picked VPK; otherwise switching maps
        # leaves the old name in place and Stage 4 paths point at the wrong
        # map dir.
        if self.map_tab.map_name.text().strip() != detected:
            self.map_tab.map_name.setText(detected)
            self._save_settings_now()
        # Re-gate buttons after the map name resolves to the new VPK -
        # downstream stages may now be incomplete for the selected map.
        self._update_action_button_gating()

    # ---- pipeline action wiring ---------------------------------------
    def _wire_actions(self):
        for mode, btn in self.map_tab.action_buttons.items():
            btn.clicked.connect(lambda _, m=mode: self._launch(m))

    def _set_actions_enabled(self, enabled: bool):
        if not enabled:
            # Pipeline running — disable everything regardless of stage state.
            for b in self.map_tab.action_buttons.values():
                b.setEnabled(False)
            return

        # Idle: drop the crimson highlight, then apply stage-completion gating
        # so the user can only start a stage that has its prereqs satisfied.
        for b in self.map_tab.action_buttons.values():
            if hasattr(b, "setActive"):
                b.setActive(False)
        self._update_action_button_gating()

    # Sequential session gating — decompile -> convert -> import.
    # Convert unlocks only after Decompile finishes successfully in this
    # session; Import unlocks only after Convert. Switching maps (or the
    # decompiled-root field) resets the chain so the user always re-runs
    # from Decompile on a new target. App restart also resets — disk
    # state is intentionally ignored.
    def _update_action_button_gating(self) -> None:
        decompile_btn = self.map_tab.action_buttons.get("stage12")
        convert_btn   = self.map_tab.action_buttons.get("stage3")
        import_btn    = self.map_tab.action_buttons.get("all")
        if decompile_btn is None or convert_btn is None or import_btn is None:
            return

        map_name        = (self.settings.get("map_name", "") or "").strip()
        decompiled_root = (self.settings.get("decompiled_root", "") or "").strip()

        # Reset the chain if the active map changed since the last gate.
        if map_name != self._gated_map_name:
            self._gated_map_name = map_name
            self._session_stage12_done = False
            self._session_stage3_done = False

        has_target = bool(map_name) and bool(decompiled_root)
        decompile_btn.setEnabled(has_target)
        convert_btn.setEnabled(has_target and self._session_stage12_done)
        import_btn.setEnabled(has_target and self._session_stage3_done)

    def _highlight_active_button(self, mode: str):
        for key, b in self.map_tab.action_buttons.items():
            if hasattr(b, "setActive"):
                b.setActive(key == mode)

    def _launch(self, mode: str):
        if self._worker_thread is not None and self._worker_thread.isRunning():
            self._on_log("[busy] Pipeline already running.")
            return
        self._save_settings_now()
        # Remember which stage the worker is running so _on_worker_finished
        # can flip the matching session flag on success.
        self._active_mode = mode
        self._set_actions_enabled(False)
        self._highlight_active_button(mode)
        # Indeterminate (marquee) bar while we run — no per-stage hooks
        # in the Adenex pipeline to drive a determinate percentage.
        self.map_tab.progress.setRange(0, 0)
        self._on_log(f"--- starting: {mode} ---")

        self._worker_thread = QThread(self)
        self._worker = PipelineWorker(dict(self.settings), mode=mode)
        self._worker.moveToThread(self._worker_thread)
        self._worker_thread.started.connect(self._worker.run)
        self._worker.log.connect(self._on_log)
        self._worker.finished.connect(self._on_worker_finished)
        self._worker_thread.start()

    def _on_log(self, msg: str):
        line = (msg or "").rstrip()
        if line:
            self._log_buffer.append(line)
            # cap buffer
            if len(self._log_buffer) > 800:
                del self._log_buffer[:200]
            # mirror to original stdout if a console is attached (no-op
            # otherwise — won't crash on pythonw / detached runs)
            try:
                sys.__stdout__.write(line + "\n")
                sys.__stdout__.flush()
            except Exception:
                pass
            # surface the latest line in the GUI status label
            try:
                self.map_tab.status_label.setText(line[:240])
            except Exception:
                pass

    def _on_worker_finished(self, ok: bool, msg: str):
        self._on_log(f"--- {'OK' if ok else 'FAILED'}: {msg} ---")
        # Advance the sequential chain: only on success, only the stage
        # that just finished. Failures leave flags untouched so the user
        # can retry the same stage without losing their place.
        if ok and self._active_mode == "stage12":
            self._session_stage12_done = True
        elif ok and self._active_mode == "stage3":
            self._session_stage3_done = True
        self._active_mode = None
        self._set_actions_enabled(True)
        # Snap the bar to a determinate state — full crimson on success,
        # empty on failure — so the user sees a clean end-state.
        self.map_tab.progress.setRange(0, 100)
        self.map_tab.progress.setValue(100 if ok else 0)
        if self._worker_thread is not None:
            self._worker_thread.quit()
            self._worker_thread.wait(2000)
            self._worker_thread.deleteLater()
        self._worker_thread = None
        self._worker = None
        if not ok:
            tail = "\n".join(self._log_buffer[-60:]) or "(no output captured)"
            box = QMessageBox(self)
            box.setIcon(QMessageBox.Icon.Warning)
            box.setWindowTitle("Pipeline failed")
            box.setText(f"Pipeline failed:\n{msg}")
            box.setDetailedText(tail)
            box.setStandardButtons(QMessageBox.StandardButton.Ok)
            box.exec()


# --- Entry --------------------------------------------------------------
def _set_windows_app_id() -> None:
    # Windows groups taskbar entries by AppUserModelID. Without this,
    # running the tool from source shows up under pythonw.exe's taskbar
    # slot (and steals the python icon). PyInstaller-frozen .exe runs
    # already get their own slot, but setting it here is harmless and
    # keeps dev runs visually consistent with the shipped .exe.
    if sys.platform != "win32":
        return
    try:
        import ctypes
        ctypes.windll.shell32.SetCurrentProcessExplicitAppUserModelID(
            "S2Bridge.S2MapsTool.1")
    except Exception:
        pass


def main():
    _set_windows_app_id()
    app = QApplication(sys.argv)
    app.setStyle("Fusion")
    # App-level icon — propagates to every top-level window, the taskbar
    # entry, and the Alt-Tab thumb so the QMainWindow's per-window
    # setWindowIcon doesn't have to fight Qt's defaults.
    if ICO_PATH.exists():
        app.setWindowIcon(QIcon(str(ICO_PATH)))
    elif LOGO_PATH.exists():
        app.setWindowIcon(QIcon(str(LOGO_PATH)))

    pal = QPalette()
    pal.setColor(QPalette.ColorRole.Window,          QColor(4, 4, 5))
    pal.setColor(QPalette.ColorRole.WindowText,      QColor(240, 240, 243))
    pal.setColor(QPalette.ColorRole.Base,            QColor(12, 12, 14))
    pal.setColor(QPalette.ColorRole.AlternateBase,   QColor(18, 18, 21))
    pal.setColor(QPalette.ColorRole.Text,            QColor(240, 240, 243))
    pal.setColor(QPalette.ColorRole.Button,          QColor(18, 18, 21))
    pal.setColor(QPalette.ColorRole.ButtonText,      QColor(240, 240, 243))
    pal.setColor(QPalette.ColorRole.Highlight,       QColor(140, 10, 28))
    pal.setColor(QPalette.ColorRole.HighlightedText, QColor(255, 255, 255))
    app.setPalette(pal)

    win = S2MapsWindow()
    win.show()
    return app.exec()


if __name__ == "__main__":
    raise SystemExit(main())
