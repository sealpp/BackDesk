# BackDesk TermService mediation plugin

This directory builds `backdesk-termsvc-mediation.dll`, an optional and invasive native mediation layer used by the experimental SessionCore backend.

The DLL is based on the public MIT-licensed TermWrap project. It forwards the original Windows `termsrv.dll` service entry points and applies a small set of in-memory patches to terminal-service policy checks. Its purpose is narrow: on supported Windows client systems, it allows an independently managed ordinary RDP session to complete session arbitration instead of remaining in the transient `Conn` state.

This component is not a remote desktop server, not an authentication bypass, and not a screen-capture or input-injection component. It does not create credentials, and it does not make an unauthorized account valid. BackDesk still relies on the normal Windows logon path and on explicit user consent before changing system service configuration.

## Safety boundary

Do not copy this DLL into a system directory manually, and do not edit the `TermService` registry configuration by hand. Installation must go through BackDesk's transactional mediation manager once that manager is available. The manager is responsible for version checks, preserving the original `ServiceDll` value, rollback, and restoration.

The vendored patch logic performs runtime pattern matching inside the loaded `termsrv.dll`. If Windows Update changes that library in an incompatible way, the patch logic can fail or only partially match. For that reason, BackDesk must treat installation as unsupported unless the exact `termsrv.dll` version and hash have been accepted by the product configuration.

## Build

On a Windows x64 machine with Visual Studio C++ build tools installed, run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File native\termsvc-mediation\build.ps1
```

The script detects MSBuild and the available MSVC platform toolset. You can override either value explicitly:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File native\termsvc-mediation\build.ps1 `
  -MSBuildPath 'C:\Path\To\MSBuild.exe' `
  -PlatformToolset v143
```

The output is written to the ignored local build directory:

```text
native\termsvc-mediation\.build\backdesk-termsvc-mediation.dll
```

## Vendored sources and licenses

Exact upstream repositories, commits, vendored file sets, and BackDesk build-system changes are recorded in `provenance.json`. The corresponding license texts are included beside this file:

- `LICENSE.TermWrap.txt`
- `LICENSE.Zydis.txt`
- `LICENSE.Zycore.txt`

The upstream source logic in `DllMain.cpp`, `Patch.cpp`, and `Utils.cpp` is vendored without behavioral changes. BackDesk currently changes only the build system, static-library compile definitions, output artifact name, and version metadata.
