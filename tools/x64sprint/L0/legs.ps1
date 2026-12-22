param([string]$Set, [string]$Bin = 'ref8c05', [int]$Par = 3)
# L0 leg runner: legs_<Set>.txt lines = tag|args|K=V;K=V   ({D} data, {L} L0 data, {O} out dir, {T} tag)
$R = 'C:\brokennes\x86'; $L0 = "$R\x64s\L0"; $O = "$L0\runs\$Set"; New-Item -ItemType Directory -Force $O | Out-Null
$E = "$R\bin\$Bin\BrokenNes.Workshop.exe"
$legs = Get-Content "$L0\legs_$Set.txt" | Where-Object { $_ -and $_ -notmatch '^#' }
$legs | ForEach-Object -ThrottleLimit $Par -Parallel {
  $tag, $a, $envs = $_.Split('|'); $O = $using:O
  if (Test-Path "$O\$tag.rc") { return }
  $a = $a.Replace('{D}', "$using:R\data").Replace('{L}', "$using:L0\data").Replace('{O}', $O).Replace('{T}', $tag)
  $psi = New-Object System.Diagnostics.ProcessStartInfo $using:E; $psi.Arguments = $a; $psi.UseShellExecute = $false; $psi.WorkingDirectory = $O
  $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  foreach ($k in @($psi.EnvironmentVariables.Keys)) { if ($k -like 'X86_*') { $psi.EnvironmentVariables.Remove($k) } }
  if ($envs) { foreach ($kv in $envs.Split(';')) { $k, $v = $kv.Split('='); $psi.EnvironmentVariables[$k] = $v } }
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $p = [Diagnostics.Process]::Start($psi); $er = $p.StandardError.ReadToEndAsync(); $so = $p.StandardOutput.ReadToEnd(); $p.WaitForExit()
  Set-Content "$O\$tag.txt" ($so + $er.Result)
  Set-Content "$O\$tag.rc" "$($p.ExitCode) $([int]$sw.Elapsed.TotalSeconds)s"
  "$tag rc=$($p.ExitCode) $([int]$sw.Elapsed.TotalSeconds)s" | Add-Content "$O\progress.txt"
}
# summary. instr = sum of framelog column 3 = guest Cycle delta (cost-model cycles, not instructions). No ms: these runs share the PC, they are never timings;
# the seconds in .rc / progress.txt are a progress aid only.
$md5 = [Security.Cryptography.MD5]::Create(); $sha = [Security.Cryptography.SHA256]::Create()
$out = foreach ($l in $legs) { $tag = $l.Split('|')[0]; $rc = (Get-Content "$O\$tag.rc" -ErrorAction SilentlyContinue)
  $s = "$tag rc=$rc"
  if (Test-Path "$O\$tag.fl") { $n = 0; $h = [Text.StringBuilder]::new(); $ins = [long]0; $last = ''
    foreach ($x in [IO.File]::ReadLines("$O\$tag.fl")) { if ($x[0] -eq '#') { continue }; $p = $x.Split(' '); $n++; $ins += [long]$p[2]; [void]$h.Append($p[3]); $last = $p[3] }
    $b = [Text.Encoding]::ASCII.GetBytes($h.ToString())
    $s += " frames=$n pic=" + ([BitConverter]::ToString($md5.ComputeHash($b)).Replace('-','').Substring(0,10).ToLower()) + " picsha=" + ([BitConverter]::ToString($sha.ComputeHash($b)).Replace('-','').Substring(0,16).ToLower()) + " last=$last instr=$ins"
    ($h.ToString() -split '(.{16})' | Where-Object { $_ }) -join "`n" | Set-Content "$O\$tag.hashes" }
  if (Test-Path "$O\$tag.wav") { $s += " wav=" + (Get-FileHash "$O\$tag.wav" -Algorithm MD5).Hash.Substring(0,10).ToLower() + " wavsha=" + (Get-FileHash "$O\$tag.wav").Hash.Substring(0,16).ToLower(); Remove-Item "$O\$tag.wav" }
  if (Test-Path "$O\$tag.st") { $s += " state=" + (Get-FileHash "$O\$tag.st").Hash.Substring(0,16).ToLower(); Remove-Item "$O\$tag.st" }
  $s }
$out | Set-Content "$O\sum.txt"; "ALLDONE" | Add-Content "$O\progress.txt"
