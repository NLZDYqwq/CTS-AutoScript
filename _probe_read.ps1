# 取最新的那份探针文件（数据目录可能已回落到程序目录）
$cands = @(
    "$env:APPDATA\CtsStudio\ui-probe.json",
    "$env:LOCALAPPDATA\CtsStudio\ui-probe.json",
    "E:\dsh文件\CTS-Studio\CtsStudio\bin\Release\.CtsStudioData\ui-probe.json"
)
$f = $null; $newest = [DateTime]::MinValue
foreach ($c in $cands) {
    if (Test-Path $c) {
        $t = (Get-Item $c).LastWriteTime
        if ($t -gt $newest) { $newest = $t; $f = $c }
    }
}
if (-not $f) { Write-Host "no probe"; exit }
Write-Host ("file = " + $f + "   mtime = " + $newest.ToString("HH:mm:ss"))
$j = Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json
Write-Host ("view = " + $j.view + "  elements = " + $j.elements.Count)
$j.elements | ForEach-Object { Write-Host ("  " + $_.key) }