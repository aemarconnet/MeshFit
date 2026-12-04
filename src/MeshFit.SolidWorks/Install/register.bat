@echo off
rem Registers the MeshFit add-in in this folder with SOLIDWORKS.
rem Double-click it: it asks for administrator rights itself. Close SOLIDWORKS first.
setlocal
cd /d "%~dp0"

rem ---- administrator rights (RegAsm writes to HKEY_LOCAL_MACHINE)
net session >nul 2>&1
if errorlevel 1 (
  echo Asking for administrator rights...
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)

rem ---- every file of the release must be here, from the same build
for %%F in (MeshFit.SolidWorks.dll MeshFit.Core.dll) do (
  if not exist "%~dp0%%F" (
    echo %%F is missing from %~dp0
    echo Copy ALL files of the release zip into this folder, then run register.bat again.
    pause
    exit /b 1
  )
)

rem ---- SOLIDWORKS keeps the old add-in loaded until it restarts
tasklist /FI "IMAGENAME eq SLDWORKS.exe" 2>nul | find /I "SLDWORKS.exe" >nul
if not errorlevel 1 (
  echo.
  echo SOLIDWORKS is running. Save your work and close it, then press a key.
  echo ^(Registering now works, but SOLIDWORKS keeps the old MeshFit until it restarts.^)
  pause
)

set REGASM=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe
if not exist "%REGASM%" (
  echo 64-bit RegAsm not found: %REGASM%
  echo Install the .NET Framework 4.8 runtime.
  pause
  exit /b 1
)

rem Files downloaded from the internet are blocked by Windows; unblock them first.
powershell -NoProfile -Command "Get-ChildItem -Path '%~dp0' -Recurse | Unblock-File" >nul 2>&1

"%REGASM%" /codebase "%~dp0MeshFit.SolidWorks.dll"
if errorlevel 1 (
  echo.
  echo Registration failed. See the messages above.
  pause
  exit /b 1
)

echo.
powershell -NoProfile -Command "$v=(Get-Item '%~dp0MeshFit.SolidWorks.dll').VersionInfo.ProductVersion; Write-Host ('MeshFit ' + $v + ' registered from %~dp0')"
echo Start SOLIDWORKS and enable MeshFit under Tools ^> Add-Ins if it is not already active.
echo The first line of %%LOCALAPPDATA%%\MeshFit\MeshFit.log shows the version SOLIDWORKS loaded.
pause
