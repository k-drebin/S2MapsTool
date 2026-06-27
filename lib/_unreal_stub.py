"""
Drop-in replacement for the `unreal` module when running outside Unreal
Engine 5.

Adenex's pipeline scripts (s2_main_importer.py, s2_map_importer.py) were
written to run inside UE5's embedded Python and call dozens of `unreal.*`
APIs (dialogs, notifications, slow-task progress bars, widget logs).
CS2MapToolV2 runs standalone (PyQt6 + headless Blender + Unity C# importer),
so this module provides no-op stubs for every `unreal.*` symbol the read-
layer pipeline touches. UI feedback lands on stdout/stderr instead of the
UE editor, and progress bars become silent.

Importing this module is engine-safe — it has zero UE5 dependencies and
never touches Unreal APIs. The pipeline files toggle between this and the
real `unreal` module via a try/except at import time.
"""

from __future__ import annotations

import sys
from typing import Any


def _print(msg: str, *, file=sys.stdout) -> None:
    print(msg, file=file)


# ----- Logging -----------------------------------------------------------
def log(msg: Any) -> None:
    _print(f"[unreal.log] {msg}")


def log_warning(msg: Any) -> None:
    _print(f"[unreal.log_warning] {msg}")


def log_error(msg: Any) -> None:
    _print(f"[unreal.log_error] {msg}", file=sys.stderr)


# ----- Sentinels: every enum-like attribute returns itself --------------
class _Enum:
    """Returns itself for any attribute access. Used for AppMsgType / State /
    Severity / AppReturnType etc. so equality checks always work."""
    def __getattr__(self, name: str) -> "_Enum":
        return self

    def __repr__(self) -> str:
        return "<unreal._Enum stub>"


AppMsgType = _Enum()
AppReturnType = _Enum()
State = _Enum()
Severity = _Enum()


# ----- Text wrapper: passthrough ----------------------------------------
def Text(value: Any) -> Any:
    return value


# ----- EditorDialog.show_message ----------------------------------------
class EditorDialog:
    @staticmethod
    def show_message(caption: Any, text: Any, *_args, **_kwargs) -> Any:
        _print(f"[dialog] {caption}: {text}")
        return None


# ----- PyToolkitBPLibrary -----------------------------------------------
class PyToolkitBPLibrary:
    @staticmethod
    def register_widget_message_log(*_a, **_kw) -> None: ...
    @staticmethod
    def reset_widget_message_log(*_a, **_kw) -> None: ...
    @staticmethod
    def add_simple_message_to_widget_message_log(message, severity=None, *_a, **_kw):
        _print(f"[widget-log] {message}")
    @staticmethod
    def show_notification(message, *_a, **_kw):
        _print(f"[notify] {message}")


# ----- PluginBlueprintLibrary -------------------------------------------
class PluginBlueprintLibrary:
    @staticmethod
    def get_plugin_version(_name: str) -> str:
        return "stub"


# ----- ScopedSlowTask: a context manager that's a silent no-op ----------
class ScopedSlowTask:
    """Stand-in for unreal.ScopedSlowTask. Acts as a no-op context manager
    with progress methods that print only when verbose=True (off by default
    to keep stdout quiet during long pipeline runs)."""
    verbose = False

    def __init__(self, total: float = 0.0, default_message: str = "") -> None:
        self.total = total
        self.default_message = default_message
        self._progress = 0.0

    def __enter__(self) -> "ScopedSlowTask":
        if ScopedSlowTask.verbose:
            _print(f"[slow-task] start: {self.default_message} (total={self.total})")
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        if ScopedSlowTask.verbose:
            _print(f"[slow-task] end: {self.default_message}")

    def make_dialog(self, *_a, **_kw) -> None: ...

    def enter_progress_frame(self, amount: float = 1.0, message: Any = "") -> None:
        self._progress += amount
        if ScopedSlowTask.verbose and message:
            _print(f"[slow-task] {message} ({self._progress}/{self.total})")

    def should_cancel(self) -> bool:
        return False


# ----- Catch-all attribute access for anything we missed ----------------
def __getattr__(name: str) -> Any:
    """Module-level attribute fallback (PEP 562). Any unknown `unreal.X`
    access returns a callable that swallows args silently. This keeps the
    pipeline robust against new UE5 API references in upstream Script4
    updates without us having to add stubs every time."""
    class _Fallback:
        def __getattr__(self, _n: str) -> "_Fallback":
            return self
        def __call__(self, *_a, **_kw) -> "_Fallback":
            return self
    return _Fallback()
