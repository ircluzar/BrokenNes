param([string]$Bin, [string]$List, [string]$Level = 'quick', [string]$Tag = '', [int]$Limit = 900)
# T1: the planted-error table. One line of <List> = FAMILY|K=V (the planted error; empty = the CONTROL: the net itself, no error)|switch list of the lane.
# Each runs "--x86net <Level> --arms x64[sw] --kill K=V" on bin <Bin>; one result line each -> out\kill_<Tag>.txt
$X='C:\brokennes\x86\x64s\T1'; $O="$X\out"; $exe="$X\bin\$Bin\BrokenNes.Workshop.exe"; if(!$Tag){$Tag="$Bin`_$Level"}
New-Item -ItemType Directory $O -Force | Out-Null
foreach($k in @(gci env: | ?{ $_.Name -like 'X86_*' })){ Remove-Item "env:$($k.Name)" }
foreach($line in Get-Content "$X\$List"){ if(!$line -or $line.StartsWith('#')){continue}; $fam,$kv,$sw=$line.Split('|',3)
  $a=@('--x86net',$Level,'--refcache',"$X\refcache",'--work',$O)
  if($sw){ $a+=@('--arms','x64sw','--sw',$sw) } else { $a+=@('--arms','x64') }
  if($kv){ $a+=@('--kill',$kv) }
  $t=[Diagnostics.Stopwatch]::StartNew()
  $job = Start-Job -ScriptBlock { param($exe,$a) & $exe @a 2>&1 | Out-String } -ArgumentList $exe,$a
  if(Wait-Job $job -Timeout $Limit){ $outp = Receive-Job $job } else { $outp = "x86net: TIME LIMIT $Limit s"; Stop-Job $job }
  Remove-Job $job -Force
  $v = ($outp -split "`n" | ?{ $_ -match '^x86net: (KILL|VERDICT|TIME)' } | select -Last 1); if(!$v){ $v = '(no verdict) ' + (($outp -split "`n" | ?{ $_.Trim() } | select -Last 2) -join ' / ') }
  $v = $v.Trim(); if($v.Length -gt 330){ $v=$v.Substring(0,330) }
  Add-Content "$O\kill_$Tag.txt" "$fam|$kv|$sw|$Bin|$Level|$([int]$t.Elapsed.TotalSeconds)s|$v"
}
Add-Content "$O\kill_$Tag.txt" "DONE $List $Bin $Level"
