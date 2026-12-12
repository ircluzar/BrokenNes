<#
.SYNOPSIS
  The desktop half of the shared-menu check: every item of the desktop's menu bar is in the shared tree
  (Windows/NesEmulator/menu/AppMenuModel.Tree.cs, which Lite renders too) and every tree item is on the desktop, live or greyed.
.DESCRIPTION
  Starts the given build (or uses -ProcessId), reads GET /api/menu, fails when "unmatched" (desktop items the tree lacks) or
  "missing" (tree items the desktop shows neither live nor greyed) is not empty. -Dump writes the menu as indented text for a before/after diff.
  No GUI driving: the endpoint reads the ToolStrip on the UI thread.
#>
param(
    [string]$ExePath,
    [int]$ProcessId = 0,
    [string]$Dump
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\lib\ApiClient.ps1')
$started = $null
if ($ProcessId -eq 0) {
    if (-not $ExePath) { throw 'give -ExePath or -ProcessId' }
    $started = Start-BrokenNesInstance -ExePath $ExePath
    $ProcessId = $started.ProcessId
}
try {
    $r = Invoke-BrokenNesApi -ProcessId $ProcessId -Method GET -Path '/api/menu'
    if ($Dump) {
        $lines = New-Object System.Collections.Generic.List[string]
        function Walk($items, $ind) {
            foreach ($it in $items) {
                $lines.Add(('  ' * $ind) + $it.text + $(if ($it.id) { "  {" + $it.id + "}" } else { '' }) + $(if (-not $it.enabled) { ' (off)' } else { '' }))
                if ($it.children) { Walk $it.children ($ind + 1) }
            }
        }
        Walk $r.tree 0
        $lines | Set-Content -LiteralPath $Dump -Encoding utf8
    }
    $ok = ($r.unmatched.Count -eq 0) -and ($r.missing.Count -eq 0) -and ($r.model -gt 100)
    Write-Host ("{0} [menu-model] desktop menu vs shared tree: {1} tree items, {2} unmatched, {3} missing" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $r.model, $r.unmatched.Count, $r.missing.Count)
    foreach ($u in $r.unmatched) { Write-Host "  unmatched (desktop item not in the tree): $u" }
    foreach ($m in $r.missing) { Write-Host "  missing (tree item not on the desktop): $m" }
    if (-not $ok) { exit 1 }
}
finally {
    if ($started) { try { Stop-Process -Id $ProcessId -Force -ErrorAction SilentlyContinue } catch { } }
}
