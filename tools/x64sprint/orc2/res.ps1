param([string]$Dir)
Get-ChildItem $Dir -Filter *.txt | ? { $_.Name -notin 'sum.txt','progress.txt','pids.txt','cmp.txt' } | sort Name | % {
  $rc = if (Test-Path ($_.FullName -replace '\.txt$','.rc')) { (Get-Content ($_.FullName -replace '\.txt$','.rc') -Raw).Trim() } else { 'norc' }
  "== $($_.BaseName) $rc"
  Select-String -Path $_.FullName -Pattern 'x86oracle: (PASS|COVERAGE whole|SAVE STATES comp|MUTANT|CONTROL|mutant .*(MADE|made on|rewritten|LEFT NO)|DIFFERENCE SEEN|FIRST DIV|  NARROWED|NOT REPRO|  the planted|  NOTE|refus|state .* MB|FOLD|  --strict|COMPARED after)|x86sst .*tests' | % { $l = $_.Line; if ($l.Length -gt 520) { $l.Substring(0,520) } else { $l } }
}
