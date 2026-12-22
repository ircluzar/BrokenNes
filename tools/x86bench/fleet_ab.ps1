param([string]$Spec)
# x86bench fleet runner (PC side). Started by `x86bench.py fleet-ab`; reads spec.json next to it.
# One process at a time: round r runs every arm (order rotated by r), each arm runs every game.
# Per run: NAME.fl (framelog), NAME.txt (output); the wav is hashed then deleted (unless keepWav).
# results.tsv: name game arm rep rc others load wavmd5 startUtc   ("others" = emulator/build processes seen before the run)
$ErrorActionPreference = 'Stop'
$S = Get-Content $Spec -Raw | ConvertFrom-Json
$O = $S.out; New-Item -ItemType Directory -Force $O | Out-Null; Set-Location $O
$arms = @($S.arms); $games = @($S.games)
function Others { @(Get-Process BrokenNes*, dotnet, MSBuild, VBCSCompiler -ErrorAction SilentlyContinue).Count }
"# spec $Spec pc $env:COMPUTERNAME start $([DateTime]::UtcNow.ToString('s'))" | Add-Content "$O\results.tsv"
foreach ($rep in 1..$S.reps) {
  foreach ($ai in 0..($arms.Count - 1)) {
    $arm = $arms[($ai + $rep - 1) % $arms.Count]
    foreach ($gm in $games) {
      $t = "$($gm.name).$($arm.tag).r$rep"
      if (Test-Path "$O\$t.done") { continue }          # a restarted job continues where it stopped
      $oth = Others
      $load = (Get-CimInstance Win32_Processor | Measure-Object LoadPercentage -Average).Average
      $psi = New-Object System.Diagnostics.ProcessStartInfo $arm.exe
      $psi.Arguments = "$($gm.args) --frames $($S.frames) --framelog $O\$t.fl --wav $O\$t.wav"
      $psi.UseShellExecute = $false; $psi.WorkingDirectory = $O; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
      foreach ($k in @($S.clearEnv)) { $psi.EnvironmentVariables.Remove($k) }
      foreach ($p in $gm.env.PSObject.Properties) { $psi.EnvironmentVariables[$p.Name] = [string]$p.Value }
      foreach ($p in $arm.env.PSObject.Properties) { $psi.EnvironmentVariables[$p.Name] = [string]$p.Value }
      $st = [DateTime]::UtcNow.ToString('s')
      $p = [Diagnostics.Process]::Start($psi); $er = $p.StandardError.ReadToEndAsync(); $so = $p.StandardOutput.ReadToEnd(); $p.WaitForExit()
      Set-Content "$O\$t.txt" ($so + $er.Result)
      $wh = '-'
      if (Test-Path "$O\$t.wav") { $wh = (Get-FileHash "$O\$t.wav" -Algorithm MD5).Hash.Substring(0, 10).ToLower(); if (-not $S.keepWav) { Remove-Item "$O\$t.wav" -Force } }
      "$t`t$($gm.name)`t$($arm.tag)`t$rep`t$($p.ExitCode)`t$oth`t$load`t$wh`t$st" | Add-Content "$O\results.tsv"
      Set-Content "$O\$t.done" $p.ExitCode
    }
  }
}
"# ALLDONE $([DateTime]::UtcNow.ToString('s'))" | Add-Content "$O\results.tsv"
