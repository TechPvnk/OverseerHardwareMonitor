# Building the Overseer Installer

The installer uses Inno Setup 6 and packages the self-contained x64 publish output.

## Prerequisites

- Inno Setup 6: https://jrsoftware.org/isinfo.php
- .NET 8 SDK to publish Overseer
- Reviewed DiskSpd 2.3 x64 source build and the corresponding Microsoft Visual
  C++ x64 redistributable files. See the
  [source-build and licensing notes](../../tools/StorageBenchmarkPoc/SOURCE-BUILD.md).

## Build

Stage the reviewed helper using the source-build instructions. From the project
directory, stage the three signed runtime DLLs from Visual Studio's REDIST
directory with the exact VC Tools version used for the helper:

```powershell
& '..\tools\StorageBenchmarkPoc\Stage-DiskSpdRuntime.ps1' -VCToolsVersion 14.51.36231
```

Then publish from the project directory:

```powershell
dotnet publish Overseer.csproj -p:PublishProfile=win-x64
```

Then compile `installer\Overseer.iss` with the Inno Setup Compiler (`ISCC.exe`). Winget commonly installs it here:

```powershell
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" installer\Overseer.iss
```

Some installations instead use `C:\Program Files (x86)\Inno Setup 6\ISCC.exe`.

The installer is written to `dist\Overseer-Setup-<version>-x64.exe`.
The same publish folder can be distributed intact as a portable ZIP.
The Windows profile verifies hashes and refuses to publish without the helper
and runtime. The installer requires the helper, runtime, and notices in its
input folder. Neither package downloads the benchmark engine at runtime.

## Installer Behavior

- Installs the self-contained x64 application under Program Files by default.
- Creates Start Menu entries and offers an optional desktop shortcut.
- Registers a standard Windows uninstaller.
- Installs the bundled PawnIO helper silently when the PawnIO service is not already installed; this enables the widest available CPU sensor coverage on first launch.
- Preserves the external Smartmontools, PresentMon, and DiskSpd executables as files beside the application. DiskSpd uses an app-local CRT.
- Runs with administrator privileges, matching Overseer's hardware-access requirements.
- Detects and upgrades a previous Overseer installation in place while preserving its folder, language, shortcuts, settings, and local data. It closes a running Overseer process before replacing application files and prevents downgrades over a newer installed version.
- Is not code-signed by this build process. Sign the generated setup executable with a trusted code-signing certificate before public distribution to avoid Windows SmartScreen reputation warnings.
