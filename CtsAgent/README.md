# CTS Agent — 游戏内 BepInEx 插件

《从细胞到奇点》（Cell to Singularity）的 BepInEx 插件：在游戏进程内执行宿主下发的自动化指令，
并通过本地命名管道向桌面端回报状态。

> **功能清单、使用说明与界面介绍见仓库根目录的 [README.md](../README.md)。**
> 本文只记录插件侧内容：编译、安装、命名管道协议、线程模型与点击语义。

---

## 1. 代码组织

插件按职责拆成多个 partial 文件：

| 文件 | 说明 |
| --- | --- |
| `CtsAgent.csproj` | net472 工程（Unity Mono 运行时，**不能用 net8**） |
| `Plugin*.cs` | BepInEx 入口、配置绑定、命令分发、游戏状态只读读取、自动点击 |
| `AgentServer.cs` | 命名管道服务端 + 极简 JSON 解析/生成（无第三方依赖） |
| `Auto*.cs` | 各自动化函数的游戏侧执行（领奖励 / 购买 / 重启 / 预测矩阵 / 活动推图） |
| `CurrencyTable.cs` / `Probe.cs` / `PluginLog.cs` / `AutomationGate.cs` | 币种映射、游戏对象探针、日志桥、场景门控 |

各函数的用途见根目录 [README.md 的「功能」表](../README.md#功能)。

---

## 2. 编译

前置：.NET SDK（可用 `dotnet build`）、游戏本体、BepInEx 5.x（Mono）。

```powershell
# 默认路径（可按需覆盖）
#   GameDir      = D:\Steam\steamapps\common\Cell to Singularity
#   BepInExCore  = <BepInEx 5.4.23.5 x64 解压后的 core 目录>（例如 ..\deploy\third_party\BepInEx\core）

dotnet build CtsAgent.csproj -c Release
```

若游戏或 BepInEx 不在默认位置，通过 MSBuild 属性覆盖，例如：

```powershell
dotnet build CtsAgent.csproj -c Release `
  -p:GameDir="E:\Steam\steamapps\common\Cell to Singularity" `
  -p:BepInExCore="D:\BepInEx\core"
```

工程对**所有游戏程序集与 BepInEx 程序集**都设了 `<Private>false</Private>`，
因此输出的 DLL 不会附带任何游戏依赖，可以直接丢进插件目录。

---

## 3. 安装

1. 确认游戏已装好 BepInEx 5.x，且 `BepInEx\core` 下存在 `BepInEx.dll`、`0Harmony.dll`。
2. 把编译产物 `CtsAgent.dll` 复制到：

   ```
   <游戏目录>\BepInEx\plugins\CtsAgent\CtsAgent.dll
   ```

3. 启动游戏。`BepInEx\LogOutput.log` 中应出现：

   ```
   ==================================================
     CTS Agent v1.3.8  已加载
     功能范围：仅自动点击（无购买 / 无解锁 / 不改数值）
     命名管道：CtsStudio.Agent
     初始状态：已停止  速率 10/s  遵守游戏限流 True
   ==================================================
   [CTS Agent] 命名管道服务端已启动: CtsStudio.Agent
   ```

4. 启动桌面程序 CtsStudio，切到「自动点击」页即可看到「已连接」。

### 卸载

删掉 `BepInEx\plugins\CtsAgent\` 整个文件夹即可，不会残留任何状态。
配置文件 `<游戏目录>\BepInEx\config\local.cts.agent.cfg` 可一并删除。

---

## 4. 配置项（`BepInEx\config\local.cts.agent.cfg`）

配置项由 BepInEx 在首次启动时自动生成。下表是自动点击的 4 个常用项，其余函数与参数的配置项在同一个文件里自动生成：

| 节 | 键 | 默认 | 说明 |
| --- | --- | --- | --- |
| `AutoTap` | `Enabled` | **`false`** | 自动点击总开关。默认关闭：插件加载后不会自己开始点击，必须由桌面程序发 `start` 启动。桌面程序的 start/stop 会改写并持久化此项。 |
| `AutoTap` | `ClicksPerSecond` | `10` | 每秒点击次数，范围 `1`–`50`。游戏自身限流为 50 次/秒（`Calculator.tapLimitCounter` 每秒重置，上限 50），超过 50 的部分会被游戏直接忽略。建议 5~20 接近真人手速。 |
| `AutoTap` | `RespectGameTapLimit` | `true` | 遵守游戏自身的每秒 50 次上限（推荐开启）。关闭后插件仍会发点击，但超出部分会被游戏丢弃，统计里会体现为「未入账」。 |
| `AutoTap` | `UseSceneInstance` | `true` | 优先调用场景中真实存在的 `TapEmptySpace` 实例（更贴近真人点击）。关闭则总是走静态入口 `TapEmptySpace.ExecuteTriggerBackgroundTap(...)`。 |

**运行时真值优先于配置文件**：桌面程序的 `start/stop/setRate/setRespectLimit`
先改内存中的运行时状态，再（去抖 1.5 秒后）写回配置文件。
这避免了拖动速率滑杆时每个像素都触发一次磁盘写入。

---

## 5. 命名管道协议

### 5.1 连接

| 项 | 值 |
| --- | --- |
| 管道名 | `CtsStudio.Agent` |
| 方向 | `PipeDirection.InOut`（双工） |
| 传输模式 | `PipeTransmissionMode.Byte` |
| 实例数 | `1`（同时只服务一个客户端） |
| 编码 | UTF-8（**无 BOM**） |
| 帧格式 | **一行一条 JSON，以 `\n` 结尾** |
| 并发 | 支持多个客户端**顺序**连接；前一个断开后服务端继续 accept 下一个 |

C# 客户端示例：

```csharp
using (var pipe = new NamedPipeClientStream(".", "CtsStudio.Agent", PipeDirection.InOut))
{
    pipe.Connect(2000);
    using (var reader = new StreamReader(pipe, new UTF8Encoding(false)))
    using (var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true })
    {
        writer.Write("{\"cmd\":\"status\"}\n");
        string line = reader.ReadLine();   // 一行 JSON 响应
    }
}
```

### 5.2 请求

下表是基础命令；宿主还可以透传 `setFunction` / `runFunction` 与各函数的 `set*` 命令，
完整命令集见 `Plugin.Commands.cs`。

| 请求 | 含义 |
| --- | --- |
| `{"cmd":"start"}` | 启动自动点击（等价于把 `Enabled` 置 true 并落盘） |
| `{"cmd":"stop"}` | 停止自动点击（点击定时器保留，下次 start 从当前相位继续） |
| `{"cmd":"singleTap"}` | 只点一次（尊重 `respectLimit` 与游戏就绪检查），不影响自动运行状态 |
| `{"cmd":"setRate","value":20}` | 设置每秒点击次数，会被夹紧到 `[1, 50]` |
| `{"cmd":"setRespectLimit","value":true}` | 是否遵守游戏自身 50 次/秒限流（接受 `true`/`false`，也接受 `1`/`0`） |
| `{"cmd":"status"}` | 查询状态（`refreshStatus` 是它的同义别名） |
| `{"cmd":"ping"}` | 心跳 / 连通性探测，仅回状态，不做任何事 |

字段说明：

- `cmd` 必填，字符串；`value` 可选，数字（`setRate`）或布尔（`setRespectLimit`）。
- 报文为**扁平对象**，只支持字符串 / 数字 / 布尔三种字段类型。
- 服务端刻意**不引入 Newtonsoft.Json 或任何 NuGet 包**（离线环境），
  自带一个极简解析器（`AgentServer.cs` 中的 `MiniJson`），
  未知字段会被忽略但必须语法合法，嵌套对象/数组会被整体跳过。
- 单条报文长度上限 4096 字符，超长会被拒绝而非截断。

### 5.3 响应

下面是简化示例；实际状态字段随功能增加（完整字段见 `AgentServer.AgentStatus` 与宿主 `AgentStatusMapper`）。

**成功响应**（`ok` 为 `true`，字段集与协议完全一致）：

```json
{"ok":true,"connected":true,"running":false,"rate":10,"respectLimit":true,"tapCount":0,"verifiedTaps":0,"notReadySkips":0,"limitSkips":0,"failCount":0,"lastError":"","lastRate":0,"bankALog10":"","version":"1.3.8"}
```

**失败响应**（额外多一个 `error` 字段，其余字段照常回带，便于客户端同步状态）：

```json
{"ok":false,"connected":true,"running":false,"rate":10,"respectLimit":true,"tapCount":0,"verifiedTaps":0,"notReadySkips":0,"limitSkips":0,"failCount":0,"lastError":"","lastRate":0,"bankALog10":"","version":"1.3.8","error":"未知命令: foo"}
```

所有命令的响应都是**同一份完整状态**——客户端发完命令后无需再补一次 `status` 往返。

字段含义：

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `ok` | bool | 命令是否被接受并执行（`false` 时看 `error`） |
| `connected` | bool | 当前是否有客户端连着（本响应发出时恒为 `true`） |
| `running` | bool | 自动点击是否运行中 |
| `rate` | number | 目标速率（次/秒），`1`–`50` |
| `respectLimit` | bool | 是否遵守游戏自身限流 |
| `tapCount` | number | 累计已发起的点击次数（含未入账的） |
| `verifiedTaps` | number | **入账确认**次数：点击前后 `bank.a` 的 log10 差值 > 0 的次数 |
| `notReadySkips` | number | 因游戏未就绪（`GameController.UI` 未初始化）而跳过的次数 |
| `limitSkips` | number | 因触发游戏自身限流而跳过的次数 |
| `failCount` | number | 点击过程抛异常的次数 |
| `lastError` | string | 最近一次错误描述（`类型名: 消息`），无错误时为空串 |
| `lastRate` | number | **实测速率**：最近一个 1 秒窗口内实际完成的点击次数 |
| `bankALog10` | string | 当前 `bank.a`（EVO）量级的可读形式，如 `"9.63e43"`；取不到时为空串 |
| `version` | string | 插件版本，如 `"1.3.8"`（随 `CtsAgent.csproj` 的 `<Version>`） |
| `error` | string | **仅失败响应出现**，人类可读的失败原因 |

---

## 6. 线程模型（重要）

Unity 的 API **只能在主线程调用**，而命名管道的 accept / 读写**绝不能阻塞主线程**
（会直接卡住游戏渲染）。本插件的分工如下：

```
┌─────────────────────────────┐        ┌──────────────────────────────────┐
│  Unity 主线程                │        │  管道后台线程 (IsBackground=true) │
│  (CtsAgentPlugin.Update)     │        │  AgentServer.Loop / ServeClient   │
├─────────────────────────────┤        ├──────────────────────────────────┤
│ DrainAgentCommands()         │        │ WaitForConnection()  ← 阻塞在这里 │
│   └ ConcurrentQueue 出队      │◀───────┤ 读到一行 → 解析 cmd/value          │
│   └ ExecuteCommand(...)      │        │ Enqueue(command)  ────────────────▶│
│   └ PublishStatus()          │        │ command.Wait(3000ms)  ← 轮询等待   │
│   └ command.Complete()  ─────┼───────▶│ 读 Error → 写响应行 → flush        │
│ DoTap() / ReadBankALog10()   │        │ 客户端断开 → 回到 accept 循环      │
│ 每 0.25s Publish(status)     │        │                                  │
└─────────────────────────────┘        └──────────────────────────────────┘
```

关键设计点：

1. **主线程不做任何 I/O**。`Update()` 里只做一次无锁的 `ConcurrentQueue.TryDequeue`，
   每帧最多处理 16 条命令（`MaxCommandsPerFrame`），防止刷命令拖慢渲染。
2. **命令出队在时间基准判断之前**。即使 `Time.unscaledDeltaTime` 为 0
   （暂停 / `timeScale=0` / 首帧），`start`/`stop`/`singleTap` 依然会被执行。
3. **状态用不可变快照传递**。主线程每次 `Publish` 都 new 一个 `AgentStatus`
   整份替换那个 `volatile` 引用；后台线程只读该实例。没有锁，也不会读到「一半新一半旧」。
4. **后台线程永远不碰 Unity 对象**。它只读 `AgentStatus`（纯值类型 + 字符串）
   和 `ManualLogSource`（BepInEx 的日志源本身线程安全）。
   所有 `TapEmptySpace` / `Calculator` / `Screen` 访问都发生在主线程。
5. **顺序保证**。主线程先写 `volatile _status`、再写 `volatile _done`；
   后台线程先看到 `done` 才会去读 `_status`，因此读到的必定是执行后的新状态。
6. **不会吊死**。单条命令等待上限 3 秒（`CommandTimeoutMs`）；
   主线程卡住时后台线程照常超时并回 `ok:false`，不会把连接拖死。
7. **停止时立即解阻塞**。`Stop()` 先 `Dispose()` 掉当前管道对象，
   让阻塞中的 `WaitForConnection`/`ReadLine` 立刻抛异常退出，
   再 `Join(1000)` 等后台线程收尾——最多等 1 秒，绝不拖住游戏退出。
8. **异常全部就地捕获**。accept 循环的 `try/catch` 包住整个循环体，
   单条命令的执行异常也被主线程的 `try/catch` 转成 `ok:false` 响应。
   任何情况都不会让异常逃逸到 Unity 主循环。

> 为什么用同步的 `WaitForConnection` 而不是 `BeginWaitForConnection`？
> 二者都只占用本后台线程（异步版本改占用线程池），对「一次只有一个客户端」
> 的场景没有收益，而同步版本的错误处理与生命周期清晰得多。**阻塞的是后台线程，不是 Unity 主线程**——
> 这正是需求里「必须异步、不能阻塞主线程」的实质要求。

---

## 7. 点击语义（与原插件逐字一致）

`DoTap(bool manual)` 的执行顺序：

1. `IsGameReady()`——反射查 `GameController.UI` 是否为非空。
   `ExecuteTriggerBackgroundTap` 的最后一步会访问 `GameController.UI.Popups` 显示飘字，
   UI 未初始化会抛 `NullReferenceException`（IL 偏移 `0x345`）。
   货币入账在该步**之前**，因此不影响收益，但会刷错误日志，故提前拦截。
   未就绪 → `notReadySkips++` 并返回（`singleTap` 会额外打一条警告）。
2. `RespectGameTapLimit && !AllowTapInput()`——调用游戏自己的 `Calculator.AllowTapInput()`。
   被限流 → `limitSkips++` 并返回。
3. 点击坐标固定为屏幕中心 `new Vector2(Screen.width * 0.5f, Screen.height * 0.5f)`。
4. **点击前**采样 `bank.a` 的 log10。
5. `UseSceneInstance` 为真时先找场景实例（`FindTapInstance()`）并调
   `inst.TriggerBackgroundTap(pos)`（实例方法内部转调静态入口，用的是该实例自己的
   `type` 与 `scale`）；找不到实例则退回静态入口
   `TapEmptySpace.ExecuteTriggerBackgroundTap(pos, ClickerType.Evolution, 1.0, CurrencyType.EVO)`。
6. **点击后**再次采样 `bank.a` 的 log10。两次采样在同一次 `Update` 调用内完成，
   中间不会插入 `Calculator.FixedUpdate`，因此差值**纯来自本次点击**，不受被动收入干扰。
7. 若前后两次都拿到了有效值且 `after - before > 0`，则 `verifiedTaps++`（入账确认）。
8. `tapCount++`、`rateCount++`。
9. 任何异常 → `failCount++`，记录 `lastError`；前 3 次与每 200 次打一次错误日志，
   `singleTap` 则每次都打。

`FindTapInstance()` 有 5 秒缓存（`CacheSeconds`）：优先返回
`allowTap == true` 且 `type == ClickerType.Evolution` 的实例；
没有则退回第一个 `type != ClickerType.None` 的实例。

---

## 8. 故障排查

| 现象 | 排查方向 |
| --- | --- |
| CtsStudio 一直显示「等待宿主连接…」 | 看 `LogOutput.log` 有没有 `命名管道服务端已启动`。没有则是管道创建失败（日志里有 `LogError`）。确认游戏与桌面程序在**同一个用户会话**下运行（管道不跨会话）。 |
| 连接后命令全部 `ok:false`，`error` 为「主线程未在超时时间内执行该命令」 | 游戏主线程卡住了。`Update()` 中命令出队位于时间判断之前，正常情况下不会发生；若游戏加载中卡死，等它恢复即可。 |
| `tapCount` 涨但 `verifiedTaps` 不涨 | 点击没被游戏接受。检查 `limitSkips`（限流）与 `notReadySkips`（未就绪）。也可能是 `bank.a` 的反射取不到值——此时 `bankALog10` 会是空串。 |
| `bankALog10` 恒为空串 | 反射链 `Calculator.bank.a → Mantissa/Exponent` 中某一环没找到。游戏更新后类名/字段名可能变了，需要同步改 `ReadBankALog10()`。 |
| `failCount` 持续增长 | 看 `lastError` 与日志里的异常堆栈。常见原因是 `UseSceneInstance` 找到的实例被销毁（缓存 5 秒内会复用失效引用），可临时把该项设为 `false` 验证。 |
| 游戏窗口切到后台后点击停了 | 插件在 `Awake()` 里设了 `Application.runInBackground = true` 来防止 Unity 停掉 `Update`。若被其他模组改回，需要重新设置。 |

---

## 9. 版本

当前版本见 `CtsAgent.csproj` 的 `<Version>` 与仓库根 README 的版本徽章。

- `1.0.0` —— 从 `CtsAuto` v1.0.0 派生：新增命名管道 IPC，`Enabled` 默认改为 `false`。
