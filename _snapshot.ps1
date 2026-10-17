# 用存档快照做「购买前后」对比：成就/奖杯是否被误解锁
param([string]$Out)
$d = "E:\dsh文件\CTS-Studio\_probe_boost"
Push-Location $d
dotnet run --project probe.csproj -c Release -- "C:\Users\NLZDY\AppData\LocalLow\Computer Lunch\Cell to Singularity\savedGames.gd" 2>&1 | Out-File -FilePath $Out -Encoding UTF8
Pop-Location