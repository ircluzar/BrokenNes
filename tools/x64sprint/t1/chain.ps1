param([string]$Steps, [string]$Level = 'quick', [int]$Limit = 900)
# T1: several kill tables one after the other: "bin:list:tag,bin:list:tag"
foreach($s in $Steps.Split(',')){ $b,$l,$t=$s.Split(':'); & 'C:\brokennes\x86\x64s\T1\kill.ps1' -Bin $b -List $l -Level $Level -Tag $t -Limit $Limit }
