param(
    [string]$FreeRdpSourceDir,
    [string]$FreeRdpBuildDir
)
$ErrorActionPreference = 'Stop'
$Root = $PSScriptRoot
$Build = Join-Path $Root '.build'
$CacheFile = Join-Path $Build 'CMakeCache.txt'

function Read-CMakeCachePath {
    param([string]$Name)
    if (-not (Test-Path -LiteralPath $CacheFile)) { return $null }
    $line = Select-String -LiteralPath $CacheFile -Pattern ('^' + [regex]::Escape($Name) + ':(?:PATH|UNINITIALIZED)=(.*)$') | Select-Object -First 1
    if (-not $line) { return $null }
    return $line.Matches[0].Groups[1].Value
}

if (-not $FreeRdpSourceDir) { $FreeRdpSourceDir = $env:FREERDP_SOURCE_DIR }
if (-not $FreeRdpBuildDir) { $FreeRdpBuildDir = $env:FREERDP_BUILD_DIR }
if (-not $FreeRdpSourceDir) { $FreeRdpSourceDir = Read-CMakeCachePath 'FREERDP_SOURCE_DIR' }
if (-not $FreeRdpBuildDir) { $FreeRdpBuildDir = Read-CMakeCachePath 'FREERDP_BUILD_DIR' }
if (-not $FreeRdpSourceDir -or -not (Test-Path -LiteralPath $FreeRdpSourceDir)) {
    throw 'FreeRDP source tree not found. Pass -FreeRdpSourceDir or set FREERDP_SOURCE_DIR.'
}
if (-not $FreeRdpBuildDir -or -not (Test-Path -LiteralPath $FreeRdpBuildDir)) {
    throw 'FreeRDP build tree not found. Pass -FreeRdpBuildDir or set FREERDP_BUILD_DIR.'
}

$CMake = (Get-Command cmake -ErrorAction Stop).Source
& $CMake -S $Root -B $Build -G Ninja "-DFREERDP_SOURCE_DIR=$FreeRdpSourceDir" "-DFREERDP_BUILD_DIR=$FreeRdpBuildDir"
if ($LASTEXITCODE -ne 0) { throw "session-rdp configure failed with exit code $LASTEXITCODE." }
& $CMake --build $Build
if ($LASTEXITCODE -ne 0) { throw "session-rdp build failed with exit code $LASTEXITCODE." }

$Compiler = Read-CMakeCachePath 'CMAKE_CXX_COMPILER'
$ClangRuntimeDir = $null
if ($Compiler) { $ClangRuntimeDir = Split-Path ($Compiler -replace '/', '\') -Parent }
if ((-not $ClangRuntimeDir -or -not (Test-Path -LiteralPath $ClangRuntimeDir)) -and (Get-Command clang++ -ErrorAction SilentlyContinue)) {
    $ClangRuntimeDir = Split-Path (Get-Command clang++).Source -Parent
}
if (-not $ClangRuntimeDir -or -not (Test-Path -LiteralPath $ClangRuntimeDir)) {
    throw 'Could not locate the Clang runtime DLL directory.'
}

$runtimeSources = @{
    'libfreerdp3.dll' = (Join-Path $FreeRdpBuildDir 'libfreerdp\libfreerdp3.dll')
    'libfreerdp-client3.dll' = (Join-Path $FreeRdpBuildDir 'client\common\libfreerdp-client3.dll')
    'libwinpr3.dll' = (Join-Path $FreeRdpBuildDir 'winpr\libwinpr\libwinpr3.dll')
    'libssl-3-x64.dll' = (Join-Path $ClangRuntimeDir 'libssl-3-x64.dll')
    'libcrypto-3-x64.dll' = (Join-Path $ClangRuntimeDir 'libcrypto-3-x64.dll')
    'zlib1.dll' = (Join-Path $ClangRuntimeDir 'zlib1.dll')
    'libc++.dll' = (Join-Path $ClangRuntimeDir 'libc++.dll')
    'libunwind.dll' = (Join-Path $ClangRuntimeDir 'libunwind.dll')
    'libwinpthread-1.dll' = (Join-Path $ClangRuntimeDir 'libwinpthread-1.dll')
}
foreach ($name in $runtimeSources.Keys) {
    $source = $runtimeSources[$name]
    if (-not (Test-Path -LiteralPath $source)) { throw "Required session-rdp runtime is missing: $source" }
    Copy-Item -LiteralPath $source -Destination (Join-Path $Build $name) -Force
}
$executable = Join-Path $Build 'backdesk-rdp-session.exe'
if (-not (Test-Path -LiteralPath $executable)) { throw "session-rdp executable was not produced: $executable" }
Write-Output "session-rdp executable: $executable"
Write-Output 'session-rdp runtime closure: complete'
