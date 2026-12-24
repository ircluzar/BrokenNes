#!/bin/sh
# usage: st.sh [n] -> the last n lines of every kill table on ZIRCON, short, and lanes.txt
cd C:/BrokenNes-work/x64sprint/T1
timeout 100 python fl.py ps ZIRCON "\$o='C:\\brokennes\\x86\\x64s\\T1\\out'; gci \$o\\kill_*.txt | sort LastWriteTime | select -Last ${2:-3} | % { '== ' + \$_.BaseName + ' ' + (gc \$_).Count; gc \$_ | select -Last ${1:-3} | % { \$t = \$_ -split '\\|'; if (\$t.Count -gt 6) { \$r = (\$t[6] -replace '^x86net: (KILL [^:]*: |VERDICT )',''); \$t[1] + ' ' + \$t[5] + ' ' + \$r.Substring(0,[Math]::Min(70,\$r.Length)) } else { \$_ } } }; gc \$o\\lanes.txt -EA 0 | select -Last 4; 'free ' + [int]((Get-PSDrive C).Free/1GB)"
