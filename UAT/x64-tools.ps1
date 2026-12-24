<#
.SYNOPSIS
  Gate for the x64 backend's test tools: builds tools/x64rt, tools/x64memtest and tools/x64str and runs the runtime self-test.

.DESCRIPTION
  x64 megasprint, lane C1-core. On the wave 2 join tools/x64rt no longer built (15 errors) and nobody saw it, because no gate built it.
  This script is called at the end of run-parallel.ps1 (a full run, no -Filter; its ONLY caller: battery.ps1 reaches it only through
  run-parallel.ps1), and can be run alone:
    1. dotnet build of the three tool projects (a build error = FAIL);
    2. x64rt alone (the runtime file compiled with the shim, no emulator): every check must pass;
    3. with -Dll <BrokenNes.Workshop.dll>: inside that build: x64rt ("- <dll> quick": every check must pass, at least -MinChecks ran),
       x64memtest (<dll>: exit code 0 wanted) and x64str ("- <dll> seeds=<StrSeeds>": 0 programs may differ).
  Without -Dll only steps 1 and 2 run: the line then says PARTIAL, never PASS (exit 0, or 1 with -Strict).
  It runs native code for some seconds and times nothing. The SDK: -Dotnet, else 'dotnet' on the PATH, else the fleet's portable SDK
  (C:\brokennes\kit\sdk10\dotnet.exe). None found = SKIP, said loudly (exit 0, or 1 with -Strict).
  Exit code: 0 = pass, partial or skip; 1 = fail (with -Strict: also partial and skip). -Result <file> gets ONE word: PASS, PARTIAL,
  SKIP or FAIL (run-parallel.ps1 puts it in its -Json file). The last line is always "x64 tools: PASS|PARTIAL|FAIL|SKIP ...".

.EXAMPLE
  powershell -NoProfile -File UAT\x64-tools.ps1 -Dll <folder>\BrokenNes.Workshop.dll
#>
param(
    [string] $Dll,
    [string] $Dotnet,
    [string] $Out,
    [string] $Result,
    [int]    $MinChecks = 230,     # (the count on x64-C1-core; a join that adds checks raises it, so that none can disappear unseen)
    [int]    $StrSeeds = 300,
    [switch] $Strict
)
$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
if (-not $Out) { $Out = Join-Path ([System.IO.Path]::GetTempPath()) ("bn-x64tools-" + [Guid]::NewGuid().ToString('N').Substring(0, 8)) }
New-Item -ItemType Directory -Force -Path $Out | Out-Null
function Done($word, $code) { if ($Result) { Set-Content -LiteralPath $Result -Value $word -Encoding ASCII }; exit $code }
if (-not $Dotnet) { $Dotnet = if (Get-Command 'dotnet' -ErrorAction SilentlyContinue) { 'dotnet' } elseif (Test-Path 'C:\brokennes\kit\sdk10\dotnet.exe') { 'C:\brokennes\kit\sdk10\dotnet.exe' } else { 'dotnet' } }
if (-not (Get-Command $Dotnet -ErrorAction SilentlyContinue)) { Write-Host "x64 tools: SKIP (no dotnet SDK found as '$Dotnet': the tools were NOT built and NOT run)" -ForegroundColor Yellow; Done 'SKIP' $(if ($Strict) { 1 } else { 0 }) }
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
# (the two lane tools: only the exit code is judged, and the log must not be empty; a clean X86_* environment plus $envs.
# x64memtest refuses without its four switches (lane L5's header); x64str sets its own defaults)
function Tool($label, $argl, $envs = @{}) {
    $log = Join-Path $Out "$label.txt"
    $saved = @{}; foreach ($k in @(Get-ChildItem env: | Where-Object { $_.Name -like 'X86_*' })) { $saved[$k.Name] = $k.Value; Remove-Item "env:$($k.Name)" }
    try { foreach ($k in $envs.Keys) { Set-Item "env:$k" $envs[$k] }; & $Dotnet @argl *> $log; $rc = $LASTEXITCODE } finally { foreach ($k in @(Get-ChildItem env: | Where-Object { $_.Name -like 'X86_*' })) { Remove-Item "env:$($k.Name)" }; foreach ($k in $saved.Keys) { Set-Item "env:$k" $saved[$k] } }
    $lines = @(Get-Content $log -ErrorAction SilentlyContinue)
    return [pscustomobject]@{ Label = $label; Rc = $rc; Lines = $lines.Count; Last = $(if ($lines.Count) { [string]$lines[-1] } else { '' }); Log = $log }
}
$partial = $false
if ($bad.Count -eq 0) {
    $x = Join-Path $Out 'x64rt\x64rt.dll'
    $a = Selftest 'x64rt_alone' @($x, 'quick')
    if ($a.Rc -ne 0 -or $a.Fail -ne 0 -or $a.Pass -lt 100) { $bad += "x64rt alone: pass=$($a.Pass) fail=$($a.Fail) rc=$($a.Rc) ($($a.Log))" } else { $said += "alone $($a.Pass) checks" }
    if ($Dll) {
        if (-not (Test-Path -LiteralPath $Dll)) { $bad += "no such build: $Dll" }
        else {
            $r = Selftest 'x64rt_real' @($x, '-', $Dll, 'quick')
            if ($r.Rc -ne 0 -or $r.Fail -ne 0 -or $r.Pass -lt $MinChecks) { $bad += "x64rt inside the build: pass=$($r.Pass) fail=$($r.Fail) rc=$($r.Rc), at least $MinChecks wanted ($($r.Log))" } else { $said += "inside the build $($r.Pass) checks" }
            $m = Tool 'x64memtest' @((Join-Path $Out 'x64memtest\x64memtest.dll'), $Dll) @{ X86_BACKEND = 'x64'; X86_X64COUNT = '1'; X86_JITSYNC = '1'; X86_JITHOT = '16' }
            if ($m.Rc -ne 0 -or $m.Lines -eq 0) { $bad += "x64memtest: rc=$($m.Rc) ($($m.Last); $($m.Log))" } else { $said += "x64memtest rc 0 ($($m.Last))" }
            $t = Tool 'x64str' @((Join-Path $Out 'x64str\x64str.dll'), '-', $Dll, "seeds=$StrSeeds")
            if ($t.Rc -ne 0 -or $t.Lines -eq 0) { $bad += "x64str seeds=${StrSeeds}: rc=$($t.Rc) (= programs that differ; 64 = no x64 arm) ($($t.Last); $($t.Log))" } else { $said += "x64str $StrSeeds programs rc 0" }
        }
    } else { $partial = $true; $said += 'inside a build: NOT RUN (no -Dll: x64rt real mode, x64memtest and x64str did not run)' }
}
if ($bad.Count -gt 0) { foreach ($b in $bad) { Write-Host "        > $b" -ForegroundColor Red }; Write-Host ("x64 tools: FAIL  " + ($bad -join '; ')) -ForegroundColor Red; Done 'FAIL' 1 }
if ($partial) { Write-Host ("x64 tools: PARTIAL  " + ($said -join ', ')) -ForegroundColor Yellow; Done 'PARTIAL' $(if ($Strict) { 1 } else { 0 }) }
Write-Host ("x64 tools: PASS  " + ($said -join ', ')) -ForegroundColor Green
Done 'PASS' 0
