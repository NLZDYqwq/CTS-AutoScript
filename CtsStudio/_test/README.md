# CTS Studio UI 测试指南

> 本文档约束**所有**后续对 CTS Studio 界面的自动化测试。
> 核心原则：**永远不要写死坐标。** 先取窗口尺寸/元素位置，再点击。

---

## 1. 为什么不能硬编码坐标

界面是 WebView2 里的网页，窗口可以被用户随意拖动、缩放，还能换 DPI 的显示器。
同一个按钮在不同窗口尺寸下位置完全不同；窗口一旦被拖动，之前测出来的坐标全部作废。
更麻烦的是：**WebView2 的 DOM 不暴露给 Windows UI Automation**
（实测 `TreeScope.Descendants` 只能拿到 17 个后代，仅两个 Pane 有名称），
所以外部脚本没法靠「按控件名查找」来定位元素。

## 2. 方案：前端自检探针 + 宿主坐标换算

```
前端 app.js                      宿主 MainWindow.xaml.cs             测试脚本
──────────                       ──────────────────────              ────────
按选择器扫描可见元素
收集 key / 文本 / checked /
     disabled / offscreen
     + CSS 矩形
        │
        ├── probeResult ───────► HandleProbeResult()
                                 ① Web.PointToScreen(0,0) 得内容原点
                                 ② cssToDip = Web.ActualWidth / viewport.width
                                 ③ 屏幕坐标 = 原点 + CSS × cssToDip × dpiScale
                                        │
                                        └── 写 %APPDATA%\CtsStudio\ui-probe.json
                                                       │
                                                       └────────────► UiProbe.ps1
                                                                      按 key 查 cx/cy 点击
```

窗口位置、窗口尺寸、DPI 缩放、滚动位置全部在运行时解析，脚本里**没有任何字面坐标**。

### 探针文件

`%APPDATA%\CtsStudio\ui-probe.json`（即 `C:\Users\<用户>\AppData\Roaming\CtsStudio\ui-probe.json`）

```jsonc
{
  "generatedAt": "2026-10-17 20:29:04",
  "reason": "resize",              // boot / resize / view:agent / scroll:#xxx / host
  "view": "agent",                 // 当前页面
  "window": { "title": "CTS Studio", "left": 252, "top": 109, "width": 819, "height": 620, "state": "Normal" },
  "contentOrigin": { "x": 260, "y": 140, "w": 803, "h": 581 },   // 内容区屏幕坐标（物理像素）
  "dpiScale": 1,
  "elements": [
    {
      "key": "[data-target=\"dino\"]",
      "tag": "button",
      "text": "化石 DINO",
      "disabled": false,
      "checked": false,            // 选中态：按钮类看 class/aria，输入类看 checked/value
      "offscreen": false,          // true = 被滚动裁掉，点击前必须先滚动
      "x": 268, "y": 725.2, "w": 96, "h": 28,   // 左上角（屏幕物理像素）
      "cx": 316, "cy": 739.2                     // 中心点，脚本点这里
    }
  ]
}
```

### 元素 key 的生成规则

| 情况 | key 形式 | 例 |
|---|---|---|
| 有 id | `#id` | `#agentToggle` |
| 有 data-* 属性 | `[data-X="值"]` | `[data-view="agent"]`、`[data-target="dino"]`、`[data-rate="35"]` |
| 都没有 | `标签:文本#序号` | `button:单次点击#42` |

**新增 UI 元素无需改任何代码**：探针按选择器扫描（所有 `button/input/select/textarea`、
`.nav-item[data-view]`、`[data-target]`、`[data-rate]`、`[data-sort]`、`[data-theme-value]`、
`[role="radio"]`、`.chip`、`.segment`、`.switch-row`），自动覆盖。

### 只读读数元素

统计卡片这类不可点击但测试要断言数值的元素，在 HTML 上加 `data-probe` 属性即可进探针：

```html
<div class="mini-value" id="mTapCount" data-probe>0</div>
```

---

## 3. 使用方法

