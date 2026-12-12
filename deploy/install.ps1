# ============================================================================
#  CTS Studio / CtsAgent 一键部署脚本
# ----------------------------------------------------------------------------
#  做三件事：
#    1. 找到《从细胞到奇点》游戏目录（读 Steam 库清单，不用手填路径）
#    2. 若游戏还没装 BepInEx 5.4.23.5（x64），从 third_party 里的官方 zip 装进去
#    3. 把 CtsAgent.dll 放进 BepInEx\plugins
#
#  用法：
#    powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1
#    powershell ... -File install.ps1 -GameDir "D:\Steam\steamapps\common\Cell to Singularity"
#    powershell ... -File install.ps1 -Uninstall                  # 只卸 CtsAgent.dll
#    powershell ... -File install.ps1 -Uninstall -RemoveBepInEx   # 连 BepInEx 一起卸
#
#  本脚本不写注册表、不改系统设置、不联网，只在游戏目录里放文件。
#  与 CtsStudio/Core/Prereq.cs（宿主 GUI 一键安装）是有意保留的双实现：
#  改 BepInEx 版本 / 插件路径 / 配置路径 / 卸载语义必须两边同步，
#  跑 CtsStudio\_test\check-prereq-sync.ps1 可机器检查。
# ============================================================================
[CmdletBinding()]
param(
    [string]$GameDir,
    [switch]$Uninstall,
    [switch]$RemoveBepInEx,
    [switch]$SkipBepInEx,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$AppId       = '977400'
$GameExeName = 'CellToSingularity.exe'
$BepInExZip  = 'BepInEx_win_x64_5.4.23.5.zip'
$AgentDll    = 'CtsAgent.dll'
$LF = [Environment]::NewLine

# ---- 输出 ------------------------------------------------------------------
function Write-Step($msg) { Write-Host ""; Write-Host "==> $msg" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "  [OK]   $msg" -ForegroundColor Green }
function Write-Info($msg) { Write-Host "         $msg" -ForegroundColor DarkGray }
function Write-Warn2($msg){ Write-Host "  [WARN] $msg" -ForegroundColor Yellow }
function Fail($msg) {
    Write-Host ""
    Write-Host "  [FAIL] $msg" -ForegroundColor Red
    Write-Host ""
    Write-Host '部署未完成。修正后重跑本脚本即可，之前已完成的步骤会被自动跳过。' -ForegroundColor Yellow
    Read-Host '按回车退出'
    exit 1
}

# ---- 定位游戏 ---------------------------------------------------------------
function Get-SteamLibraries {
    $roots = New-Object System.Collections.Generic.List[string]
    $regs = @(
        'HKCU:\Software\Valve\Steam',
        'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam',
        'HKLM:\SOFTWARE\Valve\Steam'
    )
    foreach ($reg in $regs) {
        try {
            $p = (Get-ItemProperty -Path $reg -Name SteamPath -ErrorAction Stop).SteamPath
            if ($p) { $roots.Add(($p -replace '/', '\')) }
        } catch { }
    }
    foreach ($g in @('C:\Program Files (x86)\Steam', 'C:\Program Files\Steam', 'D:\Steam', 'E:\Steam')) {
        if (Test-Path $g) { $roots.Add($g) }
    }

    $libs = New-Object System.Collections.Generic.List[string]
    foreach ($r in ($roots | Select-Object -Unique)) {
        if (-not (Test-Path $r)) { continue }
        if (-not $libs.Contains($r)) { $libs.Add($r) }
        $vdf = Join-Path $r 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            $txt = Get-Content -LiteralPath $vdf -Raw -ErrorAction SilentlyContinue
            foreach ($m in [regex]::Matches($txt, '"path"\s+"([^"]+)"')) {
                $lib = $m.Groups[1].Value -replace '\\\\', '\'
                if ((Test-Path $lib) -and -not $libs.Contains($lib)) { $libs.Add($lib) }
            }
        }
    }
    return $libs
}

function Resolve-GameDir {
    $libs = Get-SteamLibraries
    foreach ($lib in $libs) {
        $acf = Join-Path $lib ('steamapps\appmanifest_' + $AppId + '.acf')
        if (Test-Path $acf) {
            $txt = Get-Content -LiteralPath $acf -Raw -ErrorAction SilentlyContinue
            if ($txt -match '"installdir"\s+"([^"]+)"') {
                $dir = Join-Path $lib ('steamapps\common\' + $Matches[1])
                if (Test-Path (Join-Path $dir $GameExeName)) { return $dir }
            }
        }
        $guess = Join-Path $lib 'steamapps\common\Cell to Singularity'
        if (Test-Path (Join-Path $guess $GameExeName)) { return $guess }
    }
    return $null
}

# ---- WebView2（宿主需要，与游戏无关） ---------------------------------------
function Test-WebView2 {
    $guid = '{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
    foreach ($base in @('HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients',
                        'HKLM:\SOFTWARE\Microsoft\EdgeUpdate\Clients',
                        'HKCU:\SOFTWARE\Microsoft\EdgeUpdate\Clients')) {
        try {
            $pv = (Get-ItemProperty -Path ($base + '\' + $guid) -Name pv -ErrorAction Stop).pv
            if ($pv) { return $pv }
        } catch { }
    }
    $pf86 = [Environment]::GetFolderPath('ProgramFilesX86')
    $pf   = [Environment]::GetFolderPath('ProgramFiles')
    $candidates = @(
        (Join-Path $pf86 'Microsoft\EdgeWebView\Application'),
        (Join-Path $pf   'Microsoft\EdgeWebView\Application')
    )
    foreach ($d in $candidates) {
        if ($d -and (Test-Path $d)) { return '已安装' }
    }
    return $null
}

# ============================================================================
Write-Host ""
Write-Host '========================================================' -ForegroundColor Cyan
Write-Host '  CTS Studio  一键部署' -ForegroundColor Cyan
Write-Host '========================================================' -ForegroundColor Cyan

# ---- 解析游戏目录 -----------------------------------------------------------
Write-Step '定位游戏目录'
if ($GameDir) {
    if (-not (Test-Path (Join-Path $GameDir $GameExeName))) {
        Fail "指定的目录里没有 $GameExeName ：$GameDir"
    }
    Write-Ok '使用手动指定目录'
} else {
    $GameDir = Resolve-GameDir
    if (-not $GameDir) {
        Fail ("没找到游戏。请确认已通过 Steam 安装《从细胞到奇点》(appid $AppId)，" + $LF +
              '或者用 -GameDir 手动指定，例如：' + $LF +
              '  -GameDir "D:\Steam\steamapps\common\Cell to Singularity"')
    }
    Write-Ok '已从 Steam 库中自动找到游戏'
}
Write-Info $GameDir

# ---- 游戏在跑就先让用户关掉 ------------------------------------------------
$proc = Get-Process -Name 'CellToSingularity' -ErrorAction SilentlyContinue
if ($proc) {
    if ($Uninstall) {
        Write-Warn2 '游戏正在运行，卸载的插件会在下次启动时失效'
    } elseif ($Force) {
        Write-Warn2 '游戏正在运行，按 -Force 强制继续（部署的插件要等游戏重启才生效）'
    } else {
        Fail '游戏正在运行，请先完全退出游戏再部署（否则 dll 被占用，且新插件不会加载）'
    }
}

$bepinexDir  = Join-Path $GameDir 'BepInEx'
$pluginsDir  = Join-Path $bepinexDir 'plugins'
$bepinexCore = Join-Path $bepinexDir 'core\BepInEx.dll'
$doorstop    = Join-Path $GameDir 'winhttp.dll'
$targetDll   = Join-Path $pluginsDir $AgentDll

# ---- 卸载分支 ---------------------------------------------------------------
if ($Uninstall) {
    Write-Step '卸载 CtsAgent'
    if (Test-Path $targetDll) {
        Remove-Item -LiteralPath $targetDll -Force
        Write-Ok "已删除 $targetDll"
    } else {
        Write-Info 'CtsAgent.dll 本来就不在，跳过'
    }

    $cfg = Join-Path $bepinexDir 'config\local.cts.agent.cfg'
    if (Test-Path $cfg) {
        Remove-Item -LiteralPath $cfg -Force
        Write-Ok '已删除代理配置 local.cts.agent.cfg'
    }

    if ($RemoveBepInEx) {
        Write-Step '移除 BepInEx'
        Write-Warn2 '这会一并停用游戏里所有依赖 BepInEx 的 mod'
        # changelog.txt 也是 BepInEx 官方包放到游戏根目录的，一并清掉
        foreach ($item in @('winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'changelog.txt')) {
            $p = Join-Path $GameDir $item
            if (Test-Path $p) { Remove-Item -LiteralPath $p -Force; Write-Ok "已删除 $item" }
        }
        if (Test-Path $bepinexDir) {
            Remove-Item -LiteralPath $bepinexDir -Recurse -Force
            Write-Ok '已删除 BepInEx 目录'
        }
    } else {
        Write-Info 'BepInEx 本体保留（可能有别的 mod 在用）；要一并删除请加 -RemoveBepInEx'
    }

    Write-Host ""
    Write-Host '卸载完成。' -ForegroundColor Green
    Read-Host '按回车退出'
    exit 0
}

# ---- 安装 / 校验 BepInEx ----------------------------------------------------
Write-Step '检查 BepInEx'
$hasBepInEx = (Test-Path $doorstop) -and (Test-Path $bepinexCore)

if ($hasBepInEx) {
    Write-Ok 'BepInEx 已安装，跳过'
} elseif ($SkipBepInEx) {
    Write-Warn2 '按 -SkipBepInEx 要求跳过，但 BepInEx 未装 —— CtsAgent 不会被游戏加载'
} else {
    $zip = Join-Path $PSScriptRoot ('third_party\' + $BepInExZip)
    if (-not (Test-Path $zip)) {
        Fail ("压缩包里缺少 $BepInExZip 。" + $LF +
              '请确认解压完整，或手动安装 BepInEx 5.4.23.5 x64 后重跑本脚本。')
    }
    Write-Info '正在释放 BepInEx 5.4.23.5 (x64) ...'
    try {
        Expand-Archive -LiteralPath $zip -DestinationPath $GameDir -Force
    } catch {
        Fail ("释放 BepInEx 失败：$($_.Exception.Message)" + $LF +
              '常见原因：游戏目录在受保护位置，请用管理员身份重跑。')
    }
    if (-not ((Test-Path $doorstop) -and (Test-Path $bepinexCore))) {
        Fail 'BepInEx 释放后校验失败，请手动检查游戏目录下的 winhttp.dll 与 BepInEx\core。'
    }
    Write-Ok 'BepInEx 安装完成'
}

# ---- 安装 CtsAgent.dll ------------------------------------------------------
if ($SkipBepInEx -and -not $hasBepInEx) {
    Write-Warn2 '跳过 CtsAgent 安装（没有 BepInEx 可加载它）'
} else {
    Write-Step '安装 CtsAgent 插件'
    $srcDll = Join-Path $PSScriptRoot ('plugins\' + $AgentDll)
    if (-not (Test-Path $srcDll)) {
        $alt = Join-Path $PSScriptRoot ('..\CtsAgent\bin\Release\' + $AgentDll)
        if (Test-Path $alt) { $srcDll = $alt } else {
            Fail "压缩包里缺少 plugins\$AgentDll ，请确认解压完整。"
        }
    }

    if (-not (Test-Path $pluginsDir)) {
        New-Item -ItemType Directory -Path $pluginsDir -Force | Out-Null
    }

    $same = $false
    if (Test-Path $targetDll) {
        $h1 = (Get-FileHash -LiteralPath $srcDll    -Algorithm SHA256).Hash
        $h2 = (Get-FileHash -LiteralPath $targetDll -Algorithm SHA256).Hash
        if ($h1 -eq $h2) { $same = $true }
    }

    if ($same) {
        Write-Ok '已是最新版本，跳过复制'
    } else {
        if (Test-Path $targetDll) {
            Copy-Item -LiteralPath $targetDll -Destination ($targetDll + '.bak') -Force
            Write-Info '旧版本已备份为 CtsAgent.dll.bak'
        }
        Copy-Item -LiteralPath $srcDll -Destination $targetDll -Force
        $h1 = (Get-FileHash -LiteralPath $srcDll    -Algorithm SHA256).Hash
        $h2 = (Get-FileHash -LiteralPath $targetDll -Algorithm SHA256).Hash
        if ($h1 -ne $h2) { Fail '复制后哈希不一致，请检查磁盘或杀毒软件拦截。' }
        Write-Ok 'CtsAgent.dll 已部署（哈希校验通过）'
    }
    Write-Info $targetDll
}

# ---- 宿主运行环境 -----------------------------------------------------------
Write-Step '检查 CTS Studio 运行环境'
$studioExe = Join-Path $PSScriptRoot 'CtsStudio\CtsStudio.exe'
if (Test-Path $studioExe) {
    Write-Ok '找到 CtsStudio.exe'
} else {
    Write-Warn2 '没找到 CtsStudio\CtsStudio.exe（如果你只想装游戏内插件，可以忽略）'
}

$wv2 = Test-WebView2
if ($wv2) {
    Write-Ok "WebView2 运行时：$wv2"
} else {
    Write-Warn2 '未检测到 WebView2 运行时，CTS Studio 界面会打不开'
    Write-Info '下载：https://developer.microsoft.com/microsoft-edge/webview2/ (Evergreen Runtime)'
}

# ---- 完成 -------------------------------------------------------------------
Write-Host ""
Write-Host '========================================================' -ForegroundColor Green
Write-Host '  部署完成' -ForegroundColor Green
Write-Host '========================================================' -ForegroundColor Green
Write-Host ""
Write-Host '下一步：' -ForegroundColor Cyan
Write-Host '  1. 启动游戏（Steam 正常启动即可，BepInEx 会自动注入）'
if (Test-Path $studioExe) {
    Write-Host "  2. 启动 CTS Studio：$studioExe"
    Write-Host '     两者都起来后，界面左上角应显示「已连接」。'
} else {
    Write-Host '  2. 启动 CTS Studio'
}
Write-Host ""
Write-Host '日志位置：' -ForegroundColor DarkGray
Write-Host "  游戏/BepInEx : $(Join-Path $GameDir 'BepInEx\LogOutput.log')" -ForegroundColor DarkGray
Write-Host '  宿主         : %APPDATA%\CtsStudio\logs\ctsstudio.log' -ForegroundColor DarkGray
Write-Host ""
Read-Host '按回车退出'
