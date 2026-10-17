# ============================================================================
#  UiProbe.ps1 —— CTS Studio UI 测试辅助（按元素 key 点击，禁止硬编码坐标）
# ----------------------------------------------------------------------------
#  为什么存在：WebView2 的 DOM 不暴露给 Windows UI Automation，外部脚本拿不到
#  「按钮在哪」。硬编码像素坐标在窗口被拖动/缩放/换 DPI 后必然失效。
#
#  解法：宿主把前端上报的元素矩形换算成屏幕物理像素，写到
#        %APPDATA%\CtsStudio\ui-probe.json
#  本脚本只读该文件，按 key 查坐标 → 点击其中心。窗口怎么变都不会点错。
#
#  关键约束（务必遵守）：
#    1. 任何点击前先调用 Refresh-Probe，确保坐标是当前布局；
#    2. 只用 Click-Key，不要写字面坐标；
#    3. 若元素 disabled，Click-Key 会拒绝点击并报错——这本身也是断言。
#
#  用法（在 pwsh 中 dot-source）：
#    Invoke-Expression (Get-Content .\CtsStudio\_test\UiProbe.ps1 -Raw -Encoding UTF8)
#    Initialize-UiProbe
#    Click-Key '[data-view="agent"]'
#    Click-Key '#agentToggle'
# ============================================================================

# 探针文件位置取决于宿主的数据目录：
# 正常情况下是 %APPDATA%\CtsStudio，但当 %APPDATA% 不可写时宿主会回落到
# %LOCALAPPDATA% 或程序目录下的 .CtsStudioData（见 AppSettings.ResolveConfigDir）。
# 所以这里取「最新生成」的那一份，而不是写死 %APPDATA%。
function Get-ProbePath {
    $candidates = @(
        (Join-Path $env:APPDATA      'CtsStudio\ui-probe.json'),
        (Join-Path $env:LOCALAPPDATA 'CtsStudio\ui-probe.json')
    )
    # 注意：本脚本常以 Invoke-Expression 加载，此时 $PSScriptRoot 为空，
    # 程序目录只能从「已运行进程的可执行路径」反推；拿不到就跳过。
    try {
        $proc = Get-Process CtsStudio -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($proc -and $proc.Path) {
            $exeDir = Split-Path -Parent $proc.Path
            $candidates += (Join-Path $exeDir '.CtsStudioData\ui-probe.json')
            $candidates += (Join-Path (Split-Path -Parent $exeDir) '.CtsStudioData\ui-probe.json')
        }
    } catch { }

    $best = $null; $newest = [DateTime]::MinValue
    foreach ($c in $candidates) {
        if (Test-Path $c) {
            $t = (Get-Item $c).LastWriteTime
            if ($t -gt $newest) { $newest = $t; $best = $c }
        }
    }
    if ($best) { return $best }
    return $candidates[0]
}

$script:ProbePath = Get-ProbePath
$script:Probe = $null

# ---- Win32 / 输入注入 ------------------------------------------------------
if (-not ('CtsUiNative' -as [type])) {
    Add-Type -AssemblyName System.Drawing
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class CtsUiNative {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, IntPtr dwExtraInfo);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int X, int Y, int cx, int cy, uint flags);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    public const uint LEFTDOWN = 0x0002, LEFTUP = 0x0004, WHEEL = 0x0800;
}
'@
}

function Initialize-UiProbe {
    <#
      启动（或接管）CTS Studio 宿主并等待探针文件就绪。
      参数 -Restart 先杀掉已有进程；-Width/-Height 指定窗口尺寸（用于分辨率测试）。
    #>
    param(
        [switch]$Restart,
        [int]$Width = 0,
        [int]$Height = 0,
        [int]$TimeoutSec = 30
    )

    if ($Restart) {
        Get-Process CtsStudio -ErrorAction SilentlyContinue | Stop-Process -Force
        Start-Sleep -Milliseconds 700
    }

    # 相对本脚本解析（仓库可放任意盘符/路径，不再硬编码）
    $exe = Join-Path (Split-Path -Parent $PSScriptRoot) 'bin\Release\CtsStudio.exe'
    if (-not (Get-Process CtsStudio -ErrorAction SilentlyContinue)) {
        Remove-Item $script:ProbePath -ErrorAction SilentlyContinue
        Start-Process $exe
    }

    # 等探针文件出现且足够新
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $script:ProbePath) { break }
        Start-Sleep -Milliseconds 300
    }
    if (-not (Test-Path $script:ProbePath)) {
        throw "探针文件未生成：$script:ProbePath"
    }

    if ($Width -gt 0 -and $Height -gt 0) {
        Resize-Window -Width $Width -Height $Height
    } else {
        Refresh-Probe
    }
}

