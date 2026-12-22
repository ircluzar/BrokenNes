param([string]$Bin = 'f6')
# fix pass: the light sets 3 side by side, then the FX5200 set alone (one such oracle process holds two machines with a 2 GB disk each in RAM)
& 'C:\brokennes\x86\x64s\ORC2\kit\seq.ps1' -Sets 'c,s,o,k,u,p' -Par 3 -Bin $Bin
& 'C:\brokennes\x86\x64s\ORC2\kit\seq.ps1' -Sets 'q' -Par 1 -Bin $Bin
