function DecideBoost($mode, $free, $pass, $darwin) {
    if ($mode -eq 0) { return "None" }
    if ($free) { return "ClaimFree" }
    switch ($mode) {
        1 { return "None" }
        2 { if ($pass) { return "UsePass" } else { return "SkipNoPass" } }
        3 { if ($pass) { return "UsePass" } elseif ($darwin -gt 0) { return "UseDarwin" } else { return "SkipNoDarwin" } }
        4 { if ($pass) { return "UsePass" } else { return "SkipNoPass" } }
    }
    return "None"
}

$names = @{1="1仅免费";2="2仅广告";3="3仅达尔文";4="4仅通行证"}
Write-Host "=== 加速/机器人：免费不可用时的决策 ==="
Write-Host "模式       | 有通行证     | 无通行证"
Write-Host "-----------|--------------|-------------"
foreach ($mode in @(1,2,3,4)) {
  $a = DecideBoost $mode $false $true 1000
  $b = DecideBoost $mode $false $false 1000
  Write-Host ("{0,-10} | {1,-12} | {2}" -f $names[$mode], $a, $b)
}

Write-Host ""
Write-Host "=== 免费可用时（应全部先 ClaimFree）==="
foreach ($mode in @(1,2,3,4)) {
  Write-Host ("{0,-10} => {1}" -f $names[$mode], (DecideBoost $mode $true $true 1000))
}

Write-Host ""
Write-Host "=== 达尔文护栏：余额不足 ==="
Write-Host ("模式3 无通行证 达尔文=0 => " + (DecideBoost 3 $false $false 0))