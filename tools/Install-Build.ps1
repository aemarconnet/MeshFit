<#
.SYNOPSIS
  Copies a fresh Release build of the add-in into one or more install folders (all files, one build).

.DESCRIPTION
  Builds src/MeshFit.SolidWorks (Release) unless -NoBuild, then copies every file of the build output
  (MeshFit.SolidWorks.dll/.pdb, MeshFit.Core.dll/.pdb, interop DLLs, register.bat ...) into each folder
  and checks that the copies match. Copying only some files leaves MeshFit.Core.dll from another build,
  which the add-in reports at start-up.

  The folder must already be registered (register.bat once); after that, copying is enough. SOLIDWORKS
  keeps the old add-in loaded until it restarts.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\Install-Build.ps1 -Target 'D:\MeshFit-SolidWorks-addin-v0.2.0'
#>
param(
    [Parameter(Mandatory = $true)] [string[]] $Target,
    [switch] $NoBuild
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'src\MeshFit.SolidWorks\bin\Release\net48'

if (-not $NoBuild) {
    & dotnet build (Join-Path $root 'src\MeshFit.SolidWorks') -c Release -v q
    if ($LASTEXITCODE -ne 0) { throw 'Build failed; nothing was copied.' }
}
if (-not (Test-Path (Join-Path $out 'MeshFit.SolidWorks.dll'))) { throw "No build output in $out" }

$version = (Get-Item (Join-Path $out 'MeshFit.SolidWorks.dll')).VersionInfo.ProductVersion
if (Get-Process SLDWORKS -ErrorAction SilentlyContinue) {
    Write-Warning 'SOLIDWORKS is running: it keeps the old MeshFit loaded until you restart it.'
}

# "powershell -File" passes 'a','b' as one string "a,b".
$Target = $Target | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim().Trim("'").Trim('"') } | Where-Object { $_ }
foreach ($t in $Target) {
    if (-not (Test-Path $t)) { throw "$t does not exist. Copy a release there and run register.bat once first." }
    $files = Get-ChildItem $out -File
    foreach ($f in $files) { Copy-Item $f.FullName -Destination $t -Force }
    $bad = $files | Where-Object {
        (Get-FileHash $_.FullName).Hash -ne (Get-FileHash (Join-Path $t $_.Name)).Hash
    }
    if ($bad) { throw "Copy to $t does not match the build: $($bad.Name -join ', ')" }
    Write-Host "MeshFit $version -> $t ($($files.Count) files, all match)"
}
