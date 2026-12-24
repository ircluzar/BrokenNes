param([string]$Lanes = 'S4,S1,S2,S5,L6,B1', [string]$Level = 'quick', [int]$Limit = 900)
# T1: for every lane: build its throwaway-join bin j<lane> from the overlay ovj_<lane> (pushed by mkjoin.sh), run its planted-error list, delete the bin.
$X='C:\brokennes\x86\x64s\T1'
foreach($l in $Lanes.Split(',')){
  $free=[int]((Get-PSDrive C).Free/1GB); if($free -lt 7){ Add-Content "$X\out\lanes.txt" "STOP before ${l}: $free GB free"; break }
  & "$X\build.ps1" -Name "j$l" -Seed 'C:\brokennes\x86\x64s\S6\src' -Ov "ovj_$l"
  $b=(Get-Content "$X\build_j$l.log" | Select-Object -Last 1); Add-Content "$X\out\lanes.txt" "$l $b"
  if($b -notmatch 'built rc=0'){ continue }
  & "$X\kill.ps1" -Bin "j$l" -List "ml_$l.txt" -Level $Level -Tag "$l`_$Level" -Limit $Limit
  Remove-Item -Recurse -Force "$X\bin\j$l"
}
Add-Content "$X\out\lanes.txt" "LANES DONE $Lanes"
