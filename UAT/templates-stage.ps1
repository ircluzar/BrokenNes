<#
.SYNOPSIS
  Console templates stage (SNES_Album_dev docs/console-templates-plan.md phase 6): the template songs in BrokenDev/tools/music/flp/songs/Templates against goldens.json.
.DESCRIPTION
  1. FruityHost flp-test --only templates: every <song>.<console>.flp (11 songs x nes, gb, gbc, gg, sms, md, dos, snes VRUN songs) through its console's back end, twice
     (byte-identical), sha256 + fence = goldens.json 'exports'; plus the deliberate bug (the reader drops each pattern's last note) that must be caught. No toolchain.
  2. Toolchain rows (goldens.json 'toolchain'): one real game build per console that needs a compiler, sha256 = golden:
       md   build-supervrun-mt.ps1 -Engine md -Sgdk <SGDK 2.11>   (SGDK: $env:SGDK_HOME, else C:/BrokenNes-work/toolchains/sgdk/2.11/sgdk)
       dos  build-vaults-adlib.ps1 -Engine dos                    (Open Watcom: C:/BrokenNes-tools/dos/open-watcom)
     A missing toolchain (or game repo) = SKIP with the reason, never a pass and never a failure.
  Writes <Out>/templates.txt; prints one summary line "templates: P pass, F fail, S skip" and exits 1 on any failure.
.EXAMPLE
  pwsh -NoProfile -File UAT/templates-stage.ps1 -Out C:/BrokenNes-work/tmpl_stage
#>
param(
    [string]$Out = (Join-Path $(if ($env:BROKENNES_WORK) { $env:BROKENNES_WORK } else { 'C:\BrokenNes-work' }) ('templates-stage\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))),
    [string]$FruityHost = '',
    [switch]$NoToolchain
)
$ErrorActionPreference = 'Stop'
$Repo = Split-Path -Parent $PSScriptRoot
$Projects = Split-Path -Parent $Repo
New-Item -ItemType Directory -Force -Path $Out | Out-Null
$log = Join-Path $Out 'templates.txt'
$rows = New-Object System.Collections.Generic.List[string]
function Row($s) { $rows.Add($s); Write-Host $s }
$tdir = Join-Path $Repo 'BrokenDev\tools\music\flp\songs\Templates'
$gold = Get-Content (Join-Path $tdir 'goldens.json') -Raw | ConvertFrom-Json

if (-not $FruityHost) {
    $a = Join-Path $Out 'build'
    & dotnet build (Join-Path $Repo 'Plugin\BrokenNes.FruityHost\BrokenNes.FruityHost.csproj') -c Release --artifacts-path $a --disable-build-servers 2>&1 | Select-String ' error ' | ForEach-Object { Write-Host $_ -ForegroundColor Red }
    if ($LASTEXITCODE -ne 0) { Row "FAIL build: FruityHost did not build"; $rows | Set-Content $log; Write-Host 'templates: 0 pass, 1 fail, 0 skip'; exit 1 }
    $FruityHost = Join-Path $a 'bin\BrokenNes.FruityHost\release\BrokenNes.FruityHost.exe'
}

# 1. in-process exports + the deliberate bug
$t = & $FruityHost flp-test --only templates 2>&1 | ForEach-Object { "$_" }
$t | Set-Content (Join-Path $Out 'flp-test.txt')
$pl = $t | Where-Object { $_ -match '^(PASS|FAIL|NOT RUN) templates' } | Select-Object -First 1
$cnt = ($t | Where-Object { $_ -match 'template exports' } | Select-Object -First 1)
$plIn = if ($pl -match '\(([^)]*)\)') { $Matches[1] } else { '' }
$cntT = if ($cnt) { $cnt.Trim() } else { '' }
if ($pl -like 'PASS*') { Row ("PASS exports: " + $plIn + "; " + $cntT) }
else { Row "FAIL exports: $pl"; $t | Where-Object { $_ -match 'FAIL:' } | Select-Object -First 8 | ForEach-Object { Row "    $($_.Trim())" } }
$mut = $t | Where-Object { $_ -match '^\s+(caught|MISSED|NOT RUN): ' }
foreach ($m in $mut) { if ($m -match '^\s+caught') { $mt = $m.Trim(); Row ("PASS mutant " + $mt.Substring(0, [Math]::Min(110, $mt.Length))) } else { Row "FAIL mutant: $($m.Trim())" } }
if (-not $mut) { Row "FAIL mutant: flp-test ran no deliberate bug for templates" }

# 2. toolchain rows
function Sha($f) { (Get-FileHash -Algorithm SHA256 $f).Hash.ToLowerInvariant() }
if ($NoToolchain) { Row "SKIP toolchain rows: -NoToolchain" }
else {
    $g = $gold.toolchain.md
    $sgdk = if ($env:SGDK_HOME) { $env:SGDK_HOME } else { 'C:\BrokenNes-work\toolchains\sgdk\2.11\sgdk' }
    $mdTree = Join-Path $Projects 'SuperVRUN_MD_dev'
    if (-not (Test-Path (Join-Path $sgdk 'bin\make.exe'))) { Row "SKIP md toolchain: no SGDK 2.11 at $sgdk (set SGDK_HOME)" }
    elseif (-not (Test-Path $mdTree)) { Row "SKIP md toolchain: no SuperVRUN_MD_dev beside the repository" }
    else {
        $flp = Join-Path $tdir "$($g.song)\$($g.song).md.flp"; $o = Join-Path $Out 'md'; $w = Join-Path $Out 'md_work'
        $env:MNES_SF2 = Join-Path $Repo 'Windows\Data\MNES.sf2'
        & pwsh -NoProfile -File (Join-Path $Repo 'BrokenDev\tools\music\flp\musictest\build-supervrun-mt.ps1') -Engine md -Flp $flp -Out $o -Work $w -FruityHost $FruityHost -Projects $Projects -Sgdk $sgdk *> (Join-Path $Out 'md-build.txt')
        $rom = Join-Path $o "$($g.song)_md.supervrun-md-mt.bin"
        if (-not (Test-Path $rom)) { Row "FAIL md toolchain: no ROM (see md-build.txt)" }
        elseif ((Sha $rom) -eq $g.sha256) { Row "PASS md toolchain: $($g.song) ROM sha256 $($g.sha256.Substring(0,12)) = golden" }
        else { Row "FAIL md toolchain: $($g.song) ROM sha256 $((Sha $rom).Substring(0,12)) != golden $($g.sha256.Substring(0,12))" }
    }
    $g = $gold.toolchain.dos
    $wat = 'C:\BrokenNes-tools\dos\open-watcom'
    if (-not (Test-Path $wat)) { Row "SKIP dos toolchain: no Open Watcom at $wat" }
    elseif (-not (Test-Path (Join-Path $Projects 'VRUN_VOC_DOS_dev'))) { Row "SKIP dos toolchain: no VRUN_VOC_DOS_dev beside the repository" }
    else {
        $flp = Join-Path $tdir "$($g.song)\$($g.song).dos.flp"; $o = Join-Path $Out 'dos'; $w = Join-Path $Out 'dos_work'
        & pwsh -NoProfile -File (Join-Path $Repo 'BrokenDev\tools\music\flp\build-vaults-adlib.ps1') -Flp $flp -Engine dos -Out $o -Work $w -FruityHost $FruityHost -Projects $Projects *> (Join-Path $Out 'dos-build.txt')
        $exe = Join-Path $o "$($g.song)_dos.vaults-dos.exe"
        if (-not (Test-Path $exe)) { Row "FAIL dos toolchain: no exe (see dos-build.txt)" }
        elseif ((Sha $exe) -eq $g.sha256) { Row "PASS dos toolchain: $($g.song) exe sha256 $($g.sha256.Substring(0,12)) = golden" }
        else { Row "FAIL dos toolchain: $($g.song) exe sha256 $((Sha $exe).Substring(0,12)) != golden $($g.sha256.Substring(0,12))" }
    }
}
$p = @($rows | Where-Object { $_ -like 'PASS*' }).Count; $f = @($rows | Where-Object { $_ -like 'FAIL*' }).Count; $s = @($rows | Where-Object { $_ -like 'SKIP*' }).Count
$rows | Set-Content $log
Write-Host "templates: $p pass, $f fail, $s skip"
if ($f -gt 0) { exit 1 } else { exit 0 }
