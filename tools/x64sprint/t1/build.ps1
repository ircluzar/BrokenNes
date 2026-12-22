param([string]$Name = 't0', [string]$Seed = '', [string]$Ov = '', [string]$Tree = 'src')
# T1-tests: source tree x64s\T1\<Tree>; -Seed PATH = mirror that tree first (no obj/bin); -Ov NAME = copy x64s\T1\NAME over it (+ _delete.txt); publish to x64s\T1\bin\<Name>
$K = 'C:\brokennes\kit\sdk10'; $X = 'C:\brokennes\x86\x64s\T1'; $S = "$X\$Tree"
$env:DOTNET_ROOT = $K; $env:DOTNET_MULTILEVEL_LOOKUP = '0'; $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
$L = "$X\build_$Name.log"; "start $(Get-Date) free $([int]((Get-PSDrive C).Free/1GB))" | Set-Content $L
if ($Seed) { robocopy $Seed $S /MIR /MT:4 /NFL /NDL /NJH /NJS /XD obj bin | Out-Null; "seeded from $Seed rc=$LASTEXITCODE" | Add-Content $L }
if ($Ov) { robocopy "$X\$Ov" $S /E /NFL /NDL /NJH /NJS /XF _delete.txt | Out-Null; "overlay $Ov rc=$LASTEXITCODE" | Add-Content $L
  if (Test-Path "$X\$Ov\_delete.txt") { Get-Content "$X\$Ov\_delete.txt" | ? { $_ } | % { Remove-Item -Force (Join-Path $S $_) -ErrorAction SilentlyContinue; "deleted $_" | Add-Content $L } } }
Get-ChildItem "$S\Windows\NesEmulator\x86","$S\Workshop\X86" -Filter *.cs | % { $_.LastWriteTime = Get-Date }
"sha " + ((Get-ChildItem "$S\Windows\NesEmulator\x86" -Filter *.cs | Sort-Object Name | % { (Get-FileHash $_.FullName -Algorithm SHA1).Hash.Substring(0,8) + ':' + $_.Name }) -join ' ') | Add-Content $L
& "$K\dotnet.exe" publish "$S\Workshop\BrokenNes.Workshop.csproj" -c Release -r win-x64 --self-contained -o "$X\bin\$Name" -nologo -v q *>> $L
$brc=$LASTEXITCODE; & "$K\dotnet.exe" build-server shutdown *> $null
if (Test-Path "$S\UAT\pc16") { robocopy "$S\UAT\pc16" "$X\bin\$Name\pc16" *.bin /NFL /NDL /NJH /NJS | Out-Null }
"built rc=$brc free $([int]((Get-PSDrive C).Free/1GB))" | Add-Content $L
