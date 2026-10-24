# ============================================================================
#  发布打包脚本 —— 生成可分发的 ZIP
# ----------------------------------------------------------------------------
#  产物：build\CTS-AutoScript-v<版本>-win-x64.zip
#  内容：self-contained 的 CtsStudio（用户无需安装 .NET）+ CtsAgent.dll
#        + BepInEx 官方包 + 一键部署脚本 + README
#
#  用法：
#    powershell -NoProfile -ExecutionPolicy Bypass -File build\build-release.ps1
#    ... -Version 1.0.0        # 指定版本号（默认读 csproj）
#    ... -SkipAgent            # 只打包桌面端
# ============================================================================
[CmdletBinding()]
param(
    [string]$Version,
    [string]$Configuration = "Release",
    [switch]$SkipAgent
)

$ErrorActionPreference = 'Stop'
$LF = [Environment]::NewLine
$RepoRoot = Split-Path -Parent $PSScriptRoot
$BuildDir = Join-Path $RepoRoot 'build'
$StageDir = Join-Path $BuildDir 'staging'
$ObjDir   = Join-Path $BuildDir 'obj'

function Step($m) { Write-Host ""; Write-Host "==> $m" -ForegroundColor Cyan }
function Ok($m)   { Write-Host "  [OK]   $m" -ForegroundColor Green }
function Info($m) { Write-Host "         $m" -ForegroundColor DarkGray }
function Die($m)  { Write-Host ""; Write-Host "  [FAIL] $m" -ForegroundColor Red; exit 1 }

# ---- 版本号 ----------------------------------------------------------------
if (-not $Version) {
    $csproj = Join-Path $RepoRoot 'CtsStudio\CtsStudio.csproj'
    $raw = Get-Content -LiteralPath $csproj -Raw
    if ($raw -match '<Version>([^<]+)</Version>') { $Version = $Matches[1] } else { $Version = '0.0.0' }
}
Ok "版本 $Version"

# ---- 检查工具链 ------------------------------------------------------------
Step "检查构建环境"
try { $v = (& dotnet --version) 2>&1 } catch { Die "找不到 dotnet，请安装 .NET 8 SDK 或更高版本。" }
Ok "dotnet $v"

$wv2Ref = Join-Path $RepoRoot "CtsStudio\CtsStudio.csproj"
if (-not (Test-Path $wv2Ref)) { Die "找不到 CtsStudio.csproj，仓库结构不对？" }

# ---- 清理 ------------------------------------------------------------------
Step "清理旧产物"
if (Test-Path $StageDir) { Remove-Item $StageDir -Recurse -Force }
New-Item -ItemType Directory -Path $StageDir -Force | Out-Null
Ok "已清理"

# ---- 编译 + 发布 CtsStudio（self-contained） -------------------------------
Step "发布 CtsStudio（self-contained，用户无需装 .NET）"
$studioOut = Join-Path $StageDir "CtsStudio"
$studioProj = Join-Path $RepoRoot "CtsStudio\CtsStudio.csproj"

if (Get-Process -Name "CtsStudio" -ErrorAction SilentlyContinue) {
    Info "检测到 CtsStudio 正在运行，先结束它（否则 exe 被锁）"
    Get-Process -Name "CtsStudio" -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 800
}
& dotnet publish $studioProj -c $Configuration -r win-x64 --self-contained true -o $studioOut -p:Version=$Version -p:DebugType=none
if ($LASTEXITCODE -ne 0) { Die "CtsStudio 发布失败（退出码 $LASTEXITCODE）" }

$exe = Join-Path $studioOut "CtsStudio.exe"
if (-not (Test-Path $exe)) { Die "发布后没找到 CtsStudio.exe" }

# PDB 不随包发（体积 + 无调试需求）
Get-ChildItem -LiteralPath $studioOut -Filter *.pdb -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force
Ok "CtsStudio 发布完成"
Info ("文件数 " + (Get-ChildItem -LiteralPath $studioOut -Recurse -File).Count)

