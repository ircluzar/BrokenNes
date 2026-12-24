param([string]$Bin, [string]$List, [string]$Level = 'quick', [string]$Tag = '', [int]$Limit = 900, [int]$First = 1, [switch]$All, [string]$X = 'C:\brokennes\x86\x64s\NET200')
# NET200: the planted-error table. One line of <List> = FAMILY|K=V|switch list|arms|expected catcher(s)
#   K=V empty = the CONTROL (the net itself with that switch list, no error). Switch list "BEST" = the join's BEST. Arms default: x64, or x64sw with a switch list.
#   expected catcher(s): leg-name prefixes, comma separated (link, t1ring, pinw3a, ...). With -All (--killall, no early stop: every catching leg is
#   counted) the result line ends with "EXPECTED yes [legs]" or "EXPECTED NO" (caught, but not by the test written for it = a catch by luck).
# Each line runs "--x86net <Level> --arms .. [--sw ..] --kill K=V" on bin <Bin>; one result line each -> out\kill_<Tag>.txt
# A run past -Limit seconds is stopped with its children and written as "TIME LIMIT" (= no verdict; the net's own parent-side kill should make this impossible).
$O="$X\out"; $exe="$X\bin\$Bin\BrokenNes.Workshop.exe"; if(!$Tag){$Tag="$Bin`_$Level"}
New-Item -ItemType Directory $O -Force | Out-Null
foreach($k in @(gci env: | ?{ $_.Name -like 'X86_*' })){ Remove-Item "env:$($k.Name)" }
foreach($line in Get-Content "$X\$List"){ if(!$line -or $line.StartsWith('#')){continue}; $fam,$kv,$sw,$arms,$exp=$line.Split('|',5)
  if($sw -eq 'BEST'){ $sw='X86_X64CHAIN=2;X86_X64LIVESEG=1;X86_X64REACH=1;X86_X64LINK=all' }
  $a=@('--x86net',$Level,'--refcache',"$X\refcache",'--work',$O)
  if($sw){ $a+=@('--arms',$(if($arms){$arms}else{'x64sw'}),'--sw',$sw) } else { $a+=@('--arms',$(if($arms){$arms}else{'x64'}),'--sw','none') }
  if($First -ne 1){ $a+=@('--first',"$First") }
  if($All -and $kv){ $a+=@('--killall') }
  if($kv){ $a+=@('--kill',$kv) }
  $t=[Diagnostics.Stopwatch]::StartNew()
  $psi=New-Object Diagnostics.ProcessStartInfo $exe; $psi.UseShellExecute=$false; $psi.RedirectStandardOutput=$true; $psi.RedirectStandardError=$true; $psi.WorkingDirectory=$O
  $psi.Arguments=(($a | %{ if($_ -match '[ ;]'){ '"'+$_+'"' } else { $_ } }) -join ' ')
  $p=[Diagnostics.Process]::Start($psi); $so=$p.StandardOutput.ReadToEndAsync(); $se=$p.StandardError.ReadToEndAsync()
  if($p.WaitForExit($Limit*1000)){ [void]$so.Wait(20000); $outp=$so.Result } else {
    $all=Get-CimInstance Win32_Process; function Kids($id){ $all | ?{ $_.ParentProcessId -eq $id } | %{ Kids $_.ProcessId; $_.ProcessId } }
    @(Kids $p.Id) + $p.Id | %{ Stop-Process -Id $_ -Force -EA 0 }; $outp="x86net: TIME LIMIT $Limit s (no verdict)" }
  $v = ($outp -split "`n" | ?{ $_ -match '^x86net: (KILL|KILLALL|VERDICT|TIME)' } | select -Last 1); if(!$v){ $v = '(no verdict) ' + (($outp -split "`n" | ?{ $_.Trim() } | select -Last 2) -join ' / ') }
  $v = $v.Trim(); $e=''
  if($exp -and $kv){
    $m=[regex]::Match($v,'fuzz legs \[([^\]]*)\].*other legs failing \d+ \[([^\]]*)\]')
    if($m.Success){ $legs=@(($m.Groups[1].Value+' '+$m.Groups[2].Value).Split(' ') | ?{ $_ }); $hit=@($legs | ?{ $l=$_; @($exp.Split(',') | ?{ $l.StartsWith($_) }).Count -gt 0 })
      $e = if($hit.Count){ " EXPECTED yes [$($hit -join ' ')]" } else { " EXPECTED NO (wanted $exp)" } }
    else { $m2=[regex]::Match($v,'CAUGHT at level \w+ by ([^ :;]+)'); if($m2.Success){ $l=$m2.Groups[1].Value; $e = if(@($exp.Split(',') | ?{ $l.StartsWith($_) }).Count){ " EXPECTED yes [$l]" } else { " EXPECTED ? (first catcher $l, wanted $exp; rerun with -All)" } } } }
  if($v.Length -gt 1500){ $v=$v.Substring(0,1500) }
  Add-Content "$O\kill_$Tag.txt" "$fam|$kv|$sw$(if($arms){'|'+$arms})|$Bin|$Level|$([int]$t.Elapsed.TotalSeconds)s|$v$e"
}
Add-Content "$O\kill_$Tag.txt" "DONE $List $Bin $Level"
