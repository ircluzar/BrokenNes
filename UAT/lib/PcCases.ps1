<#
  The x86 PC case kind of UAT/run-suite.ps1 ('pc-run'), dot-sourced by it. Added by the x64 megasprint (lane S6-hard, 2026-12-22):
  until then UAT/cases held no PC case, so a green suite said nothing about the PC core.

  A case is one headless `BrokenNes.Workshop.exe --x86boot` run with a clean X86_* environment plus the case's own `env`
  (which names the block compiler: X86_BACKEND=il or x64), from a save state or from a boot disk:

    "kind": "pc-run", "rom": "{pcstates}/sc98_st_sbingame2.bin",      the state (or the boot floppy): the file the case stands on
    "args": ["--machine", "WIN98-P166", "--hdd", "{pcstates}/hd_scpairC_256.img", ..., "--loadstate", "{rom}"],
    "needs": ["{pcstates}/hd_scpairC_256.img", ...],                    every other file the run reads
    "env": { "X86_BACKEND": "x64", "X86_JITSYNC": "1" }, "frames": 300

  What is recorded: the exit code, the number of frames drawn, the hash of the last picture, a hash over EVERY frame's picture, the
  SHA-256 of the save state written at the end, and - so that a fallback is never silent - the block compiler the run asked for
  ("il" / "x64") and whether native x64 code really ran ("x64Native": True / False / n/a). A case that asks for x64 on a machine where
  the native backend does not start FAILS on that field instead of passing on IL.

  "x64Native" is True only when ALL of this holds (fix pass after reports/REV-S6.md issue 6: before, it was True unless the run said
  "NOT an x64 run", so a run where nearly every region fell back to IL passed as native, IL giving the same hashes):
    - the run does not say "NOT an x64 run" or "KILL SWITCH";
    - the run's own "really native share of all compiled instructions" is at or above the case's "x64Floor" (percent, default 50);
    - the code arena never filled under policy il (the run's "ARENA FULL ... MIXES the two compilers" line).
  The share itself is shown in the row (it moves with every emitter change, so it is not a golden value); the floor is.

  "poisonRan" (join W6): True when a case with X86_JITPUBPOISON really compiled regions under the poison; n/a for every other case.

  "tool": [...]  (T1-tests) the case runs that tool of the exe, not --x86boot: expect = exitCode and verdict; "timeoutSeconds": N its own limit.
  "padTo": N  (the directed 16-bit floppy, UAT/pc16): `rom` is a trimmed image; the run gets a copy padded with zeros to N bytes.
  Root {uat} is the UAT folder of this checkout.

  NEVER SILENTLY ABSENT: a file of `rom` / `needs` that is not on this machine makes the case a SKIP row with the missing path in its
  note (run-suite's own rule for a missing ROM; Test-PcCaseFiles for the others). The save states and disks are the user's own
  (C:\BrokenNes-work\x86bench\states: not in the repository); the FreeDOS legs need only the FreeDOS image the battery's pc block uses.
  Roots may be overridden without editing the manifest: BROKENNES_PCSTATES, BROKENNES_PCCDS, BROKENNES_FREEDOS (the image itself).
#>

function Resolve-PcText {
    param([string]$Text, $Roots, [string]$RomPath)
    $t = $Text.Replace('{rom}', $RomPath)
    if ($Roots) { foreach ($p in $Roots.PSObject.Properties) { $t = $t.Replace('{' + $p.Name + '}', (Resolve-PcRoot $p.Name ([string]$p.Value))) } }
    $t
}

function Resolve-PcRoot {
    param([string]$Name, [string]$Value)
    if ($Name -eq 'uat') { return (Split-Path -Parent $PSScriptRoot) }
    $o = switch ($Name) { 'pcstates' { $env:BROKENNES_PCSTATES } 'pccds' { $env:BROKENNES_PCCDS } 'freedos' { if ($env:BROKENNES_FREEDOS) { Split-Path -Parent $env:BROKENNES_FREEDOS } } default { $null } }
    if ($o) { return $o }
    [Environment]::ExpandEnvironmentVariables($Value)
}

function Test-PcCaseFiles {
    # the first file of the case's `needs` that is not on this machine ('' = all there)
    param($Case, $Roots, [string]$RomPath)
    foreach ($n in @(Get-Prop $Case 'needs' @())) {
        $p = Resolve-PcText ([string]$n) $Roots $RomPath
        if (-not (Test-Path -LiteralPath $p)) { return $p }
    }
    ''
}

function Invoke-PcRunCase {
    param($Case, [string]$RomPath, $Roots)
    $dir = Join-Path ([System.IO.Path]::GetTempPath()) ('bn-uat-pc-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $saved = @{}
    try {
        $fl = Join-Path $dir 'frames.fl'; $st = Join-Path $dir 'end.bin'
        $pad = [int](Get-Prop $Case 'padTo' 0)
        if ($pad -gt 0) {   # a trimmed disk image: the run reads a zero-padded copy
            $b = [System.IO.File]::ReadAllBytes($RomPath); $img = New-Object byte[] ([Math]::Max($pad, $b.Length)); [Array]::Copy($b, $img, $b.Length)
            $RomPath = Join-Path $dir 'disk.img'; [System.IO.File]::WriteAllBytes($RomPath, $img)
        }
        $a = @('--x86boot')
        foreach ($x in @(Get-Prop $Case 'args' @())) { $a += (Resolve-PcText ([string]$x) $Roots $RomPath) }
        $a += @('--frames', "$([int](Get-Prop $Case 'frames' 300))", '--framelog', $fl, '--savestate', $st)
        # T1-tests: "tool": [...] = the case runs another tool of the exe (--x86net, --x86link) in place of --x86boot; it is judged on its exit
        # code and on its verdict line ("x86net: VERDICT PASS ...", "x86link: ARMS interp vs x64: IDENTICAL ...")
        $tool = @(Get-Prop $Case 'tool' @())
        if ($tool.Count -gt 0) { $a = @(); foreach ($x in $tool) { $a += (Resolve-PcText ([string]$x) $Roots $RomPath) } }
        # a clean X86_* environment: a switch left in the shell must not change what a golden means
        foreach ($k in @([Environment]::GetEnvironmentVariables().Keys | Where-Object { $_ -like 'X86_*' })) { $saved[$k] = [Environment]::GetEnvironmentVariable($k); [Environment]::SetEnvironmentVariable($k, $null) }
        $set = @{ 'X86_NONIC' = '1'; 'X86_BACKENDSTAT' = '1' }
        $envs = Get-Prop $Case 'env' $null
        if ($envs) { foreach ($p in $envs.PSObject.Properties) { $set[$p.Name] = [string]$p.Value } }
        # lane CLK: BROKENNES_PC_ENV="X86_A=1;X86_B=2" (unset by default: nothing changes) adds switches to EVERY pc case, to run the same goldens with a default-off switch on
        if ($env:BROKENNES_PC_ENV) { foreach ($kv in $env:BROKENNES_PC_ENV.Split(';')) { if ($kv) { $k2, $v2 = $kv.Split('=', 2); $set[$k2] = [string]$v2 } } }
        foreach ($k in $set.Keys) { if (-not $saved.ContainsKey($k)) { $saved[$k] = $null }; [Environment]::SetEnvironmentVariable($k, $set[$k]) }
        $r = Invoke-Workshop -Arguments $a -TimeoutMs (([int](Get-Prop $Case 'timeoutSeconds' $TimeoutSeconds)) * 1000)
        if ($tool.Count -gt 0) {
            $verdict = '(none)'
            foreach ($ln in ([string]$r.StdOut -split "`n")) { if ($ln.Trim() -match '^x86\w+: (VERDICT \w+|ARMS [^:]*: \w+|(?:PASS|FAIL)$)') { $verdict = $Matches[1] } }
            return [pscustomobject]@{ Raw = $r; Observed = [pscustomobject]@{ exitCode = $r.ExitCode; verdict = $verdict }; Display = "exit=$($r.ExitCode) $verdict" }
        }

        $frames = 0; $last = ''; $pic = ''
        if (Test-Path -LiteralPath $fl) {
            $hs = @(Get-Content -LiteralPath $fl | Where-Object { $_ -and -not $_.StartsWith('#') } | ForEach-Object { ($_ -split ' ')[3] })
            $frames = $hs.Count
            if ($frames -gt 0) {
                $last = $hs[-1]
                $md = [System.Security.Cryptography.MD5]::Create()
                $pic = ([BitConverter]::ToString($md.ComputeHash([Text.Encoding]::ASCII.GetBytes(($hs -join '')))) -replace '-', '').Substring(0, 16)
            }
        }
        $state = ''
        if (Test-Path -LiteralPath $st) { $state = (Get-FileHash -LiteralPath $st -Algorithm SHA256).Hash.Substring(0, 16) }
        # the backend the run itself reports (stderr, I386.BackendSummary): asked, and whether native code ran
        $asked = ''; $native = 'n/a'
        $e = [string]$r.StdErr
        if ($e -match 'x86 backend: asked (\w+)') { $asked = $Matches[1] }
        $share = -1.0; $floor = [double](Get-Prop $Case 'x64Floor' 50); $why = ''
        if ($e -match 'really native share of all compiled instructions (\d+)[.,](\d+)%') { $share = [double]::Parse($Matches[1] + '.' + $Matches[2], [Globalization.CultureInfo]::InvariantCulture) }
        if ($asked -eq 'x64') {
            if ($e -match 'NOT an x64 run') { $why = 'the run says: NOT an x64 run' }
            elseif ($e -match 'KILL SWITCH') { $why = 'kill switch' }
            elseif ($e -match 'ARENA FULL[^\r\n]*MIXES the two compilers') { $why = 'the arena filled under policy il: a mix of x64 and il' }
            elseif ($share -lt 0) { $why = 'the run did not report its native share' }
            elseif ($share -lt $floor) { $why = "native share $share% is under the floor $floor%" }
            $native = if ($why) { 'False' } else { 'True' }
        }
        # join W6 (REV-HUNT200): a case that asks for X86_JITPUBPOISON must SHOW that the poison ran (it does nothing under X86_JITSYNC): "poisonRan": "True" in its expect,
        # and without that field the exit code itself is spoiled, so such a case can never pass unpoisoned
        $poison = 'n/a'
        if ([string]$set['X86_JITPUBPOISON'] -match '^[1-9]') { $poison = if ($e -match 'X86_JITPUBPOISON: (\d+) regions compiled while' -and [long]$Matches[1] -gt 0) { 'True' } else { 'False' } }
        $exit = if ($poison -eq 'False') { "$($r.ExitCode) (X86_JITPUBPOISON set but NO region was compiled under it)" } else { $r.ExitCode }
        [pscustomobject]@{
            Raw      = $r
            Observed = [pscustomobject]@{
                exitCode        = $exit
                frames          = $frames
                frameBufferHash = $last
                allFramesHash   = $pic
                stateSha256     = $state
                backend         = $asked
                x64Native       = $native
                poisonRan       = $poison
            }
            Display  = "exit={0} {1} frames last {2} all {3} state {4} backend {5} native {6}{7}" -f $r.ExitCode, $frames, $last, $pic, $state, $asked, $native, $(if ($asked -eq 'x64') { " (native share $share%, floor $floor%$(if ($why) { ': ' + $why }))" } else { '' })
        }
    }
    finally {
        foreach ($k in $saved.Keys) { [Environment]::SetEnvironmentVariable($k, $saved[$k]) }
        Remove-Item -Recurse -Force -LiteralPath $dir -ErrorAction SilentlyContinue
    }
}
