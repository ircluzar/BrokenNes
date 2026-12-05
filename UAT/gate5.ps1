<#
.SYNOPSIS
  The 5-minute gate: the smallest set of golden cases (plus x86 self-checks) that kills every planted bug the full suite kills.

.DESCRIPTION
  RIG-GATE Stage B (docs/projects/cognitive-climb/rig-gate-stage-b.md). UAT/gate5.json lists the cases; tools/coggate/matrix.py picks them
  from the mutation kill matrix (a greedy cover) and rewrites that file. This script:
    1. builds the Workshop of THIS tree into a scratch folder (never the copy the user runs); -Exe skips the build,
    2. runs the gate cases with UAT/run-parallel.ps1 (verdicts are run-suite.ps1's own),
    3. runs the x86 self-checks the gate names (the battery's pass rule),
    4. prints one verdict line and exits 0 (green) or 1.
  It is a fast first net, not the full suite: a green gate means "none of the planted bug classes", the battery is still the merge check.
  Heavy on the dev PC for a few minutes: it holds one C:\BrokenNes-work\heavylock.sh slot unless BROKENNES_HEAVYSLOT says the caller has one.

.EXAMPLE
  powershell -NoProfile -File UAT\gate5.ps1
  powershell -NoProfile -File UAT\gate5.ps1 -Exe C:\some\build\BrokenNes.Workshop.exe -Jobs 4 -Json out\gate5.json
#>
param(
    [string] $Exe,
    [int]    $Jobs = [Math]::Max(2, [Math]::Min(6, [Environment]::ProcessorCount - 2)),
    [string] $Json,
    [string] $Gate,
    [string] $WorkDir
)
$ErrorActionPreference = 'Stop'
$UatRoot = $PSScriptRoot
$Repo = Split-Path -Parent $UatRoot
if (-not $Gate) { $Gate = Join-Path $UatRoot 'gate5.json' }
$t0 = Get-Date
$g = Get-Content -LiteralPath $Gate -Raw | ConvertFrom-Json
$want = @($g.cases)
$x86 = @(); if ($g.PSObject.Properties['x86'] -and $g.x86) { $x86 = @($g.x86) }
$sc = @(); if ($g.PSObject.Properties['selfchecks'] -and $g.selfchecks) { $sc = @($g.selfchecks) }   # RIG-GATE t104: Workshop self-checks pinned in tools/coggate/selfchecks.json

$heavySlot = $null; $heavyTok = $null
if (-not $env:BROKENNES_HEAVYSLOT) {
    $lockSh = 'C:/BrokenNes-work/heavylock.sh'
    if (Test-Path $lockSh) {
        while ($true) {
            $c = & sh $lockSh claim "gate5.ps1 pid $PID" 2>$null
            if ($LASTEXITCODE -eq 0 -and "$c" -match '^(slot\d+) (\S+)') { $heavySlot = $Matches[1]; $heavyTok = $Matches[2]; break }
            Write-Host 'gate5: all heavy slots taken, waiting...' -ForegroundColor Yellow; Start-Sleep 20
        }
        $env:BROKENNES_HEAVYSLOT = $heavySlot
    }
}
try {
    if (-not $WorkDir) { $WorkDir = Join-Path ([System.IO.Path]::GetTempPath()) ('bn-gate5-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)) }
    New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null

    # ---- 1. build (scratch output)
    if (-not $Exe) {
        $build = Join-Path $(if ($env:BROKENNES_WORK) { $env:BROKENNES_WORK } else { 'C:\BrokenNes-work' }) 'gate5-build'
        $Exe = Join-Path $build 'bin\BrokenNes.Workshop\release\BrokenNes.Workshop.exe'
        Write-Host "gate5: building into $build" -ForegroundColor White
        $errs = & dotnet build (Join-Path $Repo 'Workshop') -c Release --artifacts-path $build -nologo -v q 2>&1 | Select-String -Pattern ' error '
        $rc = $LASTEXITCODE
        $errs | Select-Object -First 5 | ForEach-Object { Write-Host $_ -ForegroundColor Red }
        if ($rc -ne 0 -or -not (Test-Path $Exe)) { Write-Host "GATE5 FAIL: the Workshop does not build (dotnet exit $rc)" -ForegroundColor Red; exit 1 }
    }
    if (-not (Test-Path -LiteralPath $Exe)) { Write-Host "GATE5 FAIL: no Workshop at $Exe" -ForegroundColor Red; exit 1 }

    # ---- 2. the gate's golden cases: copies of the manifests holding only those cases
    $cases = Join-Path $WorkDir 'cases'; New-Item -ItemType Directory -Force -Path $cases | Out-Null
    $found = @{}
    foreach ($mf in Get-ChildItem -LiteralPath (Join-Path $UatRoot 'cases') -Filter '*.json' -File | Sort-Object Name) {
        $doc = Get-Content -LiteralPath $mf.FullName -Raw | ConvertFrom-Json
        $mine = @($doc.cases | Where-Object { $want -contains [string]$_.id })
        if ($mine.Count -eq 0) { continue }
        foreach ($c in $mine) { $found[[string]$c.id] = $true }
        $doc.cases = $mine
        ($doc | ConvertTo-Json -Depth 30) | Set-Content -LiteralPath (Join-Path $cases $mf.Name) -Encoding UTF8
    }
    $lost = @($want | Where-Object { -not $found.ContainsKey($_) })
    $fail = 0; $pass = 0; $skip = 0; $bad = @()
    if ($lost.Count -gt 0) { $fail += $lost.Count; $bad += ($lost | ForEach-Object { "$_ (named by gate5.json, not in UAT/cases: remake the gate)" }) }
    if ($found.Count -gt 0) {
        $sj = Join-Path $WorkDir 'suite.json'
        & powershell -NoProfile -File (Join-Path $UatRoot 'run-parallel.ps1') -Exe $Exe -Jobs $Jobs -CasesDir $cases -Json $sj -WorkDir (Join-Path $WorkDir 'shards') | Select-Object -Last 2 | ForEach-Object { Write-Host $_ }
        if (-not (Test-Path $sj)) { $fail++; $bad += 'the suite wrote no result' }
        else {
            $s = Get-Content -LiteralPath $sj -Raw | ConvertFrom-Json
            $pass += [int]$s.totals.pass; $fail += [int]$s.totals.fail; $skip += [int]$s.totals.skip
            $bad += @($s.cases | Where-Object { $_.status -eq 'FAIL' } | ForEach-Object { "$($_.id): $($_.note)" })
            # a gate case that does not run proves nothing: a skip fails the gate (the ROM store is the fix, not the skip)
            $bad += @($s.cases | Where-Object { $_.status -eq 'SKIP' } | ForEach-Object { "$($_.id): SKIPPED $($_.note)" })
        }
    }

    # ---- 3. x86 self-checks (pass rule of UAT/battery.ps1 4b)
    if ($x86.Count -gt 0) {
        $xd = Join-Path $WorkDir 'x86'; New-Item -ItemType Directory -Force -Path $xd | Out-Null
        $procs = foreach ($k in $x86) {
            $xa = @("--$k"); if ($k -eq 'x86cpu') { $xa += @('--vec', (Join-Path $Repo 'tools\x86-cpu\cpuvec.bin')) }
            $p = Start-Process -FilePath $Exe -ArgumentList $xa -NoNewWindow -PassThru -RedirectStandardOutput (Join-Path $xd "$k.txt") -RedirectStandardError (Join-Path $xd "$k.err.txt")
            $null = $p.Handle; [pscustomobject]@{ k = $k; p = $p }
        }
        foreach ($x in $procs) { if (-not $x.p.WaitForExit(240000)) { try { $x.p.Kill() } catch { } } }
        foreach ($x in $procs) {
            $txt = @(Get-Content (Join-Path $xd "$($x.k).txt") -ErrorAction SilentlyContinue)
            $last = ($txt | Where-Object { $_ -match '\S' } | Select-Object -Last 1)
            $isBad = (-not $x.p.HasExited) -or ($x.p.ExitCode -ne 0) -or (@($txt -cmatch 'FAILED|CRASH|NOT EXACT').Count -gt 0) -or ($last -match '[1-9]\d* flagged')
            if ($isBad) { $fail++; $bad += "x86 $($x.k): $last" } else { $pass++ }
        }
    }

    # ---- 3b. Workshop self-checks (test ROMs / vectors on this PC; output pinned in tools/coggate/selfchecks.json)
    if ($sc.Count -gt 0) {
        $out = & python -I (Join-Path $Repo 'tools\coggate\selfcheck.py') --gate $Exe ($sc -join ',') 2>&1
        foreach ($l in $out) { $t = [string]$l; if ($t -match '^PASS ') { $pass++ } elseif ($t -match '^FAIL ') { $fail++; $bad += $t } }
        if (@($out | Where-Object { [string]$_ -match '^(PASS|FAIL) ' }).Count -ne $sc.Count) { $fail++; $bad += "self-checks: $(($out | Select-Object -Last 2) -join ' / ')" }
    }

    # ---- 4. verdict
    $secs = ((Get-Date) - $t0).TotalSeconds
    $ok = ($fail -eq 0 -and $skip -eq 0 -and $pass -gt 0)
    foreach ($b in $bad) { Write-Host "  $b" -ForegroundColor Red }
    $line = "GATE5 {0}: {1} pass, {2} fail, {3} skip of {4} checks in {5:0} s ({6} runners)" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $pass, $fail, $skip, ($want.Count + $x86.Count + $sc.Count), $secs, $Jobs
    Write-Host $line -ForegroundColor $(if ($ok) { 'Green' } else { 'Red' })
    if ($Json) {
        $d = Split-Path -Parent $Json; if ($d) { New-Item -ItemType Directory -Force -Path $d | Out-Null }
        ([ordered]@{ ok = $ok; pass = $pass; fail = $fail; skip = $skip; seconds = [Math]::Round($secs, 1); runners = $Jobs; exe = $Exe; failures = $bad } | ConvertTo-Json -Depth 4) | Set-Content -LiteralPath $Json -Encoding UTF8
    }
    if ($ok) { exit 0 } else { exit 1 }
} finally {
    if ($heavySlot) { & sh C:/BrokenNes-work/heavylock.sh release $heavySlot $heavyTok | Out-Null; Remove-Item Env:BROKENNES_HEAVYSLOT -ErrorAction SilentlyContinue }
}
