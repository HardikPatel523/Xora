<#
.SYNOPSIS
  Returns the path of a working VsixPublisher.exe: Microsoft.VSSDK.BuildTools 18.12.1606 from nuget.org, signed by
  Microsoft, with the assembly binding redirects its package is missing.

.DESCRIPTION
  Used by the Marketplace workflow and by publish-marketplace.ps1, so both publish with the same tool.

  - Not Visual Studio's copy: VsixPublisher 18.13.1091 (Visual Studio 18.13, also on the GitHub runner image) refuses
    every upload with "VS30063: You are not authorized to access https://marketplace.visualstudio.com", with valid
    tokens (2026-12-30; madskristensen/publish-marketplace issue 4). 18.12 accepts the same token.
  - The 18.12.1606 package ships Microsoft.Identity.Client 4.87 and Azure.Identity 1.21 in tools\vssdk\bin\lib, but
    VsixPublisher.exe references Microsoft.Identity.Client 4.85.2 and its .config has no redirect, so it fails with
    "VsixPub0031 ... Could not load file or assembly 'Microsoft.Identity.Client, Version=4.85.2.0'". This script adds
    redirects to the shipped versions of the Microsoft.Identity.* and Azure.* assemblies (the .config is not signed;
    the executable stays Microsoft's, checked by its Authenticode signature).

  Raise $Version only after a version has published.
#>
param(
    [string] $Version = '18.12.1606',
    [string] $Folder = (Join-Path $env:LOCALAPPDATA "Xora\vssdk-buildtools\$Version")
)
$ErrorActionPreference = 'Stop'

$bin = Join-Path $Folder 'tools\vssdk\bin'
$publisher = Join-Path $bin 'VsixPublisher.exe'
if (-not (Test-Path $publisher)) {
    $nupkg = Join-Path ([IO.Path]::GetTempPath()) "vssdk-buildtools-$Version.zip"
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/microsoft.vssdk.buildtools/$Version/microsoft.vssdk.buildtools.$Version.nupkg" -OutFile $nupkg -UseBasicParsing
    Expand-Archive $nupkg $Folder -Force
    Remove-Item $nupkg -ErrorAction SilentlyContinue
}

$signature = Get-AuthenticodeSignature $publisher
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
    throw "VsixPublisher.exe ($publisher) is not signed by Microsoft."
}

# Binding redirects to the assemblies the package ships (idempotent).
$configPath = "$publisher.config"
[xml] $config = Get-Content $configPath -Raw
$ns = 'urn:schemas-microsoft-com:asm.v1'
$binding = $config.configuration.runtime.ChildNodes | Where-Object { $_.LocalName -eq 'assemblyBinding' } | Select-Object -First 1
if (-not $binding) { throw "$configPath has no assemblyBinding section." }
$changed = $false
foreach ($dll in Get-ChildItem (Join-Path $bin 'lib') -Filter *.dll | Where-Object { $_.BaseName -like 'Microsoft.Identity.*' -or $_.BaseName -like 'Azure.*' }) {
    $name = [Reflection.AssemblyName]::GetAssemblyName($dll.FullName)
    $token = ($name.GetPublicKeyToken() | ForEach-Object { $_.ToString('x2') }) -join ''
    if (-not $token) { continue }
    $exists = $binding.ChildNodes | Where-Object { $_.LocalName -eq 'dependentAssembly' } |
        Where-Object { $_.ChildNodes | Where-Object { $_.LocalName -eq 'assemblyIdentity' -and $_.GetAttribute('name') -eq $name.Name } }
    if ($exists) { continue }
    $dependent = $config.CreateElement('dependentAssembly', $ns)
    $identity = $config.CreateElement('assemblyIdentity', $ns)
    $identity.SetAttribute('name', $name.Name); $identity.SetAttribute('publicKeyToken', $token); $identity.SetAttribute('culture', 'neutral')
    $redirect = $config.CreateElement('bindingRedirect', $ns)
    $redirect.SetAttribute('oldVersion', "0.0.0.0-$($name.Version)"); $redirect.SetAttribute('newVersion', "$($name.Version)")
    [void] $dependent.AppendChild($identity); [void] $dependent.AppendChild($redirect); [void] $binding.AppendChild($dependent)
    $changed = $true
}
if ($changed) { $config.Save($configPath) }

Write-Host "Using VsixPublisher $((Get-Item $publisher).VersionInfo.FileVersion) from Microsoft.VSSDK.BuildTools $Version"
$publisher
