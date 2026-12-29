param([Parameter(Mandatory=$true)][string]$Destination, [switch]$Snapshot)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$target = [IO.Path]::GetFullPath($Destination)
$folders = 'src','native','tests','pacing-tests','update-tests','update-smoke','updater','packaging'
foreach ($folder in $folders) {
    if ($target.StartsWith((Join-Path $root $folder)+'\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Destination inside a source folder.' }
}
if ($Snapshot) {
    if (Test-Path -LiteralPath $target) { throw 'Choose a new directory for the source snapshot.' }
    New-Item -ItemType Directory -Path $target | Out-Null
} elseif (-not (Test-Path -LiteralPath (Join-Path $target '.git'))) { throw 'Destination must be your separately cloned repository.' }
foreach ($folder in $folders) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root $folder) -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($root, $file.FullName)
        if ($file.Extension -in '.mdqueue','.mdlook','.cube','.m3u','.m3u8' -or
            $file.Name -in 'MirrorDeck.settings.json','preview-render-settings.json','settings.json','media-progress.json','media-queue.json') { continue }
        if ($relative -match '(^|\\)(bin|obj|build)\\|^native\\vendor\\' -or $file.Extension -in '.dll','.exe','.pdb','.lib','.log','.zip','.addon64','.user','.cso','.obj','.tmp','.suo') { continue }
        $to = Join-Path $target $relative
        New-Item -ItemType Directory -Path (Split-Path $to) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $to -Force
    }
}
foreach ($name in 'MirrorDeck.sln','Directory.Build.props','build-portable.ps1','README-PORTABLE.txt','GITHUB-SETUP.txt','RELEASE-NOTES-1.0.36.txt','RELEASE-NOTES-1.0.37.txt','RELEASE-NOTES-1.0.38.txt','RELEASE-NOTES-1.0.39.txt','NATIVE-DLSS.txt','THIRD-PARTY-UPSCALERS.txt','UPSCALING-TEST-NOTES.txt','FRAME-PACING-TEST-NOTES.txt') {
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $target -Force
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'source.gitignore') -Destination (Join-Path $target '.gitignore') -Force
foreach ($name in 'RELEASE-NOTES-1.0.40.txt','RELEASE-NOTES-1.0.41.txt','REFINEMENTS-1.0.41.txt','RELEASE-NOTES-1.0.42.txt','HDR-FSR41.txt','RELEASE-NOTES-1.1.0.txt','MEDIA-TOOLS.txt','STUDIO-GUIDE.md') {
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $target -Force
}
if ($Snapshot) { Copy-Item -LiteralPath (Join-Path $root 'STUDIO-GUIDE.md') -Destination (Join-Path $target 'README.md') }
Write-Output "Prepared source: $target (nothing committed or pushed)"
