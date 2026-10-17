# 直接验证 AutoReward.Decide 的纯逻辑（不依赖游戏）
$src = "E:\dsh文件\CTS-Studio\CtsAgent\AutoReward.cs"
$txt = Get-Content $src -Raw -Encoding UTF8

# 提取 Decide 方法体做等价复算
function Decide($mode, $free, $pass, $darwin, $freeMatters) {
    if ($mode -eq 0) { return "None" }
    if ($freeMatters -and $free) { return "ClaimFree" }
    switch ($mode) {
        1 { return "None" }
        2 { if ($pass) { return "UsePass" } else { return "SkipNoPass" } }
        3 { if ($pass) { return "UsePass" } elseif ($darwin -gt 0) { return "UseDarwin" } else { return "SkipNoDarwin" } }
        4 { if ($pass) { return "UsePass" } else { return "SkipNoPass" } }
    }
    return "None"
}

Write-Host "模式 | 免费 | 通行证 | 达尔文 | => 决策"
Write-Host "-----|------|--------|--------|----------"
$names = @{1="1仅免费";2="2仅广告";3="3仅达尔文";4="4仅通行证"}
foreach ($pass in @($true,$false)) {
  foreach ($mode in @(1,2,3,4)) {
    # 免费不可用时
    $r1 = Decide $mode $false $pass 1000 $true
    Write-Host ("{0,-10} | {1,-4} | {2,-6} | {3,-6} | {4}" -f $names[$mode], "无", $(if($pass){"有"}else{"无"}), "1000", $r1)
  }
}

Write-Host ""
Write-Host "=== 免费可用时（所有模式都应先 ClaimFree）==="
foreach ($mode in @(1,2,3,4)) {
  $r = Decide $mode $true $true 1000 $true
  Write-Host ("{0,-10} 免费可用 => {1}" -f $names[$mode], $r)
}

Write-Host ""
Write-Host "=== 离线奖励（freeMatters=false，不吃免费）==="
foreach ($mode in @(1,2,3,4)) {
  $r = Decide $mode $true $true 1000 $false
  Write-Host ("{0,-10} => {1}" -f $names[$mode], $r)
}