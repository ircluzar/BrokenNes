# T1: the lane tables, after after.ps1 (the first lanes.ps1 had a parse error: "$l:" in a string, and never ran)
$X='C:\brokennes\x86\x64s\T1'
for($i=0; $i -lt 600; $i++){ if((Get-Content "$X\out\lanes.txt" -EA 0) -match 'AFTER DONE'){ break }; Start-Sleep 60 }
& "$X\lanes.ps1"
