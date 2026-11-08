using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using UnityEngine;

namespace CtsAgent
{
    /// <summary>
    /// 自动重启（现实引擎）。
    ///
    /// ── 做什么 ──
    /// 1) 复刻游戏自己的「推荐重启」判据：AscensionCanisters.GetCombinedFillCount() >
    ///    AscensionCanisters.GetFillsToReboot()（AutoSim.IsTimeToReboot 的核心 flag2）。
    ///    AutoSim 是 MonoBehaviour，玩家没开游戏内自动化时可能没有实例，因此只在实例存在时
    ///    拿它的 IsTimeToReboot() 当真值，拿不到就自己算（见 ComputeReady）。
    /// 2) 走快路径重启：AssendReset.AscensionSaveCommand(skipReboot: true) → 直接
    ///    SceneManager.LoadSceneAsync("Main")，跳过飞升动画。
    ///    ⚠ 这条路会让 GameController.isAscending 停在 true，游戏没有任何代码在加载新场景时
    ///    把它清回 false（只有 StartUniverse.OnPressedYes / RebootUniverse / AscensionUI.OnPressedTree
    ///    三个阶段会清）。所以这里补一步「收尾」：加载完成后替玩家走游戏自己的「开始新宇宙」路径
    ///    （StartUniverse.OnPressedYes），玩家自己点过（didStartUniverse=true）就跳过。
    /// 3) 收尾完成（isAscending 回 false）后买一轮现实引擎升级：
    ///    白名单 = CategoryType.ASCENSION + NodeType.BASE + 排除 AutoBase.ignoreList 四项
    ///    （逐字复刻 AutoBase.AscensionFilter），按优先表顺序买，直到买不起为止。
    ///
    /// ── 安全 ──
    /// 只碰 ASCENSION 分类条目（现实引擎升级），绝不触碰成就 / 奖杯 / 目标 / 剧情（沿用 AutoBuy 的红线）。
    /// 全部动作发生在 Unity 主线程（Plugin.Update 调用 Tick），不开线程。
    /// 每次 Tick 都重新解析游戏对象，绝不跨 tick 缓存会随场景销毁的引用。
    /// </summary>
    internal sealed partial class AutoReboot
    {
        private const BindingFlags All =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static;

        /// <summary>两次重启的最小间隔（秒）。</summary>
        private const float RebootCooldownSeconds = 90f;

        /// <summary>一轮现实升级购买的循环上限（防止游戏接口异常时死循环）。</summary>
        private const int MaxBuysPerRound = 200;

        /// <summary>重启后等「新宇宙可开始」的上限（秒）；超时只警告，绝不强行改 isAscending。</summary>
        private const float SettleTimeoutSeconds = 30f;

        /// <summary>读数刷新间隔（秒）。反射读游戏状态不需要每帧做。</summary>
        private const float ReadoutSeconds = 0.25f;

        /// <summary>优先表缓存有效期（秒）。</summary>
        private const float OrderCacheSeconds = 10f;

        /// <summary>触发条件门的日志节流间隔（秒），避免每帧刷同一条等待原因。</summary>
        private const float GateLogSeconds = 30f;

        /// <summary>
        /// 逐字复刻 AutoBase.ignoreList：这四个条目虽然也是 ASCENSION + BASE，
        /// 但游戏自己的现实引擎面板并不把她们当普通升级买（其中 a_nanobot_side_sim_enabled
        /// 是开关型条目），所以排除。
        /// </summary>
        private static readonly HashSet<string> AscensionIgnore = new HashSet<string>(StringComparer.Ordinal)
        {
            "sim_score_entropy",
            "sim_score_ideas",
            "rebirth_simspeed",
            "a_nanobot_side_sim_enabled",
        };

        private readonly ManualLogSource _log;

        // ---------------- 开关（由 Plugin 从配置灌入） ----------------
        /// <summary>AutoReboot/Enabled。</summary>
        public bool Enabled;
        /// <summary>AutoReboot/AutoBuyReality：重启后是否自动买现实引擎升级。</summary>
        public bool AutoBuyReality = true;

        /// <summary>
        /// 现实升级购买模式（AutoReboot/RealityBuyMode）：
        ///   auto     —— 默认。先按优先表（系统推荐）顺序买，推荐序列一个都买不起时降价兜底；
        ///   priority —— 只按系统推荐顺序买，买不起就停（不降价兜底）；
        ///   cost     —— 候选按价格从低到高买，不看推荐顺序。
        /// 非法值一律按 auto 处理（读取处统一走 NormalizeBuyMode，不给旧配置留下行为突变）。
        /// </summary>
        public string RealityBuyMode = "auto";

        /// <summary>最近一轮购买是否走了「降价兜底」（auto 模式下推荐序列全买不起时置 true）。</summary>
        public bool FallbackToCost;

        /// <summary>最近一轮购买的一行中文诊断（模式 · 优先表来源 · 买入项数 · 是否降价兜底）。</summary>
        public string RealityBuyDiagnostic = "";

