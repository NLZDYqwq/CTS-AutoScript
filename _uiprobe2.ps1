$path = Join-Path $PSScriptRoot "CtsStudio\_test\UiProbe.ps1"
Invoke-Expression (Get-Content -LiteralPath $path -Raw -Encoding UTF8)
Write-Host ("probe = " + $script:ProbePath)

Click-Key -Key "#subAuto"
Start-Sleep -Milliseconds 1500
Refresh-Probe | Out-Null
Write-Host ("view = " + $script:Probe.view)

Write-Host "=== 自动奖励页元素 ==="
$s = Get-ProbeSummary
$s | ForEach-Object { Write-Host ("  " + $_.key) }