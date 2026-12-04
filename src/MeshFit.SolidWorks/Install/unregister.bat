@echo off
rem Removes the MeshFit add-in registration. Double-click it: it asks for administrator rights itself.
setlocal
cd /d "%~dp0"
net session >nul 2>&1
if errorlevel 1 (
  echo Asking for administrator rights...
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)
set REGASM=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe
"%REGASM%" /unregister "%~dp0MeshFit.SolidWorks.dll"
if errorlevel 1 (echo Unregistering failed. See the messages above.) else (echo MeshFit unregistered. Restart SOLIDWORKS.)
pause
