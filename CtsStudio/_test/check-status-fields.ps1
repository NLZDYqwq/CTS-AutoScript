<#
.SYNOPSIS
  宿主状态透传对账：检查「前端读取的 agentStatus 字段」是否都被宿主 AgentStatusMapper 转发。

.DESCRIPTION
  背景：插件 → 宿主 → 前端是一条手工维护的字段链：
    - 插件 AgentServer 序列化 AgentStatus
    - 宿主 AgentClient.ToFrontendJson 用白名单 Copy 逐字段转给前端
    - 前端 app.js 从 status 对象读字段
  白名单漏一个字段，界面就会静默显示旧值/默认值（v1.3.6 的 realityBuyMode、
  tapProgressBar、autoRewardOn 都是这么漏的）。本脚本把「前端读的字段 ⊆ 宿主转发的字段」
  做成机器检查，退出码 1 表示有漏传。

  规则：
    A. 全文件扫描 lastAgentStatus.<f> / state.agent.<f> 的读取。
    B. 扫描「状态读取函数」体内形参 .<f> 的读取。清单里的函数必须覆盖住所有
       「把 lastAgentStatus 赋给形参」和「以 lastAgentStatus 为实参调用」的位置（自检），
       避免以后新增状态页函数时漏扫。
    C. 已知可选字段（$KnownOptional）单独登记，必须写原因。

.PARAMETER AgentClientPath
  被测 AgentClient.cs。默认当前仓库；传历史版本路径可复现旧漏传（红/绿对照）。

.PARAMETER AppJsPath
  前端 app.js 路径。

.EXAMPLE
  pwsh -NoProfile -File CtsStudio\_test\check-status-fields.ps1
  # 复现 v1.3.6 修复前的漏传：
  git show 461b4ac:CtsStudio/Core/AgentClient.cs > $env:TEMP\AgentClient.before.cs
  pwsh -NoProfile -File CtsStudio\_test\check-status-fields.ps1 -AgentClientPath $env:TEMP\AgentClient.before.cs
#>
[CmdletBinding()]
param(
    [string]$AgentClientPath,
    [string]$AppJsPath
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $AgentClientPath) { $AgentClientPath = Join-Path $here '..\Core\AgentClient.cs' }
if (-not $AppJsPath) { $AppJsPath = Join-Path $here '..\www\app.js' }

if (-not (Test-Path -LiteralPath $AgentClientPath)) { throw "找不到 AgentClient.cs: $AgentClientPath" }
if (-not (Test-Path -LiteralPath $AppJsPath)) { throw "找不到 app.js: $AppJsPath" }

# 状态读取函数清单：体内用形参读取 status 字段的函数。
# 自检会校验它覆盖住所有 lastAgentStatus 的赋值/传参位置，漏加会直接 FAIL。
$StatusFns = @('applyAgentStatus', 'applyAutoStatus', 'fnOnFromStatus', 'syncFnToggle')

# 前端自己显式判过 undefined/null 的历史字段：读得到就显示，读不到就兜底。
# 新增条目必须写清原因，否则这个名单会变成第二个漏传黑洞。
$KnownOptional = [ordered]@{
    'nanobotEnabled'  = '旧版插件的机器人开关字段；app.js:868 判 undefined 后回落到 autoNanobot 模式'
    'nanobotCooldown' = '插件从未下发（AgentStatus 无此字段）；app.js:1019 判 undefined 后显示「冷却剩余 —」。补字段属功能变更，待确认'
}

$client = Get-Content -LiteralPath $AgentClientPath -Raw -Encoding UTF8
$js = Get-Content -LiteralPath $AppJsPath -Raw -Encoding UTF8

# ---------- 1) 宿主转发集合 = Copy(src,obj,"x") ∪ obj["x"] = 默认值 ----------
$forward = @{}
foreach ($m in [regex]::Matches($client, 'Copy\s*\(\s*src\s*,\s*obj\s*,\s*"(\w+)"\s*\)')) {
    $forward[$m.Groups[1].Value] = 'Copy'
}
foreach ($m in [regex]::Matches($client, 'obj\[\s*"(\w+)"\s*\]\s*=')) {
    if (-not $forward.ContainsKey($m.Groups[1].Value)) { $forward[$m.Groups[1].Value] = '默认值' }
}

# ---------- 2) 解析 app.js 的函数定义（名 / 形参 / 函数体）----------
function Get-BraceBody([string]$source, [int]$openIndex) {
    $depth = 0
    for ($i = $openIndex; $i -lt $source.Length; $i++) {
        $c = $source[$i]
        if ($c -eq '{') { $depth++ }
        elseif ($c -eq '}') {
            $depth--
            if ($depth -eq 0) { return $source.Substring($openIndex, $i - $openIndex + 1) }
        }
    }
    return $null
}

