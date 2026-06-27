"""Single source of truth for the S2Bridge tool version.

Everything that needs the version string — PyInstaller spec, PyQt window
title, /status bridge endpoint, auto-updater, and the Unity-package sync
version gate — imports __version__ from this module so a release bump is
a one-line change.
"""

from __future__ import annotations

__version__ = "1.1.0"
