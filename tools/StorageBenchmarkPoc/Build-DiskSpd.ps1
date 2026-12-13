#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^14\.\d+\.\d+$')]
    [string]$VCToolsVersion,
    [string]$SourceArchive
)

$ErrorActionPreference = 'Stop'
$commit = '5e7025bfc9d1364f185d4c30963d7ac79195435e'
$sourceSha256 = 'E47A390810467CE79777D7FE34878920394921F4BDD4C146C1C19119AB1356F3'
$licenseSha256 = '51735C96CC8534146E63277870EE9CE2CBE827F64A6C8FEF03C7C0AA73A7A8AE'
$sdkVersion = '10.0.26100.0'
$programFilesX86 = [Environment]::GetFolderPath('ProgramFilesX86')
$vswhere = Join-Path $programFilesX86 'Microsoft Visual Studio\Installer\vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere -PathType Leaf)) {
    throw 'Install Visual Studio 2026 with the MSVC x64 toolset and the Windows SDK 26100 component.'
}

$installs = @(& $vswhere -products '*' -version '[18.0,19.0)' -property installationPath)
if ($LASTEXITCODE -ne 0) { throw 'Visual Studio discovery failed.' }
$vs = $installs | Where-Object {
    Test-Path -LiteralPath (Join-Path $_ "VC\Tools\MSVC\$VCToolsVersion\bin\Hostx64\x64\cl.exe") -PathType Leaf
} | Select-Object -First 1
if (!$vs) { throw "No Visual Studio 2026 install contains the requested MSVC toolset $VCToolsVersion." }
if (!(Test-Path -LiteralPath (Join-Path $vs "VC\Tools\MSVC\$VCToolsVersion\atlmfc\include\atlbase.h") -PathType Leaf)) {
    throw "Install the C++ ATL x64/x86 component for MSVC $VCToolsVersion (required by the XML profile parser)."
}

$registryPath = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows Kits\Installed Roots'
$kitsRoot = (Get-ItemProperty $registryPath -Name KitsRoot10 -ErrorAction SilentlyContinue).KitsRoot10
if (!$kitsRoot) { $kitsRoot = Join-Path $programFilesX86 'Windows Kits\10' }
$resourceCompiler = Join-Path $kitsRoot "bin\$sdkVersion\x64\rc.exe"
if (!(Test-Path -LiteralPath $resourceCompiler -PathType Leaf) -or
    !(Test-Path -LiteralPath (Join-Path $kitsRoot "Lib\$sdkVersion\um\x64\onecore.lib") -PathType Leaf)) {
    throw "Install Windows SDK $sdkVersion with its x64 desktop libraries and resource compiler."
}

$nativeTools = Join-Path $vs "VC\Tools\MSVC\$VCToolsVersion\bin\Hostx64\x64"
$msbuild = Join-Path $vs 'MSBuild\Current\Bin\amd64\MSBuild.exe'
$dumpbin = Join-Path $nativeTools 'dumpbin.exe'
$buildDir = Join-Path $PSScriptRoot ('artifacts\source-build\' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $buildDir | Out-Null

if ($SourceArchive) {
    $archive = (Get-Item -LiteralPath $SourceArchive).FullName
} else {
    $archive = Join-Path $buildDir 'source.zip'
    Invoke-WebRequest -UseBasicParsing -Uri "https://codeload.github.com/microsoft/diskspd/zip/$commit" -OutFile $archive
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $sourceSha256) {
    throw 'Source archive does not match the pinned DiskSpd v2.3 commit archive.'
}

Expand-Archive -LiteralPath $archive -DestinationPath $buildDir
$source = Join-Path $buildDir "diskspd-$commit"
$noticeDir = Join-Path $PSScriptRoot '..\..\WpfApp1\ThirdParty\DiskSpd'
$license = Join-Path $source 'LICENSE'
$upstreamText = (Get-Content -LiteralPath $license -Raw).Replace("`r`n", "`n")
$packagedText = (Get-Content -LiteralPath (Join-Path $noticeDir 'LICENSE.txt') -Raw).Replace("`r`n", "`n")
if ((Get-FileHash -LiteralPath $license -Algorithm SHA256).Hash -ne $licenseSha256 -or
    $upstreamText -cne $packagedText) {
    throw 'The upstream or packaged MIT license differs from the audited copy.'
}

$solution = Join-Path $source 'diskspd_vs\diskspd.sln'
$buildOptions = @(
    '/t:CmdRequestCreator'
    '/m'
    '/nr:false'
    '/p:Configuration=Release'
    '/p:Platform=x64'
    '/p:PlatformToolset=v145'
    "/p:VCToolsVersion=$VCToolsVersion"
    "/p:WindowsTargetPlatformVersion=$sdkVersion"
    "/p:UserRootDir=$buildDir"
    "/p:ForceImportAfterCppTargets=$(Join-Path $PSScriptRoot 'DiskSpd.Repro.targets')"
    "/p:DiskSpdSourceRoot=$source"
    '/p:ImportDirectoryBuildProps=false'
    '/p:ImportDirectoryBuildTargets=false'
)
& $msbuild $solution @buildOptions
if ($LASTEXITCODE -ne 0) { throw "DiskSpd build failed with MSBuild exit code $LASTEXITCODE." }

$exe = Get-Item -LiteralPath (Join-Path $source 'diskspd_vs\Release\x64\diskspd.exe')
if ($exe.VersionInfo.FileMajorPart -ne 2 -or $exe.VersionInfo.FileMinorPart -ne 3 -or $exe.VersionInfo.FileBuildPart -ne 0) {
    throw 'The compiled executable does not identify as DiskSpd 2.3.0.'
}
$headers = @(& $dumpbin /headers $exe.FullName)
if ($LASTEXITCODE -ne 0 -or !($headers -match '^\s*8664\s+machine\s+\(x64\)')) {
    throw 'Could not confirm AMD64 machine type on the compiled executable.'
}
$imports = @(& $dumpbin /dependents /imports $exe.FullName)
if ($LASTEXITCODE -ne 0) { throw 'Could not audit the compiled executable imports.' }

$review = Join-Path $buildDir 'review'
New-Item -ItemType Directory -Path $review | Out-Null
Copy-Item -LiteralPath $exe.FullName, (Join-Path $noticeDir 'LICENSE.txt'), (Join-Path $noticeDir 'NOTICE.txt') -Destination $review
$imports | Set-Content -LiteralPath (Join-Path $review 'imports.txt') -Encoding UTF8
[ordered]@{
    version = $exe.VersionInfo.FileVersion
    sourceCommit = $commit
    sourceArchiveSha256 = $sourceSha256
    executableSha256 = (Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash
    executableBytes = $exe.Length
    configuration = 'Release'
    platform = 'x64'
    toolset = 'v145'
    reproducibilityTargetsSha256 = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'DiskSpd.Repro.targets') -Algorithm SHA256).Hash
    vcToolsVersion = $VCToolsVersion
    clVersion = (Get-Item -LiteralPath (Join-Path $nativeTools 'cl.exe')).VersionInfo.FileVersion
    linkVersion = (Get-Item -LiteralPath (Join-Path $nativeTools 'link.exe')).VersionInfo.FileVersion
    msbuildVersion = (Get-Item -LiteralPath $msbuild).VersionInfo.FileVersion
    windowsSdkVersion = $sdkVersion
    resourceCompilerVersion = (Get-Item -LiteralPath $resourceCompiler).VersionInfo.FileVersion
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $review 'build.json') -Encoding UTF8
Write-Output "Source-built DiskSpd review files: $review"
