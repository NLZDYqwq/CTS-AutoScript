$ErrorActionPreference = "Continue"
$path = Join-Path $PSScriptRoot "CtsStudio\_test\UiProbe.ps1"
Invoke-Expression (Get-Content -LiteralPath $path -Raw -Encoding UTF8)
Write-Host ("probe = " + $script:ProbePath)

Write-Host "=== 点击 #subAuto ==="
Click-Key -Key "#subAuto"
Start-Sleep -Milliseconds 1200

Write-Host ("view = " + $script:Probe.view)
$s = Get-ProbeSummary
Write-Host ("elements = " + $s.Count)
$s | ForEach-Object { Write-Host ("  " + $_.key) }