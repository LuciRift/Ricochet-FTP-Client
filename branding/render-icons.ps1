<#
.SYNOPSIS
    Renders the Ricochet FTP app icon PNGs and packs ricochet.ico.

.DESCRIPTION
    Renders branding/logo-small.svg at 16, 24 and 32 px and branding/logo.svg at 48, 64, 128 and 256 px
    into src/Ricochet.Ftp/Assets/ricochet-<size>.png, then writes src/Ricochet.Ftp/Assets/ricochet.ico
    with all seven sizes as PNG-compressed entries.

    Uses rsvg-convert or resvg when one is on PATH; otherwise builds and runs tools/IconRender
    (Svg.Skia + SkiaSharp). Needs the .NET 10 SDK for the fallback.
#>
[CmdletBinding()]
param(
    [string]$OutDir
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $repo 'src\Ricochet.Ftp\Assets' }
New-Item -ItemType Directory -Force $OutDir | Out-Null

$full  = Join-Path $PSScriptRoot 'logo.svg'
$small = Join-Path $PSScriptRoot 'logo-small.svg'
$sizes = 16, 24, 32, 48, 64, 128, 256
$jobs  = foreach ($s in $sizes) {
    [pscustomobject]@{
        Size = $s
        Svg  = $(if ($s -le 32) { $small } else { $full })
        Png  = Join-Path $OutDir "ricochet-$s.png"
    }
}

# --- Render -------------------------------------------------------------------------------------
$rsvg  = Get-Command rsvg-convert -ErrorAction SilentlyContinue
$resvg = Get-Command resvg -ErrorAction SilentlyContinue

if ($rsvg) {
    foreach ($j in $jobs) { & $rsvg.Source -w $j.Size -h $j.Size -o $j.Png $j.Svg; if ($LASTEXITCODE) { throw "rsvg-convert failed" } }
}
elseif ($resvg) {
    foreach ($j in $jobs) { & $resvg.Source -w $j.Size -h $j.Size $j.Svg $j.Png; if ($LASTEXITCODE) { throw "resvg failed" } }
}
else {
    # Pick the first dotnet that has a .NET 10 SDK: the per-user install first, then PATH.
    $candidates = @((Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'))
    $onPath = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($onPath) { $candidates += $onPath.Source }
    $dotnet = $candidates | Where-Object { (Test-Path $_) -and ((& $_ --list-sdks 2>$null) -match '^10\.') } | Select-Object -First 1
    if (-not $dotnet) { throw "No rsvg-convert, resvg or .NET 10 SDK found." }

    $proj = Join-Path $repo 'tools\IconRender\IconRender.csproj'
    & $dotnet build $proj -c Release --nologo -v q | Out-Host
    if ($LASTEXITCODE) { throw "IconRender build failed" }
    $dll = Join-Path $repo 'tools\IconRender\bin\Release\net10.0\IconRender.dll'

    $renderArgs = foreach ($j in $jobs) { $j.Svg; "$($j.Size)"; $j.Png }
    & $dotnet $dll @renderArgs | Out-Host
    if ($LASTEXITCODE) { throw "IconRender failed" }
}

# --- Pack ICO (ICONDIR + ICONDIRENTRY[] + PNG blobs) --------------------------------------------
$icoPath = Join-Path $OutDir 'ricochet.ico'
$blobs = foreach ($j in $jobs) { , [System.IO.File]::ReadAllBytes($j.Png) }

$ms = New-Object System.IO.MemoryStream
$w  = New-Object System.IO.BinaryWriter($ms)
$w.Write([uint16]0)              # reserved
$w.Write([uint16]1)              # type: icon
$w.Write([uint16]$jobs.Count)    # image count

$offset = 6 + 16 * $jobs.Count
for ($i = 0; $i -lt $jobs.Count; $i++) {
    $s = $jobs[$i].Size
    $dim = if ($s -ge 256) { 0 } else { $s }   # 0 means 256
    $w.Write([byte]$dim)             # width
    $w.Write([byte]$dim)             # height
    $w.Write([byte]0)                # palette colours
    $w.Write([byte]0)                # reserved
    $w.Write([uint16]1)              # colour planes
    $w.Write([uint16]32)             # bits per pixel
    $w.Write([uint32]$blobs[$i].Length)
    $w.Write([uint32]$offset)
    $offset += $blobs[$i].Length
}
foreach ($b in $blobs) { $w.Write($b) }
$w.Flush()
[System.IO.File]::WriteAllBytes($icoPath, $ms.ToArray())
$w.Dispose()

Write-Host "Wrote $($jobs.Count) PNGs and $icoPath ($((Get-Item $icoPath).Length) bytes)"
