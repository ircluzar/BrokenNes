# T1: after the lane tables (lanes2.ps1): bin t7 = T1-tests (templates 9, 10) + REFFIX; the two errors that the clean base table (base2_quick) did not catch
$X='C:\brokennes\x86\x64s\T1'
for($i=0; $i -lt 900; $i++){ if((Get-Content "$X\out\lanes.txt" -EA 0) -match 'LANES DONE'){ break }; Start-Sleep 60 }
Remove-Item -Recurse -Force "$X\bin\t5","$X\bin\jR3" -EA 0
& "$X\build.ps1" -Name t7 -Seed 'C:\brokennes\x86\x64s\S6\src' -Ov ovj_base3
Add-Content "$X\out\lanes.txt" ("t7 " + (Get-Content "$X\build_t7.log" | Select-Object -Last 1))
& "$X\kill.ps1" -Bin t7 -List ml_rest.txt -Level quick -Tag rest_quick -Limit 1200
& "$X\kill.ps1" -Bin t7 -List ml_rest.txt -Level full -Tag rest_full -Limit 5400
& "$X\run.ps1" -Id g7_t1 -Bin t7 -Envs 'X86_ARMFUZZ_T1=1;X86_ARMFUZZ_ENDS=1' -A "--x86armfuzz --child --arm interp --first 1 --seeds 300 --armout $X\out\g7_t1.arm" -Limit 300
Add-Content "$X\out\lanes.txt" "LAST DONE"
