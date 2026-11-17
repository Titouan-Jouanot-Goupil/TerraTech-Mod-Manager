@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0ModManager.ps1" %*
if errorlevel 1 pause