$fnDefs = @()
foreach ($m in [regex]::Matches($js, 'function\s+(\w+)\s*\(([^)]*)\)\s*\{')) {
    $params = @($m.Groups[2].Value.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $body = Get-BraceBody $js ($m.Index + $m.Length - 1)
    $fnDefs += [pscustomobject]@{ Name = $m.Groups[1].Value; Params = $params; Body = $body; Line = ($js.Substring(0, $m.Index) -split "`n").Count }
}
$fnByName = @{}
foreach ($f in $fnDefs) { if (-not $fnByName.ContainsKey($f.Name)) { $fnByName[$f.Name] = $f } }

# ---------- 3) 自检：清单必须覆盖所有「lastAgentStatus 赋值 / 作为实参」的位置 ----------
$coverageErrors = @()

# 3a) 函数体内出现 lastAgentStatus = <形参>
foreach ($f in $fnDefs) {
    foreach ($m in [regex]::Matches($f.Body, 'lastAgentStatus\s*=\s*(\w+)')) {
        $p = $m.Groups[1].Value
        if (($f.Params -contains $p) -and ($StatusFns -notcontains $f.Name)) {
            $coverageErrors += "$($f.Name)(L$($f.Line)) 把形参 $p 赋给了 lastAgentStatus，但不在 StatusFns 清单里"
        }
    }
}
# 3b) 以 lastAgentStatus 作为实参、调用 app.js 内自定义函数的调用
foreach ($m in [regex]::Matches($js, '(\w+)\s*\([^()]*\blastAgentStatus\b')) {
    $callee = $m.Groups[1].Value
    # String( / if( / typeof( 之类是 JS 内置或关键字，不是状态读取函数
    if (-not $fnByName.ContainsKey($callee)) { continue }
    if ($StatusFns -notcontains $callee) {
        $coverageErrors += "调用了 $callee(... lastAgentStatus ...)，但 $callee 不在 StatusFns 清单里"
    }
}

# ---------- 4) 前端读取集合 ----------
$read = @{}   # field -> 来源说明
function Add-Read([string]$field, [string]$where) {
    if (-not $script:read.ContainsKey($field)) { $script:read[$field] = @() }
    if ($script:read[$field] -notcontains $where) { $script:read[$field] += $where }
}

# 4a) 清单函数体内的形参读取（用形参名匹配，不硬编码 s）
foreach ($name in $StatusFns) {
    $f = $fnByName[$name]
    if (-not $f) { $coverageErrors += "StatusFns 里的 $name 在 app.js 中不存在（函数名改过？）"; continue }
    $p = if ($f.Params -contains 's') { 's' } elseif ($f.Params.Count -gt 0) { $f.Params[-1] } else { continue }
    foreach ($m in [regex]::Matches($f.Body, '\b' + [regex]::Escape($p) + '\.(\w+)')) {
        Add-Read $m.Groups[1].Value $name
    }
}
# 4b) 全文件 lastAgentStatus.<f> / state.agent.<f>
foreach ($m in [regex]::Matches($js, '\blastAgentStatus\.(\w+)')) { Add-Read $m.Groups[1].Value 'lastAgentStatus' }
foreach ($m in [regex]::Matches($js, '\bstate\.agent\.(\w+)')) { Add-Read $m.Groups[1].Value 'state.agent' }

# ---------- 5) 求差集 ----------
$missing = @()
foreach ($f in ($read.Keys | Sort-Object)) {
    if ($forward.ContainsKey($f)) { continue }
    if ($KnownOptional.Contains($f)) { continue }
    $missing += [pscustomobject]@{ Field = $f; ReadIn = ($read[$f] -join ' / ') }
}

Write-Host "== 状态透传对账 =="
Write-Host ("AgentClient  : " + (Resolve-Path -LiteralPath $AgentClientPath).Path)
Write-Host ("app.js       : " + (Resolve-Path -LiteralPath $AppJsPath).Path)
Write-Host ("宿主转发字段 : " + $forward.Keys.Count)
Write-Host ("前端读取字段 : " + $read.Keys.Count + "（已知可选 " + $KnownOptional.Count + "： " + (($KnownOptional.Keys) -join ', ') + "）")

if ($coverageErrors.Count -gt 0) {
    Write-Host ""
    Write-Host "FAIL 对账清单未覆盖以下状态读取位置（请更新 `$StatusFns）：" -ForegroundColor Red
    $coverageErrors | ForEach-Object { Write-Host ("  - " + $_) }
    exit 2
}

if ($missing.Count -eq 0) {
    Write-Host "PASS 前端读取的状态字段全部有宿主转发" -ForegroundColor Green
    exit 0
}

Write-Host ""
Write-Host ("FAIL 有 " + $missing.Count + " 个字段前端在读、但宿主 AgentStatusMapper 不转发：") -ForegroundColor Red
$missing | ForEach-Object { Write-Host ("  - " + $_.Field + "  (读于 " + $_.ReadIn + ")") }
Write-Host ""
Write-Host "修法：在 CtsStudio/Core/AgentClient.cs 的 ToFrontendJson 里补 Copy(src, obj, `<字段`>)，" -ForegroundColor Yellow
Write-Host "      或在 `$KnownOptional 里登记并写清原因（前端自己兜底）。" -ForegroundColor Yellow
exit 1
