<#
.SYNOPSIS
  Starts the Visual Studio experimental instance that has the deployed Xora build (default: VS 2026).
  The experimental instance uses its own profile ("Exp" hive), separate from your normal Visual Studio settings.
#>
param(
    [ValidateSet('2026', '2022')]
    [string] $VisualStudio = '2026'
)

foreach ($name in 'VisualStudioVersion', 'VSINSTALLDIR', 'VSCMD_VER', 'DevEnvDir', 'VCINSTALLDIR', 'VSSDK150INSTALL', 'VSSDKINSTALL') {
    Remove-Item "env:$name" -ErrorAction SilentlyContinue
}

$range = if ($VisualStudio -eq '2026') { '[18.0,19.0)' } else { '[17.0,18.0)' }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -version $range -products * -property installationPath | Select-Object -First 1
if (-not $vs) { throw "Visual Studio $VisualStudio was not found." }

Start-Process -FilePath (Join-Path $vs 'Common7\IDE\devenv.exe') -ArgumentList '/rootsuffix', 'Exp'
Write-Host "Started Visual Studio $VisualStudio experimental instance."
