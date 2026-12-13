# DiskSpd v2.3 Source Build and Licensing

## Upstream binary and source

The EULA in Microsoft's official DiskSpd.ZIP, section 2 (Scope of License),
lists these restrictions:

> publish the software for others to copy;
>
> transfer the software or this agreement to any third party; or

The EULA identifies the software and media received under that distribution.
The separate v2.3 source tree grants MIT rights, including commercial
redistribution of source and independently compiled copies of that code, with
the copyright and full permission notice preserved. The build recipe takes its
inputs exclusively from the MIT source archive and the Windows build toolchain.
It does not use the official binary archive or any of its files.

- [Official v2.3 binary ZIP and digest](https://github.com/microsoft/diskspd/releases/expanded_assets/v2.3)
- [Pinned source and MIT license](https://github.com/microsoft/diskspd/blob/5e7025bfc9d1364f185d4c30963d7ac79195435e/LICENSE)

## Dependency audit

| Input | Role and distribution treatment |
| --- | --- |
| CmdRequestCreator, CmdLineParser, Common, IORequestGenerator, ResultParser, XmlProfileParser, XmlResultParser | Upstream DiskSpd C++ source and resources. The executable is built from the CmdRequestCreator solution target and its declared dependencies. Preserve the upstream MIT license and copyright. |
| Windows SDK 10.0.26100.0 | Compiler inputs and Windows import libraries, including onecore.lib, powrprof.lib, and msxml6.lib. MSXML 6 is used for parsing XML profiles. The proposed distribution relies on Windows components and includes no SDK tools, headers, libraries, or Windows system DLLs. |
| Visual Studio 2026 stable MSVC v145, C++ ATL and retail runtime | Separate Microsoft licenses. DiskSpd's XML profile parser uses ATL headers. Upstream Release project settings use the normal Visual C++ runtime defaults. Inspect the actual imports to establish the runtime set. A licensed distributor can include applicable unmodified x64 REDIST components under Microsoft's terms. Never label those binaries MIT. |
| TAEF, Test Explorer, VM Fleet, samples, other architectures and PDBs | Outside the production build target or distribution. The audited production projects contain no NuGet/vcpkg references or external submodules. |

Reference: [executable project and link inputs](https://github.com/microsoft/diskspd/blob/v2.3/diskspd_vs/CmdRequestCreator/CmdRequestCreator.vcxproj), [upstream Release settings](https://github.com/microsoft/diskspd/blob/v2.3/diskspd_vs/DiskSpdBuild.props), [Visual Studio license terms](https://visualstudio.microsoft.com/license-terms/), and [Microsoft REDIST list](https://learn.microsoft.com/visualstudio/releases/2026/redistribution).

## Build Release x64 for review

Use a Windows build machine with stable Visual Studio 2026 (or its Build
Tools), the MSVC x64/x86 tools, matching C++ ATL, and Windows SDK 26100. Supply the exact
installed VC tool version so servicing does not silently select a different
compiler. The toolset directory names are listed under the Visual Studio
installation in VC\Tools\MSVC.

    .\Build-DiskSpd.ps1 -VCToolsVersion <installed-14.x.y>

An existing copy of the **commit-addressed** source archive can be passed with
-SourceArchive. The script verifies its pinned SHA-256, builds the upstream
CmdRequestCreator target in Release/x64 in a fresh directory, and checks the
output version and PE machine type with DUMPBIN. It emits the executable, MIT
license, notice, import listing, and provenance with tool versions and hashes
in the ignored artifacts\source-build review directory. It neither copies the
binary into Overseer nor runs a benchmark.

Upstream Release uses /Brepro. DiskSpd.Repro.targets suppresses embedding the
build directory in the PDB reference and assertion file paths, without
turning off assertions or changing the upstream sources. Verify byte-for-byte
reproducibility by comparing two clean builds with the same source, MSBuild,
compiler, linker, SDK build, and environment.

Two clean local builds with MSVC 14.51.36231 (compiler and linker build
36260), MSBuild 18.10.1, and Windows SDK 26100 matched SHA-256
`EFA9995A291FC6000DDA789783A1F88A9B23AC114AF44F4E95FE4AD309EC2381`.
The AMD64 executable is 386,048 bytes and reports version 2.3.0.

## Distribution decision

The DiskSpd code in an independent build is eligible for commercial
redistribution with the included MIT notice. Final clearance of a particular
package depends on the built PE and the runtime deployment chosen. For a
dynamic MSVC runtime, apply Microsoft's redistributable terms, including
their conditions on licensed build tools, unmodified retail distribution
files and end-user protections, to that runtime separately from DiskSpd.
Review the runtime terms before adding any static Microsoft runtime code or
redistributable package. The intended installer can supply approved
dependencies itself. End users should not need a manual DiskSpd download.

The reviewed executable imports MSVCP140.dll, VCRUNTIME140.dll, and
VCRUNTIME140_1.dll from the retail Visual C++ runtime. Its other imports
are Windows APIs, including the Universal CRT and COM. The Windows package
uses app-local deployment of these three signed retail DLLs from Visual
Studio's x64 REDIST folder. No debug CRT, ATL runtime DLL, Windows SDK file,
or Microsoft precompiled DiskSpd binary is staged. Clean-machine validation
is required before distribution, along with compliance with the applicable
Microsoft redistribution terms for these DLLs.

Overseer includes the MIT license and notice in published output. To enable a
reviewed helper, build with the properties below, or put an equivalent
PropertyGroup in the ignored WpfApp1\artifacts\DiskSpd\Approved.props file
for Visual Studio builds:

    -p:OverseerDiskSpdPath=<reviewed-diskspd.exe> -p:OverseerDiskSpdSha256=<reviewed-SHA256>

MSBuild compares the executable against the reviewed hash before bundling it
under ThirdParty\DiskSpd beside Overseer, and the app checks the hash again
before using it. The Microsoft release-archive binary is explicitly rejected.
Without a configured helper, normal builds still work and Storage Start stays
disabled. Test the source-built helper through the contained file-only
runner and verify the runtime on clean Windows before shipping an installer.
See the [installer build instructions](../../WpfApp1/installer/README.md) for
hash-verified staging of the runtime.
