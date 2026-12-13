param([Parameter(Mandatory)][string]$Archive)

$ErrorActionPreference = 'Stop'
$archiveFile = Get-Item -LiteralPath $Archive
$archiveSha = '18609981E8B04B4F645F1FD182AD0541615FE71722DE36A9A933C54F747218A3'
$exeSha = 'DD4E57E1E8CCAF5D6437938F8AAB7F17E9A1E6D8FBA8A093006B7CADF16FAEA2'
$destination = Join-Path $PSScriptRoot 'artifacts\DiskSpd'
New-Item -ItemType Directory -Force -Path $destination | Out-Null

Add-Type -AssemblyName System.IO.Compression.FileSystem
$stream = [System.IO.File]::OpenRead($archiveFile.FullName)
try {
    if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $archiveSha) {
        throw 'The archive does not match the published DiskSpd v2.3 SHA-256.'
    }
    $stream.Position = 0
    $zip = [System.IO.Compression.ZipArchive]::new($stream, [System.IO.Compression.ZipArchiveMode]::Read, $true)
    try {
        $exe = $zip.GetEntry('amd64/diskspd.exe')
        $terms = $zip.GetEntry('EULA')
        if ($null -eq $exe -or $null -eq $terms) { throw 'The expected x64 binary and EULA are missing.' }
        $exeStream = $exe.Open()
        try {
            if ((Get-FileHash -InputStream $exeStream -Algorithm SHA256).Hash -ne $exeSha) {
                throw 'The executable does not match the pinned x64 SHA-256.'
            }
        } finally { $exeStream.Dispose() }
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($exe, (Join-Path $destination 'diskspd.exe'), $true)
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($terms, (Join-Path $destination 'EULA'), $true)
    } finally { $zip.Dispose() }
} finally { $stream.Dispose() }
Write-Output $destination
