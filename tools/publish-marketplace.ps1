<#
.SYNOPSIS
  Publishes Xora.vsix to the Visual Studio Marketplace with its full listing.
.DESCRIPTION
  VsixPublisher uploads the VSIX together with publishManifest.json: the overview (overview.md), the screenshots it
  references, categories, price, Q&A and repository link. Nothing on the listing has to be filled in by hand.
  (A Visual Studio extension's listing page cannot be carried inside the VSIX itself; the Marketplace takes it only
  from its web form or from VsixPublisher, which this script runs.)
  Double-click Publish.cmd in the bundle (Downloads\Xora-Marketplace, created by every Release build), or run this
  script with -Vsix. The personal access token (scope Marketplace > Manage) is asked for the first time only: it is
  then kept encrypted for your Windows account (DPAPI) in %LOCALAPPDATA%\Xora\marketplace-token.xml. -Token or
  $env:VSMARKETPLACE_PAT override it; -ForgetToken deletes it.
.EXAMPLE
  Double-click "%USERPROFILE%\Downloads\Xora-Marketplace\Publish.cmd"
#>
param(
    [string] $Vsix,
    [string] $Token,
    [switch] $ForgetToken
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$tokenFile = Join-Path $env:LOCALAPPDATA 'Xora\marketplace-token.xml'
if ($ForgetToken) {
    Remove-Item $tokenFile -ErrorAction SilentlyContinue
    Write-Host 'The saved Marketplace token was deleted.'
    return
}

if (-not $Vsix) { $Vsix = Join-Path $here 'Xora.vsix' }
$manifest = Join-Path $here 'publishManifest.json'
foreach ($f in $Vsix, $manifest, (Join-Path $here 'overview.md')) {
    if (-not (Test-Path $f)) { throw "Missing $f. Run a Release build (build.ps1) first; it stages the bundle in Downloads\Xora-Marketplace." }
}

# VsixPublisher from the pinned NuGet package Microsoft.VSSDK.BuildTools, not Visual Studio's copy: 18.13.1091 refuses
# every upload with "VS30063: You are not authorized" (2026-12-30), 18.12.1606 publishes. Same pin as the workflow.
$vsixPublisherVersion = '18.12.1606'
$toolFolder = Join-Path $env:LOCALAPPDATA "Xora\vssdk-buildtools\$vsixPublisherVersion"
$publisher = Join-Path $toolFolder 'tools\vssdk\bin\VsixPublisher.exe'
if (-not (Test-Path $publisher)) {
    Write-Host "Downloading VsixPublisher (Microsoft.VSSDK.BuildTools $vsixPublisherVersion) from nuget.org..."
    $nupkg = Join-Path ([IO.Path]::GetTempPath()) "vssdk-buildtools-$vsixPublisherVersion.zip"
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/microsoft.vssdk.buildtools/$vsixPublisherVersion/microsoft.vssdk.buildtools.$vsixPublisherVersion.nupkg" -OutFile $nupkg -UseBasicParsing
    Expand-Archive $nupkg $toolFolder -Force
    Remove-Item $nupkg -ErrorAction SilentlyContinue
}
$signature = Get-AuthenticodeSignature $publisher
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') { throw "VsixPublisher.exe ($publisher) is not signed by Microsoft." }

$saved = $false
if (-not $Token) { $Token = $env:VSMARKETPLACE_PAT }
if (-not $Token -and (Test-Path $tokenFile)) {
    $secure = Import-Clixml $tokenFile
    $Token = [System.Net.NetworkCredential]::new('', $secure).Password
    $saved = $true
}
if (-not $Token) {
    # Read from the clipboard: pasting into a hidden console prompt is easy to get wrong (Ctrl+V types one character).
    Write-Host 'Copy your Marketplace token (scope Marketplace > Manage) so it is on the clipboard, then press Enter here.'
    [void](Read-Host)
    $Token = (Get-Clipboard -Raw).Trim()
    if ($Token.Length -lt 40 -or $Token -match '\s') { throw "The clipboard does not hold a token (it has $($Token.Length) characters). Copy the token and run Publish.cmd again." }
    Write-Host "Token read from the clipboard ($($Token.Length) characters)."
    $secure = ConvertTo-SecureString $Token -AsPlainText -Force
    $newToken = $secure
}

Write-Host "Publishing $Vsix with its overview and $(@((Get-Content $manifest -Raw | ConvertFrom-Json).assetFiles).Count) screenshots"
Push-Location $here   # overview.md and screenshots\ are relative to the manifest
try { & $publisher publish -payload (Resolve-Path $Vsix).Path -publishManifest $manifest -personalAccessToken $Token } finally { Pop-Location }
if ($LASTEXITCODE -ne 0) {
    if ($saved) { Write-Host 'The saved token was rejected; it has been deleted. Run Publish.cmd again and enter a new token.'; Remove-Item $tokenFile -ErrorAction SilentlyContinue }
    throw "VsixPublisher failed ($LASTEXITCODE)."
}
if ($newToken) { New-Item -ItemType Directory (Split-Path $tokenFile) -Force | Out-Null; $newToken | Export-Clixml $tokenFile }   # saved only after a successful publish
Write-Host 'Published. The listing can take a few minutes to update: https://marketplace.visualstudio.com/manage/publishers/HardikPatel523'
