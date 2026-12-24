param([string]$Bin, [string[]]$Lists, [string]$Pre = '', [int]$Limit = 600, [string]$AllLists = '')
# NET200: several kill lists one after the other on one bin (one job slot). -AllLists a,b: those lists run with -All (--killall: every catching leg).
foreach($l in @($Lists | %{ $_.Split(",") })){ $n=[IO.Path]::GetFileNameWithoutExtension($l)
  if(@($AllLists.Split(',')) -contains $l){ & "$PSScriptRoot\nkill.ps1" -Bin $Bin -List $l -Tag "$Pre$n" -Limit $Limit -All } else { & "$PSScriptRoot\nkill.ps1" -Bin $Bin -List $l -Tag "$Pre$n" -Limit $Limit } }
