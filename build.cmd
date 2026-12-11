@echo off
rem Double-click to build and self-test. Exit Step Capture from the tray first, or the exe is locked.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -Test
pause
