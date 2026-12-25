# T1 close: the S1 table's control failed on the two pc16 c16 legs; build jS1 again, keep the control's whole output, and count S1MUT 8 / 9 with --killall
$X='C:\brokennes\x86\x64s\T1'
& "$X\build.ps1" -Name jS1 -Seed 'C:\brokennes\x86\x64s\S6\src' -Ov ovj_S1
$b=(Get-Content "$X\build_jS1.log" | Select-Object -Last 1); Add-Content "$X\out\lanes.txt" "S1RE jS1 $b"; if($b -notmatch 'built rc=0'){ exit }
& "$X\run.ps1" -Id S1_ctl -Bin jS1 -A "--x86net quick --arms x64sw --sw X86_X64RUNS=2 --refcache $X\refcache --work $X\out" -Limit 1200
& "$X\run.ps1" -Id S1_ctl_x64 -Bin jS1 -A "--x86net quick --arms x64 --refcache $X\refcache --work $X\out" -Limit 1200
Set-Content "$X\ml_S1b.txt" "S1|X86_X64S1MUT=8|X86_X64RUNS=2","S1|X86_X64S1MUT=9|X86_X64RUNS=2"
& "$X\kill2.ps1" -Bin jS1 -List ml_S1b.txt -Level quick -Tag S1b_all -All -Limit 900
Remove-Item -Recurse -Force "$X\bin\jS1"
Add-Content "$X\out\lanes.txt" "S1RE DONE"