```powershell
# 本机执行策略禁止 dot-source .ps1，必须用 Invoke-Expression 加载（否则报
# "because running scripts is disabled on this system"）
Invoke-Expression (Get-Content '.\CtsStudio\_test\UiProbe.ps1' -Raw -Encoding UTF8)

# 启动宿主并等探针就绪（-Restart 先杀旧进程；可指定初始窗口尺寸）
Initialize-UiProbe -Restart -Width 1280 -Height 820

# 按 key 点击（内部自动：刷新探针 → 必要时滚动 → 置前窗口 → 重算坐标 → 点击）
Click-Key '[data-view="agent"]'
Click-Key '[data-target="dino"]'
Click-Key '#agentToggle'

# 断言状态（失败抛异常）
Assert-ProbeState '[data-target="dino"]' -Checked
Assert-ProbeState '[data-target="evo"]'  -NotChecked
Assert-ProbeState '#agentToggle'         -Text '运行中'

# 读取状态
(Get-ProbeState '#mTapCount' -Refresh).text

# 改变窗口尺寸后继续点（坐标自动重算）
Resize-Window -Width 820 -Height 620

# 截图（会先把窗口压到最前，否则会截到盖在上面的窗口）
Save-Screenshot -Path ".\CtsStudio\_check\shot.png"
```

### 可用函数

| 函数 | 说明 |
|---|---|
| `Initialize-UiProbe [-Restart] [-Width N] [-Height N] [-TimeoutSec 30]` | 启动宿主并等待探针文件 |
| `Get-HostWindow` | 返回 Handle/Left/Top/Width/Height（自动从最小化/离屏恢复） |
| `Resize-Window -Width -Height` | 调整窗口并刷新探针 |
| `Refresh-Probe [-TimeoutMs 3000]` | 触发一次 1px resize 让前端重报，等待文件更新后解析 |
| `Get-ProbeElement -Key` | 取元素对象（含 cx/cy/checked/offscreen…） |
| `Get-ProbeState -Key [-Refresh]` | 读元素当前状态（断言用） |
| `Assert-ProbeState -Key [-Checked] [-NotChecked] [-Text 子串]` | 状态断言，失败抛异常 |
| `Click-Key -Key [-AllowDisabled] [-SettleMs 420]` | **按 key 点击**，唯一的正规点击方式 |
| `Scroll-ProbeElement -Key` | 把视口外元素滚进可视区（双向） |
| `Save-Screenshot -Path` | 截图 |
| `Get-ProbeSummary` | 打印摘要（视图/尺寸/DPI/元素数） |

`Click-Point -X -Y` 只是兜底，正常测试**禁止使用**。

---

## 4. 踩过的坑（务必避免重犯）

