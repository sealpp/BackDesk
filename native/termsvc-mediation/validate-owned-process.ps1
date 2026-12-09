param(
    [string]$DllPath
)
$ErrorActionPreference = 'Stop'
$Root = $PSScriptRoot
if (-not $DllPath) { $DllPath = Join-Path $Root '.build\backdesk-termsvc-mediation.dll' }
$DllPath = (Resolve-Path -LiteralPath $DllPath).Path

if (-not [Environment]::Is64BitProcess) { throw 'The owned-process probe must run in a 64-bit process.' }

$source = @'
using System;
using System.Runtime.InteropServices;

public static class OwnedProbeNative
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    public static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    public static extern bool GetModuleInformation(IntPtr hProcess, IntPtr hModule, out MODULEINFO lpmodinfo, uint cb);

    [StructLayout(LayoutKind.Sequential)]
    public struct MODULEINFO
    {
        public IntPtr lpBaseOfDll;
        public uint SizeOfImage;
        public IntPtr EntryPoint;
    }

    public static byte[] ReadMemory(IntPtr address, int size)
    {
        var data = new byte[size];
        Marshal.Copy(address, data, 0, size);
        return data;
    }

    public static int[] CompareBytes(byte[] before, byte[] after)
    {
        if (before.Length != after.Length) throw new ArgumentException("Length mismatch");
        var differences = 0;
        var regions = 0;
        var inRegion = false;
        for (var i = 0; i < before.Length; i++)
        {
            if (before[i] == after[i])
            {
                inRegion = false;
                continue;
            }
            differences++;
            if (!inRegion)
            {
                regions++;
                inRegion = true;
            }
        }
        return new[] { differences, regions };
    }
}
'@
Add-Type -TypeDefinition $source -Language CSharp

$termsrvPath = Join-Path ([Environment]::SystemDirectory) 'termsrv.dll'
if (-not (Test-Path -LiteralPath $termsrvPath)) { throw "termsrv.dll was not found: $termsrvPath" }

$termsrv = [OwnedProbeNative]::LoadLibraryW($termsrvPath)
if ($termsrv -eq [IntPtr]::Zero) { throw 'LoadLibraryW failed for termsrv.dll.' }

$mediation = [IntPtr]::Zero
try {
    $moduleInfo = New-Object OwnedProbeNative+MODULEINFO
    $moduleInfoSize = [System.Runtime.InteropServices.Marshal]::SizeOf([type][OwnedProbeNative+MODULEINFO])
    if (-not [OwnedProbeNative]::GetModuleInformation([OwnedProbeNative]::GetCurrentProcess(), $termsrv, [ref]$moduleInfo, $moduleInfoSize)) {
        throw 'GetModuleInformation failed for termsrv.dll.'
    }

    $before = [OwnedProbeNative]::ReadMemory($moduleInfo.lpBaseOfDll, [int]$moduleInfo.SizeOfImage)

    $mediation = [OwnedProbeNative]::LoadLibraryW($DllPath)
    if ($mediation -eq [IntPtr]::Zero) {
        $error = [System.Runtime.InteropServices.Marshal]::GetLastWin32Error()
        throw "LoadLibraryW failed for mediation DLL with Win32 error $error."
    }

    $serviceMain = [OwnedProbeNative]::GetProcAddress($mediation, 'ServiceMain')
    $pushGlobals = [OwnedProbeNative]::GetProcAddress($mediation, 'SvchostPushServiceGlobals')
    if ($serviceMain -eq [IntPtr]::Zero -or $pushGlobals -eq [IntPtr]::Zero) {
        throw 'The mediation DLL does not export the required TermService entry points.'
    }

    $after = [OwnedProbeNative]::ReadMemory($moduleInfo.lpBaseOfDll, [int]$moduleInfo.SizeOfImage)
    $comparison = [OwnedProbeNative]::CompareBytes($before, $after)
    $changedBytes = $comparison[0]
    $changedRegions = $comparison[1]
    if ($changedBytes -le 0) {
        throw 'The mediation DLL loaded, but no owned-process termsrv.dll memory differences were detected.'
    }

    [pscustomobject]@{
        result = 'pass'
        mediationDll = $DllPath
        termsrvDll = $termsrvPath
        serviceMainExported = ($serviceMain -ne [IntPtr]::Zero)
        svchostPushServiceGlobalsExported = ($pushGlobals -ne [IntPtr]::Zero)
        termsrvImageBytes = [int]$moduleInfo.SizeOfImage
        changedBytes = $changedBytes
        changedRegions = $changedRegions
    } | ConvertTo-Json -Compress
} finally {
    if ($mediation -ne [IntPtr]::Zero) { [void][OwnedProbeNative]::FreeLibrary($mediation) }
    [void][OwnedProbeNative]::FreeLibrary($termsrv)
}
