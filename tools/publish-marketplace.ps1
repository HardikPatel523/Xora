<#
.SYNOPSIS
  Publishes Xora.vsix to the Visual Studio Marketplace with its full listing.
.DESCRIPTION
  VsixPublisher uploads the VSIX together with publishManifest.json: the overview (overview.md), the screenshots it
  references, categories, price, Q&A and repository link. Nothing on the listing has to be filled in by hand.
  Run it from the staged bundle (Downloads\Xora-Marketplace, created by a Release build) or from docs\marketplace
  with -Vsix. A personal access token with the Marketplace (Manage) scope is read from -Token, then from
  $env:VSMARKETPLACE_PAT, and is otherwise asked for. It is never written to disk.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File "$env:USERPROFILE\Downloads\Xora-Marketplace\publish-marketplace.ps1"
#>
param(
    [string] $Vsix,
    [string] $Token
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
if (-not $Vsix) { $Vsix = Join-Path $here 'Xora.vsix' }
$manifest = Join-Path $here 'publishManifest.json'
foreach ($f in $Vsix, $manifest, (Join-Path $here 'overview.md')) {
    if (-not (Test-Path $f)) { throw "Missing $f. Run a Release build (build.ps1) first; it stages the bundle in Downloads\Xora-Marketplace." }
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VSSDK -property installationPath | Select-Object -First 1
$publisher = if ($vs) { Join-Path $vs 'VSSDK\VisualStudioIntegration\Tools\Bin\VsixPublisher.exe' }
if (-not $publisher -or -not (Test-Path $publisher)) { throw "VsixPublisher.exe not found (needs the 'Visual Studio extension development' workload)." }

if (-not $Token) { $Token = $env:VSMARKETPLACE_PAT }
if (-not $Token) {
    $secure = Read-Host 'Marketplace personal access token (scope: Marketplace > Manage)' -AsSecureString
    $Token = [System.Net.NetworkCredential]::new('', $secure).Password
}

Write-Host "Publishing $Vsix"
& $publisher publish -payload $Vsix -publishManifest $manifest -personalAccessToken $Token
if ($LASTEXITCODE -ne 0) { throw "VsixPublisher failed ($LASTEXITCODE)." }
Write-Host 'Published. The listing can take a few minutes to update: https://marketplace.visualstudio.com/manage/publishers/HardikPatel523'
