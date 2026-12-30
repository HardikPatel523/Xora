<#
.SYNOPSIS
  Renders the Marketplace screenshots of the UDE Manager, Model Management and Trace Explorer pages (09-15) with sample data.
.DESCRIPTION
  Uses the real pages from src\Xora.Visualization\web with a mock Visual Studio host that answers them with sample
  data only (Microsoft's FleetManagement model names, Contoso and Fabrikam environments), in headless Microsoft Edge
  (or Chrome), at the size of the other Marketplace screenshots (2192 x 1079). Runs locally and in the
  marketplace GitHub workflow. Screenshots 01-08 (the main Xora window) need Visual Studio with the Finance and
  Operations tools and are taken by hand.
#>
param([string] $OutputFolder)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$web = Join-Path $repo 'src\Xora.Visualization\web'
if (-not $OutputFolder) { $OutputFolder = Join-Path $repo 'docs\marketplace\screenshots' }

$browser = @(
    "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
    "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe",
    "$env:ProgramFiles\Google\Chrome\Application\chrome.exe",
    "${env:ProgramFiles(x86)}\Google\Chrome\Application\chrome.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $browser) { throw 'Microsoft Edge or Google Chrome is needed to render the screenshots.' }

# A throwaway copy of the pages: same files, the content security policy removed, the mock host added.
$work = Join-Path ([IO.Path]::GetTempPath()) ('xora-shots-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory (Join-Path $work 'ude'), (Join-Path $work 'models') | Out-Null
try {
    Copy-Item (Join-Path $web 'ude\ude.js'), (Join-Path $web 'ude\ude.css') (Join-Path $work 'ude')
    Copy-Item (Join-Path $PSScriptRoot 'mock-ude.js') (Join-Path $work 'ude\mock.js')
    Copy-Item (Join-Path $PSScriptRoot 'drive-ude.js') (Join-Path $work 'ude\drive.js')
    $html = [IO.File]::ReadAllText((Join-Path $web 'ude\index.html'))
    $html = [regex]::Replace($html, '<meta http-equiv="Content-Security-Policy"[^>]*>', '')
    $html = $html.Replace('<script src="ude.js"></script>', '<script src="mock.js"></script><script src="ude.js"></script><script src="drive.js"></script>')
    [IO.File]::WriteAllText((Join-Path $work 'ude\index.html'), $html)

    Copy-Item (Join-Path $web 'models\models.js') (Join-Path $work 'models')
    Copy-Item (Join-Path $PSScriptRoot 'mock-models.js') (Join-Path $work 'models\mock.js')
    $html = [IO.File]::ReadAllText((Join-Path $web 'models\index.html'))
    $html = [regex]::Replace($html, '<meta http-equiv="Content-Security-Policy"[^>]*>', '')
    $html = $html.Replace('<script src="models.js"></script>', '<script src="mock.js"></script><script src="models.js"></script>')
    [IO.File]::WriteAllText((Join-Path $work 'models\index.html'), $html)

    # Trace Explorer: the main Xora page with a fictional trace (Contoso demo company, made-up values).
    New-Item -ItemType Directory (Join-Path $work 'main') | Out-Null
    Copy-Item (Join-Path $web '*') (Join-Path $work 'main') -Recurse -Exclude 'ude', 'models'
    Copy-Item (Join-Path $PSScriptRoot 'mock-trace.js') (Join-Path $work 'main\mock.js')
    $html = [IO.File]::ReadAllText((Join-Path $web 'index.html'))
    $html = [regex]::Replace($html, '<meta http-equiv="Content-Security-Policy"[^>]*>', '')
    $html = $html.Replace('<script src="trace.js"></script>', '<script src="mock.js"></script><script src="trace.js"></script>')
    [IO.File]::WriteAllText((Join-Path $work 'main\index.html'), $html)

    $shots = @(
        @('ude/index.html#workspace', '09-ude-manager-workspace.png'),
        @('ude/index.html#deploy,instpref', '10-ude-manager-deploy-installed-model.png'),
        @('ude/index.html#activity,running', '11-ude-manager-activity.png'),
        @('models/index.html', '12-model-management.png'),
        @('main/index.html#light-builder', '13-trace-explorer.png'),
        @('main/index.html#light-sql', '14-trace-explorer-sql-values.png'),
        @('main/index.html#light', '15-trace-explorer-inferred-values.png')
    )
    New-Item -ItemType Directory $OutputFolder -Force | Out-Null
    foreach ($s in $shots) {
        $profile = Join-Path $work ('profile-' + [guid]::NewGuid().ToString('N').Substring(0, 6))
        $target = Join-Path $OutputFolder $s[1]
        $url = 'file:///' + $work.Replace('\', '/') + '/' + $s[0]
        Start-Process $browser -ArgumentList '--headless=new', '--disable-gpu', '--hide-scrollbars', '--no-first-run', "--user-data-dir=$profile", '--window-size=1400,689', '--force-device-scale-factor=1.5657', '--virtual-time-budget=5000', "--screenshot=$target", $url -Wait
        if (-not (Test-Path $target) -or (Get-Item $target).Length -lt 20000) { throw "Rendering $($s[1]) failed." }
        Write-Host "Rendered $($s[1])"
    }
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
