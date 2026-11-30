<#
.SYNOPSIS
  Builds the Ricochet FTP installer (Setup.exe), portable zip and Velopack
  package for one Windows architecture.

.DESCRIPTION
  Publishes the app fully self-contained and wraps it with Velopack. The
  result is a per-user installer that needs no administrator rights and no
  prerequisites: it carries its own .NET runtime and its own Windows App SDK.

  Two things here are load bearing and easy to undo by accident:

    EnableMsixTooling      must be true in the csproj, even though nothing
                           is packaged as MSIX. It is what carries the
                           compiled XAML index (.pri) into a publish. Without
                           it `dotnet build` works and `dotnet publish`
                           quietly produces an app that dies on launch.

    self-contained         both halves. --self-contained covers .NET, and
                           WindowsAppSDKSelfContained covers WinUI. Dropping
                           either turns a prerequisite back on.

  Output lands in publish/installer/<runtime>/:
      RicochetFTP-<runtime>-Setup.exe
      RicochetFTP-<runtime>-Portable.zip
      RicochetFTP-<version>-<runtime>-full.nupkg
      releases.<runtime>.json (and friends)

  Run it from anywhere:
      powershell -File build-installer.ps1
      powershell -File build-installer.ps1 -Version 1.2.0 -Runtime win-arm64

.PARAMETER Version
  The SemVer version to stamp on the package, without a leading "v".

.PARAMETER Runtime
  win-x64 or win-arm64. Also used as the Velopack channel, so x64 and ARM64
  installs each update from their own feed.

.PARAMETER SkipSmokeTest
  Skip launching the published exe. The launch only runs when the runtime
  matches this machine's architecture anyway; this is for headless hosts
  where a window cannot be shown.
#>
param(
  [string]$Version = "0.1.0",
  [ValidateSet("win-x64", "win-arm64")]
  [string]$Runtime = "win-x64",
  [switch]$SkipSmokeTest
)

# Continue, not Stop. Windows PowerShell 5.1 turns anything a native
# program writes to stderr into an ErrorRecord, and dotnet writes perfectly
# ordinary progress there, so Stop aborts a build that is going fine. Each
# step is checked below by its exit code and by whether it actually produced
# its artefact.
$ErrorActionPreference = 'Continue'

$Version = $Version.TrimStart('v', 'V')
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z\.-]+)?(\+[0-9A-Za-z\.-]+)?$') {
  throw "Version '$Version' is not SemVer (expected something like 1.2.3 or 1.2.3-beta.1)."
}

$root = $PSScriptRoot
$projectDir = Join-Path $root "src\Ricochet.Ftp"
$project = Join-Path $projectDir "Ricochet.Ftp.csproj"
$icon = Join-Path $projectDir "Assets\ricochet.ico"
$publish = Join-Path $root "publish\$Runtime"
$output = Join-Path $root "publish\installer\$Runtime"
$exeName = "Ricochet.Ftp.exe"

$platform = if ($Runtime -eq "win-arm64") { "ARM64" } else { "x64" }

if (-not (Test-Path $project)) { throw "Project not found: $project" }
if (-not (Test-Path $icon)) { throw "Installer icon not found: $icon" }

# --- dotnet -------------------------------------------------------------
# Asking whether `dotnet` exists is not enough: a machine-wide install can
# hold the runtime only, so `dotnet` resolves, `dotnet publish` fails with
# "no SDKs were found", and the error arrives looking like something else.
# The per-user install that dotnet-install.ps1 makes is the one with the
# SDK, and it is not on PATH in a fresh shell.
function Test-DotnetSdk($exe) {
  if (-not $exe -or -not (Test-Path $exe)) { return $false }
  $sdks = & $exe --list-sdks 2>$null
  return [bool]$sdks
}

$onPath = Get-Command dotnet -ErrorAction SilentlyContinue
$perUser = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"

if ($onPath -and (Test-DotnetSdk $onPath.Source)) {
  # Already good.
} elseif (Test-DotnetSdk $perUser) {
  $env:PATH = (Split-Path $perUser) + ";$env:PATH"
} else {
  throw "No .NET SDK found. Install the .NET 10 SDK: https://dotnet.microsoft.com/download"
}

