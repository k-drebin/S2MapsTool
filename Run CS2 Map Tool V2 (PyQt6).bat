@echo off
cd /d "%~dp0"

if not exist .qt_deps_installed (
    echo Installing PyQt6...
    python -m pip install PyQt6
    if errorlevel 1 goto :err
    type nul > .qt_deps_installed
)

if not exist .deps_installed (
    echo Installing requirements...
    python -m pip install -r requirements.txt
    if errorlevel 1 goto :err
    type nul > .deps_installed
)

python ui\cs2_map_tool_v2_qt.py
goto :eof

:err
echo Dependency install failed.
pause