function Get-HostWindow {
    <#
      返回宿主主窗口句柄与矩形（屏幕物理像素）。

      关键：窗口最小化时 GetWindowRect 会返回 (-32000,-32000) 哨兵坐标，
      据此算出的点击坐标全部落在屏幕外（表现为"点了没反应"）。
      所以这里先做状态归一化：IsIconic → 还原；再用 IsOnScreen 兜底校验。
    #>
    param([switch]$NoRestore)

    $p = Get-Process CtsStudio -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $p) { throw 'CTS Studio 未运行' }
    $p.Refresh()
    $h = $p.MainWindowHandle
    if ($h -eq [IntPtr]::Zero) { throw '宿主主窗口句柄为空' }

    if (-not $NoRestore -and [CtsUiNative]::IsIconic($h)) {
        [void][CtsUiNative]::ShowWindow($h, 9)   # SW_RESTORE
        Start-Sleep -Milliseconds 420
    }

    $r = New-Object CtsUiNative+RECT
    [void][CtsUiNative]::GetWindowRect($h, [ref]$r)
    $left = $r.Left; $top = $r.Top
    $width = $r.Right - $r.Left
    $height = $r.Bottom - $r.Top

    # 哨兵值兜底：窗口可能被挪到屏幕外（GetWindowRect 报 -32000 一类）。
    # 这种几何绝不能传给点击逻辑，就地搬回主屏。
    if ($left -le -30000 -or $top -le -30000 -or $width -le 0 -or $height -le 0) {
        if ($NoRestore) {
            throw ("窗口几何异常且 -NoRestore 已指定：left={0} top={1} w={2} h={3}" -f $left,$top,$width,$height)
        }
        $left = 200; $top = 120
        if ($width -le 0) { $width = 1280 }
        if ($height -le 0) { $height = 820 }
        [void][CtsUiNative]::SetWindowPos($h, [IntPtr]::Zero, $left, $top, $width, $height, 0x0040)
        Start-Sleep -Milliseconds 500
        [void][CtsUiNative]::GetWindowRect($h, [ref]$r)
        $left = $r.Left; $top = $r.Top
        $width = $r.Right - $r.Left
        $height = $r.Bottom - $r.Top
    }

    [pscustomobject]@{
        Handle = $h
        Process = $p
        Left = $left; Top = $top
        Width = $width; Height = $height
        Maximized = [CtsUiNative]::IsZoomed($h)
    }
}

function Resize-Window {
    <# 把宿主窗口调整到指定尺寸并置前，然后刷新探针 #>
    param([int]$Width, [int]$Height)

    $w = Get-HostWindow
    $flags = 0x0040 -bor 0x0004   # SWP_SHOWWINDOW | SWP_NOZORDER
    [void][CtsUiNative]::ShowWindow($w.Handle, 9)   # SW_RESTORE
    [void][CtsUiNative]::SetWindowPos($w.Handle, [IntPtr]::Zero, $w.Left, $w.Top, $Width, $Height, $flags)
    Start-Sleep -Milliseconds 900
    Refresh-Probe
}

function Refresh-Probe {
    <#
      等待探针文件「更新」（而不是简单地重新读旧文件）。
      做法：记录当前 mtime → 给宿主发一次 probeRequest 不方便（无宿主入向通道），
      所以改为：先读现有文件；若需要强制刷新，可通过调整窗口 1px 触发 resize。
      这里默认等到文件 mtime 变化或超时，返回最新内容。
    #>
    param([int]$TimeoutMs = 3000)

    $oldMtime = $null
    if (Test-Path $script:ProbePath) {
        $oldMtime = (Get-Item $script:ProbePath).LastWriteTimeUtc
    }

    # 触发一次 resize（改变 1px 再还原），让前端重算并上报
    $w = Get-HostWindow
    [void][CtsUiNative]::SetWindowPos($w.Handle, [IntPtr]::Zero, $w.Left, $w.Top, $w.Width - 1, $w.Height, 0x0004)
    Start-Sleep -Milliseconds 260
    [void][CtsUiNative]::SetWindowPos($w.Handle, [IntPtr]::Zero, $w.Left, $w.Top, $w.Width, $w.Height, 0x0004)

    $deadline = (Get-Date).AddMilliseconds($TimeoutMs)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 150
        if (Test-Path $script:ProbePath) {
            $m = (Get-Item $script:ProbePath).LastWriteTimeUtc
            if ($m -ne $oldMtime) { break }
        }
    }

    $script:ProbePath = Get-ProbePath; $script:Probe = Get-Content -Raw -Encoding UTF8 $script:ProbePath | ConvertFrom-Json
    return $script:Probe
}

