<div align="center">

# CTS AutoScript

《从细胞到奇点》(Cell to Singularity) 的自动化桌面工具

七个自动化函数 · 自动重启 · 预测矩阵 · 内置前置安装

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-lightgrey)]()
[![Version](https://img.shields.io/badge/version-1.3.3-brightgreen)](../../releases/latest)

![函数总览](docs/screenshots/functions-dark.png)

</div>

---

## 这是什么

CTS AutoScript 把原 BepInEx 插件 `CtsAuto` 的功能重做成一个**独立桌面程序**：

- **`CtsStudio`** —— WPF + WebView2 桌面端（界面是纯 HTML/CSS/JS，无框架无构建）
- **`CtsAgent`** —— 一个很薄的游戏内 BepInEx 插件，只负责执行点击和回报状态

### 为什么要拆成两半

自动点击必须调用游戏进程内的 `TapEmptySpace.ExecuteTriggerBackgroundTap()`，
才能和真人点击走**完全同一条代码路径**（包括 PlayFab 活跃度上报）。
外部模拟鼠标既保真度不足，又会误触界面元素。

所以游戏内只留一个薄代理，所有界面、存档解析、交互逻辑都在独立程序里，
两者通过命名管道 `CtsStudio.Agent` 通信（一行一条 JSON）。


## 快速开始

### 方式一：下载发行版（推荐）

1. 到 [Releases](../../releases/latest) 下载 `CTS-AutoScript-v*-win-x64.zip`
2. 解压到任意目录，双击 `CtsStudio\CtsStudio.exe`
3. 到 **设置 → 游戏集成** 点 **一键安装前置**
   （自动定位游戏目录、按需安装 BepInEx、部署插件，进度实时显示在日志页）
4. 启动游戏，宿主会自动连上

发行包是 **self-contained** 的，不需要事先安装 .NET 运行时。
设置里也有 **卸载插件** / **彻底卸载** 两档，卸载同样不需要手动翻目录。
`一键安装.bat` 保留给无界面 / 脚本化场景（`一键安装.bat -GameDir <路径>`）。

### 方式二：从源码构建

**环境要求**：Windows 10/11、.NET 8 SDK（或更高）、游戏本体

```bash
git clone https://github.com/NLZDYqwq/CTS-AutoScript.git
cd CTS-AutoScript
```

```powershell
# 打包（会自动编译两个工程，产出 build\CTS-AutoScript-v<版本>-win-x64.zip）
powershell -NoProfile -ExecutionPolicy Bypass -File build\build-release.ps1
```

只编译不打包：

```powershell
# 桌面端（先结束 CtsStudio 进程，否则 exe 被锁）
Get-Process CtsStudio -ErrorAction SilentlyContinue | Stop-Process -Force
dotnet build CtsStudio -c Release

# 游戏内插件（需要游戏目录提供托管程序集）
dotnet build CtsAgent -c Release -p:GameDir="D:\Steam\steamapps\common\Cell to Singularity"
```


## 界面

| 函数总览（浅色） | 日志（普通 / 详细两档） |
|---|---|
| ![浅色](docs/screenshots/functions-light.png) | ![日志](docs/screenshots/logs.png) |

| 设置（游戏集成与一键安装前置） |
|---|
| ![设置](docs/screenshots/settings.png) |

侧栏只保留 **函数 / 统计 / 日志 / 更新 / 设置** 五个入口。
七个函数各自有独立页面，橙色大按钮管总开关，参数随时可改——关掉函数不会锁住设置。


## 功能

| 模块 | 说明 |
|---|---|
| 自动点击 | 速率 1–50/s，可选遵守游戏自身 50 次/秒限流，多货币目标，按仿真自动灰化 |
| 自动领奖励 | 加速、机器人与离线奖励自动领取，支持机器人续能策略 |
| 购买 · 进化技术 | 只在进化/技术面板内出手，跳过买不起与未解锁条目 |
| 购买 · 生命文明 | 列表由游戏研究树推导并自动同步，支持推图模式、按成本或按性价比排序 |
| 自动重启 | 系统建议重启时跳过动画直接飞升，重启后把现实币花在现实引擎升级上 |
| 预测矩阵 | 按系统推荐切换目标，场上可升级的直接升 |
| 活动推图 | 活动场景内按推演选购买顺序（升级 / 生成器），显示「场上 / 全部」两个预计完成时间 |
| 游戏内插件开关 | 设置页可一键停用 / 启用插件（写删标记文件，不依赖游戏能否启动） |
| 统计 | 当前模拟类型、各货币存量、累计购买与重启次数 |
| 更新 / 前置 | 内置版本检查、一键安装与卸载 BepInEx 前置 |
| 日志 | 宿主与插件日志实时推送，分普通 / 详细两档 |
| 分辨率自适应 | 侧栏/留白/字号全部 `clamp()`，680×520 到超宽屏都可用 |

**函数总览页**可以一眼看到七个函数的运行状态，直接开关、固定到侧栏，
点卡片其它位置进入对应详情页。

> 需求的模拟（活动 / 恐龙 / 超越时空）里，只有主模拟能开自动重启与预测矩阵；
> 切走时自动暂停，切回来时按你切走前的状态恢复。


## 自动重启的重启条件

自动重启页会把决定能否重启的每一条条件列出来，满足标绿 ✔、不满足标红 ✘ 并给出原因：

| 条件 | 不满足时显示 |
|---|---|
| 开关 | 已关闭 |
| 飞升 | 进行中（正在飞升，不叠加第二次） |
| 时光 | 播放中（时光流动动画未结束，打断会让重启后的 UI 错乱） |
| 闸门 | 重启保护期内 / 等待新宇宙开始（此期间所有自动化停手） |
| 冷却 | 还需 N 秒（两次重启至少间隔 90 秒） |
| 时间 | 未到（按时间模式下距上次重启的时间） |
| 罐 | 未满（飞升罐不足需求；满足需求即算满） |

> 重启后闸门会一直锁到「新宇宙真正开始」（检测到银行存款发生变化）才放行购买，
> 避免在「开始模拟」界面就下手把存档写坏。


## 更新日志

### v1.3.3

**活动推图 · 算法**

- 修复：某些活动的整条科技树买不动（恒满足的前置被写成 `need = -1`，与缺失条目的 -1 哨兵撞车，
  判成「前置未满足」→ 候选 0 项）。修复后候选 0 → 53。
- 修复：解锁链只看一跳导致的「等待解锁」死锁（`生成器A → 生成器B → 目标` 中间隔了非目标节点，
  被误判为「解锁不了任何东西」）。改为沿前置边传递搜索。
- 修复：5% 改善阈值在两侧都「无法估算」时比值恒为 1.0，导致整轮取消购买、长时间零购买。
- 新增：生成器分「开门型 / 纯收益型」——开门型不受回本窗口约束、门槛满足即停买；全锁时不再乱买。
- 新增：开门成本计入 ETA，算不出可信值时不显示（不再自相矛盾地报「0 秒」）。
- 修正：加速 buff 的倍率口径（游戏的 `incomeRate()` 内部已含 `PRODUCTION_RATE`，
  原来再乘一次是重复计 4 倍；进度条收益则需单独补乘）。

**活动推图 · 进度条节点（新功能）**

- 活动里「点一下才跑条、跑满给货币」的节点（如蜜蜂）现在会自动点击：调用游戏自己的
  `TryTriggerItem`，跑完一圈自动重新开始；开关在「自动点击 → 选项 → 自动点进度条」。
- 这类节点的收入按游戏口径计入模型：`满条结算 / 单圈秒数 × 加速倍率`。

**时间预测**

- 修复倒计时「变来变去、时快时慢」：总量与「场上 N 项」都改为单调承诺（只许前移）+ 5 秒节流发布，
  来源标注统一；`0 秒` 改为「可立即买」。

**自动点击**

- 恢复货币多选：可勾选要点击的货币，实际生效 = 手选 ∩ 当前模拟适用（切场景自动取交集）；
  全部不选 = 点全部适用货币。

**自动领奖励**

- 修复：改「自动加速」的子模式会把「自动领奖励」总开关顶开（总开关改为独立权威存储）。
- 修复：关闭状态下的选项选完立刻弹回、重启后选择丢失（关闭时不再改写子模式配置）。

**调试页**

- 新增：进任意活动（列出全部活动 key + 指定进入）。
- 新增：加速调试（开 4 倍 / 关加速 / 查状态）。修正原「关闭加速」写派生字段无效的问题。
- 新增：面板诊断 / 关闭常驻面板。

**工程**

- 两个巨石文件按职责拆分为 partial class：`Plugin.cs` 4514 行 → 6 个文件、
  `AutoEventPush.cs` 4668 行 → 6 个文件、`AutoReboot.cs` 2159 行 → 7 个文件。
- 决策推演改为自适应候选数：按实测单次推演耗时把候选压到 120ms 预算内，
  超预算时也不再整轮丢弃已算出的结果。
- 清理死代码与失效配置项；离线自测保持 74 项全通过。

### v1.3.2

- 修复：自动重启 + 自动购买同时开时，重启后罗吉特变负数、界面错乱（重启期间购买把半重启状态写进存档）。
- 修复：时间到了不重启（触发点两处静默守卫）+ 飞升罐 3/3 判成未满（改用大于等于）。
- 修复：手动重启后本周期不再自动重启，避免双重重启。
- 修复：重启检测移出 AutoReboot.Tick（原来首次重启后失效）。
- 新增：自动重启页显示重启条件清单（见上）。

### v1.3.1 / v1.3.0

- 活动推图重做：货币动态读取、推演比较、未解锁节点纳入整体推演、升级倍率与点击收益入模。
- 新增程序图标、算法验证结论卡片、调试页（默认隐藏）。


## 设计红线

这些不是「还没做」，是**明确不做**：

> **只做玩家在界面上点得到的事。** 不写存档、不改 `owned` / `locked`，不解锁任何东西。
>
> 自动购买走的是游戏自己的 `Calculator.BuyItem()`，并且必须同时满足「面板里有这条」
> 与「游戏判定已解锁」——绕过解锁门去买，地图上那些节点会画不出连线（前置没买）。
>
> 原插件 v0.5 曾遍历 `ItemInfo._items` 全表调用 `Calculator.BuyItem()`，
> 导致成就 / 奖杯 / 目标 / 剧情 / 研究被批量解锁——那是一次事故，功能已彻底删除。
>
> 任何「遍历游戏对象表 + 批量调用游戏事务方法」的操作，必须先按类别白名单严格过滤。


## 常见问题

**插件导致游戏打不开？**
打开 CTS AutoScript →「设置」→「游戏内插件」→ 点「停用插件」，它会写一个 BepInEx\plugins\CtsAgent.disabled 标记，
插件下次启动就不加载；删掉该文件即可恢复。

**想用调试页？**
调试页默认完全隐藏（不面向普通用户）：连点侧栏「设置」10 次解锁，解锁后可在设置里重新隐藏。

**装完之后宿主显示「未连接游戏」？**
先确认游戏已经启动并进到主界面；再看 **设置 → 游戏集成** 里的「游戏目录 / BepInEx / 插件」
三行是否都是绿色。插件版本与宿主版本不一致时重开一次游戏（插件在游戏启动时加载）。

**自动购买没反应？**
看日志页切到「详细」，会打印每一轮的漏斗：全表多少条、面板内多少条、已拥有多少、
买得起多少（已解锁 / 未解锁跳过 / 分数锁跳过）。「买得起 0」说明此刻确实没有可买项。

**能把勾掉的函数设置留住吗？**
可以。函数关掉时参数行仍然可编辑，设置存到 `%AppData%\CtsStudio`，重启宿主后恢复。

**更新检查说「未配置更新源」？**
到 **设置 → 更新源** 填 `owner/repo`（本仓库是 `NLZDYqwq/CTS-AutoScript`），留空则不做检查。


## 技术要点

### NRBF 存档解析

存档是 .NET `BinaryFormatter` 的 NRBF 线格式。用 `BinaryFormatter.Deserialize`
读真实存档会失败（`Invalid BinaryFormatter stream`），所以 `Core/Nrbf.cs` 是手写的解析器。

实现中发现三处与 MS-NRBF 文档不一致，照文档写会全盘错位：

1. `ClassInfo.memberCount` 是 **INT32**，不是 7-bit 编码整数
2. 线格式用 CLR 内部的 `InternalPrimitiveTypeE`，不是文档的 `PrimitiveTypeEnumeration`
   ——差一个 `Currency(=4)`，之后整体偏移一位
3. `AdditionalInfo` 的 `SystemClass(3)` 只有 TypeName，`Class(4)` 才带 LibraryId

### 数据驱动而不是写死列表

生命 / 文明的条目名单不是硬编码的 MetaTag，而是从游戏当前场景里的
`UIEvolutionItem` 实例反推（10 秒缓存 + 并集累积）。游戏更新加新条目时不用改代码：
宿主每 10 分钟比对一次「研究树探测结果」与逐项配置，**只补缺项、只删消失项**，
已有的数量 / 上限 / 次序 / 勾选一个字节都不动。
探测数不足 20 项或名单未就绪时本次跳过、不删不加，避免把用户配置清空。

### 分辨率自适应 + 测试基础设施

Windows UI Automation 读不到 WebView2 的 DOM，硬编码坐标在窗口拖动/缩放/换 DPI 后必然失效。

方案是**前端自检探针 + 宿主坐标换算**：前端上报每个可交互元素的 CSS 矩形，
宿主用 `PointToScreen` + DPI 换算成屏幕物理像素写进 `ui-probe.json`，
测试脚本只按元素 key 取坐标。窗口怎么变都不会点错。

详见 [`CtsStudio/_test/README.md`](CtsStudio/_test/README.md)。

### 改源码时的数据安全（血泪教训）

批量删改大文件（`Plugin.cs` / `AutoEventPush.cs` 都是几千行）之前，先做备份、再用不会破坏文件的方式写回。

**写回文件的正确方式**

```powershell
# 读
$lines = [System.IO.File]::ReadAllLines($path, [System.Text.Encoding]::UTF8)
# 写（保留每行独立）
[System.IO.File]::WriteAllLines($path, $lines, (New-Object System.Text.UTF8Encoding($false)))
```

- **绝对不要** `Set-Content $path $lines -NoNewline`：`-NoNewline` 会把整个字符串数组直接拼接，
  5000 行的源文件会变成 1 行。
- `Get-Content` / `Set-Content` 会把行尾 CRLF/LF 规范掉，能直接用 `[System.IO.File]` 就别用 cmdlet。

**批量删方法不要靠「数花括号」**

注释里的 `{}`、字符串里的 `"}"`、内插字符串都会被计入，算出来的方法边界会多删或少删一个 `}`，
文件表面上还在、编译却报 `CS1513: 应输入 }`。按「签名行 → 下一个同缩进 `/// <summary>`」切块，
或者干脆一次只删一个方法、每次编译一遍。

**备份（几秒钟的事，能救命）**

```powershell
# 1) Git 快照：不改工作区、不切分支
$sha = git stash create "backup: ..."
git branch -f backup/2026-11-08 $sha

# 2) 源码物理 zip：先把要备份的文件复制到暂存目录（保留结构），再整目录打包
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, 'Optimal', $false)
```

- `Compress-Archive -Path <文件列表>` 会**把目录结构拍平**，所有文件堆到根目录；必须传目录本身。
- 打包前排除 `bin / obj / build / .vs / _decomp*`，否则几百 MB 的 release zip 会全塞进去。
- 备份完用 `git hash-object` / SHA256 **核对内容一致**，别只看「文件生成了」。


## 项目结构

```
CTS-Studio/                    （程序内部名沿用 CTS-Studio，显示名 CTS AutoScript）
├── CtsStudio/                  桌面主程序（.NET 8 / WPF + WebView2）
│   ├── Core/
│   │   ├── Nrbf.cs             自研 NRBF 反序列化器
│   │   ├── SaveModel.cs        存档语义层（存档 → JSON）
│   │   ├── AgentClient.cs      命名管道客户端
│   │   ├── AppSettings.cs      设置持久化
│   │   ├── HostLog.cs          日志（普通 / 详细两档）
│   │   ├── Prereq.cs           一键安装 / 卸载前置（BepInEx + 插件 + WebView2）
│   │   └── Updater.cs          GitHub Releases 版本检查
│   ├── www/                    前端（纯 HTML/CSS/原生 JS）
│   └── _test/                  UI 自动化测试基础设施
├── CtsAgent/                   游戏内 BepInEx 插件（.NET Framework 4.7.2）
│   ├── Plugin.cs               自动点击、状态上报、仿真判定
│   ├── AutoBuy.cs              进化技术 / 生命文明购买
│   ├── AutoReward.cs           加速、机器人、离线奖励
│   ├── AutoReboot.cs           飞升重启与现实升级
│   ├── AutoPredict.cs          预测矩阵
│   ├── PluginLog.cs            插件日志转发到宿主
│   └── AgentServer.cs          命名管道服务端
├── deploy/                     部署脚本与第三方组件
│   ├── install.ps1             一键部署（自动找游戏 / 装 BepInEx / 放 dll）
│   ├── 一键安装.bat
│   ├── 卸载.bat
│   └── third_party/            BepInEx 官方包
├── docs/screenshots/           README 用截图
└── build/
    └── build-release.ps1       发布打包
```


## 兼容性

| 项 | 要求 |
|---|---|
| 操作系统 | Windows 10 / 11 (x64) |
| 游戏 | 《从细胞到奇点》，Steam appid `977400` |
| WebView2 | Evergreen Runtime（Win11 通常自带） |
| 注入层 | BepInEx 5.4.23.5 x64（安装脚本会自动装） |

游戏版本更新后如果 `ItemInfo` 之类的内部结构变了，插件可能失效；
届时日志页会显示「代理指令超时」或状态不再刷新，请提交 issue 并附上
`BepInEx/LogOutput.log` 的最后几十行。


## 许可

本项目采用 [MIT 许可](LICENSE)。

第三方组件声明见 [NOTICE.txt](deploy/NOTICE.txt)，其中 BepInEx 为 LGPL-2.1。

本项目不是《从细胞到奇点》的官方产品，与 Computer Lunch 无任何关联，
也不包含游戏本体的任何代码或资源。使用自动化工具可能违反游戏的用户协议，
请自行评估风险。
