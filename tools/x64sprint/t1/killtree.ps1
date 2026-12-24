param([string]$Match)
# T1: stop OUR OWN job whose command line contains $Match, with its descendants (by process id)
$all = Get-CimInstance Win32_Process
function Kids($id) { $all | ? { $_.ParentProcessId -eq $id } | % { Kids $_.ProcessId; $_.ProcessId } }
$roots = $all | ? { $_.CommandLine -and $_.CommandLine -like "*$Match*" -and $_.CommandLine -notlike '*killtree*' -and $_.CommandLine -like '*x64s\T1*' }
foreach ($r in $roots) { $ids = @(Kids $r.ProcessId) + $r.ProcessId; "stopping $($r.ProcessId) $($r.Name) + $($ids.Count - 1) descendants"; $ids | % { Stop-Process -Id $_ -Force -EA 0 } }
