using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using BepInEx.Logging;

namespace CtsAgent
{
    /// <summary>
    /// 从客户端收到的一条命令。
    ///
    /// 线程模型（本文件的核心约定）：
    ///   - 本对象由「管道后台线程」创建并填充 Cmd / Value，
    ///     随后经 <see cref="AgentServer.TryDequeue"/> 交给「Unity 主线程」；
    ///   - 主线程执行完毕后调用 <see cref="Complete"/>；
    ///   - 后台线程在 <see cref="Wait"/> 上等待该信号，然后读 Error 并写响应。
    ///   - Cmd / Value 只在入队前写、出队后读，中间有 Queue 的内存屏障，无竞争；
    ///     Error 与 Done 用 volatile 保证跨线程可见性。
    /// </summary>
    internal sealed class AgentCommand
    {
        /// <summary>命令名，如 start / stop / singleTap / setRate / setRespectLimit / setTapTarget / status / ping。</summary>
        public string Cmd = "";

        /// <summary>命令自带的 value 字段原文（数字、true/false 或货币目标名），无则 null。</summary>
        public string Value;

        /// <summary>
        /// 命令自带的 id 字段（setFunction / runFunction 用）。无则 null。
        /// 老的前端通道（MainWindow.SendAgent）只透传 cmd + value，
        /// 所以这两个命令同时支持「把 id 编进 value」的写法（见 Plugin 的 SplitFunctionArg）。
        /// </summary>
        public string Id;

        /// <summary>命令自带的 on 字段（setFunction 用）；null = 没带，视为切换。</summary>
        public bool? On;

        /// <summary>
        /// 数据型命令（如 gardenList）的执行结果。
        /// 放在这里而不是 Value，是因为 Value 是「入参」，两者语义不同，
        /// 且 BuildResponse 不会回传 Value。
        /// </summary>
        public string Data;

        /// <summary>主线程执行失败时写入的错误描述（成功为空）。</summary>
        private string _error = "";

        public string Error
        {
            get { return _error; }
            set { _error = value ?? ""; }
        }

        private volatile bool _done;

        public void Complete()
        {
            _done = true;
        }

        /// <summary>后台线程调用：等待主线程执行完成，最多等待 <paramref name="timeoutMs"/> 毫秒。</summary>
        public bool Wait(int timeoutMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!_done)
            {
                if (sw.ElapsedMilliseconds > timeoutMs)
                {
                    return false;
                }
                Thread.Sleep(2);
            }
            return true;
        }