function Get-ProbeElement {
    <# 按 key 取元素；找不到时返回 $null #>
    param([string]$Key)

    if (-not $script:Probe) { Refresh-Probe | Out-Null }
    $e = $script:Probe.elements | Where-Object { $_.key -eq $Key } | Select-Object -First 1
    return $e
}

function Scroll-ProbeElement {
    <#
      把位于视口之外的探针元素滚动到可见区。
      为什么需要：小窗口下页面内容高于视口，#target 那一行会掉到视口以下，
      探针上报的 y 就落在内容区外，照着点会点到别处。这里模拟用户滚动，
      滚动后重新刷新探针拿新坐标。

      方向：元素在可视区「下方」就向下滚，在「上方」就向上滚。
      只朝一个方向滚会在「先点下面的元素、再点上面的元素」时永远滚不回来。
    #>
    param([Parameter(Mandatory = $true)][string]$Key)

    for ($i = 0; $i -lt 10; $i++) {
        Refresh-Probe | Out-Null
        $e = Get-ProbeElement -Key $Key
        if (-not $e) { return $false }
        if (-not $e.offscreen) { return $true }

        $contentTop = $script:Probe.contentOrigin.y
        $contentBottom = $script:Probe.contentOrigin.y + $script:Probe.contentOrigin.h

        # 判断该往哪边滚
        if ($e.y -lt $contentTop) {
            $wheel = [uint32]120        # 向上：WHEEL_DELTA 正数
        } else {
            $wheel = [uint32]::MaxValue - 119   # 向下：-120 的补码
        }

        $w = Get-HostWindow
        [void][CtsUiNative]::SetForegroundWindow($w.Handle)
        $cx = [int]($w.Left + $w.Width / 2)
        $cy = [int]($w.Top + $w.Height / 2)
        [void][CtsUiNative]::SetCursorPos($cx, $cy)
        Start-Sleep -Milliseconds 110
        [CtsUiNative]::mouse_event([CtsUiNative]::WHEEL, 0, 0, $wheel, [IntPtr]::Zero)
        Start-Sleep -Milliseconds 330
    }
    return $false
}

# ---- 强制夺取前台（绕过 Windows 前台锁）-----------------------------------
# 问题：Windows 只允许「当前前台进程」把前台权限交给别人。脚本在后台时
# SetForegroundWindow 会被静默拒绝 → 点击落到仍然在前台的游戏窗口上，
# 表现为「点了没反应」。AttachThreadInput 把自己的线程挂到前台线程的输入
# 队列上，再配合一次 ALT 按键（系统视为用户交互），即可合法夺取前台。
if (-not ('CtsUiFocus' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class CtsUiFocus {
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr SetActiveWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, IntPtr extra);

    // 返回 true 表示宿主窗口确实拿到了前台。
    public static bool Force(IntPtr hwnd) {
        IntPtr fg = GetForegroundWindow();
        if (fg == hwnd) return true;
        uint fgThread = GetWindowThreadProcessId(fg, IntPtr.Zero);
        uint cur = GetCurrentThreadId();
        bool attached = false;
        if (fgThread != 0 && fgThread != cur) {
            attached = AttachThreadInput(fgThread, cur, true);
        }
        // ALT 按下-抬起：让系统认为发生了用户交互，从而允许前台切换
        keybd_event(0x12, 0, 0, IntPtr.Zero);
        keybd_event(0x12, 0, 2, IntPtr.Zero);
        ShowWindow(hwnd, 9);
        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);
        SetActiveWindow(hwnd);
        if (attached) AttachThreadInput(fgThread, cur, false);
        return GetForegroundWindow() == hwnd;
    }
}
"@
}

