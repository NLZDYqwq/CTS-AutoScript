function DecideOffline($mode, $pass, $darwin) {
    switch ($mode) {
        0 { return "None" }
        1 { return "ClaimFree" }
        2 { if ($pass) { return "UsePass" } else { return "SkipNoPass" } }
        3 { if ($pass) { return "UsePass" } elseif ($darwin -gt 0) { return "UseDarwin" } else { return "SkipNoDarwin" } }
        4 { if ($pass) { return "UsePass" } else { return "ClaimFree" } }
    }
    return "None"
}

$names = @{1="1仅免费";2="2仅广告";3="3仅达尔文";4="4仅通行证"}
Write-Host "=== 离线奖励：通行证 × 四模式 ==="
Write-Host "模式       | 有通行证     | 无通行证"
Write-Host "-----------|--------------|-------------"
foreach ($mode in @(1,2,3,4)) {
  $a = DecideOffline $mode $true 1000
  $b = DecideOffline $mode $false 1000
  Write-Host ("{0,-10} | {1,-12} | {2}" -f $names[$mode], $a, $b)
}

Write-Host ""
Write-Host "=== 验收要点 ==="
Write-Host ("模式1 无通行证 = 领取免费 : " + (DecideOffline 1 $false 1000))
Write-Host ("模式4 无通行证 = 只用免费 : " + (DecideOffline 4 $false 1000))
Write-Host ("模式2 无通行证 = 停手     : " + (DecideOffline 2 $false 1000))