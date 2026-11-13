<#
.SYNOPSIS
    Runs the real-audio tests in Screenbox.Core.Tests with package identity.

.DESCRIPTION
    The UWP build of LibVLC (LibVLC.UWP) loads libvlc and its plugins with LoadPackagedLibrary,
    which only works in a process that has a package identity. This script:

      1. Builds Screenbox.Core.Tests (Debug, x64) with -p:ScreenboxAudioTests=true, which copies the
         native LibVLC binaries next to the test executable.
      2. Copies Screenbox.Core.Tests/Packaging/AppxManifest.xml and logo images into the output folder.
      3. Registers the output folder as a loose package. This requires Developer Mode.
      4. Runs the tests through the package's app execution alias, so they run with package identity
         and print to this terminal.

    The tests play audible tones. Use -Remove to unregister the package afterwards.

.PARAMETER Filter
    TUnit tree-node filter for the tests to run. Defaults to the VlcMediaPlayerAudioTests class.

.PARAMETER SkipBuild
    Registers and runs the existing build output without rebuilding.

.PARAMETER Remove
    Unregisters the test package and exits.

.EXAMPLE
    PS> ./scripts/Invoke-AudioTests.ps1

.EXAMPLE
    PS> ./scripts/Invoke-AudioTests.ps1 -Remove
#>
[CmdletBinding()]
param(
    [string]$Filter = '/*/*/VlcMediaPlayerAudioTests/*',
    [switch]$SkipBuild,
    [switch]$Remove
)

$ErrorActionPreference = 'Stop'

$packageName = 'Screenbox.Core.Tests'
$alias = 'ScreenboxCoreTests.exe'
$repoRoot = Split-Path -Parent $PSScriptRoot
$testProject = Join-Path $repoRoot 'Screenbox.Core.Tests\Screenbox.Core.Tests.csproj'
$manifestSource = Join-Path $repoRoot 'Screenbox.Core.Tests\Packaging\AppxManifest.xml'
$appAssets = Join-Path $repoRoot 'Screenbox\Assets'
$buildProperties = @('/p:Configuration=Debug', '/p:Platform=x64', '/p:ScreenboxAudioTests=true')

if ($Remove) {
    $existing = Get-AppxPackage -Name $packageName
    if ($existing) {
        $existing | Remove-AppxPackage
        Write-Host "Removed package $($existing.PackageFullName)."
    }
    else {
        Write-Host "Package $packageName is not registered."
    }
    return
}

$devMode = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock' -ErrorAction SilentlyContinue).AllowDevelopmentWithoutDevLicense
if ($devMode -ne 1) {
    throw 'Developer Mode is required to register a loose package. Enable it in Windows Settings > System > Advanced > Developer Mode.'
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$msbuild = & $vswhere -version '[18.0,19.0)' -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) {
    throw 'MSBuild from Visual Studio 2026 (18) was not found.'
}

if (-not $SkipBuild) {
    & $msbuild $testProject /restore /t:Build @buildProperties /m /v:minimal /nologo
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed with exit code $LASTEXITCODE."
    }
}

$outputDir = (& $msbuild $testProject -getProperty:TargetDir @buildProperties /nologo).Trim()
if (-not (Test-Path (Join-Path $outputDir 'libvlc.dll'))) {
    throw "libvlc.dll was not found in $outputDir. Run without -SkipBuild first."
}

# Lay out the package files next to the build output.
Copy-Item $manifestSource (Join-Path $outputDir 'AppxManifest.xml') -Force
$assetsDir = Join-Path $outputDir 'Assets'
New-Item -ItemType Directory -Path $assetsDir -Force | Out-Null
foreach ($logo in 'StoreLogo', 'Square150x150Logo', 'Square44x44Logo') {
    Copy-Item (Join-Path $appAssets "$logo.scale-100.png") (Join-Path $assetsDir "$logo.png") -Force
}

# Windows refuses to re-register a changed manifest with the same version, and the test package keeps no data,
# so always start from a clean registration.
Get-AppxPackage -Name $packageName | Remove-AppxPackage
Add-AppxPackage -Register (Join-Path $outputDir 'AppxManifest.xml') -ForceApplicationShutdown
$package = Get-AppxPackage -Name $packageName
Write-Host "Registered $($package.PackageFullName) from $($package.InstallLocation)."

$aliasPath = Join-Path $env:LOCALAPPDATA "Microsoft\WindowsApps\$alias"
if (-not (Test-Path $aliasPath)) {
    throw "App execution alias $aliasPath was not created."
}

Write-Host "Running '$Filter' with package identity. This plays audible tones."
# LibVLC writes diagnostics to stderr; they must not stop the script.
$ErrorActionPreference = 'Continue'
& $aliasPath --treenode-filter $Filter
$testExitCode = $LASTEXITCODE
Write-Host "Tests exited with code $testExitCode. Run with -Remove to unregister the test package."
exit $testExitCode
