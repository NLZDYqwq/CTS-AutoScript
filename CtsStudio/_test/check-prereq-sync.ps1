<#
.SYNOPSIS
  「一键安装」双实现同步检查：deploy/install.ps1（无界面/脚本化）与 CtsStudio/Core/Prereq.cs（宿主 GUI）必须保持一致。

.DESCRIPTION
  这是有意保留的两条入口（README: 发行版用宿主内一键安装；install.ps1 + BAT 给无界面/脚本化场景），
  但两套实现各自维护 BepInEx 版本、插件路径、配置路径与卸载语义。任何一边改动而另一边没跟，
  用户会得到两套行为不同的安装结果（且都不会报错）。本脚本把关键常量做成机器检查。

  退出码：0 = 一致；1 = 发现分叉（会列出差异）。

.EXAMPLE
  pwsh -NoProfile -File CtsStudio\_test\check-prereq-sync.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$repo = Split-Path -Parent (Split-Path -Parent $here)
$installPath = Join-Path $repo 'deploy\install.ps1'
$prereqPath = Join-Path $repo 'CtsStudio\Core\Prereq.cs'

if (-not (Test-Path -LiteralPath $installPath)) { throw "找不到 $installPath" }
if (-not (Test-Path -LiteralPath $prereqPath)) { throw "找不到 $prereqPath" }

$ps = Get-Content -LiteralPath $installPath -Raw -Encoding UTF8
$cs = Get-Content -LiteralPath $prereqPath -Raw -Encoding UTF8

function Get-One([string]$text, [string]$pattern, [string]$label) {
    $m = [regex]::Match($text, $pattern)
    if (-not $m.Success) { throw "未能从源码里解析出「$label」（正则：$pattern）" }
    return $m.Groups[1].Value
}

$checks = @()

# 1) BepInEx 官方包文件名
$zipPs = Get-One $ps "BepInExZip\s*=\s*'([^']+)'" 'install.ps1 BepInExZip'
$zipCs = Get-One $cs 'BepInExZipName\s*=\s*"([^"]+)"' 'Prereq.cs BepInExZipName'
$checks += [pscustomobject]@{ Item = 'BepInEx 包文件名'; Ps = $zipPs; Cs = $zipCs }

# 2) 插件 dll 文件名
$dllPs = Get-One $ps "AgentDll\s*=\s*'([^']+)'" 'install.ps1 AgentDll'
$dllCs = Get-One $cs 'AgentDllName\s*=\s*"([^"]+)"' 'Prereq.cs AgentDllName'
$checks += [pscustomobject]@{ Item = '插件 dll 文件名'; Ps = $dllPs; Cs = $dllCs }

# 3) 插件配置文件相对路径
$cfgPs = Get-One $ps "(config\\local\.cts\.agent\.cfg|config/local\.cts\.agent\.cfg)" 'install.ps1 配置路径'
$cfgCs = Get-One $cs 'AgentConfigRel\s*=\s*@"([^"]+)"' 'Prereq.cs AgentConfigRel'
# 基准目录不同：install.ps1 相对 BepInEx 目录，Prereq.cs 相对游戏根 → 归一化后比较
$cfgPsNorm = 'BepInEx/' + (($cfgPs -replace '\\', '/') -replace '^BepInEx/', '')
$cfgCsNorm = ($cfgCs -replace '\\', '/') -replace '^BepInEx/', 'BepInEx/'
$checks += [pscustomobject]@{ Item = '插件配置相对路径'; Ps = $cfgPsNorm; Cs = $cfgCsNorm }

# 4) 插件目标目录（必须都是 BepInEx\plugins）
$pluginDirPs = if ($ps -match "pluginsDir\s*=\s*Join-Path\s+\`$bepinexDir\s+'plugins'") { 'BepInEx\plugins' } else { '(未识别)' }
$pluginDirCs = if ($cs -match '"BepInEx",\s*"plugins"') { 'BepInEx\plugins' } else { '(未识别)' }
$checks += [pscustomobject]@{ Item = '插件目标目录'; Ps = $pluginDirPs; Cs = $pluginDirCs }

# 5) 卸载语义：两边都要能「只卸插件」和「连 BepInEx 一起卸」
$unloadPs = ((@('-Uninstall') | Where-Object { $ps -match [regex]::Escape($_) } | Measure-Object).Count -eq 1) -and ($ps -match '-RemoveBepInEx')
$unloadCs = ($cs -match 'Uninstall\s*\(') -and ($cs -match 'RemoveBepInEx|UninstallMode|BepInEx')
$checks += [pscustomobject]@{ Item = '卸载语义（插件 / 连 BepInEx）'; Ps = if ($unloadPs) { '支持' } else { '缺失' }; Cs = if ($unloadCs) { '支持' } else { '缺失' } }

Write-Host '== 一键安装双实现同步检查 =='
Write-Host ("install.ps1 : " + $installPath)
Write-Host ("Prereq.cs   : " + $prereqPath)
Write-Host ''
$fail = 0
foreach ($c in $checks) {
    $ok = ($c.Ps -eq $c.Cs)
    if (-not $ok) { $fail++ }
    Write-Host ("{0} {1,-24} install.ps1={2}  Prereq.cs={3}" -f ($(if ($ok) { 'PASS' } else { 'FAIL' })), $c.Item, $c.Ps, $c.Cs)
}
Write-Host ''
if ($fail -gt 0) {
    Write-Host "FAIL 双实现已分叉 $fail 处：改一处必须同步另一处（deploy/install.ps1 ↔ CtsStudio/Core/Prereq.cs）" -ForegroundColor Red
    exit 1
}
Write-Host 'PASS 关键常量一致（双实现是有意保留的两条入口，改动请两边同步）' -ForegroundColor Green
exit 0
