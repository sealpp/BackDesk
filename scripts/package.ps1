param(
    [string]$OutputDirectory,
    [string]$ProxyUrl,
    [switch]$SkipChecks,
    [switch]$CreateZip
)
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$RepoRoot = Split-Path $PSScriptRoot -Parent
$Lock = Get-Content -LiteralPath (Join-Path $RepoRoot 'components\cua-driver.lock.json') -Raw | ConvertFrom-Json
[xml]$Project = Get-Content -LiteralPath (Join-Path $RepoRoot 'src\BackDesk\BackDesk.csproj') -Raw
$Version = $Project.Project.PropertyGroup.Version
$TargetFramework = [string]$Project.Project.PropertyGroup.TargetFramework
$RequiredSdkMajor = 0
if ($TargetFramework -match '^net(\d+)') { $RequiredSdkMajor = [int]$Matches[1] }
$DotnetCandidates = @()
$LocalSdk = Join-Path $RepoRoot '.local\dotnet\dotnet.exe'
if (Test-Path -LiteralPath $LocalSdk) { $DotnetCandidates += $LocalSdk }
$DotnetCandidates += (Get-Command dotnet -ErrorAction Stop).Source
$Dotnet = $null
foreach ($Candidate in ($DotnetCandidates | Select-Object -Unique)) {
    $SdkVersions = @(& $Candidate --list-sdks 2>$null | ForEach-Object { ([string]$_).Split(' ')[0] } | Where-Object { $_ })
    if ($RequiredSdkMajor -eq 0 -or @($SdkVersions | Where-Object { ([int]([version]$_).Major) -ge $RequiredSdkMajor }).Count -gt 0) {
        $Dotnet = $Candidate
        break
    }
}
if (-not $Dotnet) { throw "No dotnet SDK supporting $TargetFramework was found." }
Write-Output "dotnet SDK host: $Dotnet"
$Artifacts = Join-Path $RepoRoot 'artifacts'
New-Item -ItemType Directory -Force -Path $Artifacts | Out-Null
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $Artifacts "BackDesk-$Version-win-x64" }
$Stage = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $Stage) { throw "Output directory already exists: $Stage. Choose a new -OutputDirectory." }

$Cache = Join-Path $RepoRoot '.local\cache'
New-Item -ItemType Directory -Force -Path $Cache | Out-Null
$Archive = Join-Path $Cache $Lock.asset
if (-not (Test-Path -LiteralPath $Archive)) {
    $Download = @{ Uri = $Lock.url; OutFile = "$Archive.download"; UseBasicParsing = $true }
    if ($ProxyUrl) { $Download.Proxy = $ProxyUrl }
    Invoke-WebRequest @Download
    Move-Item -LiteralPath "$Archive.download" -Destination $Archive
}
if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ine $Lock.sha256) {
    throw "Cua archive checksum mismatch: $Archive"
}

