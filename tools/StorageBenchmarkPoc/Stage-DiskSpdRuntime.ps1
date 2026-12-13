#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^14\.\d+\.\d+$')]
    [string]$VCToolsVersion
)

$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
$subdir = "VC\Redist\MSVC\$VCToolsVersion\x64\Microsoft.VC145.CRT"
$root = & $vswhere -products '*' -version '[18.0,19.0)' -property installationPath |
    Where-Object { Test-Path -LiteralPath (Join-Path $_ $subdir) -PathType Container } |
    Select-Object -First 1
if (!$root) { throw "The retail x64 Visual C++ redistributables for $VCToolsVersion were not found." }

$names = [ordered]@{
    'msvcp140.dll' = 'OverseerDiskSpdMsvcpHash'
    'vcruntime140.dll' = 'OverseerDiskSpdVcruntimeHash'
    'vcruntime140_1.dll' = 'OverseerDiskSpdVcruntime1Hash'
}
$source = Join-Path $root $subdir
$hashes = [ordered]@{}
foreach ($name in $names.Keys) {
    $file = Join-Path $source $name
    $signature = Get-AuthenticodeSignature -LiteralPath $file
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
        throw "Expected a valid Microsoft signature on $file."
    }
    $hashes[$name] = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
}

$target = Join-Path $PSScriptRoot '..\..\WpfApp1\artifacts\DiskSpd'
$runtime = Join-Path $target 'runtime'
New-Item -ItemType Directory -Path $runtime -Force | Out-Null
foreach ($name in $names.Keys) {
    Copy-Item -LiteralPath (Join-Path $source $name) -Destination $runtime
    if ((Get-FileHash -LiteralPath (Join-Path $runtime $name) -Algorithm SHA256).Hash -ne $hashes[$name]) {
        throw "The staged copy of $name does not match the signed source."
    }
}

$properties = [xml]'<Project><PropertyGroup /></Project>'
$group = $properties.SelectSingleNode('/Project/PropertyGroup')
foreach ($name in $names.Keys) {
    $node = $properties.CreateElement($names[$name])
    $node.InnerText = $hashes[$name]
    [void]$group.AppendChild($node)
}
$properties.Save(([IO.Path]::GetFullPath((Join-Path $target 'Runtime.props'))))
Write-Output "Staged three unmodified, signed x64 CRT files in $runtime"
