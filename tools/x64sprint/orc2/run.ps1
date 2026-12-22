param([string]$Legs, [string]$Exe, [string]$Out, [int]$Par = 3, [switch]$Keep)
# SWEEP leg runner (adapted from L0 legs.ps1). Leg file lines: tag|args|K=V;K=V  ({O} out dir, {T} tag). Paths are baked in by mklegs.py.
# A leg with a .rc file is skipped (resume). Never a timing: legs run side by side.
New-Item -ItemType Directory -Force $Out | Out-Null
$ll = Get-Content $Legs | Where-Object { $_ -and $_ -notmatch '^#' }
$ll | ForEach-Object -ThrottleLimit $Par -Parallel {
  $tag, $a, $envs = $_.Split('|'); $O = $using:Out
  if (Test-Path "$O\$tag.rc") { return }
  $a = $a.Replace('{O}', $O).Replace('{T}', $tag)
  $psi = New-Object System.Diagnostics.ProcessStartInfo $using:Exe; $psi.Arguments = $a; $psi.UseShellExecute = $false; $psi.WorkingDirectory = $O
  $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  foreach ($k in @($psi.EnvironmentVariables.Keys)) { if ($k -like 'X86_*') { $psi.EnvironmentVariables.Remove($k) } }
  if ($envs) { foreach ($kv in $envs.Split(';')) { $k, $v = $kv.Split('='); $psi.EnvironmentVariables[$k] = $v } }
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $p = [Diagnostics.Process]::Start($psi); "$tag pid=$($p.Id)" | Add-Content "$O\pids.txt"
  try { $p.PriorityClass = 'BelowNormal' } catch {}
  $er = $p.StandardError.ReadToEndAsync(); $so = $p.StandardOutput.ReadToEnd(); $p.WaitForExit()
  Set-Content "$O\$tag.txt" ("ARGS $a`nENV $envs`n" + $so + $er.Result)
  # hash and drop the big outputs at once (disk): sound always, the saved state unless -Keep
  if (Test-Path "$O\$tag.wav") { Set-Content "$O\$tag.wavh" ((Get-FileHash "$O\$tag.wav" -Algorithm MD5).Hash.Substring(0,10).ToLower() + " " + (Get-FileHash "$O\$tag.wav").Hash.Substring(0,16).ToLower()); Remove-Item "$O\$tag.wav" }
  if (Test-Path "$O\$tag.st") { Set-Content "$O\$tag.sth" ((Get-FileHash "$O\$tag.st").Hash.Substring(0,16).ToLower() + " " + (Get-Item "$O\$tag.st").Length); if (-not $using:Keep) { Remove-Item "$O\$tag.st" } }
  Set-Content "$O\$tag.rc" "$($p.ExitCode) $([int]$sw.Elapsed.TotalSeconds)s"
  "$tag rc=$($p.ExitCode) $([int]$sw.Elapsed.TotalSeconds)s" | Add-Content "$O\progress.txt"
}
$md5 = [Security.Cryptography.MD5]::Create(); $sha = [Security.Cryptography.SHA256]::Create()
$res = foreach ($l in $ll) { $tag = $l.Split('|')[0]; $rc = (Get-Content "$Out\$tag.rc" -ErrorAction SilentlyContinue)
  $s = "$tag rc=$rc"
  if (Test-Path "$Out\$tag.fl") { $n = 0; $h = [Text.StringBuilder]::new(); $ins = [long]0; $last = ''
    foreach ($x in [IO.File]::ReadLines("$Out\$tag.fl")) { if ($x[0] -eq '#') { continue }; $p = $x.Split(' '); $n++; $ins += [long]$p[2]; [void]$h.Append($p[3]); $last = $p[3] }
    $b = [Text.Encoding]::ASCII.GetBytes($h.ToString())
    $s += " frames=$n pic=" + ([BitConverter]::ToString($md5.ComputeHash($b)).Replace('-','').Substring(0,10).ToLower()) + " picsha=" + ([BitConverter]::ToString($sha.ComputeHash($b)).Replace('-','').Substring(0,16).ToLower()) + " last=$last cycles=$ins"
    [IO.File]::WriteAllText("$Out\$tag.hashes", ((($h.ToString() -split '(.{16})' | Where-Object { $_ }) -join "`n") + "`n")) }
  if (Test-Path "$Out\$tag.wavh") { $w = (Get-Content "$Out\$tag.wavh").Split(' '); $s += " wav=$($w[0]) wavsha=$($w[1])" }
  if (Test-Path "$Out\$tag.sth") { $w = (Get-Content "$Out\$tag.sth").Split(' '); $s += " state=$($w[0]) statelen=$($w[1])" }
  if (Test-Path "$Out\$tag.txt") { $r = Select-String -Path "$Out\$tag.txt" -Pattern 'x86oracle: (PASS|FAIL|FIRST DIVERGENT|DIVERGENCE|DIFFERENCE SEEN|COVERAGE|SAVE STATES|MUTANT|CONTROL|NOT REPRODUCED|mutant .*(MADE|rewritten|made on)|  step .*no divergence)' | ForEach-Object { $_.Line }; if ($r) { $s += " | " + ($r -join ' | ') } }
  $s }
$res | Set-Content "$Out\sum.txt"; "ALLDONE" | Add-Content "$Out\progress.txt"
