<#
.SYNOPSIS
  Builds Xora, optionally deploys it to the experimental instance and runs the tests.
.DESCRIPTION
  Uses the newest installed Visual Studio with the extension-development workload (VS 2026 on the dev VM) unless
  -VisualStudio selects another one. -Deploy installs the build into THAT version's experimental hive
  (e.g. 18.0_xxxxExp for VS 2026). The VSIX itself targets VS 2022 and later regardless of the toolchain used.
  Developer-shell variables are cleared first so a prompt from one VS version cannot redirect another's MSBuild.
  Release builds copy the VSIX to %USERPROFILE%\Downloads\Xora.vsix (after the tests pass, with -Test) and stage the
  Marketplace bundle in Downloads\Xora-Marketplace (see docs\marketplace); -NoDownloadsCopy skips both.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Release -Test
  powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Debug -Deploy
  powershell -ExecutionPolicy Bypass -File .\build.ps1 -VisualStudio 2022
#>
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',
    [ValidateSet('latest', '2026', '2022')]
    [string] $VisualStudio = 'latest',
    [switch] $Test,
    [switch] $Deploy,
    [switch] $NoDownloadsCopy
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

# The pre-commit check (docs, Marketplace screenshots, version) lives in .githooks: turn it on for this clone.
if ((Test-Path (Join-Path $PSScriptRoot '.git')) -and (Get-Command git -ErrorAction SilentlyContinue)) {
    if ((git config --get core.hooksPath) -ne '.githooks') { git config core.hooksPath .githooks }
}

foreach ($name in 'VisualStudioVersion', 'VSINSTALLDIR', 'VSCMD_VER', 'DevEnvDir', 'VCINSTALLDIR', 'VSSDK150INSTALL', 'VSSDKINSTALL', 'MSBuildLoadMicrosoftTargetsReadOnly', 'MSBuildExtensionsPath') {
    Remove-Item "env:$name" -ErrorAction SilentlyContinue
}

# Marketplace limits, checked before building so a listing is never cut or rejected.
[xml] $vsixManifest = Get-Content (Join-Path $PSScriptRoot 'src\Xora.Vsix\source.extension.vsixmanifest') -Raw -Encoding UTF8
$meta = $vsixManifest.PackageManifest.Metadata
$description = $meta.Description.'#text'
if (-not $description) { $description = [string] $meta.Description }
$tags = @(([string] $meta.Tags).Split(';') | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$limits = @()
if ($description.Length -gt 200) { $limits += "Description is $($description.Length) characters (Marketplace shows 200)" }
if ($tags.Count -gt 10) { $limits += "$($tags.Count) tags (max 10)" }
if (([string] $meta.Tags).Contains(',')) { $limits += 'Tags must be separated by '';'', not '','' (VsixPublisher reads a comma list as one tag)' }
$long = @($tags | Where-Object { $_.Length -gt 50 }); if ($long) { $limits += 'tags longer than 50 characters: ' + ($long -join ', ') }
if (([string] $meta.DisplayName).Length -gt 100) { $limits += "DisplayName is over 100 characters" }
if ($limits) { throw "source.extension.vsixmanifest exceeds Marketplace limits: $($limits -join '; ')" }
Write-Host "Marketplace metadata OK: description $($description.Length)/200, $($tags.Count)/10 tags"

$range = switch ($VisualStudio) { '2026' { '[18.0,19.0)' } '2022' { '[17.0,18.0)' } default { '[17.0,)' } }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -version $range -products * -requires Microsoft.VisualStudio.Component.VSSDK -property installationPath | Select-Object -First 1
if (-not $vs) { throw "Visual Studio $VisualStudio with the 'Visual Studio extension development' workload was not found." }
$msbuild = Join-Path $vs 'MSBuild\Current\Bin\amd64\MSBuild.exe'
Write-Host "Using $vs"

& $msbuild Xora.sln /restore "/p:Configuration=$Configuration" "/p:DeployExtension=$($Deploy.IsPresent)" /m /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }

$vsix = Join-Path $PSScriptRoot "src\Xora.Vsix\bin\$Configuration\Xora.vsix"
if (Test-Path $vsix) {
    # An incremental build can keep a stale generated extension.vsixmanifest (old version) in obj\. Refuse such a VSIX.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($vsix)
    try {
        $reader = New-Object IO.StreamReader(($zip.Entries | Where-Object FullName -eq 'extension.vsixmanifest').Open())
        $built = ([regex]::Match($reader.ReadToEnd(), '<Identity[^>]*\sVersion="([^"]+)"')).Groups[1].Value
        $reader.Close()
    } finally { $zip.Dispose() }
    $expected = [string] $meta.Identity.Version
    if ($built -ne $expected) {
        throw "The VSIX says version $built but source.extension.vsixmanifest says $expected. Clean (delete src\Xora.Vsix\obj\$Configuration and bin\$Configuration) and build again."
    }
    Write-Host "VSIX: $vsix (version $built)"
}

if ($Test) {
    & dotnet test tests\Xora.Tests\Xora.Tests.csproj --no-build -c $Configuration --logger 'console;verbosity=normal'
    if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)." }
}

# Release builds replace Downloads\Xora.vsix (after the tests passed, when -Test is given), so the latest
# installable build is always in one place. -NoDownloadsCopy skips this.
if ($Configuration -eq 'Release' -and -not $NoDownloadsCopy -and (Test-Path $vsix)) {
    $downloads = Join-Path $env:USERPROFILE 'Downloads'
    if (Test-Path $downloads) {
        Copy-Item $vsix (Join-Path $downloads 'Xora.vsix') -Force
        Write-Host "Copied to $(Join-Path $downloads 'Xora.vsix')"

        # Marketplace bundle: VSIX + publishManifest.json + overview.md + screenshots + publish script, so one
        # run of publish-marketplace.ps1 publishes the whole listing. Rebuilt from scratch every time.
        $bundle = Join-Path $downloads 'Xora-Marketplace'
        # Emptied rather than deleted: a Publish window still open in the folder would block deleting the folder itself.
        New-Item -ItemType Directory $bundle -Force | Out-Null
        Get-ChildItem $bundle -Force | Remove-Item -Recurse -Force
        $market = Join-Path $PSScriptRoot 'docs\marketplace'
        Copy-Item $vsix, (Join-Path $market 'publishManifest.json'), (Join-Path $market 'overview.md'), (Join-Path $PSScriptRoot 'tools\publish-marketplace.ps1'), (Join-Path $PSScriptRoot 'tools\get-vsixpublisher.ps1') $bundle
        New-Item -ItemType Directory (Join-Path $bundle 'screenshots') | Out-Null
        Copy-Item (Join-Path $market 'screenshots\*.png') (Join-Path $bundle 'screenshots')
        $assets = (Get-Content (Join-Path $market 'publishManifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json).assetFiles
        $missing = @($assets | Where-Object { -not (Test-Path (Join-Path $bundle $_.pathOnDisk)) } | ForEach-Object { $_.pathOnDisk })
        if ($missing) { throw "publishManifest.json lists missing screenshots: $($missing -join ', ')" }
        # Every overview image must be published as an asset, or the listing shows a broken image.
        $images = [regex]::Matches((Get-Content (Join-Path $market 'overview.md') -Raw -Encoding UTF8), '!\[[^\]]*\]\(([^)]+)\)') | ForEach-Object { $_.Groups[1].Value }
        $unlisted = @($images | Where-Object { $assets.targetPath -notcontains $_ })
        if ($unlisted) { throw "overview.md shows images that publishManifest.json does not publish: $($unlisted -join ', ')" }
        # Double-click to publish (asks for the Marketplace token the first time only).
        Set-Content (Join-Path $bundle 'Publish.cmd') -Encoding ASCII -Value "@echo off`r`npowershell.exe -NoProfile -ExecutionPolicy Bypass -File `"%~dp0publish-marketplace.ps1`" %*`r`necho.`r`npause"
        Write-Host "Marketplace bundle: $bundle (double-click Publish.cmd)"
    }
}