        /// <summary>解析 value 为 double（协议规定是 JSON 数字）。</summary>
        public bool TryGetDouble(out double value)
        {
            value = 0d;
            if (string.IsNullOrEmpty(Value))
            {
                return false;
            }
            return double.TryParse(Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>解析 value 为 bool（接受 true/false，也接受 1/0）。</summary>
        public bool TryGetBool(out bool value)
        {
            value = false;
            if (string.IsNullOrEmpty(Value))
            {
                return false;
            }
            if (string.Equals(Value, "true", StringComparison.OrdinalIgnoreCase) || Value == "1")
            {
                value = true;
                return true;
            }
            if (string.Equals(Value, "false", StringComparison.OrdinalIgnoreCase) || Value == "0")
            {
                value = false;
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 状态的不可变快照。
    /// 主线程每次 <see cref="AgentServer.Publish"/> 都创建一个全新实例并整份替换引用，
    /// 后台线程只读该实例，因此无需加锁，也不会读到「一半新一半旧」的状态。
    /// </summary>
    internal sealed class AgentStatus
    {
        public bool Running;
        public float Rate = 10f;
        public bool RespectLimit = true;
        public long TapCount;
        public long VerifiedTaps;
        public long NotReadySkips;
        public long LimitSkips;
        public long FailCount;
        public string LastError = "";
        public int LastRate;
        public string BankALog10 = "";
        /// <summary>
        /// 每个已选点击目标当前的货币量级，形如 "evo:1.61e168,idea:2.57e152"。
        /// 多选时前端要分别显示各货币量级，只给单个槽位（BankALog10）会全部显示成同一个数。
        /// </summary>
        public string BankLog10 = "";
        /// <summary>
        /// 当前模拟的货币及数量，形如 "熵 1.61e168;想法 2.57e152;研究 3.14e40;恐龙 8.40e39"。
        /// 分号分隔的「名称 空格 数值」；名称由插件侧决定（含事件场景的 e/f 互换），
        /// 取不到值的槽位整段省略，全取不到为空串。前端只做字符串切分。
        /// </summary>
        public string Banks = "";
        /// <summary>罗吉特（Logits）当前值；取不到为 0。</summary>
        public double Logits;
        /// <summary>
        /// 当前启用的点击目标货币集合（逗号分隔，如 "evo,idea"）。
        /// 多选：每秒按轮转顺序在这几个目标之间循环点击。
        /// </summary>
        public string TapTargets = "evo";
        /// <summary>用户手选的货币（空 = 全部适用）。与 TapTargets 的交集才是实际点击集合。</summary>
        public string TapTargetsSelected = "";
        /// <summary>是否自动点进度条节点（活动里蜜蜂那种）。</summary>
        public bool TapProgressBar = true;
        /// <summary>游戏当前仿真类型：main / dino / beyond / event / invalid；空串表示未取到。</summary>
        public string SimType = "";
        /// <summary>因「所选目标全部不属于当前仿真」而跳过的点击次数。</summary>
        public long SimSkips;
        /// <summary>
        /// 当前模拟下四个点击目标各自对应的货币名（**永远四个键都在**），形如
        /// "evo=熵,idea=想法,sci=突变,dino=化石"；不适用的目标也给当前模拟下该槽位的名字，
        /// 取不到时回落静态中文默认值。前端只做切分，不自己判断模拟类型。
        /// </summary>
        public string CurrencyNames = "";
        /// <summary>
        /// 当前模拟适用的点击目标集合（逗号分隔）：main→"evo,idea"，dino→"sci,dino"，
        /// beyond→"evo,idea,sci"，event→前 N 个活动币，未知→空串。
        /// </summary>
        public string CurrencyApplicable = "";
        /// <summary>当前模拟的货币种数：main=2 / dino=2 / beyond=3 / event=1..4 / 取不到=0。</summary>
        public int CurrencyCount;
        public string Version = "1.0.0";

        // ---- 自动领奖励（加速 / 机器人 / 离线奖励）----
        public string AutoBoost = "off";
        public string AutoNanobot = "off";
        public string AutoOffline = "off";
        /// <summary>干跑模式（只记录不执行）。</summary>
        public bool DryRun = true;
        /// <summary>最近一次自动决策。</summary>
        public string LastAutoAction = "";
        /// <summary>加速状态：active / expired / unknown。</summary>
        public string BoostState = "";
        public double BoostMinutesLeft;
        public double BoostMaxMinutes;
        /// <summary>当前世界的一次性免费加速是否还没用掉。</summary>
        public bool FreeBoostAvailable;
        /// <summary>加速续满：连续购买直到加速计时器到上限。</summary>
        public bool BoostFillUp;
        public int NanobotCharges;
        public bool NanobotNeedsRecharge;
        /// <summary>是否持有通行证（noAdsActive）。</summary>
        public bool HasPass;
        /// <summary>达尔文元素余额（bank.c）。</summary>
        public double Darwinium;

        // ---- 自动购买 ----
        public bool AutoUpgrade;
        public bool AutoGarden;
        public bool GardenAutoOrder;
        public bool GardenPush;
        public string GardenOrderMode = "manual";
        /// <summary>逐项配置自动同步开关。</summary>
        public bool GardenSyncAuto = true;
        /// <summary>上次同步的本地时间（yyyy-MM-dd HH:mm）；从未同步为空串。</summary>
        public string GardenSyncLast = "";
        /// <summary>上次同步新增的条目数。</summary>
        public int GardenSyncAdded;
        /// <summary>上次同步移除的条目数。</summary>
        public int GardenSyncRemoved;
        /// <summary>上次同步后逐项配置的条目总数。</summary>
        public int GardenSyncTotal;
        /// <summary>上次同步的人话结论：已同步 / 无变化 / 探测不足 N 项，本次跳过 / 尚未同步。</summary>
        public string GardenSyncReason = "尚未同步";
        public long UpgradeBought;
        public long GardenBought;
        public string LastBuyAction = "";

        // ---- 自动重启（现实引擎）----
        /// <summary>游戏自己的「推荐重启」判定是否成立。</summary>
        public bool RebootReady;
        /// <summary>飞升罐合并填充数（AscensionCanisters.GetCombinedFillCount）。</summary>
        public double RebootFills;
        /// <summary>重启所需填充数（AscensionCanisters.GetFillsToReboot）。</summary>
        public double RebootFillsNeeded;
        /// <summary>重启可得熵比特（GetEntroBitsOnReboot）。</summary>
        public double RebootEntrobits;
        /// <summary>重启可得想法比特（GetIdeaBitsOnReboot）。</summary>
        public double RebootIdeabits;
        /// <summary>已重启次数（Calculator.GetMainSimPrestigeCount）。</summary>
        public int RebootCount;
        /// <summary>本会话已买现实引擎升级次数。</summary>
        public long RealityBought;
        /// <summary>现实升级优先表来源：reboot-list / priority / cost / none。</summary>
        public string RebootOrderSource = "none";
        /// <summary>自动重启总开关。</summary>
        public bool AutoReboot;
        /// <summary>重启后是否自动购买现实引擎升级。</summary>
        public bool RebootAutoBuy = true;
        /// <summary>现实升级购买模式：auto（推荐优先、买不起再按价）/ priority（只按推荐）/ cost（只按价）。</summary>
        public string RealityBuyMode = "auto";
        /// <summary>自动领奖励的权威总开关（不再由子模式反推，避免改子模式把总开关顶开）。</summary>
        public bool AutoRewardOn;
        /// <summary>上一轮现实购买是否走了「降价兜底」（仅 auto 模式可能出现）。</summary>
        public bool RealityFallbackToCost;
        /// <summary>触发条件模式：auto / time / fills。</summary>
        public string RebootMode = "auto";
        /// <summary>time 模式的等待分钟数（玩家设定值）。</summary>
        public int RebootTimeMinutes = 60;
        /// <summary>time 模式剩余秒数；-1 = 该模式不适用或已满足。</summary>
        public int RebootTimeLeftSeconds = -1;
        /// <summary>fills 模式的玩家阈值；0 = 跟随游戏当前要求。</summary>
        public int RebootFillsTarget;

        // ---- 预测矩阵（自动研究 + 满级自动升级）----
        /// <summary>预测矩阵总开关。</summary>
        public bool PredictAuto;
        /// <summary>游戏自带的自动化组件是否已就位（接管成功）。</summary>
        public bool PredictLinked;
        /// <summary>当前研究目标（中文名，空 = 还没有可研究的目标）。</summary>
        public string PredictUnit = "";
        /// <summary>当前研究目标等级。</summary>
        public int PredictLevel;
        /// <summary>当前研究目标等级上限。</summary>
        public int PredictMax;
        /// <summary>当前研究目标是否可以升级（生产满了）。</summary>
        public bool PredictPromoteReady;
        /// <summary>当前研究目标到满级的进度（0..1）。</summary>
        public double PredictProgress;
        /// <summary>预测矩阵累计完成的升级次数。</summary>
        public int PredictUpgrades;
        /// <summary>已解锁的 Holder 数量。</summary>
        public int PredictHolders;
        /// <summary>预测速度倍率。</summary>
        public double PredictSpeed;

        // ---- 活动推图（前瞻启发式规划器）----
        /// <summary>活动推图总开关（持久）。</summary>
        public bool EventPush;
        /// <summary>运行状态：运行中 / 已完成 / 已关闭 / 当前模拟无可买节点。</summary>
        public string EventPushState = "";
        /// <summary>下一步计划（买谁 / 攒钱等升级）。</summary>
        public string EventPushPlan = "";
        /// <summary>进度文案：已买 X / 总数 Y。</summary>
        public string EventPushRemaining = "";
        /// <summary>预计清空用时 + 预计完成时刻。</summary>
        public string EventPushEta = "";
        /// <summary>已买到 owned&gt;0 的节点数。</summary>
        public int EventPushBought;
        /// <summary>候选节点总数。</summary>
        public int EventPushTotal;

        /// <summary>闭包外（被外部前置 / 等级 / 商店挡住，不计入分母）的目标数。</summary>
        public int EventPushLocked;
        /// <summary>活动剩余时间文案（非活动场景 = 非活动场景）。</summary>
        public string EventPushSimLeft = "";
        /// <summary>当前是否处于活动场景。</summary>
        public bool EventPushInSim;
        public string PluginDir = "";
        public string RebootChecklist = "";

        // ---- 函数注册表（顺序固定，前端按 id 索引）----
        /// <summary>
        /// 函数注册表：固定 8 项，顺序 autoTap / autoReward / autoNanobot / autoBuyUpgrade /
        /// autoBuyGarden / autoReboot / autoPredict / autoEventPush。
        /// State / Detail 是给人读的中文短句，前端不必再做拼接。
        /// </summary>
        public List<AgentFunction> Functions = new List<AgentFunction>();
        /// <summary>机器人充值策略：wait / pass / darwin / auto。</summary>
        public string NanobotRecharge = "auto";
        /// <summary>升级扫描间隔（秒）。</summary>
        public double UpgradeInterval = 1.0;

        /// <summary>函数注册表的一项。</summary>
        internal sealed class AgentFunction
        {
            public string Id = "";
            public string Name = "";
            public bool On;
            public string State = "";
            public string Detail = "";
        }

        public AgentStatus Clone()
        {
            // 逐字段复制而不是 MemberwiseClone：成员全是值类型 / 不可变 string，浅拷贝即可，
            // 这里手写是为了让「新增字段必须同步」这件事在编译期就看得见。
            var c = new AgentStatus();
            c.Running = Running;
            c.Rate = Rate;
            c.RespectLimit = RespectLimit;
            c.TapCount = TapCount;
            c.VerifiedTaps = VerifiedTaps;
            c.NotReadySkips = NotReadySkips;
            c.LimitSkips = LimitSkips;
            c.FailCount = FailCount;
            c.LastError = LastError;
            c.LastRate = LastRate;
            c.BankALog10 = BankALog10;
            c.BankLog10 = BankLog10;
            c.TapTargets = TapTargets;
            c.TapTargetsSelected = TapTargetsSelected;
            c.TapProgressBar = TapProgressBar;
            c.SimType = SimType;
            c.SimSkips = SimSkips;
            c.CurrencyNames = CurrencyNames;
            c.CurrencyApplicable = CurrencyApplicable;
            c.CurrencyCount = CurrencyCount;
            c.Version = Version;
            c.AutoBoost = AutoBoost;
            c.AutoNanobot = AutoNanobot;
            c.AutoOffline = AutoOffline;
            c.DryRun = DryRun;
            c.LastAutoAction = LastAutoAction;
            c.BoostState = BoostState;
            c.BoostMinutesLeft = BoostMinutesLeft;
            c.BoostMaxMinutes = BoostMaxMinutes;
            c.FreeBoostAvailable = FreeBoostAvailable;
            c.BoostFillUp = BoostFillUp;
            c.NanobotCharges = NanobotCharges;
            c.NanobotNeedsRecharge = NanobotNeedsRecharge;
            c.HasPass = HasPass;
            c.Darwinium = Darwinium;
            c.AutoUpgrade = AutoUpgrade;
            c.AutoGarden = AutoGarden;
            c.GardenAutoOrder = GardenAutoOrder;
            c.GardenPush = GardenPush;
            c.GardenOrderMode = GardenOrderMode;
            c.GardenSyncAuto = GardenSyncAuto;
            c.GardenSyncLast = GardenSyncLast;
            c.GardenSyncAdded = GardenSyncAdded;
            c.GardenSyncRemoved = GardenSyncRemoved;
            c.GardenSyncTotal = GardenSyncTotal;
            c.GardenSyncReason = GardenSyncReason;
            c.UpgradeBought = UpgradeBought;
            c.GardenBought = GardenBought;
            c.LastBuyAction = LastBuyAction;
            c.RebootReady = RebootReady;
            c.RebootFills = RebootFills;
            c.RebootFillsNeeded = RebootFillsNeeded;
            c.RebootEntrobits = RebootEntrobits;
            c.RebootIdeabits = RebootIdeabits;
            c.RebootCount = RebootCount;
            c.RealityBought = RealityBought;
            c.RebootOrderSource = RebootOrderSource;
            c.AutoReboot = AutoReboot;
            c.RebootAutoBuy = RebootAutoBuy;
            c.RealityBuyMode = RealityBuyMode;
            c.AutoRewardOn = AutoRewardOn;
            c.RealityFallbackToCost = RealityFallbackToCost;
            c.RebootMode = RebootMode;
            c.RebootTimeMinutes = RebootTimeMinutes;
            c.RebootTimeLeftSeconds = RebootTimeLeftSeconds;
            c.RebootFillsTarget = RebootFillsTarget;
            c.PredictAuto = PredictAuto;
            c.PredictLinked = PredictLinked;
            c.PredictUnit = PredictUnit;
            c.PredictLevel = PredictLevel;
            c.PredictMax = PredictMax;
            c.PredictPromoteReady = PredictPromoteReady;
            c.PredictProgress = PredictProgress;
            c.PredictUpgrades = PredictUpgrades;
            c.PredictHolders = PredictHolders;
            c.PredictSpeed = PredictSpeed;
            c.EventPush = EventPush;
            c.EventPushState = EventPushState;
            c.EventPushPlan = EventPushPlan;
            c.EventPushRemaining = EventPushRemaining;
            c.EventPushEta = EventPushEta;
            c.EventPushBought = EventPushBought;
            c.EventPushTotal = EventPushTotal;
            c.EventPushLocked = EventPushLocked;
            c.EventPushSimLeft = EventPushSimLeft;
            c.EventPushInSim = EventPushInSim;
            c.PluginDir = PluginDir;
            c.RebootChecklist = RebootChecklist;
            c.NanobotRecharge = NanobotRecharge;
            c.UpgradeInterval = UpgradeInterval;
            // 列表是引用类型，必须逐项复制，否则后台线程会和主线程共享同一个 List
            var src = Functions;
            var list = new List<AgentFunction>(src == null ? 0 : src.Count);
            if (src != null)
            {
                for (int i = 0; i < src.Count; i++)
                {
                    var f = src[i];
                    if (f == null) continue;
                    list.Add(new AgentFunction { Id = f.Id, Name = f.Name, On = f.On, State = f.State, Detail = f.Detail });
                }
            }
            c.Functions = list;
            return c;
        }
    }

    /// <summary>
    /// 本地命名管道服务端（管道名 CtsStudio.Agent）。
    ///
    /// ★ 绝不阻塞 Unity 主线程：
    ///   - Accept 循环 / 读写全部跑在 IsBackground = true 的后台线程上；
    ///   - 命令通过 <see cref="ConcurrentQueue{T}"/> 投递给主线程，
    ///     由 CtsAgentPlugin.Update() 出队执行（点击必须在主线程做）；
    ///   - 状态由主线程经 <see cref="Publish"/> 发布为不可变快照，
    ///     后台线程只读 <see cref="_status"/> 这个 volatile 引用，
    ///     因此后台线程永远不会触碰任何 Unity 对象。
    ///
    /// 任何异常都在后台线程内部被捕获并写日志，绝不让异常逃逸到游戏主循环。
    /// </summary>
    internal sealed class AgentServer
    {
        /// <summary>管道名（协议固定，桌面程序必须用同一个名字）。</summary>
        public const string DefaultPipeName = "CtsStudio.Agent";

        /// <summary>单条命令等待主线程执行的超时（主线程卡住时不能把后台线程吊死）。</summary>
        private const int CommandTimeoutMs = 3000;

        /// <summary>单条报文长度上限，防止畸形客户端撑爆内存。</summary>
        private const int MaxLineLength = 4096;

        /// <summary>
        /// 管道服务启动前的静默延迟（毫秒）。插件在 Awake 里启动本服务时，游戏正处在 Loader
        /// 场景加载中；此时立刻构造 NamedPipeServerStream 会在 Mono 里触发程序集加载，
        /// 与主线程的场景加载争锁，真机上表现为「卡死在 Loader、永不进 Main」。
        /// 等过了这段窗口再建管道即可（游戏进 Main 通常只需 2~3 秒，宿主侧连接有重试，不受影响）。
        /// </summary>
        private const int StartupDelayMs = 3000;

        private readonly string _pipeName;
        private readonly ManualLogSource _log;
        private readonly string _version;

        private readonly ConcurrentQueue<AgentCommand> _commands = new ConcurrentQueue<AgentCommand>();

        // 状态快照：只在主线程写，后台线程读。volatile 保证引用写入的可见性。
        private volatile AgentStatus _status = new AgentStatus();
        private volatile bool _running;
        private volatile bool _clientConnected;

        private Thread _thread;
        private NamedPipeServerStream _currentPipe;

        public AgentServer(string pipeName, ManualLogSource log, string version)
        {
            _pipeName = string.IsNullOrEmpty(pipeName) ? DefaultPipeName : pipeName;
            _log = log;
            _version = string.IsNullOrEmpty(version) ? "1.0.0" : version;
        }

        /// <summary>当前是否有客户端连着（供主线程参考，不影响点击逻辑）。</summary>
        public bool ClientConnected
        {
            get { return _clientConnected; }
        }

        /// <summary>主线程调用：发布新的状态快照。</summary>
        public void Publish(AgentStatus status)
        {
            if (status == null)
            {
                return;
            }
            _status = status;
        }

        /// <summary>主线程调用：取出一条待执行命令（无则返回 false）。</summary>
        public bool TryDequeue(out AgentCommand command)
        {
            return _commands.TryDequeue(out command);
        }

        /// <summary>启动后台 accept 线程。可重复调用（已启动时忽略）。</summary>
        /// <remarks>
        /// ★ 必须在**主线程**调用。这里只 memulai线程，不在主线程做任何管道 I/O：
        /// `NamedPipeServerStream` 的构造在 Mono 下首次执行会加载网络/安全相关程序集，
        /// 如果放在后台线程、又恰好赶上 Unity 正在加载场景（Loader），两条线程会争抢
        /// Mono 的域/程序集锁，表现为「游戏卡在 Loader、主线程 CPU 恒定、永不进 Main」。
        /// 因此把首次构造留在后台线程的循环里，并给循环一个可退避的启动延迟。
        /// </remarks>
        public void Start()
        {
            if (_running)
            {
                return;
            }
            _running = true;
            _thread = new Thread(Loop)
            {
                IsBackground = true,           // 游戏退出时不阻塞进程结束
                Name = "CtsAgent.PipeServer"
            };
            _thread.Start();
            _log.LogInfo($"[CTS Agent] 命名管道服务端已启动: {_pipeName}");
        }

        /// <summary>
        /// 停止服务：关闭当前管道（让阻塞中的 ReadLine 立刻抛异常退出），
        /// 然后等后台线程收尾。最多等 1 秒，绝不无限等待，避免拖住游戏退出。
        /// </summary>
        public void Stop()
        {
            if (!_running)
            {
                return;
            }
            _running = false;

            try
            {
                var pipe = _currentPipe;
                if (pipe != null)
                {
                    pipe.Dispose();
                }
            }
            catch
            {
                // 已释放 / 已断开，忽略
            }

            try
            {
                var t = _thread;
                if (t != null && t.IsAlive)
                {
                    t.Join(1000);
                }
            }
            catch
            {
                // 忽略
            }

            _thread = null;
            _currentPipe = null;
            _log.LogInfo($"[CTS Agent] 命名管道服务端已停止: {_pipeName}");
        }

        // ================= 后台线程 =================

        /// <summary>
        /// 后台 accept 循环：一次服务一个客户端，处理完继续 accept 下一个。
        /// 整段被 try/catch 包住，任何异常都只写日志，不让线程带着异常退出进程。
        /// </summary>
        private void Loop()
        {
            // ★ 启动延迟：Awake 阶段游戏还在加载 Loader 场景，此时立刻构造 NamedPipeServerStream
            //   会与 Unity 主线程的场景加载争抢 Mono 的程序集/域锁，真机表现为「卡死在 Loader、
            //   主线程 CPU 恒定、永不进 Main」。先静默等一小段，错过这段关键窗口再建管道。
            try { Thread.Sleep(StartupDelayMs); } catch { }

            while (_running)
            {
                NamedPipeServerStream pipe = null;
                try
                {
                    // 说明：这里刻意使用同步的 WaitForConnection + StreamReader.ReadLine。
                    // 它们只阻塞本后台线程，不阻塞 Unity 主线程；
                    // 而异步的 BeginWaitForConnection 需要在同步上下文外做回调编排、
                    // 且同样占用线程池线程，对「一次只有一个客户端」的场景并不更优。
                    pipe = NewPipe();
                    _currentPipe = pipe;
                    pipe.WaitForConnection();

                    _clientConnected = true;
                    _log.LogInfo("[CTS Agent] 桌面程序已连接");

                    ServeClient(pipe);
                }
                catch (Exception e)
                {
                    // 停止时主动 Dispose 会让 WaitForConnection / ReadLine 抛异常，
                    // 这是预期的退出路径，不当作错误。
                    if (_running)
                    {
                        _log.LogError($"[CTS Agent] 管道服务异常: {e}");
                    }
                }
                finally
                {
                    _clientConnected = false;
                    _currentPipe = null;
                    try
                    {
                        if (pipe != null)
                        {
                            if (pipe.IsConnected)
                            {
                                pipe.Disconnect();
                            }
                            pipe.Dispose();
                        }
                    }
                    catch
                    {
                        // 忽略清理异常
                    }
                }

                if (_running)
                {
                    _log.LogInfo("[CTS Agent] 桌面程序已断开，继续等待连接");
                    // 轻微退避：避免客户端反复秒连造成空转
                    Thread.Sleep(50);
                }
            }
        }

        private NamedPipeServerStream NewPipe()
        {
            return new NamedPipeServerStream(
                _pipeName,
                PipeDirection.InOut,
                1,                                      // 同时只服务一个客户端
                PipeTransmissionMode.Byte,
                PipeOptions.None);
        }

        /// <summary>
        /// 服务一个已连接的客户端：一行一条 JSON 请求，一行一条 JSON 响应。
        /// </summary>
        private void ServeClient(NamedPipeServerStream pipe)
        {
            // UTF-8 无 BOM；与桌面程序的 StreamWriter/StreamReader 对称。
            var encoding = new UTF8Encoding(false);
            using (var reader = new StreamReader(pipe, encoding, false, 1024, true))
            using (var writer = new StreamWriter(pipe, encoding, 1024, true))
            {
                writer.AutoFlush = true;     // 每行写完立刻 flush，否则客户端会一直等

                while (_running)
                {
                    bool connected;
                    try
                    {
                        connected = pipe.IsConnected;
                    }
                    catch
                    {
                        return;              // 管道已被 Stop() 释放
                    }
                    if (!connected)
                    {
                        return;
                    }

                    string line;
                    try
                    {
                        line = reader.ReadLine();
                    }
                    catch (Exception e)
                    {
                        if (_running)
                        {
                            _log.LogWarning($"[CTS Agent] 读管道失败: {e.Message}");
                        }
                        return;
                    }

                    if (line == null)
                    {
                        return;              // 客户端关闭了连接
                    }
                    if (line.Length == 0)
                    {
                        continue;
                    }
                    if (line.Length > MaxLineLength)
                    {
                        WriteLine(writer, ErrorResponse("报文过长"));
                        continue;
                    }

                    string response;
                    try
                    {
                        response = HandleLine(line);
                    }
                    catch (Exception e)
                    {
                        _log.LogError($"[CTS Agent] 处理请求异常: {e}");
                        response = ErrorResponse(e.GetType().Name + ": " + e.Message);
                    }

                    try
                    {
                        WriteLine(writer, response);
                    }
                    catch (Exception e)
                    {
                        if (_running)
                        {
                            _log.LogWarning($"[CTS Agent] 写管道失败: {e.Message}");
                        }
                        return;
                    }
                }
            }
        }

        private static void WriteLine(StreamWriter writer, string text)
        {
            writer.Write(text);
            writer.Write('\n');
            writer.Flush();
        }

        /// <summary>
        /// 解析并执行一行请求。返回要写给客户端的响应字符串。
        /// 命令的执行本身不在这里做——这里只负责投递给主线程并等结果。
        /// </summary>
        private string HandleLine(string line)
        {
            string cmd;
            string value;
            string parseError;
            bool hasCmd = MiniJson.TryGetStringField(line, "cmd", out cmd, out parseError) && !string.IsNullOrEmpty(cmd);
            if (!hasCmd)
            {
                // 兼容契约里的 "command" 字段名（前端/脚本直接拼报文时用这个）
                hasCmd = MiniJson.TryGetStringField(line, "command", out cmd, out parseError) && !string.IsNullOrEmpty(cmd);
            }
            if (!hasCmd)
            {
                var msg = parseError != null ? parseError : "缺少 cmd 字段";
                _log.LogWarning($"[CTS Agent] 收到无法解析的请求: {msg} | 原文: {Truncate(line)}");
                return ErrorResponse(msg);
            }

            // value 字段可选；解析失败不致命，留给具体命令判定（会回一个明确的错误）
            MiniJson.TryGetStringField(line, "value", out value, out parseError);

            // id / on 也是可选的：只有 setFunction / runFunction 会用
            string id;
            MiniJson.TryGetStringField(line, "id", out id, out parseError);
            bool onValue, hasOn;
            MiniJson.TryGetBoolField(line, "on", out onValue, out hasOn, out parseError);

            var command = new AgentCommand();
            command.Cmd = cmd;
            command.Value = value;
            command.Id = string.IsNullOrEmpty(id) ? null : id;
            command.On = hasOn ? (bool?)onValue : null;

            _commands.Enqueue(command);

            if (!command.Wait(CommandTimeoutMs))
            {
                _log.LogWarning($"[CTS Agent] 命令 {cmd} 等待主线程执行超时（{CommandTimeoutMs}ms）");
                return BuildResponse(false, "主线程未在超时时间内执行该命令（游戏可能卡住/未进入主循环）");
            }

            if (!string.IsNullOrEmpty(command.Error))
            {
                return BuildResponse(false, command.Error);
            }

            // 数据型命令（gardenList 等）：执行结果放在 command.Data 里，
            // 通过独立的 payload 字段一次性回传。空则走普通成功响应。
            if (!string.IsNullOrEmpty(command.Data))
            {
                return BuildDataResponse(command.Data);
            }
            return BuildResponse(true, "");
        }

        private static string Truncate(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return "";
            }
            return s.Length <= 200 ? s : s.Substring(0, 200) + "...";
        }

        // ================= 响应构造 =================

        /// <summary>数据型响应：把执行结果放在 payload 字段里回传（一行 JSON）。</summary>
        private string BuildDataResponse(string payload)
        {
            return "{\"ok\":true,\"connected\":true,\"payload\":"
                 + MiniJson.Quote(payload ?? "") + "}";
        }

        /// <summary>失败响应：只带 ok=false / error，客户端据此报错。</summary>
        private string ErrorResponse(string message)
        {
            return BuildResponse(false, message);
        }

        /// <summary>
        /// 构造响应。成功时带上完整状态字段（与协议中的 status 响应一致），
        /// 这样客户端不必再补一次 status 往返。
        /// </summary>
        private string BuildResponse(bool ok, string error)
        {
            var s = _status ?? new AgentStatus();
            var sb = new StringBuilder(320);
            sb.Append('{');
            sb.Append("\"ok\":").Append(ok ? "true" : "false");
            sb.Append(",\"connected\":").Append(_clientConnected ? "true" : "false");
            sb.Append(",\"running\":").Append(s.Running ? "true" : "false");
            sb.Append(",\"rate\":").Append(Num(s.Rate));
            sb.Append(",\"respectLimit\":").Append(s.RespectLimit ? "true" : "false");
            sb.Append(",\"tapCount\":").Append(s.TapCount.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"verifiedTaps\":").Append(s.VerifiedTaps.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"notReadySkips\":").Append(s.NotReadySkips.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"limitSkips\":").Append(s.LimitSkips.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"failCount\":").Append(s.FailCount.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"lastError\":").Append(MiniJson.Quote(s.LastError ?? ""));
            sb.Append(",\"lastRate\":").Append(s.LastRate.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"bankALog10\":").Append(MiniJson.Quote(s.BankALog10 ?? ""));
            sb.Append(",\"bankLog10\":").Append(MiniJson.Quote(s.BankLog10 ?? ""));
            sb.Append(",\"banks\":").Append(MiniJson.Quote(s.Banks ?? ""));
            sb.Append(",\"logits\":").Append(NumD(s.Logits));
            sb.Append(",\"tapTargets\":").Append(MiniJson.Quote(s.TapTargets ?? "evo"));
            sb.Append(",\"tapTargetsSelected\":").Append(MiniJson.Quote(s.TapTargetsSelected ?? ""));
            sb.Append(",\"tapProgressBar\":").Append(s.TapProgressBar ? "true" : "false");
            sb.Append(",\"simType\":").Append(MiniJson.Quote(s.SimType ?? ""));
            sb.Append(",\"simSkips\":").Append(s.SimSkips.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"currencyNames\":").Append(MiniJson.Quote(s.CurrencyNames ?? ""));
            sb.Append(",\"currencyApplicable\":").Append(MiniJson.Quote(s.CurrencyApplicable ?? ""));
            sb.Append(",\"currencyCount\":").Append(s.CurrencyCount.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"version\":").Append(MiniJson.Quote(_version));
            sb.Append(",\"autoBoost\":").Append(MiniJson.Quote(s.AutoBoost ?? "off"));
            sb.Append(",\"autoNanobot\":").Append(MiniJson.Quote(s.AutoNanobot ?? "off"));
            sb.Append(",\"autoOffline\":").Append(MiniJson.Quote(s.AutoOffline ?? "off"));
            sb.Append(",\"dryRun\":").Append(s.DryRun ? "true" : "false");
            sb.Append(",\"lastAutoAction\":").Append(MiniJson.Quote(s.LastAutoAction ?? ""));
            sb.Append(",\"boostState\":").Append(MiniJson.Quote(s.BoostState ?? ""));
            sb.Append(",\"boostMinutesLeft\":").Append(NumD(s.BoostMinutesLeft));
            sb.Append(",\"boostMaxMinutes\":").Append(NumD(s.BoostMaxMinutes));
            sb.Append(",\"freeBoostAvailable\":").Append(s.FreeBoostAvailable ? "true" : "false");
            sb.Append(",\"boostFillUp\":").Append(s.BoostFillUp ? "true" : "false");
            sb.Append(",\"nanobotCharges\":").Append(s.NanobotCharges.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"nanobotNeedsRecharge\":").Append(s.NanobotNeedsRecharge ? "true" : "false");
            sb.Append(",\"hasPass\":").Append(s.HasPass ? "true" : "false");
            sb.Append(",\"darwinium\":").Append(NumD(s.Darwinium));
            sb.Append(",\"autoUpgrade\":").Append(s.AutoUpgrade ? "true" : "false");
            sb.Append(",\"autoGarden\":").Append(s.AutoGarden ? "true" : "false");
            sb.Append(",\"gardenAutoOrder\":").Append(s.GardenAutoOrder ? "true" : "false");
            sb.Append(",\"garden_push\":").Append(s.GardenPush ? "true" : "false");
            sb.Append(",\"gardenOrderMode\":").Append(MiniJson.Quote(s.GardenOrderMode ?? "manual"));
            sb.Append(",\"garden_sync_auto\":").Append(s.GardenSyncAuto ? "true" : "false");
            sb.Append(",\"garden_sync_last\":").Append(MiniJson.Quote(s.GardenSyncLast ?? ""));
            sb.Append(",\"garden_sync_added\":").Append(s.GardenSyncAdded.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"garden_sync_removed\":").Append(s.GardenSyncRemoved.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"garden_sync_total\":").Append(s.GardenSyncTotal.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"garden_sync_reason\":").Append(MiniJson.Quote(s.GardenSyncReason ?? ""));
            sb.Append(",\"upgradeBought\":").Append(s.UpgradeBought.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"gardenBought\":").Append(s.GardenBought.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"lastBuyAction\":").Append(MiniJson.Quote(s.LastBuyAction ?? ""));
            sb.Append(",\"nanobotRecharge\":").Append(MiniJson.Quote(s.NanobotRecharge ?? "auto"));
            sb.Append(",\"upgradeInterval\":").Append(NumD(s.UpgradeInterval));
            sb.Append(",\"rebootReady\":").Append(s.RebootReady ? "true" : "false");
            sb.Append(",\"rebootFills\":").Append(NumD(s.RebootFills));
            sb.Append(",\"rebootFillsNeeded\":").Append(NumD(s.RebootFillsNeeded));
            sb.Append(",\"rebootEntrobits\":").Append(NumD(s.RebootEntrobits));
            sb.Append(",\"rebootIdeabits\":").Append(NumD(s.RebootIdeabits));
            sb.Append(",\"rebootCount\":").Append(s.RebootCount.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"realityBought\":").Append(s.RealityBought.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"rebootOrderSource\":").Append(MiniJson.Quote(s.RebootOrderSource ?? "none"));
            sb.Append(",\"autoReboot\":").Append(s.AutoReboot ? "true" : "false");
            sb.Append(",\"rebootAutoBuy\":").Append(s.RebootAutoBuy ? "true" : "false");
            sb.Append(",\"realityBuyMode\":").Append(MiniJson.Quote(s.RealityBuyMode ?? "auto"));
            sb.Append(",\"autoRewardOn\":").Append(s.AutoRewardOn ? "true" : "false");
            sb.Append(",\"realityFallbackToCost\":").Append(s.RealityFallbackToCost ? "true" : "false");
            sb.Append(",\"rebootMode\":").Append(MiniJson.Quote(s.RebootMode ?? "auto"));
            sb.Append(",\"rebootTimeMinutes\":").Append(s.RebootTimeMinutes.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"rebootTimeLeftSeconds\":").Append(s.RebootTimeLeftSeconds.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"rebootFillsTarget\":").Append(s.RebootFillsTarget.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"predict_auto\":").Append(s.PredictAuto ? "true" : "false");
            sb.Append(",\"predict_linked\":").Append(s.PredictLinked ? "true" : "false");
            sb.Append(",\"predict_unit\":").Append(MiniJson.Quote(s.PredictUnit ?? ""));
            sb.Append(",\"predict_level\":").Append(s.PredictLevel.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"predict_max\":").Append(s.PredictMax.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"predict_promote_ready\":").Append(s.PredictPromoteReady ? "true" : "false");
            sb.Append(",\"predict_progress\":").Append(NumD(s.PredictProgress));
            sb.Append(",\"predict_upgrades\":").Append(s.PredictUpgrades.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"predict_holders\":").Append(s.PredictHolders.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"predict_speed\":").Append(NumD(s.PredictSpeed));
            sb.Append(",\"eventPush\":").Append(s.EventPush ? "true" : "false");
            sb.Append(",\"eventPushState\":").Append(MiniJson.Quote(s.EventPushState ?? ""));
            sb.Append(",\"eventPushPlan\":").Append(MiniJson.Quote(s.EventPushPlan ?? ""));
            sb.Append(",\"eventPushRemaining\":").Append(MiniJson.Quote(s.EventPushRemaining ?? ""));
            sb.Append(",\"eventPushEta\":").Append(MiniJson.Quote(s.EventPushEta ?? ""));
            sb.Append(",\"eventPushBought\":").Append(s.EventPushBought.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"eventPushTotal\":").Append(s.EventPushTotal.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"eventPushLocked\":").Append(s.EventPushLocked.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"eventPushSimLeft\":").Append(MiniJson.Quote(s.EventPushSimLeft ?? ""));
            sb.Append(",\"eventPushInSim\":").Append(s.EventPushInSim ? "true" : "false");
            sb.Append(",\"pluginDir\":").Append(MiniJson.Quote(s.PluginDir ?? ""));
            sb.Append(",\"rebootChecklist\":").Append(MiniJson.Quote(s.RebootChecklist ?? ""));
            AppendFunctions(sb, s.Functions);
            if (!ok)
            {
                // 只在失败时附加 error 字段，成功响应保持与协议文档完全一致的字段集
                sb.Append(",\"error\":").Append(MiniJson.Quote(error ?? ""));
            }
            sb.Append('}');
            return sb.ToString();
        }

        /// <summary>函数注册表序列化：固定输出一个数组（哪怕是空列表），前端不必判空。</summary>
        private static void AppendFunctions(StringBuilder sb, List<AgentStatus.AgentFunction> functions)
        {
            sb.Append(",\"functions\":[");
            int n = functions == null ? 0 : functions.Count;
            int written = 0;
            for (int i = 0; i < n; i++)
            {
                var f = functions[i];
                if (f == null) continue;
                if (written > 0) sb.Append(',');
                written++;
                sb.Append("{\"id\":").Append(MiniJson.Quote(f.Id ?? ""));
                sb.Append(",\"name\":").Append(MiniJson.Quote(f.Name ?? ""));
                sb.Append(",\"on\":").Append(f.On ? "true" : "false");
                sb.Append(",\"state\":").Append(MiniJson.Quote(f.State ?? ""));
                sb.Append(",\"detail\":").Append(MiniJson.Quote(f.Detail ?? ""));
                sb.Append('}');
            }
            sb.Append(']');
        }

        /// <summary>double 按不变文化输出；NaN/Infinity 输出为 0，避免产生非法 JSON。</summary>
        private static string NumD(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "0";
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        /// <summary>数字按不变文化输出（避免某些区域设置写出 "10,5" 这种非法 JSON）。</summary>
        private static string Num(float v)
        {
            // 整数时省掉小数尾巴（10 而不是 10.0），更贴近协议示例
            if (Math.Abs(v - Math.Round(v)) < 0.0001f)
            {
                return ((long)Math.Round(v)).ToString(CultureInfo.InvariantCulture);
            }
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// 极简 JSON 工具：只支持「扁平对象 + 字符串/数字/布尔字段」，
    /// 正好覆盖本插件的协议。刻意不引入 Newtonsoft.Json（离线环境无 NuGet 包）。
    /// </summary>
    internal static class MiniJson
    {
        /// <summary>读取扁平 JSON 对象里的一个字段，返回其原文（字符串去引号后还原转义）。</summary>
        public static bool TryGetStringField(string json, string field, out string value, out string error)
        {
            value = null;
            error = null;

            if (string.IsNullOrEmpty(json))
            {
                error = "空报文";
                return false;
            }

            int i = SkipWhitespace(json, 0);
            if (i >= json.Length || json[i] != '{')
            {
                error = "报文不是 JSON 对象";
                return false;
            }
            i++;

            // 注意：不能用 value != null 判断「是否命中字段」——
            // 未命中的字段 value 本来就是 null，命中且值为 null 的字段 value 是空串，
            // 两者必须区分，故单独用 found 标志。
            bool found = false;

            while (true)
            {
                i = SkipWhitespace(json, i);
                if (i >= json.Length)
                {
                    error = "JSON 对象未闭合";
                    return false;
                }
                if (json[i] == '}')
                {
                    return found;    // 走完了也没这个字段
                }
                if (json[i] == ',')
                {
                    i++;
                    continue;
                }
                if (json[i] != '"')
                {
                    error = "字段名必须以引号开始";
                    return false;
                }

                string key;
                if (!ReadString(json, ref i, out key, out error))
                {
                    return false;
                }

                i = SkipWhitespace(json, i);
                if (i >= json.Length || json[i] != ':')
                {
                    error = "字段 " + key + " 后缺少冒号";
                    return false;
                }
                i++;
                i = SkipWhitespace(json, i);
                if (i >= json.Length)
                {
                    error = "字段 " + key + " 缺少值";
                    return false;
                }

                string raw;
                if (!ReadValueRaw(json, ref i, out raw, out error))
                {
                    return false;
                }

                if (string.Equals(key, field, StringComparison.Ordinal))
                {
                    value = raw;
                    found = true;
                    // 命中了也继续把剩余结构扫完，确保报文本身是合法的
                }

                i = SkipWhitespace(json, i);
                if (i < json.Length && json[i] == ',')
                {
                    i++;
                    continue;
                }
                if (i < json.Length && json[i] == '}')
                {
                    // 交给下一轮循环统一处理闭合
                    continue;
                }
                if (i >= json.Length)
                {
                    error = "JSON 对象未闭合";
                    return false;
                }
                error = "字段 " + key + " 之后语法错误";
                return false;
            }
        }

        /// <summary>
        /// 读取布尔字段。hasValue=false 表示「字段不存在或不是布尔」——
        /// 调用方据此区分「没带 on」与「on:false」。
        /// </summary>
        public static bool TryGetBoolField(string json, string field, out bool value, out bool hasValue, out string error)
        {
            value = false;
            hasValue = false;
            string raw;
            if (!TryGetStringField(json, field, out raw, out error))
            {
                return false;
            }
            if (string.IsNullOrEmpty(raw))
            {
                return false;
            }
            if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) || raw == "1")
            {
                value = true;
                hasValue = true;
                return true;
            }
            if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase) || raw == "0")
            {
                value = false;
                hasValue = true;
                return true;
            }
            return false;
        }

        private static int SkipWhitespace(string s, int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n'))
            {
                i++;
            }
            return i;
        }

        /// <summary>从 i（指向开引号）读一个 JSON 字符串，i 停在闭引号之后。</summary>
        private static bool ReadString(string s, ref int i, out string value, out string error)
        {
            value = null;
            error = null;
            if (i >= s.Length || s[i] != '"')
            {
                error = "期望字符串起始引号";
                return false;
            }
            i++;
            var sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length)
                {
                    error = "字符串未闭合";
                    return false;
                }
                char c = s[i];
                if (c == '"')
                {
                    i++;
                    value = sb.ToString();
                    return true;
                }
                if (c == '\\')
                {
                    i++;
                    if (i >= s.Length)
                    {
                        error = "转义序列不完整";
                        return false;
                    }
                    char e = s[i];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 >= s.Length)
                            {
                                error = "\\u 转义不完整";
                                return false;
                            }
                            int code;
                            if (!int.TryParse(s.Substring(i + 1, 4), NumberStyles.HexNumber,
                                    CultureInfo.InvariantCulture, out code))
                            {
                                error = "\\u 转义非法";
                                return false;
                            }
                            sb.Append((char)code);
                            i += 4;
                            break;
                        default:
                            error = "未知转义 \\" + e;
                            return false;
                    }
                    i++;
                    continue;
                }
                sb.Append(c);
                i++;
            }
        }

        /// <summary>
        /// 读一个值，返回其「原文」：
        ///   - 字符串 → 去引号并还原转义后的内容；
        ///   - 数字 / true / false → 字面量；
        ///   - null → 空串。
        /// 嵌套对象/数组会被整体跳过（本协议用不到，但不因此判定为非法）。
        /// </summary>
        private static bool ReadValueRaw(string s, ref int i, out string raw, out string error)
        {
            raw = null;
            error = null;
            char c = s[i];

            if (c == '"')
            {
                string str;
                if (!ReadString(s, ref i, out str, out error))
                {
                    return false;
                }
                raw = str;
                return true;
            }

            if (c == '{' || c == '[')
            {
                if (!SkipComposite(s, ref i, out error))
                {
                    return false;
                }
                raw = "";
                return true;
            }

            int start = i;
            while (i < s.Length && s[i] != ',' && s[i] != '}' && s[i] != ']'
                   && s[i] != ' ' && s[i] != '\t' && s[i] != '\r' && s[i] != '\n')
            {
                i++;
            }
            if (i == start)
            {
                error = "值为空";
                return false;
            }
            raw = s.Substring(start, i - start);
            if (string.Equals(raw, "null", StringComparison.Ordinal))
            {
                raw = "";
            }
            return true;
        }

        private static bool SkipComposite(string s, ref int i, out string error)
        {
            error = null;
            int depth = 0;
            bool inString = false;
            while (i < s.Length)
            {
                char c = s[i];
                if (inString)
                {
                    if (c == '\\')
                    {
                        i += 2;
                        continue;
                    }
                    if (c == '"')
                    {
                        inString = false;
                    }
                }
                else if (c == '"')
                {
                    inString = true;
                }
                else if (c == '{' || c == '[')
                {
                    depth++;
                }
                else if (c == '}' || c == ']')
                {
                    depth--;
                    if (depth <= 0)
                    {
                        i++;
                        return true;
                    }
                }
                i++;
            }
            error = "嵌套结构未闭合";
            return false;
        }

        /// <summary>把字符串编码成 JSON 字面量（含首尾引号）。</summary>
        public static string Quote(string s)
        {
            if (s == null)
            {
                return "\"\"";
            }
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }
}