        /// <summary>干跑：只写日志，不重启也不花币。来源 AutoReward.DryRun（全局 DryRun）。</summary>
        public bool DryRun = true;

        // ---------------- 触发模式（由 Plugin 从配置灌入） ----------------
        /// <summary>
        /// 触发模式：auto（默认，跟随游戏自己的推荐重启）/ time（现实时间）/ fills（飞升罐填充数）。
        /// time / fills 只在「游戏本身也允许重启」之上多加一道条件门，绝不绕过游戏判据。
        /// </summary>
        public string Mode
        {
            get { return _mode; }
            set { _mode = NormalizeMode(value); }
        }

        /// <summary>time 模式的等待分钟数（AutoReboot/TimeMinutes）。</summary>
        public int TimeMinutes = 60;

        /// <summary>fills 模式的玩家阈值（AutoReboot/FillsTarget）；0 = 跟随游戏 GetFillsToReboot。</summary>
        public int FillsTarget;

        /// <summary>
        /// time 模式距下次可重启的剩余秒数：-1 = 该模式不适用，或倒计时已走完（已满足）。
        /// 即时计算（不靠刷新节流），status 任何时刻读到的都是当前值。
        /// </summary>
        public int TimeLeftSeconds
        {
            get
            {
                if (NormalizeMode(_mode) != "time") return -1;
                double left = TimeLeftSecondsRaw();
                if (left <= 0) return -1;
                return (int)Math.Ceiling(left);
            }
        }

        // ---------------- 透出给 status 的读数 ----------------
        public bool Ready;
        public double Fills;
        public double FillsNeeded;
        public double Entrobits;
        public double Ideabits;
        public int RebootCount;
        public long RealityBought;
        /// <summary>系统建议重启：等价于游戏「建议重新启动」提示出现（罐满 + 有升级现在买不起、重启后买得起）。</summary>
        public bool SuggestReady;
        private string _suggestSource = "none";
        public string OrderSource = "none";
        /// <summary>就绪判定的来源：autosim / fills / none（不在契约里，供日志与诊断用）。</summary>
        public string ReadySource = "none";
        /// <summary>最近一次动作的中文短句，供函数卡副行显示。</summary>
        public string LastAction = "";

        // ---------------- 内部状态 ----------------
        private float _readoutTimer = ReadoutSeconds;
        private float _lastRebootAt = -99999f;
        /// <summary>本开关周期内是否已经重启过（硬开关：为真时 Tick 直接返回）。</summary>
        public bool DoneThisCycle;
        private bool _autoDoneOnce;      // 本开关周期内是否已经自动重启过一次
        private float _lastAnyRebootAt = -99999f;   // 任何人（手动/自动）触发的最近一次重启时刻
        private int _pendingFromCount = -1;
        private bool _pendingBuy;
        private float _realityBuyTimer;
        private float _realityLogAt;
        private const float RealityBuyIntervalSeconds = 4f;
        private bool _pendingWarned;
        private bool _startRequested;
        private bool _boughtBeforeStart;
        private int _loadReadyFrames;
        private bool _dryRunLogged;
        private bool _ascending;

        // ---------------- 触发模式状态 ----------------
        private string _mode = "auto";
        /// <summary>Tick 里是否已经看到 Enabled=true（用于捕获「开关开启」这一刻）。</summary>
        private bool _enabledSeen;
        /// <summary>开关开启时刻（UTC）；仅在「从未重启过」时作为 time 模式的起算点。</summary>
        private DateTime? _enableUtc;
        /// <summary>上一次重启完成时刻（UTC）：time 模式的首选起算点。</summary>
        private DateTime? _lastRebootDoneUtc;
        /// <summary>上一次读到的重启计数；用于识别不经过本插件的外部重启。&lt;= 0 表示还没有可信基线。</summary>
        private int _lastSeenRebootCount = -1;
        /// <summary>已观察到外部重启的计数上涨，正在等它收尾（isAscending 回 false）。</summary>
        private bool _externalRebootSeen;
        /// <summary>条件门日志的节流状态（原因 + 上次打印时刻）。</summary>
        private string _gateReason = "";
        private float _gateLogAt = -99999f;

        private List<object> _order;
        /// <summary>
        /// 优先表里「推荐前缀」的长度：前这么多项来自游戏推荐（reboot-list / priority），
        /// 其后的条目是清单外按价格补进来的（即「剩余」）。0 = 本轮没有推荐来源。
        /// 三种购买模式靠这个边界区分（见 BuyRealityRound）。
        /// </summary>
        private int _orderRecommended;
        private float _orderAt = -99999f;

        public AutoReboot(ManualLogSource log)
        {
            _log = log;
        }

        /// <summary>重启流程是否正在收尾（等加载 / 等开始新宇宙 / 等买一轮）。</summary>
        public bool PendingBuy { get { return _pendingBuy; } }

        /// <summary>当前是否处于飞升状态（上次读数）。</summary>
        public bool Ascending { get { return _ascending; } }

    }
}
