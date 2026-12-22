param([string]$Name = 'ref8c05')
$K = 'C:\brokennes\kit\sdk10'; $S = 'C:\brokennes\x86\x64s\L0\src'
$env:DOTNET_ROOT = $K; $env:DOTNET_MULTILEVEL_LOOKUP = '0'; $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
$L = "C:\brokennes\x86\x64s\L0\build_$Name.log"
if (-not (Test-Path "$S\Workshop")) { New-Item -ItemType Directory -Force $S | Out-Null; tar -xf C:\brokennes\x86\x64s\L0\src8c05.zip -C $S; Remove-Item C:\brokennes\x86\x64s\L0\src8c05.zip }
& "$K\dotnet.exe" publish "$S\Workshop\BrokenNes.Workshop.csproj" -c Release -r win-x64 --self-contained -o "C:\brokennes\x86\bin\$Name" -nologo -v q *> $L
"built rc=$LASTEXITCODE" | Add-Content $L
