<#
.SYNOPSIS
  Builds Xora, optionally deploys it to the experimental instance and runs the tests.
.DESCRIPTION
  Uses the newest installed Visual Studio with the extension-development workload (VS 2026 on the dev VM) unless
  -VisualStudio selects another one. -Deploy installs the build into THAT version's experimental hive
  (e.g. 18.0_xxxxExp for VS 2026). The VSIX itself targets VS 2022 and later regardless of the toolchain used.
  Developer-shell variables are cleared first so a prompt from one VS version cannot redirect another's MSBuild.
  Release builds copy the VSIX to %USERPROFILE%\Downloads\Xora.vsix (after the tests pass, with -Test); -NoDownloadsCopy skips it.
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

foreach ($name in 'VisualStudioVersion', 'VSINSTALLDIR', 'VSCMD_VER', 'DevEnvDir', 'VCINSTALLDIR', 'VSSDK150INSTALL', 'VSSDKINSTALL', 'MSBuildLoadMicrosoftTargetsReadOnly', 'MSBuildExtensionsPath') {
    Remove-Item "env:$name" -ErrorAction SilentlyContinue
}

$range = switch ($VisualStudio) { '2026' { '[18.0,19.0)' } '2022' { '[17.0,18.0)' } default { '[17.0,)' } }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -version $range -products * -requires Microsoft.VisualStudio.Component.VSSDK -property installationPath | Select-Object -First 1
if (-not $vs) { throw "Visual Studio $VisualStudio with the 'Visual Studio extension development' workload was not found." }
$msbuild = Join-Path $vs 'MSBuild\Current\Bin\amd64\MSBuild.exe'
Write-Host "Using $vs"

& $msbuild Xora.sln /restore "/p:Configuration=$Configuration" "/p:DeployExtension=$($Deploy.IsPresent)" /m /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }

$vsix = Join-Path $PSScriptRoot "src\Xora.Vsix\bin\$Configuration\Xora.vsix"
if (Test-Path $vsix) { Write-Host "VSIX: $vsix" }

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
    }
}
