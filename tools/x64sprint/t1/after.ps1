# T1: runs AFTER night.ps1 (waits for its last line): bin t6 = T1-tests 74e03fe5 + REFFIX (T1 template 8), the not-caught list again, the FULL level timed once
# (arms il,x64 through run.ps1), then the review-S3 join with the new templates for its planted errors 116 / 126.
$X='C:\brokennes\x86\x64s\T1'
for($i=0; $i -lt 600; $i++){ if((Get-Content "$X\out\lanes.txt" -EA 0) -match 'NIGHT DONE'){ break }; Start-Sleep 60 }
Remove-Item -Recurse -Force "$X\bin\t4r","$X\bin\jS3" -EA 0
& "$X\build.ps1" -Name t6 -Seed 'C:\brokennes\x86\x64s\S6\src' -Ov ovj_base2
Add-Content "$X\out\lanes.txt" ("t6 " + (Get-Content "$X\build_t6.log" | Select-Object -Last 1))
& "$X\kill.ps1" -Bin t6 -List ml_surv.txt -Level quick -Tag surv2_quick -Limit 1200
& "$X\run.ps1" -Id full_il_x64 -Bin t6 -A "--x86net full --refcache $X\refcache --work $X\out" -Limit 14400
& "$X\run.ps1" -Id quick_il_x64 -Bin t6 -A "--x86net quick --refcache $X\refcache --work $X\out" -Limit 3600
& "$X\build.ps1" -Name jR3 -Seed 'C:\brokennes\x86\x64s\S6\src' -Ov ovj_R3
Add-Content "$X\out\lanes.txt" ("jR3 " + (Get-Content "$X\build_jR3.log" | Select-Object -Last 1))
& "$X\kill.ps1" -Bin jR3 -List ml_R3.txt -Level quick -Tag R3_quick -Limit 1200
& "$X\kill.ps1" -Bin jR3 -List ml_R3.txt -Level full -Tag R3_full -Limit 5400
Add-Content "$X\out\lanes.txt" "AFTER DONE"
