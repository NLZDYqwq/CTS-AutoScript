$f = "$env:APPDATA\CtsStudio\ui-probe.json"
$j = Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json
Write-Host ("view=" + $j.view + "  count=" + $j.elements.Count + "  mtime=" + (Get-Item $f).LastWriteTime.ToString("HH:mm:ss"))
$j.elements | ForEach-Object { Write-Host ("  " + $_.key.PadRight(26) + " " + $_.tag + "  " + [int]$_.w + "x" + [int]$_.h) }