# ---- 编译 CtsAgent ---------------------------------------------------------
if (-not $SkipAgent) {
    Step "编译 CtsAgent（游戏内插件）"

    # BepInEx 参考程序集：优先用仓库内 third_party 解压出来的
    # 参考程序集解压到 build\refs，避免污染会被提交的 deploy\third_party
    $zip = Join-Path $RepoRoot "deploy\third_party\BepInEx_win_x64_5.4.23.5.zip"
    if (-not (Test-Path $zip)) { Die "缺少 $zip ，无法编译 CtsAgent。" }
    $refs = Join-Path $BuildDir "refs"
    $bepCore = Join-Path $refs "BepInEx\core"
    if (-not (Test-Path (Join-Path $bepCore "BepInEx.dll"))) {
        if (Test-Path $refs) { Remove-Item $refs -Recurse -Force }
        Info "解压 BepInEx 参考程序集到 build\refs"
        Expand-Archive -LiteralPath $zip -DestinationPath $refs -Force
    }

    # 游戏托管程序集：必须由用户机器上的游戏本体提供
    $gameDir = $env:CTS_GAMEDIR
    if (-not $gameDir) {
        $gameDir = $env:CTS_DEFAULT_GAMEDIR
    }
    if (-not $gameDir) {
        $candidates = @(
            "D:\Steam\steamapps\common\Cell to Singularity",
            "C:\Program Files (x86)\Steam\steamapps\common\Cell to Singularity"
        )
        foreach ($c in $candidates) {
            if (Test-Path (Join-Path $c "CellToSingularity.exe")) { $gameDir = $c; break }
        }
    }

    if (-not $gameDir -or -not (Test-Path (Join-Path $gameDir "CellToSingularity_Data\Managed\Assembly-CSharp.dll"))) {
        Info "找不到游戏安装目录下的托管程序集，跳过 CtsAgent"
        Info "如需打包插件，设置环境变量 CTS_GAMEDIR=<游戏目录> 后重跑"
    } else {
        Info "使用游戏目录：$gameDir"
        $agentProj = Join-Path $RepoRoot "CtsAgent\CtsAgent.csproj"
        $agentOut  = Join-Path $BuildDir "agent-out"
        if (Test-Path $agentOut) { Remove-Item $agentOut -Recurse -Force }

        & dotnet build $agentProj -c $Configuration -o $agentOut "-p:GameDir=$gameDir" "-p:BepInExCore=$bepCore" "-p:Version=$Version"
        if ($LASTEXITCODE -ne 0) { Die "CtsAgent 编译失败（退出码 $LASTEXITCODE）" }

        $dll = Join-Path $agentOut "CtsAgent.dll"
        if (-not (Test-Path $dll)) { Die "编译后没找到 CtsAgent.dll" }

        $pluginsOut = Join-Path $StageDir "plugins"
        New-Item -ItemType Directory -Path $pluginsOut -Force | Out-Null
        Copy-Item -LiteralPath $dll -Destination $pluginsOut -Force
        $h = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
        Ok "CtsAgent.dll 已就位"
        Info "SHA256 $h"
    }
}

# ---- 部署脚本与第三方 ---------------------------------------------------
Step "组装部署脚本"
$deploySrc = Join-Path $RepoRoot "deploy"
foreach ($f in @("install.ps1", "一键安装.bat", "卸载.bat")) {
    $src = Join-Path $deploySrc $f
    if (-not (Test-Path $src)) { Die "缺少 deploy\$f" }
    Copy-Item -LiteralPath $src -Destination $StageDir -Force
}

$tpDst = Join-Path $StageDir "third_party"
New-Item -ItemType Directory -Path $tpDst -Force | Out-Null
$bepZip = Join-Path $deploySrc "third_party\BepInEx_win_x64_5.4.23.5.zip"
if (Test-Path $bepZip) {
    Copy-Item -LiteralPath $bepZip -Destination $tpDst -Force
    Ok "已捆绑 BepInEx 官方包"
} else {
    Die "缺少 deploy\third_party\BepInEx_win_x64_5.4.23.5.zip"
}

# 第三方许可与说明一起进包（LGPL 合规）：优先取 deploy\，没有就回落到仓库根
foreach ($f in @("README.txt", "NOTICE.txt", "LICENSE")) {
    $src = Join-Path $deploySrc $f
    if (-not (Test-Path $src)) { $src = Join-Path $RepoRoot $f }
    if (Test-Path $src) { Copy-Item -LiteralPath $src -Destination $StageDir -Force }
    else { Info "缺少 $f（不致命）" }
}
Ok "部署脚本就绪"

# ---- 打包 ------------------------------------------------------------------
Step "生成 ZIP"
$zipName = "CTS-AutoScript-v$Version-win-x64.zip"
$zipPath = Join-Path $BuildDir $zipName
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $StageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

$sizeMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 2)
Ok "$zipPath  ($sizeMb MB)"

# ---- 校验和 ----------------------------------------------------------------
$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
$hashFile = "$zipPath.sha256"
# 必须写 LF 结尾：Set-Content 会带 CRLF，sha256sum -c 在 Git Bash / Linux 下会因文件名尾部 \r 报 "FAILED open or read"
[System.IO.File]::WriteAllText($hashFile, "$hash  $zipName`n", [System.Text.Encoding]::ASCII)
Ok "SHA256 $hash"

# ---- 摘要 ------------------------------------------------------------------
Write-Host ""
Write-Host "================ 打包完成 ================" -ForegroundColor Green
Write-Host "  产物 : $zipPath"
Write-Host "  大小 : $sizeMb MB"
Write-Host "  版本 : $Version"
Write-Host "  校验 : $hashFile"
Write-Host "==========================================" -ForegroundColor Green
Write-Host ""
Write-Host "分发时上传 zip 与 .sha256 两个文件即可。" -ForegroundColor Cyan