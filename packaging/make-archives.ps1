param([Parameter(Mandatory=$true)][string]$PortableDirectory, [Parameter(Mandatory=$true)][string]$DownloadDirectory, [switch]$SkipBuildInputs)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$portable = (Resolve-Path -LiteralPath $PortableDirectory).Path
$downloads = (Resolve-Path -LiteralPath $DownloadDirectory).Path
$version = (Get-Content -LiteralPath (Join-Path $portable 'MirrorDeck.release.json') -Raw | ConvertFrom-Json).version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid package version.' }
if ((Get-Content -LiteralPath (Join-Path $portable 'MirrorDeck.settings.json') -Raw).Trim() -ne '{}') {
    throw 'Not a clean release: personal settings present. Build with -CleanDefaults from a clean template.'
}
if (($downloads+'\').StartsWith($portable+'\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Store the archive outside the portable directory.' }
foreach ($name in 'MirrorDeck.portable','MirrorDeck.App.exe','MirrorDeck.Updater.exe','MirrorDeck.Camera.dll','PreviewHost\MirrorDeck.PreviewHost.exe',
    'PreviewHost\MirrorDeck.NativeDlss.dll','PreviewHost\MirrorDeck.NativeFsr.dll','PreviewHost\MirrorDeck.AppAudio.dll',
    'PreviewHost\SharpGen.Runtime.COM.dll','PreviewHost\MirrorDeck.HdrCapture.dll','PreviewHost\libxess.dll','PreviewHost\MediaTools\ffmpeg.exe','PreviewHost\MediaTools\ffprobe.exe',
    'PreviewHost\renodx-dlss5.addon64','PreviewHost\dlss5-feed.addon64','STUDIO-GUIDE.md') {
    if (-not (Test-Path -LiteralPath (Join-Path $portable $name) -PathType Leaf)) { throw "Missing required file: $name" }
}
foreach ($name in 'ReShade.ini','ReShadePreset.ini','dlss5-feed.cfg') {
    if ((Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $name)).Hash -ne (Get-FileHash -LiteralPath (Join-Path $portable "PreviewHost\$name")).Hash) {
        throw "Not a clean release: $name has been customized."
    }
}
foreach ($file in Get-ChildItem -LiteralPath $portable -Recurse -Force) {
    $relative = [IO.Path]::GetRelativePath($portable,$file.FullName)
    if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
        $file.Name -in 'media-progress.json','media-queue.json','settings.json','preview-render-settings.json' -or
        $relative -match '(^|\\)(configs|luts|recordings|[^\\]*screenshots|NGXLogs|ReShade-runtime-backups|\.git)(\\|$)' -or
        $file.Name -match '\.(log[0-9]*|pdb|bak|tmp|cube|mdqueue|mdlook|m3u8?|mp4|mov|mkv|webm|srt|ass|ssa|vtt|user|dmp)$|^ReShade_Setup.*\.exe$|^(dxgi|d3d11|d3d10|d3d9|opengl32|ReShade64|ReShade32)\.dll(\..*)?$' -or
        $file.Extension -eq '.png' -and $relative -notlike 'PreviewHost\reshade-shaders\Textures\*' -or
        $file.Extension -eq '.zip' -and $relative -notlike 'licenses\ffmpeg\*-source.zip') {
        throw "Unexpected release file or folder: $relative"
    }
}
$zip = Join-Path $downloads "MirrorDeck-$version-win-x64.zip"
$private = Join-Path $downloads "MirrorDeck-$version-BuildInputs-PRIVATE.zip"
if ((Test-Path -LiteralPath $zip) -or (Test-Path -LiteralPath ($zip + '.sha256'))) { throw 'Release ZIP already exists; do not overwrite a published artifact.' }
$inputs = 'ffmpeg-n8.1.4-54-gc9f829d653-win64-lgpl-shared-8.1.zip','XeSS_SDK_3.0.2.zip','ffmpeg-c9f829d653-source.zip','ffmpeg-builds-a622284555-source.zip'
if (-not $SkipBuildInputs) {
    if (Test-Path -LiteralPath $private) { throw 'Private inputs archive already exists.' }
    foreach ($name in $inputs) {
        if (-not (Test-Path -LiteralPath (Join-Path $root "artifacts\$name") -PathType Leaf)) { throw "Missing cached build input: $name" }
    }
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($portable, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
"$hash  $([IO.Path]::GetFileName($zip))" | Set-Content -LiteralPath ($zip + '.sha256') -Encoding ascii
Write-Output "Release: $zip"
Write-Output "SHA256: $hash"
if ($SkipBuildInputs) { return }
$archive = [IO.Compression.ZipFile]::Open($private, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($folder in 'lib','native\vendor','artifacts\NR-runtime-verified') {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root $folder) -Recurse -File) {
            if ($file.FullName -like '*\native\vendor\fsr31\*') { continue }
            if ($folder -eq 'artifacts\NR-runtime-verified' -and $file.Name -ne 'nvngx_dlssnr.dll') { continue }
            $name = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\','/')
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $name, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    }
    foreach ($name in $inputs) {
        $file = Join-Path $root "artifacts\$name"
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file, "artifacts/$name", [IO.Compression.CompressionLevel]::NoCompression) | Out-Null
    }
} finally { $archive.Dispose() }
Write-Output "Private build inputs: $private"