function Bring-HostToFront {
    <#
      把宿主窗口真正压到最前并拿到前台焦点。

      为什么不能只靠 SetForegroundWindow：Windows 只允许「当前前台进程」把前台
      权限交给别人，脚本（pwsh）在后台时不满足条件，调用会被静默忽略 —— 于是点击
      落到游戏窗口上，表现为「点了没反应」。

      可靠做法（与 Save-Screenshot 一致的经验）：
        1) ShowWindow(SW_RESTORE) 处理最小化；
        2) SetWindowPos 到 HWND_TOPMOST，绕过前台权限限制，窗口一定可见在最上；
        3) AppActivate 拿前台焦点，让 WebView2 收到鼠标消息；
        4) 之后立即脱离 TOPMOST，避免长期压住游戏窗口。
    #>
    $w = Get-HostWindow
    # 1) 先置 TOPMOST：保证窗口一定可见在最上层（对付最小化/被遮挡）
    # SWP_NOMOVE|SWP_NOSIZE|SWP_SHOWWINDOW = 0x0002|0x0001|0x0040
    [void][CtsUiNative]::SetWindowPos($w.Handle, [IntPtr](-1), 0, 0, 0, 0, 0x0043)
    # 2) 再用 AttachThreadInput + ALT 强夺前台焦点（否则点击不会进 WebView2）
    [void][CtsUiFocus]::Force($w.Handle)
    Start-Sleep -Milliseconds 160
    return $w
}

function Release-HostTopMost {
    <# 取消宿主窗口的 TOPMOST 状态，让游戏窗口能重新盖上来。 #>
    $w = Get-HostWindow
    # HWND_NOTOPMOST = -2，SWP_NOMOVE|SWP_NOSIZE = 0x0003
    [void][CtsUiNative]::SetWindowPos($w.Handle, [IntPtr](-2), 0, 0, 0, 0, 0x0003)
}
function Click-Key {
    <#
      按元素 key 点击其中心点（屏幕物理像素由探针给出）。

      每次点击前都会强制刷新探针：因为上一步点击可能已经改变了页面布局
      （切视图、展开面板、换行导致元素位移），用旧坐标点会点空。
      点击后再刷新一次，让调用方拿到的 Get-ProbeState 反映点击后的真实状态。

      -AllowDisabled 默认关闭：点禁用元素通常说明测试预期错了，应当报错而不是静默成功。
    #>
    param(
        [Parameter(Mandatory = $true)][string]$Key,
        [switch]$AllowDisabled,
        [int]$SettleMs = 420
    )

    # 1) 点击前刷新：确保坐标对应当前布局
    Refresh-Probe | Out-Null

    $e = Get-ProbeElement -Key $Key
    if (-not $e) {
        $avail = ($script:Probe.elements | ForEach-Object { $_.key }) -join ', '
        throw "探针里找不到元素 '$Key'。当前可用：$avail"
    }

    # 2) 元素在视口外 → 先滚动到可见（小窗口必需），否则坐标无效
    if ($e.offscreen) {
        [void](Scroll-ProbeElement -Key $Key)
        $e = Get-ProbeElement -Key $Key
        if (-not $e) { throw "滚动后找不到元素 '$Key'" }
        if ($e.offscreen) { throw "元素 '$Key' 滚动后仍在视口外，无法点击" }
    }

    if ($e.disabled -and -not $AllowDisabled) {
        throw "元素 '$Key' 处于禁用状态，拒绝点击（若确实要测禁用态，请加 -AllowDisabled）"
    }

    # 2) 窗口必须在最前，否则点击会落到别的窗口上（游戏窗口抢焦点是常态）
    $w = Bring-HostToFront
    Start-Sleep -Milliseconds 320

    # 3) 点击坐标在「激活窗口之后」重新算一遍，避免置前导致布局微调
    $e = Get-ProbeElement -Key $Key
    $x = [int]$e.cx
    $y = [int]$e.cy
    [void][CtsUiNative]::SetCursorPos($x, $y)
    Start-Sleep -Milliseconds 160
    [CtsUiNative]::mouse_event([CtsUiNative]::LEFTDOWN, 0, 0, 0, [IntPtr]::Zero)
    Start-Sleep -Milliseconds 90
    [CtsUiNative]::mouse_event([CtsUiNative]::LEFTUP, 0, 0, 0, [IntPtr]::Zero)
    Start-Sleep -Milliseconds $SettleMs

    # 4) 释放 TOPMOST，避免长期压住游戏窗口
    Release-HostTopMost

    # 5) 点击后刷新，让后续断言看到新状态
    Refresh-Probe | Out-Null

    return [pscustomobject]@{ Key = $Key; X = $x; Y = $y; Text = $e.text }
}

