# T1: the unattended queue of 12-23: clean bin t5 (T1-tests + REFFIX, nothing else), the not-caught list, the lane tables, the base table again on t5, the full level
$X='C:\brokennes\x86\x64s\T1'
& "$X\build.ps1" -Name t5 -Seed 'C:\brokennes\x86\x64s\S6\src' -Ov ovj_base
Add-Content "$X\out\lanes.txt" ("t5 " + (Get-Content "$X\build_t5.log" | Select-Object -Last 1))
& "$X\kill.ps1" -Bin t5 -List ml_surv.txt -Level quick -Tag surv_quick -Limit 1200
& "$X\lanes.ps1"
& "$X\kill.ps1" -Bin t5 -List ml_surv.txt -Level full -Tag surv_full -Limit 5400
& "$X\kill.ps1" -Bin t5 -List ml_base.txt -Level quick -Tag base2_quick -Limit 900
Add-Content "$X\out\lanes.txt" "NIGHT DONE"
