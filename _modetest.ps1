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

Write-Host "=== 四种模式（当前通行证状态）==="
$st = Send "status" $null
Write-Host ("hasPass = " + $st.hasPass + "   darwinium = " + $st.darwinium)
Write-Host ""

foreach ($m in @(1,2,3,4)) {
    Send "setAutoBoost" "$m" | Out-Null
    Start-Sleep -Seconds 5
    $s = Send "status" $null
    Write-Host ("模式 {0} | 加速剩余 {1,8:0.#} 分 | 动作: {2}" -f $m, $s.boostMinutesLeft, $s.lastAutoAction)
}
Send "setAutoBoost" "off" | Out-Null