| 坑 | 现象 | 解决 |
|---|---|---|
| 窗口最小化 | `GetWindowRect` 返回 `(-32000,-32000)`，点击全落屏幕外 | `Get-HostWindow` 内用 `IsIconic` 检测并 `SW_RESTORE`，哨兵值再兜底搬回主屏 |
| 元素在视口外 | 小窗口下点击目标 chip 的 y 超出内容区，点空 | 探针上报 `offscreen`；`Click-Key` 自动 `Scroll-ProbeElement` 再点 |
| 单向滚动 | 先点下面的元素再点上面的，滚不回来 | `Scroll-ProbeElement` 按元素与内容区上下关系决定滚动方向 |
| 切视图残留滚动 | 从长页面切到短页面，新页从中段开始显示 | `switchView()` 里 `content.scrollTop = 0` |
| 点击前不刷新 | 上一步改变了布局，用旧坐标点空 | `Click-Key` 点击前后各 `Refresh-Probe` 一次 |
| 首次点击丢失 | 窗口刚启动未激活，第一下点击被吞 | `Click-Key` 内 `SetForegroundWindow` + `AppActivate` + 320ms 等待 |
| 截图截到别的窗口 | 截到盖在上面的聊天窗口 | `Save-Screenshot` 先 `SetWindowPos(HWND_TOPMOST)` + `AppActivate` + 650ms |
| `mouse_event` 负数 | `WHEEL` 向下传 -120 报 `Cannot convert to UInt32` | 用补码：`[uint32]::MaxValue - 119` |
| PowerShell 类型名复用 | 同一会话 `Add-Type` 报 `Cannot add type` | 用 `if (-not ('CtsUiNative' -as [type]))` 守卫 |
| 点禁用元素 | 代理未连接时控件禁用，点击静默失败 | `Click-Key` 默认拒绝点 `disabled` 元素并报错（这本身是断言） |
| **窗口拿不到前台焦点** | `Click-Key` 全部返回成功，但 `view` 始终不变 —— 游戏窗口占着前台，宿主只是 TOPMOST；后台进程调 `SetForegroundWindow` 被系统**静默拒绝** | `Click-Key` 改走 `Bring-HostToFront`：`CtsUiFocus.Force()` 用 `AttachThreadInput` 挂到前台线程 + ALT 键事件伪造用户交互，再 `BringWindowToTop`/`SetForegroundWindow`/`SetActiveWindow`；点完 `Release-HostTopMost` |
| 子元素压住父标签 | 紧凑模式下点次级标签实际点到里面的圆按钮（两者中心仅差 4px） | 按钮改 `position:absolute` 贴右，父项 `flex-direction:row` + `padding-right` 留位；写测试时断言两者 `cx/cy` 距离 > 10px |
| 状态无法断言 | 标签/按钮的 `checked` 只反映"选中"，不反映"运行中" | 组件上补 `aria-pressed`（`probeChecked` 已支持读 `aria-checked`/`aria-pressed`/`aria-selected` + `.active/.is-active/.selected`） |

---

## 5. 分辨率自适应断点

`styles.css` 末尾有独立的一整块「分辨率自适应」，改动时注意**必须留在文件末尾**，
否则会被前面的规则覆盖。

| 断点 | 变化 |
|---|---|
| `min-width: 1600px` | 侧栏 232px、字号略放大 |
| `min-width: 1400px` | 字号放大 |
| `max-width: 1100px` | 代理面板由两列变单列 |
| `max-width: 900px` | 侧栏收成 64px 图标模式（隐藏文字/品牌名/副标题） |
| `max-width: 680px` | 统计卡片两列、主开关独占一行、工具栏满宽 |
| `max-height: 720px` | 压缩纵向留白 |

弹性尺寸用 `clamp()`：`--sidebar-w: clamp(180px, 17vw, 220px)`、
`--topbar-h: clamp(58px, 7.2vh, 66px)`、内容内边距 `clamp(14px, 2.2vw, 26px)` 等。

窗口最小尺寸：`MinWidth=680`、`MinHeight=520`（原为 960×600，比断点还大，自适应永远触发不到）。

## 6. 窗口几何持久化

`AppSettings` 保存 `windowWidth/windowHeight/windowLeft/windowTop/windowMaximized`（WPF DIP 单位）。
启动时 `ApplySavedGeometry()` 应用，但有两道保护：

1. 尺寸必须 `>= MinWidth/MinHeight`，否则用 XAML 默认值；
2. 位置必须与某块屏幕工作区有 ≥100×100 交集（`IsOnAnyScreen`），否则保留 `CenterScreen`
   —— 换了显示器/分辨率后旧坐标可能完全在屏幕外，不能盲目照搬。

最大化时保存 `RestoreBounds`（还原后的矩形），否则下次打开就回不到原尺寸了。

---

## 7. 写新测试的标准流程

