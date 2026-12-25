param([string]$Bin, [string]$List, [string]$Level = 'quick', [string]$Tag = '', [int]$Limit = 900, [int]$First = 1, [switch]$All, [string]$X = 'C:\brokennes\x86\x64s\NET200')
# NET200: the planted-error table. One line of <List> = FAMILY|K=V|switch list|arms|expected catcher(s)
#   K=V empty = the CONTROL (the net itself with that switch list, no error). Switch list "BEST" = the join's BEST. Arms default: x64, or x64sw with a switch list.
#   A token "--nopc16" in the switch list is passed to --x86net as an option (the two 16-bit floppy legs left out: say why in the list), "--bg" likewise (the opt-in background-compiler leg).
#   expected catcher(s): leg-name prefixes, comma separated (link, t1ring, pinw3a, ...). With -All (--killall, no early stop: every catching leg is
#   counted) the result line ends with "EXPECTED yes [legs]" or "EXPECTED NO" (caught, but not by the test written for it = a catch by luck).
# Each line runs "--x86net <Level> --arms .. [--sw ..] --kill K=V" on bin <Bin>; one result line each -> out\kill_<Tag>.txt
# A run past -Limit seconds is stopped with its children and written as "TIME LIMIT" (= no verdict; the net's own parent-side kill should make this impossible).
# Stops a net this script started (by id) with everything under it: its descendants, and any Workshop process whose command line names that net's own
# work folder x86net_<id> (a grandchild whose parent has already gone is not found through the parent ids: one such floppy child stayed behind for 51 minutes).
function Stop-NetTree([int]$id){ $all=Get-CimInstance Win32_Process; function Kids($i){ $all | ?{ $_.ParentProcessId -eq $i } | %{ Kids $_.ProcessId; $_.ProcessId } }
  @(Kids $id) + $id + @($all | ?{ $_.Name -eq 'BrokenNes.Workshop.exe' -and $_.CommandLine -match "x86net_$id\\" } | %{ $_.ProcessId }) | select -Unique | %{ Stop-Process -Id $_ -Force -EA 0 } }
