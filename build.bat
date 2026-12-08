@echo off
rem Build GpuTest.exe bang csc.exe co san trong Windows (.NET Framework 4) - khong can cai gi them.
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo Khong tim thay csc.exe cua .NET Framework 4.
  exit /b 1
)
"%CSC%" /nologo /optimize+ /codepage:65001 /platform:anycpu /target:exe /out:GpuTest.exe /r:System.Management.dll /r:System.Core.dll src\GpuTest.cs
if errorlevel 1 (
  echo BUILD LOI.
  exit /b 1
)
echo Build xong: GpuTest.exe