```powershell
# 本机执行策略禁止 dot-source .ps1，必须用 Invoke-Expression 加载
Invoke-Expression (Get-Content '.\CtsStudio\_test\UiProbe.ps1' -Raw -Encoding UTF8)
Initialize-UiProbe -Restart -Width 1280 -Height 820 | Out-Null

$fail = 0
function T($name, [scriptblock]$body) {
  try { & $body; "  PASS  $name" }
  catch { $fail++; "  FAIL  $name  →  $($_.Exception.Message)" }
}

T "切到自动点击页" {
  Click-Key '[data-view="agent"]' | Out-Null
  if ($script:Probe.view -ne 'agent') { throw "视图是 $($script:Probe.view)" }
}

T "选中化石 DINO" {
  Click-Key '[data-target="dino"]' | Out-Null
  Assert-ProbeState '[data-target="dino"]' -Checked | Out-Null
}

"失败 $fail 项"
if ($fail -gt 0) { exit 1 }
```

**要测新窗口尺寸？** 把 `Resize-Window -Width N -Height N` 塞进循环即可，
坐标每次自动重算，不用改任何断言。

### 断言写法注意（踩过）

PowerShell 的 `-match` 与 `-and` 有优先级陷阱，下面这行是**错的**：

```powershell
$p.elements | Where-Object { $_.key -match 'data-target' -and $_.checked }   # 解析错误
```

必须加括号：

```powershell
$p.elements | Where-Object { ($_.key -match 'data-target') -and $_.checked }
```

写错的后果是"产品明明正常，测试报 FAIL"，排查时先怀疑断言本身。

## 8. 状态字段透传对账（check-status-fields.ps1）

插件 → 宿主 → 前端是一条**手工维护**的字段链：插件 `AgentServer` 序列化状态，
宿主 `AgentClient.ToFrontendJson` 用白名单逐字段转发，前端 `app.js` 读字段。
白名单漏一个字段，界面就会静默显示旧值/默认值（v1.3.6 的 `realityBuyMode`，
以及后来发现的 `tapProgressBar` / `autoRewardOn`，都是这么漏的）。

```powershell
# 退出码：0 = PASS；1 = 有字段前端在读但宿主没转发；2 = 对账清单本身没覆盖住状态读取位置
pwsh -NoProfile -File CtsStudio\_test\check-status-fields.ps1
```

规则：
- 扫描 `$StatusFns` 清单里的状态读取函数（形参读 `<param>.<field>`），
  以及全文件的 `lastAgentStatus.<field>`、`state.agent.<field>`；
- 差集必须被 `AgentClient.cs` 的 `Copy(src, obj, "x")` 或默认值段覆盖；
- `$KnownOptional` 只放**前端自己显式判过 undefined/null** 的历史字段，新增条目必须写原因；
- 新增读取状态的前端函数要加进 `$StatusFns`，否则脚本以退出码 2 直接提示。

红/绿对照（验证检查本身有效）：

```powershell
git show 461b4ac:CtsStudio/Core/AgentClient.cs > $env:TEMP\AgentClient.before.cs
pwsh -NoProfile -File CtsStudio\_test\check-status-fields.ps1 -AgentClientPath $env:TEMP\AgentClient.before.cs
# 期望 FAIL 并列出 v1.3.6 修复前的 5 个漏传：
# autoRewardOn / realityBuyMode / realityFallbackToCost / tapProgressBar / tapTargetsSelected
```

发布前建议跑一次；它不依赖游戏或宿主，纯静态检查。

## 9. 一键安装双实现同步（check-prereq-sync.ps1）

前置安装有两套**有意保留**的实现：
- 宿主 GUI：`CtsStudio/Core/Prereq.cs`（发行版普通用户走这条）
- 无界面 / 脚本化：`deploy/install.ps1` + `一键安装.bat` / `卸载.bat`

两套各自维护 BepInEx 版本、插件目标路径、配置路径与卸载语义，一边改了另一边没跟
不会报错，只会让用户拿到两套行为不同的安装结果。

```powershell
# 退出码：0 = 一致；1 = 发现分叉（会列出差异行）
pwsh -NoProfile -File CtsStudio\_test\check-prereq-sync.ps1
```

检查项：BepInEx 包文件名、插件 dll 文件名、插件配置相对路径（两边基准目录不同，已归一化）、
插件目标目录、卸载语义（只卸插件 / 连 BepInEx 一起卸）。

改任一侧的安装行为后跑一次；分叉时按提示同步另一侧。