$O="$X\out"; $exe="$X\bin\$Bin\BrokenNes.Workshop.exe"; if(!$Tag){$Tag="$Bin`_$Level"}
New-Item -ItemType Directory $O -Force | Out-Null
foreach($k in @(gci env: | ?{ $_.Name -like 'X86_*' })){ Remove-Item "env:$($k.Name)" }
foreach($line in Get-Content "$X\$List"){ if(!$line -or $line.StartsWith('#')){continue}; $fam,$kv,$sw,$arms,$exp=$line.Split('|',5)
  if($sw -eq 'BEST'){ $sw='X86_X64CHAIN=2;X86_X64LIVESEG=1;X86_X64REACH=1;X86_X64LINK=all;X86_X64DOS=lim,skip,sr,shd;X86_X64SEGPART=1;X86_X64GATE=1;X86_TIER=1;X86_X64RUNFAST=1;X86_M7CPG=1;X86_JITEDGE=1;X86_X64ABAFIX=1;X86_PICSAME=1;X86_X64REFILL=1;X86_X64FORMS2=1;X86_X64POPF=1;X86_X64PIT=1;X86_X64SEGLOAD=1' }   # (join W7: BEST7, = NetBest in X86ArmFuzzCli.Net.cs)
  $xa=@($sw.Split(';') | ?{ $_.StartsWith('--') } | %{ $_.Split('=',2) });   # (NETGAP: "--only=f16" = the option and its value)
  $sw=(@($sw.Split(';') | ?{ $_ -and !$_.StartsWith('--') }) -join ';')   # (a "--option" in the switch list is an option of --x86net for this line, e.g. --nopc16)
  $a=@('--x86net',$Level,'--refcache',"$X\refcache",'--work',$O) + $xa
  if($sw){ $a+=@('--arms',$(if($arms){$arms}else{'x64sw'}),'--sw',$sw) } else { $a+=@('--arms',$(if($arms){$arms}else{'x64'}),'--sw','none') }
  if($First -ne 1){ $a+=@('--first',"$First") }
  if($All -and $kv){ $a+=@('--killall') }
  if($kv){ $a+=@('--kill',$kv) }
  $t=[Diagnostics.Stopwatch]::StartNew()
  $psi=New-Object Diagnostics.ProcessStartInfo $exe; $psi.UseShellExecute=$false; $psi.RedirectStandardOutput=$true; $psi.RedirectStandardError=$true; $psi.WorkingDirectory=$O
  $psi.Arguments=(($a | %{ if($_ -match '[ ;]'){ '"'+$_+'"' } else { $_ } }) -join ' ')
  $p=[Diagnostics.Process]::Start($psi); $so=$p.StandardOutput.ReadToEndAsync(); $se=$p.StandardError.ReadToEndAsync()
  if($p.WaitForExit($Limit*1000)){ [void]$so.Wait(20000); $outp=$so.Result } else {
    Stop-NetTree $p.Id; $outp="x86net: TIME LIMIT $Limit s (no verdict)" }
  $v = ($outp -split "`n" | ?{ $_ -match '^x86net: (KILL|KILLALL|VERDICT|TIME)' } | select -Last 1); if(!$v){ $v = '(no verdict) ' + (($outp -split "`n" | ?{ $_.Trim() } | select -Last 2) -join ' / ') }
  $v = $v.Trim(); $e=''
  if($exp -and $kv){
    $m=[regex]::Match($v,'fuzz legs \[([^\]]*)\].*other legs failing \d+ \[([^\]]*)\]')
    if($m.Success){ $legs=@(($m.Groups[1].Value+' '+$m.Groups[2].Value).Split(' ') | ?{ $_ }); $hit=@($legs | ?{ $l=$_; @($exp.Split(',') | ?{ $l.StartsWith($_) }).Count -gt 0 })
      $e = if($hit.Count){ " EXPECTED yes [$($hit -join ' ')]" } else { " EXPECTED NO (wanted $exp)" } }
    else { $m2=[regex]::Match($v,'CAUGHT at level \w+ by ([^ :;]+)'); $l= if($m2.Success){ $m2.Groups[1].Value } else { '' }
      if($l -and @($exp.Split(',') | ?{ $l.StartsWith($_) }).Count){ $e=" EXPECTED yes [$l]" }
      else {
        # the first catcher is another leg (or nothing caught it): run the expected generators ALONE (--only), so that the test written for the error is judged by itself
        $only=(@($exp.Split(',') | %{ ($_ -split '/')[0] } | select -Unique) -join ',')
        $a2=@($a | ?{ $_ -ne '--killall' }) + @('--only',$only); if($only -notmatch 'pc16'){ $a2+=@('--nopc16') }
        $psi2=New-Object Diagnostics.ProcessStartInfo $exe; $psi2.UseShellExecute=$false; $psi2.RedirectStandardOutput=$true; $psi2.RedirectStandardError=$true; $psi2.WorkingDirectory=$O
        $psi2.Arguments=(($a2 | %{ if($_ -match '[ ;]'){ '"'+$_+'"' } else { $_ } }) -join ' ')
        $p2=[Diagnostics.Process]::Start($psi2); $so2=$p2.StandardOutput.ReadToEndAsync(); $se2=$p2.StandardError.ReadToEndAsync()
        if($p2.WaitForExit($Limit*1000)){ [void]$so2.Wait(20000); $o2=$so2.Result } else { Stop-NetTree $p2.Id; $o2='x86net: TIME LIMIT' }
        $v2=($o2 -split "`n" | ?{ $_ -match '^x86net: (KILL|TIME)' } | select -Last 1); if(!$v2){ $v2='(no verdict)' }
        $v2=($v2.Trim() -replace '^x86net: KILL [^:]*: ',''); if($v2.Length -gt 200){ $v2=$v2.Substring(0,200) }
        $e = if($v2 -match '^CAUGHT'){ " EXPECTED yes, alone (--only $only): $v2" } else { " EXPECTED NO, alone (--only $only): $v2" } } } }
  if($v.Length -gt 1500){ $v=$v.Substring(0,1500) }
  if($v -match 'VERDICT FAIL'){ $fl=@($outp -split "`n" | ?{ $_ -match '^x86net:\s+FAIL ' } | %{ $x=$_.Trim(); $x.Substring(0,[Math]::Min(60,$x.Length)) + ' ... ' + $x.Substring([Math]::Max(0,$x.Length-330)) }); if($fl.Count){ $e += ' ## FAILED LEGS: ' + ($fl -join ' ## ') } }   # (a failing run: why each leg failed)
  Add-Content "$O\kill_$Tag.txt" "$fam|$kv|$sw$(if($arms){'|'+$arms})|$Bin|$Level|$([int]$t.Elapsed.TotalSeconds)s|$v$e"
}
Add-Content "$O\kill_$Tag.txt" "DONE $List $Bin $Level"
