# T1 fix pass (review T1), after last.ps1 (waits for 'LAST DONE'): bin t8 = T1-tests ce3735b3+ (cap-alone verdict, --killall) + REFFIX.
# Everything here runs alone on the PC, one step after the other; kill2.ps1 = tools/x64sprint/t1/kill.ps1 of the fix pass (arms field, -First, -All).
$X='C:\brokennes\x86\x64s\T1'
for($i=0; $i -lt 1200; $i++){ if((Get-Content "$X\out\lanes.txt" -EA 0) -match 'LAST DONE'){ break }; Start-Sleep 60 }
Remove-Item -Recurse -Force "$X\bin\t5","$X\bin\t6","$X\bin\jR3" -EA 0
$free=[int]((Get-PSDrive C).Free/1GB); if($free -lt 7){ Add-Content "$X\out\lanes.txt" "FIX STOP: $free GB free"; exit }
& "$X\build.ps1" -Name t8 -Seed 'C:\brokennes\x86\x64s\S6\src' -Ov ovj_base4
$b=(Get-Content "$X\build_t8.log" | Select-Object -Last 1); Add-Content "$X\out\lanes.txt" "t8 $b"; if($b -notmatch 'built rc=0'){ exit }
# 1. the quick level COLD (no --refcache: the interpreter runs too), all three arms, then two arms: the time a first run really takes
$S='X86_X64CHAIN=2;X86_X64ARENA=1;X86_X64FULL=flush;X86_X64FLUSHGAP=0'
& "$X\run.ps1" -Id quick3_cold -Bin t8 -A "--x86net quick --arms il,x64,x64sw --sw $S --work $X\out" -Limit 3600
& "$X\run.ps1" -Id quick2_cold -Bin t8 -A "--x86net quick --arms il,x64 --work $X\out" -Limit 3600
& "$X\run.ps1" -Id quick1_cold -Bin t8 -A "--x86net quick --arms x64 --work $X\out" -Limit 3600
# 2. the verdict with the net's own planted error: must print VERDICT FAIL (the arm capped alone)
& "$X\run.ps1" -Id captest_verdict -Bin t8 -Envs 'X86_ARMFUZZ_CAPTEST=5' -A "--x86net quick --arms x64 --refcache $X\refcache --work $X\out" -Limit 3600
# 3. the errors that are not X86_X64* switches, on il and on x64
& "$X\kill2.ps1" -Bin t8 -List ml_il.txt -Level quick -Tag il_quick -Limit 1200
# 4. the base list on a second, independent seed base (early stop): which catches hold on other programs
& "$X\kill2.ps1" -Bin t8 -List ml_base.txt -Level quick -Tag base_first100001 -First 100001 -Limit 1200
# 5. the base list with --killall: how many programs and legs catch each error
& "$X\kill2.ps1" -Bin t8 -List ml_base.txt -Level quick -Tag base_all -All -Limit 1500
Add-Content "$X\out\lanes.txt" "FIX DONE"
