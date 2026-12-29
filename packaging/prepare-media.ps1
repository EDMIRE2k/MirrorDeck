param([switch]$Download)
$ErrorActionPreference = 'Stop'
$cache = Join-Path (Split-Path $PSScriptRoot) 'artifacts'
New-Item -ItemType Directory -Path $cache -Force | Out-Null

function Get-Verified([string]$name, [string]$digest, [string]$uri) {
    $path = Join-Path $cache $name
    if (-not (Test-Path -LiteralPath $path)) {
        if (-not $Download) { throw "Missing $name. Run pwsh -File packaging\prepare-media.ps1 -Download once on a connected build machine." }
        $temp = $path + '.' + [Guid]::NewGuid().ToString('N') + '.partial'
        try {
            Invoke-WebRequest -Uri $uri -OutFile $temp -TimeoutSec 600
            if ((Get-FileHash -LiteralPath $temp).Hash -ne $digest) { throw "Unexpected download for $name" }
            Move-Item -LiteralPath $temp -Destination $path
        } finally {
            if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
        }
    }
    if ((Get-FileHash -LiteralPath $path).Hash -ne $digest) { throw "Unverified build input: $name" }
    return $path
}

function Copy-ZipFiles([string]$path,[string]$destination,[string]$pattern,[string]$prefix = '') {
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName -notmatch $pattern) { continue }
            $relative = $entry.FullName.Substring($prefix.Length)
            if ($relative -match '(^/|\\|:|(^|/)\.\.(/|$))') { throw "Unexpected package path: $relative" }
            $target = Join-Path $destination $relative
            New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
        }
    } finally { $zip.Dispose() }
}

$ff = Get-Verified 'ffmpeg-n8.1.4-54-gc9f829d653-win64-lgpl-shared-8.1.zip' '8f8d44699b566bdf60826ed4d30a14712f74eb28abce76cc8e7b2f7395f468f4' 'https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-12-28-13-27/ffmpeg-n8.1.4-54-gc9f829d653-win64-lgpl-shared-8.1.zip'
$xe = Get-Verified 'XeSS_SDK_3.0.2.zip' '88b8a373f30e33f3558a77a93e634f11b8132fc3047ea1a8edeead32b8471990' 'https://github.com/intel/xess/releases/download/v3.0.2/XeSS_SDK_3.0.2.zip'
$src = Get-Verified 'ffmpeg-c9f829d653-source.zip' 'F7939D6E179EE98EFE144F067B3AFE6AE22A3C7CA4FD68806BBCF9FC6C283E9F' 'https://codeload.github.com/FFmpeg/FFmpeg/zip/c9f829d6537c35a5754b54464cc884e3ad4b69ac'
$recipes = Get-Verified 'ffmpeg-builds-a622284555-source.zip' '8BC5FB81581B5239F11A32EB47221EB6B4A051EEDF001F4E711126B4A3BF0684' 'https://codeload.github.com/FFmpeg-Builds/FFmpeg-Builds/zip/a6222845551dbde93de4ada2df6b9e3b0057830a'
$runtime = Join-Path $cache 'pinned-media'
$prefix = 'ffmpeg-n8.1.4-54-gc9f829d653-win64-lgpl-shared-8.1/'
Copy-ZipFiles $ff $runtime '^[^/]+/(LICENSE\.txt|bin/(ffmpeg\.exe|ffprobe\.exe|[^/]+\.dll))$' $prefix
Copy-ZipFiles $xe (Join-Path $runtime 'intel') '^(LICENSE\.txt|third-party-programs\.txt|bin/libxess\.dll|inc/xess/[^/]+\.h)$'
Copy-ZipFiles $src $runtime '^[^/]+/COPYING\.(L?GPLv3)$' 'FFmpeg-c9f829d6537c35a5754b54464cc884e3ad4b69ac/'
Write-Output "Verified build inputs ready: $runtime"
