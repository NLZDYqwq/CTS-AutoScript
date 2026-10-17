$ErrorActionPreference = "Continue"
function Send($cmd, $val) {
    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream(".", "CtsStudio.Agent", [System.IO.Pipes.PipeDirection]::InOut)
    $pipe.Connect(5000)
    $sw = New-Object System.IO.StreamWriter($pipe); $sw.AutoFlush = $true
    $sr = New-Object System.IO.StreamReader($pipe)
    if ($val) { $sw.WriteLine('{"cmd":"' + $cmd + '","value":"' + $val + '"}') }
    else { $sw.WriteLine('{"cmd":"' + $cmd + '"}') }
    $r = $sr.ReadLine()
    $pipe.Dispose()
    return $r | ConvertFrom-Json
}

Write-Host "================ 8 组组合验证 ================"
Write-Host "模式 | 通行证 | 加速(分) | 达尔文变化 | 判定动作"
Write-Host "-----|--------|----------|------------|----------"

foreach ($pass in @("true","false")) {
  foreach ($m in @(1,2,3,4)) {
    Send "setAutoBoost" "off" | Out-Null
    Start-Sleep -Milliseconds 600
    Send "debugForcePass" $pass | Out-Null
    Send "debugClearBoost" $null | Out-Null
    Start-Sleep -Milliseconds 800

    $before = Send "status" $null
    $d0 = $before.darwinium

    Send "setAutoBoost" "$m" | Out-Null
    Start-Sleep -Seconds 5
    $after = Send "status" $null

    $gained = [double]$after.boostMinutesLeft - [double]$before.boostMinutesLeft
    $dDelta = [double]$after.darwinium - $d0
    $act = $after.lastAutoAction
    if (-not $act) { $act = "(无动作)" }

    Write-Host ("{0,-4} | {1,-6} | {2,8:0.#} | {3,10} | {4}" -f $m, $pass, $gained, $dDelta, $act)
    Send "setAutoBoost" "off" | Out-Null
    Start-Sleep -Milliseconds 600
  }
}

Send "debugForcePass" "auto" | Out-Null
Write-Host ""
Write-Host "已恢复真实通行证状态"