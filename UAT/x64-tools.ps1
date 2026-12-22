<#
.SYNOPSIS
  Gate for the x64 backend's test tools: builds tools/x64rt, tools/x64memtest and tools/x64str and runs the runtime self-test.

.DESCRIPTION
  x64 megasprint, lane C1-core. On the wave 2 join tools/x64rt no longer built (15 errors) and nobody saw it, because no gate built it.
  This script is called at the end of run-parallel.ps1 (a full run, no -Filter) and by battery.ps1's pc block, and can be run alone:
    1. dotnet build of the three tool projects (a build error = FAIL);
    2. x64rt alone (the runtime file compiled with the shim, no emulator): every check must pass;
    3. with -Dll <BrokenNes.Workshop.dll>: x64rt inside that build ("- <dll> quick"): every check must pass, and at least -MinChecks ran.
  It runs native code for a few seconds and times nothing. No dotnet SDK on the PATH = SKIP, said loudly (exit 0, the line says SKIP).
  Exit code: 0 = pass or skip, 1 = fail. The last line is always "x64 tools: PASS|FAIL|SKIP ...".

.EXAMPLE
  powershell -NoProfile -File UAT\x64-tools.ps1 -Dll <folder>\BrokenNes.Workshop.dll
#>
param(
    [string] $Dll,
    [string] $Dotnet = 'dotnet',
    [string] $Out,
    [int]    $MinChecks = 223
)
$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
if (-not $Out) { $Out = Join-Path ([System.IO.Path]::GetTempPath()) ("bn-x64tools-" + [Guid]::NewGuid().ToString('N').Substring(0, 8)) }
New-Item -ItemType Directory -Force -Path $Out | Out-Null
if (-not (Get-Command $Dotnet -ErrorAction SilentlyContinue)) { Write-Host "x64 tools: SKIP (no dotnet SDK found as '$Dotnet': the tools were NOT built and NOT run)" -ForegroundColor Yellow; exit 0 }
$bad = @(); $said = @()
foreach ($t in 'x64rt', 'x64memtest', 'x64str') {
    $log = Join-Path $Out "build_$t.log"
    & $Dotnet build (Join-Path $repo "tools\$t\$t.csproj") -c Release -o (Join-Path $Out $t) -nologo -v q *> $log
    if ($LASTEXITCODE -ne 0) { $n = @(Select-String -Path $log -Pattern 'error CS' | ForEach-Object { $_.Line } | Sort-Object -Unique).Count; $bad += "build of tools/$t failed ($n errors, $log)" } else { $said += "$t built" }
}
function Selftest($label, $argl) {
    $log = Join-Path $Out "$label.txt"
    $saved = @{}; foreach ($k in @(Get-ChildItem env: | Where-Object { $_.Name -like 'X86_*' })) { $saved[$k.Name] = $k.Value; Remove-Item "env:$($k.Name)" }   # (the tests expect a clean X86_* environment)
    try { & $Dotnet @argl *> $log; $rc = $LASTEXITCODE } finally { foreach ($k in $saved.Keys) { Set-Item "env:$k" $saved[$k] } }
    $last = Get-Content $log | Where-Object { $_ -match '^X64SELFTEST pass=(\d+) fail=(\d+)' } | Select-Object -Last 1
    if ($last -match 'pass=(\d+) fail=(\d+)') { $p = [int]$Matches[1]; $f = [int]$Matches[2] } else { $p = 0; $f = -1 }
    return [pscustomobject]@{ Label = $label; Rc = $rc; Pass = $p; Fail = $f; Log = $log }
}
if ($bad.Count -eq 0) {
    $x = Join-Path $Out 'x64rt\x64rt.dll'
    $a = Selftest 'x64rt_alone' @($x, 'quick')
    if ($a.Rc -ne 0 -or $a.Fail -ne 0 -or $a.Pass -lt 100) { $bad += "x64rt alone: pass=$($a.Pass) fail=$($a.Fail) rc=$($a.Rc) ($($a.Log))" } else { $said += "alone $($a.Pass) checks" }
    if ($Dll) {
        if (-not (Test-Path -LiteralPath $Dll)) { $bad += "no such build: $Dll" }
        else {
            $r = Selftest 'x64rt_real' @($x, '-', $Dll, 'quick')
            if ($r.Rc -ne 0 -or $r.Fail -ne 0 -or $r.Pass -lt $MinChecks) { $bad += "x64rt inside the build: pass=$($r.Pass) fail=$($r.Fail) rc=$($r.Rc), at least $MinChecks wanted ($($r.Log))" } else { $said += "inside the build $($r.Pass) checks" }
        }
    } else { $said += 'inside a build: NOT RUN (no -Dll)' }
}
if ($bad.Count -gt 0) { foreach ($b in $bad) { Write-Host "        > $b" -ForegroundColor Red }; Write-Host ("x64 tools: FAIL  " + ($bad -join '; ')) -ForegroundColor Red; exit 1 }
Write-Host ("x64 tools: PASS  " + ($said -join ', ')) -ForegroundColor Green
exit 0
