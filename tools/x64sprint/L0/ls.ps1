Get-ChildItem C:\brokennes\x86\data -Recurse -File | ?{ $_.FullName -notmatch '\\tests\\' } | %{ "{0} {1}" -f $_.FullName.Substring(22), [int]($_.Length/1MB) }
"tests: " + ((Get-ChildItem C:\brokennes\x86\data\tests | %{$_.Name}) -join ' ')
