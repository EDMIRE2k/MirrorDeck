param([Parameter(Mandatory=$true)][string]$Destination)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$src = Join-Path $root 'src\MirrorDeck.PreviewHost\Shaders'
$kits = Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' -Name KitsRoot10
$fxc = Get-ChildItem -Path (Join-Path $kits 'bin\*\x64\fxc.exe') |
    Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (-not $fxc) { throw 'Install the Windows SDK shader compiler (x64 fxc.exe).' }
New-Item -ItemType Directory -Path $Destination -Force | Out-Null
foreach ($shader in 'Preview','HdrPreview','Motion') {
    $entries = if ($shader -eq 'Motion') { 'VSMain','Estimate','Interpolate' }
        elseif ($shader -eq 'HdrPreview') { 'VSMain','PSMain','WorkingCopy','Reconstruct','CaptureRaw','CaptureEffects' }
        else { 'VSMain','PSMain' }
    foreach ($entry in $entries) {
        $profile = if ($entry -eq 'VSMain') { 'vs_5_0' } else { 'ps_5_0' }
        $file = Join-Path $Destination "$shader.$entry.cso"
        & $fxc.FullName /nologo /O3 /T $profile /E $entry /I $src /Fo $file (Join-Path $src "$shader.hlsl")
        if ($LASTEXITCODE -ne 0) { throw "Failed to compile $shader.$entry" }
    }
}
$native = Join-Path $Destination 'native'
New-Item -ItemType Directory -Path $native -Force | Out-Null
foreach ($name in 'Guides.Orient','Guides.Guides','NrResolve.Stabilize','NrTemporal.Temporal','Stabilize.Stabilize','CaptureMotion.CSMain') {
    $shader,$entry = $name.Split('.')
    $file = Join-Path $native "$name.cso"
    & $fxc.FullName /nologo /O3 /T cs_5_0 /E $entry /I (Join-Path $src 'Vendor') /Fo $file (Join-Path $root "native\$shader.hlsl")
    if ($LASTEXITCODE -ne 0) { throw "Failed to compile $name" }
}