function Click-Point {
    <# 点击屏幕绝对坐标（仅供探针无法覆盖的场景，正常测试请用 Click-Key） #>
    param([int]$X, [int]$Y, [int]$SettleMs = 420)

    $w = Get-HostWindow
    [void][CtsUiNative]::ShowWindow($w.Handle, 9)
    [void][CtsUiNative]::SetForegroundWindow($w.Handle)
    Start-Sleep -Milliseconds 200
    [void][CtsUiNative]::SetCursorPos($X, $Y)
    Start-Sleep -Milliseconds 130
    [CtsUiNative]::mouse_event([CtsUiNative]::LEFTDOWN, 0, 0, 0, [IntPtr]::Zero)
    Start-Sleep -Milliseconds 90
    [CtsUiNative]::mouse_event([CtsUiNative]::LEFTUP, 0, 0, 0, [IntPtr]::Zero)
    Start-Sleep -Milliseconds $SettleMs
}

function Save-Screenshot {
    <# 截取宿主窗口到 png（先写 ASCII 临时路径再复制，规避中文路径问题） #>
    param([string]$Path)

    Add-Type -AssemblyName System.Drawing, System.Windows.Forms
    $w = Get-HostWindow

    # 必须先把宿主窗口压到最前，否则 CopyFromScreen 会把盖在上面的窗口截进来
    [void][CtsUiNative]::ShowWindow($w.Handle, 9)
    # HWND_TOPMOST = -1，SWP_SHOWWINDOW = 0x40
    [void][CtsUiNative]::SetWindowPos($w.Handle, [IntPtr](-1), $w.Left, $w.Top, $w.Width, $w.Height, 0x0040)
    try { (New-Object -ComObject WScript.Shell).AppActivate($w.Process.Id) | Out-Null } catch { }
    Start-Sleep -Milliseconds 650

    # 重新取矩形（置前后位置可能被系统微调）
    $w = Get-HostWindow
    $tmp = Join-Path $env:TEMP ("cts_shot_{0}.png" -f ([guid]::NewGuid().ToString('N')))
    $bmp = New-Object System.Drawing.Bitmap $w.Width, $w.Height
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($w.Left, $w.Top, 0, 0, (New-Object System.Drawing.Size $w.Width, $w.Height))
    $bmp.Save($tmp, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    Copy-Item $tmp $Path -Force
    Remove-Item $tmp -Force -ErrorAction SilentlyContinue
    return $Path
}

function Get-ProbeSummary {
    if (-not $script:Probe) { Refresh-Probe | Out-Null }
    $p = $script:Probe
    [pscustomobject]@{
        GeneratedAt = $p.generatedAt
        View = $p.view
        DpiScale = $p.dpiScale
        WindowSize = "$($p.window.width)x$($p.window.height)"
        WindowPos = "($($p.window.left),$($p.window.top))"
        ElementCount = $p.elements.Count
    }
}

function Get-ProbeState {
    <#
      读取元素当前状态（不点击）。用于断言，例如：
        (Get-ProbeState '[data-target="idea"]').checked   # 是否被选中
        (Get-ProbeState '#agentToggle').text              # 按钮文案 = 运行/停止状态
        (Get-ProbeState '#rateSlider').checked            # range 的当前 value
      -Refresh 先刷新探针（布局可能刚变化）。
    #>
    param(
        [Parameter(Mandatory = $true)][string]$Key,
        [switch]$Refresh
    )

    if ($Refresh) { Refresh-Probe | Out-Null }
    elseif (-not $script:Probe) { Refresh-Probe | Out-Null }

    $e = Get-ProbeElement -Key $Key
    if (-not $e) {
        $avail = ($script:Probe.elements | ForEach-Object { $_.key }) -join ', '
        throw "探针里找不到元素 '$Key'。当前可用：$avail"
    }
    return $e
}

function Assert-ProbeState {
    <#
      断言元素状态，失败抛异常。Expr 支持：
        -Checked      期望 checked 为 true（或等于 -Equals 给定值）
        -Text         期望 text 包含该子串
        -NotChecked   期望未选中/未激活
      用法：Assert-ProbeState '[data-target="idea"]' -Checked
    #>
    param(
        [Parameter(Mandatory = $true)][string]$Key,
        [switch]$Checked,
        [switch]$NotChecked,
        [string]$Text,
        [switch]$Refresh
    )

    $e = Get-ProbeState -Key $Key -Refresh:$Refresh
    if ($Checked) {
        if (-not $e.checked) { throw "断言失败：元素 '$Key' 期望为选中态，实际 checked=$($e.checked)（text=$($e.text)）" }
    }
    if ($NotChecked) {
        if ($e.checked) { throw "断言失败：元素 '$Key' 期望为未选中态，实际 checked=$($e.checked)（text=$($e.text)）" }
    }
    if ($Text) {
        if (("$($e.text)") -notlike "*$Text*") { throw "断言失败：元素 '$Key' 期望文本包含 '$Text'，实际为 '$($e.text)'" }
    }
    return $e
}
