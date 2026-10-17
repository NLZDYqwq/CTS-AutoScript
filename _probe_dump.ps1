$f = "E:\dsh文件\CTS-Studio\CtsStudio\bin\Release\.CtsStudioData\ui-probe.json"
$j = Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json
Write-Host ("view=" + $j.view)
Write-Host ("viewport: " + ($j.viewport | ConvertTo-Json -Compress))
Write-Host "--- subAuto ---"
$j.elements | Where-Object { $_.key -eq "#subAuto" } | ConvertTo-Json
Write-Host "--- all elements (key, cx, cy, w, h) ---"
$j.elements | ForEach-Object { Write-Host ("  " + $_.key.PadRight(22) + " cx=" + [int]$_.cx + " cy=" + [int]$_.cy + " rect=" + [int]$_.x + "," + [int]$_.y + " " + [int]$_.w + "x" + [int]$_.h) }