# --- vpk ----------------------------------------------------------------
# Global dotnet tools land in ~/.dotnet/tools, which is not always on PATH.
$tools = Join-Path $env:USERPROFILE ".dotnet\tools"
if (-not (Get-Command vpk -ErrorAction SilentlyContinue)) {
  if (-not (Test-Path (Join-Path $tools "vpk.exe"))) {
    # Match the vpk CLI to the Velopack library the app references, so the
    # packer and the in-app updater agree on the package format.
    $vpkVersion = $null
    $csproj = Get-Content $project -Raw
    if ($csproj -match '<PackageReference\s+Include="Velopack"\s+Version="([^"]+)"') {
      $vpkVersion = $Matches[1]
    }
    Write-Host "Installing vpk $vpkVersion as a global dotnet tool..." -ForegroundColor Cyan
    if ($vpkVersion) { dotnet tool install --global vpk --version $vpkVersion }
    else { dotnet tool install --global vpk }
    if ($LASTEXITCODE -ne 0) { throw "dotnet tool install vpk failed (exit $LASTEXITCODE)." }
  }
  $env:PATH = "$env:PATH;$tools"
  if (-not (Get-Command vpk -ErrorAction SilentlyContinue)) {
    throw "vpk is still not on PATH after installing it."
  }
}
# Later steps of a GitHub Actions job (vpk upload) need vpk too.
if ($env:GITHUB_PATH) { Add-Content -Path $env:GITHUB_PATH -Value $tools }

# --- publish ------------------------------------------------------------
Write-Host "Publishing $Version for $Runtime ($platform), self-contained..." -ForegroundColor Cyan
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
dotnet publish $project `
  --configuration Release `
  --runtime $Runtime `
  --self-contained `
  -p:WindowsAppSDKSelfContained=true `
  -p:Platform=$platform `
  -p:Version=$Version `
  --output $publish `
  --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }

# The things whose absence produces an app that installs and then does
# nothing (or renders in the wrong fonts). Checked rather than assumed.
foreach ($needed in $exeName, "Ricochet.Ftp.pri") {
  if (-not (Test-Path (Join-Path $publish $needed))) {
    throw "The publish is missing $needed. An installer built from it would not run."
  }
}
$fonts = @(Get-ChildItem (Join-Path $publish "Assets\Fonts") -Filter "*.ttf" -ErrorAction SilentlyContinue)
if ($fonts.Count -eq 0) {
  throw "The publish has no Assets\Fonts\*.ttf. The app would fall back to system fonts."
}

# --- smoke test ---------------------------------------------------------
# Only when the build can actually run here: an ARM64 exe will not start on
# an x64 host. (An x64 exe would start on ARM64 under emulation, but that
# tests the emulator more than the build, so it is skipped too.)
function Get-HostRuntime {
  $arch = $null
  try { $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() } catch { }
  if (-not $arch) {
    $arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
  }
  switch -Regex ($arch) {
    '^(Arm64|ARM64)$' { return "win-arm64" }
    '^(X64|AMD64)$'   { return "win-x64" }
    default           { return "unknown" }
  }
}

$hostRuntime = Get-HostRuntime
if ($SkipSmokeTest) {
  Write-Host "Skipping the launch check (-SkipSmokeTest)." -ForegroundColor Yellow
} elseif ($hostRuntime -ne $Runtime) {
  Write-Host "Skipping the launch check: this machine is $hostRuntime, the build is $Runtime." -ForegroundColor Yellow
} else {
  Write-Host "Checking the published app starts..." -ForegroundColor Cyan
  $probe = Start-Process -FilePath (Join-Path $publish $exeName) -PassThru -WorkingDirectory $publish
  Start-Sleep -Seconds 10
  if ($probe.HasExited) {
    throw "The published app exited within 10 seconds (exit code $($probe.ExitCode)). Building an installer from it would ship that."
  }
  Stop-Process -Id $probe.Id -Force
  Write-Host "It stayed up for 10 seconds." -ForegroundColor Green
}

# --- pack ---------------------------------------------------------------
Write-Host "Packing the installer..." -ForegroundColor Cyan
if (Test-Path $output) { Remove-Item -Recurse -Force $output }
vpk pack `
  --packId RicochetFTP `
  --packTitle "Ricochet FTP" `
  --packAuthors "LuciRift" `
  --packVersion $Version `
  --packDir $publish `
  --mainExe $exeName `
  --icon $icon `
  --outputDir $output `
  --runtime $Runtime `
  --channel $Runtime `
  --shortcuts StartMenuRoot
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed (exit $LASTEXITCODE)." }

$setup = Get-ChildItem $output -Filter "*Setup.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
$portable = Get-ChildItem $output -Filter "*Portable.zip" -ErrorAction SilentlyContinue | Select-Object -First 1
$nupkg = Get-ChildItem $output -Filter "*.nupkg" -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $setup) { throw "vpk pack produced no Setup.exe" }
if (-not $portable) { throw "vpk pack produced no Portable.zip" }
if (-not $nupkg) { throw "vpk pack produced no .nupkg" }

Write-Host ""
foreach ($file in $setup, $portable, $nupkg) {
  Write-Host ("{0} ({1:N1} MB)" -f $file.FullName, ($file.Length / 1MB)) -ForegroundColor Green
}
Write-Host "It is not code signed, so SmartScreen will warn on a machine that has not seen it before." -ForegroundColor Yellow
