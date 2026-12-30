<#
.SYNOPSIS
  Git pre-commit check: keeps the docs, the Marketplace screenshots and the version in step with the code.
.DESCRIPTION
  Run by .githooks\pre-commit (build.ps1 sets core.hooksPath to .githooks). Looks only at what is staged.
  1. Screenshots: when the pages under src\Xora.Visualization\web or the screenshot mocks change, renders the
     Marketplace screenshots 09-15 again (tools\marketplace\render-screenshots.ps1) and stages them.
     Screenshots 01-08 need Visual Studio with the Finance and Operations tools and stay manual.
  2. Docs: when product code under src\ changes, the same commit must change the docs: README.md, docs\*.md or
     docs\marketplace (overview.md, release-notes.txt, screenshots). Design notes in docs\design do not count.
  3. Version: the version in Directory.Build.props, AssemblyInfo.cs, the vsixmanifest, XoraPackage.cs and the README
     must agree, and release-notes.txt must have a section for it (pushing a new version to main publishes it).
  A commit with nothing for the docs to say (a refactor, a test-only fix) skips step 2 with XORA_SKIP_DOCS=1;
  XORA_SKIP_SCREENSHOTS=1 skips step 1. git commit --no-verify skips everything.
#>
$ErrorActionPreference = 'Stop'
$repo = (git rev-parse --show-toplevel).Trim()
Set-Location $repo

$staged = @(git diff --cached --name-only --diff-filter=ACMRD | Where-Object { $_ })
if ($staged.Count -eq 0) { exit 0 }
$problems = @()

# 1. Screenshots 09-15 follow the pages they show.
$shotSources = @($staged | Where-Object { $_ -like 'src/Xora.Visualization/web/*' -or $_ -match '^tools/marketplace/(mock-[^/]+\.js|drive-[^/]+\.js|render-screenshots\.ps1)$' })
if ($shotSources.Count -gt 0 -and $env:XORA_SKIP_SCREENSHOTS -ne '1') {
    Write-Host "Xora pre-commit: the pages changed ($($shotSources.Count) file(s)), rendering the Marketplace screenshots 09-15..."
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tools\marketplace\render-screenshots.ps1')
    if ($LASTEXITCODE -ne 0) {
        $problems += 'Rendering the Marketplace screenshots failed (see above). Fix it, or commit with XORA_SKIP_SCREENSHOTS=1 and render them later.'
    }
    else {
        git add -- 'docs/marketplace/screenshots/*.png'
        Write-Host 'Xora pre-commit: screenshots 09-15 rendered and staged.'
    }
}

# 2. Product code changes come with their docs.
$code = @($staged | Where-Object { $_ -like 'src/*' })
$docs = @($staged | Where-Object { $_ -eq 'README.md' -or $_ -match '^docs/[^/]+\.md$' -or $_ -like 'docs/marketplace/*' -or $_ -like 'docs/screenshots/*' })
if ($code.Count -gt 0 -and $docs.Count -eq 0 -and $env:XORA_SKIP_DOCS -ne '1') {
    $shown = ($code | Select-Object -First 8) -join "`n    "
    if ($code.Count -gt 8) { $shown += "`n    ... and $($code.Count - 8) more" }
    $problems += @"
Product code changed but no docs are staged:
    $shown
  Update what describes it and stage it with this commit:
    README.md, docs\UDE-MANAGER.md, docs\DEVELOPMENT.md,
    docs\marketplace\overview.md (the Marketplace page), docs\marketplace\release-notes.txt,
    docs\marketplace\screenshots (01-08 by hand; 09-15 render on their own).
  Nothing for the docs to say (refactor, internal fix)? Commit with XORA_SKIP_DOCS=1.
"@
}

# 3. One version everywhere, with release notes.
$versionFiles = 'Directory.Build.props', 'src/Xora.Vsix/Properties/AssemblyInfo.cs', 'src/Xora.Vsix/source.extension.vsixmanifest', 'src/Xora.Vsix/XoraPackage.cs', 'README.md', 'docs/marketplace/release-notes.txt'
if (@($staged | Where-Object { $versionFiles -contains $_ }).Count -gt 0) {
    function Get-StagedText([string] $path) { (git show ":$path" 2>$null) -join "`n" }
    function Find-Version([string] $path, [string] $pattern) {
        $m = [regex]::Match((Get-StagedText $path), $pattern)
        if ($m.Success) { $m.Groups[1].Value } else { '(not found)' }
    }
    $found = [ordered] @{
        'Directory.Build.props'    = Find-Version 'Directory.Build.props' '<Version>([0-9.]+)</Version>'
        'AssemblyInfo.cs'          = Find-Version 'src/Xora.Vsix/Properties/AssemblyInfo.cs' 'AssemblyVersion\("([0-9]+\.[0-9]+\.[0-9]+)\.0"\)'
        'source.extension.vsixmanifest' = Find-Version 'src/Xora.Vsix/source.extension.vsixmanifest' '<Identity [^>]*Version="([0-9.]+)"'
        'XoraPackage.cs'           = Find-Version 'src/Xora.Vsix/XoraPackage.cs' 'Version = "([0-9.]+)-preview"'
        'README.md'                = Find-Version 'README.md' 'Status: ([0-9.]+)-preview'
    }
    $versions = @($found.Values | Select-Object -Unique)
    if ($versions.Count -ne 1 -or $versions[0] -eq '(not found)') {
        $problems += "The version differs between files:`n" + (($found.GetEnumerator() | ForEach-Object { "    $($_.Key): $($_.Value)" }) -join "`n")
    }
    elseif (-not ((Get-StagedText 'docs/marketplace/release-notes.txt') -split "`n" | Where-Object { $_.Trim() -eq $versions[0] })) {
        $problems += "docs\marketplace\release-notes.txt has no section for $($versions[0])."
    }
}

if ($problems.Count -gt 0) {
    Write-Host ''
    Write-Host 'Xora pre-commit: commit stopped.' -ForegroundColor Red
    foreach ($p in $problems) { Write-Host ''; Write-Host "  $p" }
    Write-Host ''
    exit 1
}
exit 0