Push-Location $RepoRoot
try {
    if (-not $SkipChecks) {
        & $Dotnet run --project tests/BackDesk.Checks --configuration Release
        if ($LASTEXITCODE -ne 0) { throw 'Lifecycle/protocol checks failed.' }
    }
    & $Dotnet publish src/BackDesk/BackDesk.csproj --configuration Release --runtime win-x64 --self-contained true --output $Stage --nologo -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
    & (Join-Path $RepoRoot 'native\termsvc-mediation\build.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'TermService mediation build failed.' }
    $MediationDll = Join-Path $RepoRoot 'native\termsvc-mediation\.build\backdesk-termsvc-mediation.dll'
    if (-not (Test-Path -LiteralPath $MediationDll)) { throw 'TermService mediation DLL was not produced.' }
    Copy-Item -LiteralPath $MediationDll -Destination (Join-Path $Stage 'backdesk-termsvc-mediation.dll')
    & (Join-Path $RepoRoot 'native\session-rdp\build.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Session RDP runtime build failed.' }
    $SessionRdpFiles = @(
        'backdesk-rdp-session.exe',
        'libfreerdp3.dll', 'libfreerdp-client3.dll', 'libwinpr3.dll',
        'libssl-3-x64.dll', 'libcrypto-3-x64.dll', 'zlib1.dll',
        'libc++.dll', 'libunwind.dll', 'libwinpthread-1.dll'
    )
    foreach ($Name in $SessionRdpFiles) {
        $Source = Join-Path $RepoRoot ('native\session-rdp\.build\' + $Name)
        if (-not (Test-Path -LiteralPath $Source)) { throw "Session RDP runtime file was not produced: $Source" }
        Copy-Item -LiteralPath $Source -Destination (Join-Path $Stage $Name)
    }
} finally { Pop-Location }

$Extract = Join-Path ([IO.Path]::GetTempPath()) ('BackDesk-cua-extract-' + [Guid]::NewGuid().ToString('N'))
try {
    Expand-Archive -LiteralPath $Archive -DestinationPath $Extract
    $DriverExe = @(Get-ChildItem -LiteralPath $Extract -Filter cua-driver.exe -Recurse -File)
    if ($DriverExe.Count -ne 1 -or (Get-FileHash -LiteralPath $DriverExe[0].FullName -Algorithm SHA256).Hash -ine $Lock.executableSha256) {
        throw 'The pinned Cua executable is missing or invalid.'
    }
    $DriverDirectory = Join-Path $Stage 'driver'
    New-Item -ItemType Directory -Force -Path $DriverDirectory | Out-Null
    # The SDK, UIA helper and Node native module are required companions.
    Copy-Item -Path (Join-Path $DriverExe[0].DirectoryName '*') -Destination $DriverDirectory -Recurse
} finally {
    if (Test-Path -LiteralPath $Extract) { Remove-Item -LiteralPath $Extract -Recurse -Force }
}
foreach ($Name in @('README.md', 'LICENSE', 'NOTICE')) {
    Copy-Item -LiteralPath (Join-Path $RepoRoot $Name) -Destination $Stage
}
Copy-Item -LiteralPath (Join-Path $RepoRoot 'third-party') -Destination $Stage -Recurse
$Runtime = Get-Content -LiteralPath (Join-Path $Stage 'BackDesk.runtimeconfig.json') -Raw | ConvertFrom-Json
$PackageLocation = & $Dotnet nuget locals global-packages --list
if ($LASTEXITCODE -ne 0) { throw 'Cannot find runtime redistribution notices.' }
$GlobalPackages = ($PackageLocation | Select-Object -Last 1) -replace '^global-packages:\s*', ''
foreach ($Framework in $Runtime.runtimeOptions.includedFrameworks) {
    $Package = $Framework.name.ToLowerInvariant() + '.runtime.win-x64'
    $RuntimePackage = Join-Path (Join-Path $GlobalPackages $Package) $Framework.version
    $Notices = @(Get-ChildItem -LiteralPath $RuntimePackage -File | Where-Object Name -match '^(LICENSE(\.TXT)?|THIRD-PARTY-NOTICES\.TXT)$')
    if ($Notices.Count -eq 0) { throw "Runtime license is missing: $Package $($Framework.version)" }
    foreach ($Notice in $Notices) {
        Copy-Item -LiteralPath $Notice.FullName -Destination (Join-Path $Stage "third-party\$($Framework.name)-$($Framework.version)-$($Notice.Name)")
    }
}
Copy-Item -LiteralPath (Join-Path $RepoRoot 'components\cua-driver.lock.json') -Destination (Join-Path $Stage 'component-versions.json')
New-Item -ItemType Directory -Force -Path (Join-Path $Stage 'components') | Out-Null
Copy-Item -LiteralPath (Join-Path $RepoRoot 'components\cua-driver.lock.json') -Destination (Join-Path $Stage 'components\cua-driver.lock.json')
@{
    backdesk = $Version
    runtime = 'win-x64 self-contained .NET 11'
    includedFrameworks = $Runtime.runtimeOptions.includedFrameworks
    cuaDriver = $Lock.version
    source = 'https://github.com/sealpp/BackDesk'
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Stage 'version.json') -Encoding UTF8

& (Join-Path $Stage 'BackDesk.exe') interop-check | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Local RDP interop check failed.' }
if (-not $SkipChecks) {
    & $Dotnet run --project (Join-Path $RepoRoot 'tests\BackDesk.Checks') --configuration Release --no-build -- --executable (Join-Path $Stage 'BackDesk.exe')
    if ($LASTEXITCODE -ne 0) { throw 'Packaged MCP cold-start checks failed.' }
}
if ($CreateZip) {
    $Zip = Join-Path $Artifacts "BackDesk-$Version-win-x64.zip"
    Compress-Archive -LiteralPath $Stage -DestinationPath $Zip -Force
    $Hash = (Get-FileHash -LiteralPath $Zip -Algorithm SHA256).Hash.ToLowerInvariant()
    "$Hash  $([IO.Path]::GetFileName($Zip))" | Set-Content -LiteralPath "$Zip.sha256" -Encoding ASCII
    Write-Output "Archive: $Zip"
} else {
    Write-Output "Archive: skipped (pass -CreateZip to create a release zip)"
}
Write-Output "Executable: $(Join-Path $Stage 'BackDesk.exe')"
