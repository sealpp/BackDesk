param(
    [string]$MSBuildPath,
    [string]$PlatformToolset
)
$ErrorActionPreference = 'Stop'
$Root = $PSScriptRoot

function Find-MSBuild {
    $candidates = @()
    foreach ($vsRoot in @("$env:ProgramFiles\Microsoft Visual Studio", "${env:ProgramFiles(x86)}\Microsoft Visual Studio")) {
        if (-not (Test-Path -LiteralPath $vsRoot)) { continue }
        foreach ($year in Get-ChildItem -LiteralPath $vsRoot -Directory -ErrorAction SilentlyContinue) {
            foreach ($edition in Get-ChildItem -LiteralPath $year.FullName -Directory -ErrorAction SilentlyContinue) {
                $candidate = Join-Path $edition.FullName 'MSBuild\Current\Bin\amd64\MSBuild.exe'
                if (Test-Path -LiteralPath $candidate) { $candidates += $candidate }
            }
        }
    }
    $candidates | Sort-Object -Descending | Select-Object -First 1
}

if (-not $MSBuildPath) { $MSBuildPath = Find-MSBuild }
if (-not $MSBuildPath -or -not (Test-Path -LiteralPath $MSBuildPath)) {
    throw 'MSBuild with C++ workload was not found. Install Visual Studio Build Tools, or pass -MSBuildPath.'
}
$MSBuildPath = (Resolve-Path -LiteralPath $MSBuildPath).Path

if (-not $PlatformToolset) {
    $vsInstallRoot = $MSBuildPath -replace '\\MSBuild\\Current\\Bin\\amd64\\MSBuild\.exe$', ''
    $auxiliary = Join-Path $vsInstallRoot 'VC\Auxiliary\Build'
    $toolsets = @(Get-ChildItem -LiteralPath $auxiliary -Directory -ErrorAction SilentlyContinue | Where-Object Name -match '^v\d+$' | Sort-Object Name -Descending)
    if (@($toolsets | Where-Object Name -eq 'v143').Count -gt 0) { $PlatformToolset = 'v143' }
    elseif ($toolsets.Count -gt 0) { $PlatformToolset = $toolsets[0].Name }
}
if (-not $PlatformToolset) {
    throw 'No MSVC platform toolset was detected. Pass -PlatformToolset explicitly.'
}

$zydisProject = Join-Path $Root 'zydis\msvc\zydis\Zydis.vcxproj'
$termWrapProject = Join-Path $Root 'TermWrap\TermWrap.vcxproj'
$zydisLibrary = Join-Path $Root '.build\zydis\Zydis.lib'
$mediationDll = Join-Path $Root '.build\backdesk-termsvc-mediation.dll'

Write-Output "MSBuild: $MSBuildPath"
Write-Output "PlatformToolset: $PlatformToolset"

& $MSBuildPath $zydisProject /t:Rebuild '/p:Configuration=Release MT' /p:Platform=x64 "/p:PlatformToolset=$PlatformToolset" /m /nologo
if ($LASTEXITCODE -ne 0) { throw "Zydis build failed with exit code $LASTEXITCODE." }
if (-not (Test-Path -LiteralPath $zydisLibrary)) { throw "Zydis library was not produced: $zydisLibrary" }

& $MSBuildPath $termWrapProject /t:Rebuild /p:Configuration=Release /p:Platform=x64 "/p:PlatformToolset=$PlatformToolset" /m /nologo
if ($LASTEXITCODE -ne 0) { throw "TermService mediation build failed with exit code $LASTEXITCODE." }
if (-not (Test-Path -LiteralPath $mediationDll)) { throw "Mediation DLL was not produced: $mediationDll" }

$hash = (Get-FileHash -LiteralPath $mediationDll -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Output "Mediation DLL: $mediationDll"
Write-Output "SHA256: $hash"
