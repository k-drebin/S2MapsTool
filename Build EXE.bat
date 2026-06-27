@echo off
REM One-click build for S2MapsTool.exe.
REM Output: dist\S2MapsTool\S2MapsTool.exe (folder bundle).

setlocal
cd /d "%~dp0"

echo === CS2 Map Tool — building distributable .exe ===
echo.

REM Use a venv local to this folder so we don't fight the user's global Python.
if not exist ".venv\Scripts\python.exe" (
    echo Creating virtual environment...
    python -m venv .venv || goto :fail
)

call ".venv\Scripts\activate.bat" || goto :fail

echo Installing build dependencies...
python -m pip install --upgrade pip                              || goto :fail
python -m pip install -r requirements.txt                        || goto :fail
python -m pip install pyinstaller                                || goto :fail

echo.
echo Cleaning previous build artifacts...
if exist build rmdir /s /q build
if exist dist  rmdir /s /q dist

echo.
echo Running PyInstaller (this takes a few minutes)...
python -m PyInstaller --noconfirm --clean cs2_map_tool.spec      || goto :fail

echo.
echo === Build complete ===
echo    Folder:  dist\S2MapsTool\
echo    Exe:     dist\S2MapsTool\S2MapsTool.exe
echo.
echo Next: zip the folder for distribution:
echo    powershell Compress-Archive -Path dist\S2MapsTool\* -DestinationPath dist\S2MapsTool.zip
echo.
pause
exit /b 0

:fail
echo.
echo *** Build failed ***
pause
exit /b 1
