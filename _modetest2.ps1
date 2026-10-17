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

$st = Send "status" $null
Write-Host ("hasPass = " + $st.hasPass + "   darwinium = " + $st.darwinium)
Write-Host ""
Write-Host "=== 逐模式验证（每次先清空加速余量）==="

foreach ($m in @(1,2,3,4)) {
    Send "setAutoBoost" "off" | Out-Null
    Start-Sleep -Milliseconds 800
    Send "debugClearBoost" $null | Out-Null
    Start-Sleep -Milliseconds 800
    $before = (Send "status" $null)
    $d0 = $before.darwinium

    Send "setAutoBoost" "$m" | Out-Null
    Start-Sleep -Seconds 6
    $after = Send "status" $null
    $d1 = $after.darwinium

    Write-Host ("模式 {0}: 加速 {1,6:0.#}->{2,8:0.#} 分 | 达尔文 {3}->{4} | {5}" -f `
        $m, $before.boostMinutesLeft, $after.boostMinutesLeft, $d0, $d1, $after.lastAutoAction)
    Send "setAutoBoost" "off" | Out-Null
}