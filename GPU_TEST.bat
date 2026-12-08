@echo off
chcp 65001 >nul
cd /d "%~dp0"
title GPU / VRAM Test Tool
if not exist "GpuTest.exe" call build.bat
if not exist "GpuTest.exe" (
  pause
  exit /b 3
)
GpuTest.exe %*
