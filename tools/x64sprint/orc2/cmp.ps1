param([string]$Dir)
# per leg: frames, cycles line, hash of the frame log, end-state hash, wav hash; and the first frame-log line that differs from the state's def leg
$legs = Get-ChildItem $Dir -Filter *.rc | % { $_.BaseName } | sort
foreach ($l in $legs) {
  $st = $l.Substring(0, $l.LastIndexOf('_')); $def = "$Dir\${st}_def.fl"
  $fl = "$Dir\$l.fl"; $h = if (Test-Path $fl) { $x = ([IO.File]::ReadAllLines($fl) | % { $p = $_.Split(' '); if ($p.Length -ge 6 -and $p[0] -ne "#") { $p[0], $p[2], $p[3], $p[4], $p[5] -join ' ' } else { '' } }) -join "`n"; $sha = [Security.Cryptography.SHA256]::Create(); ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($x))) -replace '-','').Substring(0,12) } else { 'nofl' }
  $sth = if (Test-Path "$Dir\$l.sth") { (Get-Content "$Dir\$l.sth" -Raw).Trim() } else { '-' }
  $wav = if (Test-Path "$Dir\$l.wavh") { (Get-Content "$Dir\$l.wavh" -Raw).Trim() } else { '-' }
  $rc = (Get-Content "$Dir\$l.rc" -Raw).Trim()
  $first = '-'; $n = 0
  if ((Test-Path $fl) -and (Test-Path $def) -and $fl -ne $def) {
    $a = [IO.File]::ReadAllLines($def) | % { $p = $_.Split(' '); if ($p.Length -ge 6 -and $p[0] -ne "#") { $p[0], $p[2], $p[3], $p[4], $p[5] -join ' ' } else { '' } }; $b = [IO.File]::ReadAllLines($fl) | % { $p = $_.Split(' '); if ($p.Length -ge 6 -and $p[0] -ne "#") { $p[0], $p[2], $p[3], $p[4], $p[5] -join ' ' } else { '' } }; $n = [Math]::Min($a.Length, $b.Length); $first = 'same'
    $nd = 0; for ($i = 0; $i -lt $n; $i++) { if ($a[$i] -ne $b[$i]) { if ($first -eq 'same') { $first = "line $i | def: $($a[$i]) | this: $($b[$i])" }; $nd++ } }
    if ($first -ne 'same') { $first = "$nd of $n lines differ; first $first" } elseif ($a.Length -ne $b.Length) { $first = "lengths $($a.Length)/$($b.Length)" }
  }
  $speed = (Select-String -Path "$Dir\$l.txt" -Pattern 'x86boot: \d+ frames' | select -First 1).Line
  "$l | rc=$rc | fl=$h | st=$sth | wav=$wav | vs def: $first | $speed"
}
