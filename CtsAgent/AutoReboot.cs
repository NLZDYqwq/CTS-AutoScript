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
    internal sealed class AutoReboot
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

        // ================= 主线程 Tick =================

        public void Tick(float dt)
        {
            // 必须放在最前面：开关开启时刻是 time 模式的兜底起算点，
            // 而下面 _pendingBuy 分支会提前 return。
            TrackEnabledTransition();

            // 【硬开关已停用】它让自动重启只工作一次，实际使用中不可接受（真机反馈"自动重启不干活"）。
            // 现在只靠 90 秒冷却 + AutomationGate 闸门来约束，不再整体停摆。
            // DoneThisCycle 字段保留但不再拦截。

            _readoutTimer += dt;
            if (_readoutTimer >= ReadoutSeconds)
            {
                _readoutTimer = 0f;
                Refresh();
            }

            if (_pendingBuy)
            {
                // 收尾不受开关影响：已经触发的重启必须把「开始新宇宙」走完，
                // 否则玩家会被留在飞升界面。买不买由 StepPendingReboot 里按 Enabled 决定。
                StepPendingReboot();
                return;
            }

            // 常态自动买现实升级（不等重启、也不吃「自动重启」总开关）：由「自动买现实升级」自己那一格决定。
            // 飞升界面里 bank.d / bank.g 才是确定在手的钱，所以只要那格开着、不在飞升动画里，就每 4 秒买一轮。
            // 重启保护期内不买现实升级：新宇宙的 Calculator / 现实引擎面板还没重建完，
            // 此时下单和「重启后乱买进化」是同一类问题（写到半初始化的状态上）。
            // 注意这里只用保护期、不用 timeScale 判据 —— 现实升级界面本身就是 timeScale=0，
            // 用 timeScale 会把正常的现实购买一起禁掉（那就是另一个 bug 了）。
            if (AutoBuyReality && !_ascending && !AutomationGate.InRebootGrace)
            {
                _realityBuyTimer += dt;
                if (_realityBuyTimer >= RealityBuyIntervalSeconds)
                {
                    _realityBuyTimer = 0f;
                    TickRealityBuy();
                }
            }
            else if (AutoBuyReality)
            {
                _realityBuyTimer = 0f;   // 被挡住时不攒计时，免得一放行就立刻连买
            }
            else
            {
                _realityBuyTimer = 0f;
            }

            if (!Enabled)
            {
                return;
            }

            if (!Ready)
            {
                _dryRunLogged = false;
                // 条件门（time / fills）可能已经满足，但游戏自己判定还不能重启 —— 只记日志，继续等。
                NoteGameBlocked();
                return;
            }

            if (_ascending)
            {
                // isAscending == true 时绝不触发新重启（契约）。
                return;
            }

            // 触发条件门：auto 恒为真（与旧行为完全一致）；time / fills 在此额外等条件。
            // 位置在 Ready 判定之后 —— 也就是永不放宽游戏自身的可重启合法性。
            if (!ModeConditionMet())
            {
                _dryRunLogged = false;
                NoteModeWaiting();
                return;
            }

            if (DryRun)
            {
                if (!_dryRunLogged)
                {
                    _dryRunLogged = true;
                    LastAction = "干跑：本会重启";
                    LogInfo("自动重启 → 干跑：本会重启（飞升罐 " + Num(Fills) + " / " + Num(FillsNeeded) +
                            " · 熵比特 " + Num(Entrobits) + " · 想法比特 " + Num(Ideabits) + "）");
                }
                return;
            }

            // 【已停用】「每次开启只重启一次」的守卫会让自动重启在第一次之后失效
            // （真机反馈：到时间了不重启）。改由 90 秒冷却 + 闸门约束，不再限制总次数。

            // 冷却对「任何人触发的重启」都生效：手动刚重启过也不会马上被自动重启顶上去
            float lastAny = Math.Max(_lastRebootAt, _lastAnyRebootAt);
            if (Time.realtimeSinceStartup - lastAny < RebootCooldownSeconds)
            {
                return;
            }

            _autoDoneOnce = true;
            DoneThisCycle = true;
            TriggerReboot("自动");
            _lastAnyRebootAt = Time.realtimeSinceStartup;
        }

        /// <summary>
        /// runFunction 的手动执行：就绪就重启（重启后的购买由后续 Tick 继续），
        /// 没就绪就把当前攒下的现实币买一轮。尊重 DryRun。
        /// </summary>
        public string RunOnce()
        {
            Refresh();
            EnsureOrder(true);

            if (DryRun)
            {
                LogInfo("自动重启 → 干跑：本会重启（飞升罐 " + Num(Fills) + " / " + Num(FillsNeeded) + "）");
                return "干跑：本会重启（飞升罐 " + Num(Fills) + " / " + Num(FillsNeeded) + "）";
            }
            if (_ascending)
            {
                return "正在飞升中（isAscending=true），跳过本次";
            }
            if (_pendingBuy)
            {
                return "上一次重启还在收尾，跳过本次";
            }
            if (!Ready)
            {
                string note;
                int n = BuyRealityRound(out note);
                string msg = "尚未就绪（飞升罐 " + Num(Fills) + " / " + Num(FillsNeeded) + "）→ 买了 " + n + " 项现实升级";
                LogInfo("自动重启 → " + msg + (n > 0 ? " · " + note : ""));
                return msg;
            }
            TriggerReboot("手动");
            return "已触发重启（跳过动画），收尾后自动购买现实升级";
        }

        // ================= 读数 =================

        private void Refresh()
        {
            _ascending = IsAscending();
            RebootCount = ReadPrestigeCount();

            object cans = GetSingleton("AscensionCanisters");
            if (cans != null)
            {
                var ct = cans.GetType();
                var fillM = FindMethod(ct, "GetCombinedFillCount", 0);
                if (fillM != null) Fills = ToDouble(Invoke(fillM, cans, null));
                var needM = FindMethod(ct, "GetFillsToReboot", 0);
                if (needM != null) FillsNeeded = ToDouble(Invoke(needM, null, null));
                var entroM = FindMethod(ct, "GetEntroBitsOnReboot", 0);
                if (entroM != null) Entrobits = ToDouble(Invoke(entroM, cans, null));
                var ideaM = FindMethod(ct, "GetIdeaBitsOnReboot", 0);
                if (ideaM != null) Ideabits = ToDouble(Invoke(ideaM, cans, null));
            }

            SuggestReady = _ascending ? false : ComputeSuggest(cans);
            Ready = _ascending ? false : ComputeReady();
            TrackExternalReboot();
            if (Enabled) EnsureOrder(false);
        }

        /// <summary>
        /// 就绪判定。AutoSim 实例存在且能给出 true → 直接采信（游戏自己的完整判定，含 persona 分支）。
        /// 否则退回复刻：飞升罐填充数 &gt; 所需数（AutoSim.IsTimeToReboot 的 flag2 主判据）。
        /// </summary>
        private bool ComputeReady()
        {
            object sim = FindAutoSim();
            if (sim != null)
            {
                var m = FindMethod(sim.GetType(), "IsTimeToReboot", 0);
                if (m != null)
                {
                    object r = Invoke(m, sim, null);
                    if (r is bool)
                    {
                        if ((bool)r)
                        {
                            ReadySource = "autosim";
                            return true;
                        }
                        ReadySource = "fills";
                        return Fills >= FillsNeeded && FillsNeeded > 0;
                    }
                }
            }
            ReadySource = "fills";
            return FillsNeeded > 0 && Fills >= FillsNeeded;
        }

        /// <summary>
        /// 系统建议重启：与游戏「建议重新启动」提示同一口径 —— 飞升罐已填够（提示只在罐满后出现），
        /// 且 AscensionCanisters.AlertPlayerToReboot() 为真（存在「现在买不起、重启后马上买得起」的升级）。
        /// 拿不到真值一律 false：这只是加条件，绝不放宽游戏自身的重启合法性。
        /// </summary>
        private bool ComputeSuggest(object cans)
        {
            _suggestSource = "none";
            if (FillsNeeded <= 0 || Fills < FillsNeeded) return false;
            bool canisterFalse = false;
            if (cans != null)
            {
                MethodInfo m = FindMethod(cans.GetType(), "AlertPlayerToReboot", 0);
                if (m != null)
                {
                    object r = Invoke(m, cans, null);
                    if (r is bool)
                    {
                        if ((bool)r)
                        {
                            _suggestSource = "canisters";
                            return true;
                        }
                        canisterFalse = true;
                    }
                }
            }
            // 退回读 UI：「建议重新启动」提示本身的活动状态
            object gc = GetSingleton("GameController");
            object ui = gc == null ? null : ReadMember(gc.GetType(), gc, "UI");
            object hud = ui == null ? null : ReadMember(ui.GetType(), ui, "hud");
            object sug = hud == null ? null : ReadMember(hud.GetType(), hud, "rebootSuggestion");
            Component c = sug as Component;
            if (c != null && c.gameObject != null && c.gameObject.activeSelf)
            {
                _suggestSource = canisterFalse ? "canisters-false+hud" : "hud";
                return true;
            }
            _suggestSource = canisterFalse ? "canisters-false" : "none";
            return false;
        }

        // ================= 触发条件门（auto / time / fills） =================

        /// <summary>模式规范化：只认 auto / time / fills，其余一律回落 auto（绝不改变旧行为）。</summary>
        private static string NormalizeMode(string mode)
        {
            string m = (mode ?? "").Trim().ToLowerInvariant();
            if (m == "time" || m == "fills") return m;
            return "auto";
        }

        // ================= 现实升级购买模式（auto / priority / cost） =================

        /// <summary>购买模式规范化：只认 auto / priority / cost，其余（含空/null）一律回落 auto。</summary>
        private static string NormalizeBuyMode(string mode)
        {
            string m = (mode ?? "").Trim().ToLowerInvariant();
            if (m == "priority" || m == "cost") return m;
            return "auto";
        }

        /// <summary>购买模式的中文名（诊断与日志用）。</summary>
        private static string BuyModeLabel(string mode)
        {
            switch (NormalizeBuyMode(mode))
            {
                case "priority": return "推荐顺序";
                case "cost": return "价格优先";
                default: return "自动";
            }
        }

        /// <summary>
        /// 灌入购买模式（由 Plugin 从配置调用）。不认识的值归一成 auto，绝不抛异常，
        /// 也不顺手改统计字段 —— 保持「只写一个开关」的最小副作用。
        /// </summary>
        public void ApplyConfig(string mode)
        {
            try
            {
                RealityBuyMode = NormalizeBuyMode(mode);
            }
            catch
            {
                RealityBuyMode = "auto";
            }
        }

        /// <summary>模式的中文名（日志用）。</summary>
        private static string ModeLabel(string mode)
        {
            switch (NormalizeMode(mode))
            {
                case "time": return "时间模式";
                case "fills": return "填充模式";
                default: return "建议模式";
            }
        }

        /// <summary>
        /// 捕获「开关从关到开」的那一刻。time 模式的起算点：
        /// 上一次重启完成时刻；从未重启过 → 开关开启时刻（DateTime.UtcNow，不用游戏内时间）。
        /// </summary>
        private void TrackEnabledTransition()
        {
            if (!Enabled)
            {
                _enabledSeen = false;
                _autoDoneOnce = false;   // 关掉开关即复位「本周期已重启过一次」
                DoneThisCycle = false;
                return;
            }
            if (_enabledSeen) return;
            _enabledSeen = true;
            if (!_lastRebootDoneUtc.HasValue)
            {
                _enableUtc = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// 玩家手动点「飞升」/ 游戏内自动化自己重启，同样算「上一次重启完成」，必须重置 time 模式的起算点，
        /// 否则手动重启之后会自动重启一次。
        /// 只在「上次读数 &gt; 0 且本次更大」时采信：ReadPrestigeCount 反射失败时返回 0，
        /// 直接比较会让倒计时被反复重置。
        /// </summary>
        /// <summary>
        /// 供 Plugin 每帧调用：只做「重启检测 + 闸门打点」，不参与任何重启决策。
        /// 必须独立于 Tick —— Tick 在「本周期已完成一次重启」后会提前 return，
        /// 若把检测留在 Tick 里，第一次重启之后就再也检测不到重启，闸门永远不会 armed，
        /// 购买就会在新模拟还没开始时开始（真机现象：首次正常，之后每次都提前买）。
        /// </summary>
        public void PollRebootForGate()
        {
            try
            {
                int cur = ReadPrestigeCount();
                if (cur > 0 && _lastSeenRebootCount > 0 && cur > _lastSeenRebootCount)
                {
                    _lastSeenRebootCount = cur;
                    _lastAnyRebootAt = Time.realtimeSinceStartup;
                    AutomationGate.MarkReboot();
                    LogInfo("检测到重启（计数 " + cur + "）：已进入闸门保护期，等待新宇宙开始");
                }
                else if (cur > 0 && _lastSeenRebootCount <= 0)
                {
                    _lastSeenRebootCount = cur;
                }
            }
            catch { }
        }

        private void TrackExternalReboot()
        {
            if (_lastSeenRebootCount > 0 && RebootCount > _lastSeenRebootCount && !_pendingBuy)
            {
                _externalRebootSeen = true;
            }
            if (RebootCount > 0) _lastSeenRebootCount = RebootCount;
            if (!_externalRebootSeen || _ascending) return;
            _externalRebootSeen = false;
            _lastRebootDoneUtc = DateTime.UtcNow;
            _gateReason = "";

            // 【手动重启后本周期不再自动重启】真机 bug：玩家手动点重启后，自动重启不知道，
            // 立刻又开一个新模拟（双重重启），状态被打坏（罗吉特变负数、UI 错乱）。
            // 只要检测到「不是我们触发的」重启，就把本周期锁死，并计入冷却时间。
            _lastAnyRebootAt = Time.realtimeSinceStartup;
            AutomationGate.MarkReboot();   // 手动重启也计入闸门保护期：此后 30 秒所有模块停手
            DoneThisCycle = true;      // 手动重启也算：本周期不再自动重启（避免双重重启）
            if (!_autoDoneOnce)
            {
                _autoDoneOnce = true;
                LogInfo("自动重启 → 检测到手动重启，本周期不再自动重启（避免双重重启）");
            }
        }

        private DateTime TimeBaseUtc()
        {
            if (_lastRebootDoneUtc.HasValue) return _lastRebootDoneUtc.Value;
            if (_enableUtc.HasValue) return _enableUtc.Value;
            // 还没看到开关打开过：用「此刻」当起点，倒计时等于满额，条件门恒为关。
            return DateTime.UtcNow;
        }

        /// <summary>time 模式剩余秒数（可为负；&lt;= 0 表示时间已到）。</summary>
        private double TimeLeftSecondsRaw()
        {
            double total = Math.Max(0, TimeMinutes) * 60.0;
            double elapsed = (DateTime.UtcNow - TimeBaseUtc()).TotalSeconds;
            return total - elapsed;
        }

        /// <summary>fills 模式的阈值 = max(玩家设定, 游戏要求)；FillsTarget=0 时等于游戏要求。</summary>
        private double FillThreshold()
        {
            double game = FillsNeeded > 0 ? FillsNeeded : 0;
            return FillsTarget > 0 ? Math.Max(game, FillsTarget) : game;
        }

        /// <summary>模式自带的额外条件是否满足（auto 恒真，等价于旧行为）。</summary>
        private bool ModeConditionMet()
        {
            switch (NormalizeMode(_mode))
            {
                case "time":
                    return TimeLeftSecondsRaw() <= 0;
                case "fills":
                    return Fills >= FillThreshold();
                default:
                    return SuggestReady;
            }
        }

        private string BaseText()
        {
            return _lastRebootDoneUtc.HasValue ? "上次重启完成" : "开关开启";
        }

        /// <summary>剩余时间的可读文本（日志与函数卡共用）。</summary>
        private static string FormatLeft(double seconds)
        {
            if (seconds <= 0) return "0 秒";
            int s = (int)Math.Ceiling(seconds);
            if (s >= 60) return (s / 60) + " 分 " + (s % 60) + " 秒";
            return s + " 秒";
        }

        /// <summary>同一原因节流打印（30 秒），避免每帧刷屏；原因变化时立刻打印。</summary>
        private void LogGate(string reason, string msg)
        {
            float now = Time.realtimeSinceStartup;
            if (reason == _gateReason && now - _gateLogAt < GateLogSeconds) return;
            _gateReason = reason;
            _gateLogAt = now;
            LogInfo(msg);
        }

        /// <summary>模式条件尚未满足：写清还差多少，继续等。</summary>
        private void NoteModeWaiting()
        {
            switch (NormalizeMode(_mode))
            {
                case "time":
                    LogGate("time", "自动重启 → 时间模式：还需 " + FormatLeft(TimeLeftSecondsRaw()) +
                                    "（设定 " + Math.Max(0, TimeMinutes) + " 分钟 · 起算点 " + BaseText() + "）");
                    break;
                case "fills":
                    LogGate("fills", "自动重启 → 填充模式：飞升罐 " + Num(Fills) + " / 目标 " + Num(FillThreshold()) +
                                     "，继续等待");
                    break;
                case "auto":
                    LogGate("suggest", "自动重启 → 建议模式：等游戏提示「建议重新启动」（飞升罐 " + Num(Fills) + " / 需求 " +
                                       Num(FillsNeeded) + " · 出现条件：有升级现在买不起、重启后马上买得起）");
                    break;
            }
        }

        /// <summary>
        /// 模式条件已满足、但游戏自己判定还不能重启（约束 1）：写清原因并继续等，绝不强推。
        /// auto 模式不打印，保持旧日志完全不变。
        /// </summary>
        private void NoteGameBlocked()
        {
            string mode = NormalizeMode(_mode);
            if (mode == "auto" && !SuggestReady) return;
            LogGate("blocked", "自动重启 → " + ModeLabel(mode) + "条件已满足，但游戏判定当前还不能重启（飞升罐 " +
                               Num(Fills) + " / 需求 " + Num(FillsNeeded) + "），继续等待");
        }

        // ================= 重启前后清理 =================

        /// <summary>
        /// 重启前清理：复刻 AssendReset.New_OnPressedYes() 在走快路径之前做的几步。
        ///
        /// 我们直接 Invoke AscensionSaveCommand(skipReboot:true)，绕过了 New_OnPressedYes 的清理，
        /// 而 GameController / UIManager 是 DontDestroyOnLoad 常驻对象 —— 没关掉的面板、被冻住的
        /// 悬浮弹窗、停在 true 的 RowTimeWarpBoost.timeWarpInProgress 全会跨场景活下来。
        /// 表现就是「时光流动（PayoutCR）途中被自动重启打断后，屏幕上残留收集卡 / 2X! 徽标 / 悬浮数字」。
        /// </summary>
        private void PrepareCleanReboot()
        {
            var notes = new List<string>();

            // ① 时光流动标记。PayoutCR 被打断时没人把它置回 false（唯一清点是 OnPressedCollect），
            //    而 HudBase.SetState 拿它当门禁 —— 停在 true 会让之后所有 HUD 状态切换静默失效。
            //    必须最先清，否则第 ② 步的 SetState 也进不去。
            if (SetStaticBool("RowTimeWarpBoost", "timeWarpInProgress", false)) notes.Add("复位时光流动标记");

            object ui = GameUI();

            // ② 飞升 HUD 收到最小化（New_OnPressedYes 同款）
            object asc = ui == null ? null : ReadMember(ui.GetType(), ui, "ascension");
            if (SetHudState(asc, "Minimized")) notes.Add("收起飞升面板");

            // ③ 关掉所有常驻面板。ClosePanel() 内部会 Time.timeScale = 1f，
            //    所以必须排在 AscensionSaveCommand 之前（后者随后会把 timeScale 重新置 0）。
            int closed = CloseAllPanels();
            if (closed > 0) notes.Add("关闭常驻面板 " + closed + " 个");

            // ④ 清空悬浮弹窗：CryExplosion 造出来的灯泡 / 数字挂在常驻的 UIPopupManager 下，
            //    淡出靠 LeanTween（吃 Time.timeScale），重启把 timeScale 置 0 后它们就冻在屏幕上。
            if (ClearPopups()) notes.Add("清空悬浮弹窗");

            // ⑤ 飞升相机状态复位（StartUniverse.RebootSequenceCR 收尾时也做同样的事）
            if (ResetAscensionCamera()) notes.Add("复位飞升相机");

            // ⑥ 模拟计时暂停标记：StartUniverse.OnPressedYes 会把它清回 false
            if (SetStaticBool("TimeManager", "pauseSimTimer", true)) notes.Add("暂停模拟计时");

            LogInfo("自动重启 → 重启前清理：" + (notes.Count == 0 ? "无可清理项" : Join(notes)));
        }

        /// <summary>重启收尾清理：补上快路径漏掉的状态复位（自动存档 / UI 输入 / 计时 / 相机）。</summary>
        private void FinishCleanReboot()
        {
            var notes = new List<string>();

            // AscensionSaveCommand 里调了 PauseAutoSave()，快路径上没人 ResumeAutoSave
            // （全库唯一调用点是飞升决策面板的 onDismiss），不补的话这次会话的自动存档会一直停着。
            if (CallStatic("SaveSystem", "ResumeAutoSave", 0)) notes.Add("恢复自动存档");

            object ui = GameUI();
            var enableInput = ui == null ? null : FindMethod(ui.GetType(), "EnableUIInput", 0);
            if (enableInput != null)
            {
                try { enableInput.Invoke(ui, null); notes.Add("恢复 UI 输入"); }
                catch { }
            }

            // PayoutCR 被打断时它的 EnableUIInput 永远走不到；这里保险再清一遍（值没变就不记日志）。
            if (SetStaticBool("RowTimeWarpBoost", "timeWarpInProgress", false)) notes.Add("复位时光流动标记");
            if (SetStaticBool("TimeManager", "pauseSimTimer", false)) notes.Add("恢复模拟计时");
            if (ResetAscensionCamera()) notes.Add("复位飞升相机");
            if (ClearPopups()) notes.Add("清空悬浮弹窗");

            LogInfo("自动重启 → 重启后收尾：" + (notes.Count == 0 ? "无可收尾项" : Join(notes)));
        }

        /// <summary>只读诊断：清理链用到的游戏 API 是否都在，以及当前运行时状态。</summary>
        public string DiagnoseCleanup()
        {
            object ui = GameUI();
            object popups = ui == null ? null : ReadMember(ui.GetType(), ui, "Popups");
            object asc = ui == null ? null : ReadMember(ui.GetType(), ui, "ascension");
            var panelT = TypeOf("UIBasePanel");
            var saveT = TypeOf("SaveSystem");
            var sb = new StringBuilder();

            sb.Append("清理链：UI=").Append(ui != null ? "有" : "无")
              .Append(" · ClearAllPopups=").Append(popups != null && FindMethod(popups.GetType(), "ClearAllPopups", 0) != null ? "有" : "无")
              .Append(" · CloseAllPanels=").Append(panelT != null && FindMethod(panelT, "CloseAllPanels", 0) != null ? "有" : "无")
              .Append(" · SetStateWithCallback=").Append(asc != null && FindMethod(asc.GetType(), "SetStateWithCallback", 4) != null ? "有" : "无")
              .Append(" · EnableUIInput=").Append(ui != null && FindMethod(ui.GetType(), "EnableUIInput", 0) != null ? "有" : "无")
              .Append(" · ResumeAutoSave=").Append(saveT != null && FindMethod(saveT, "ResumeAutoSave", 0) != null ? "有" : "无")
              .Append(" · GameViewAscension=").Append(TypeOf("GameViewAscension") != null ? "有" : "无");

            sb.Append("\n运行时：timeScale=").Append(Num(Time.timeScale))
              .Append(" · 常驻面板=").Append(ActivePanelCount(panelT))
              .Append(" · 悬浮弹窗=").Append(PopupCount())
              .Append(" · UI输入=").Append(BoolText(ui == null ? null : ReadMember(ui.GetType(), ui, "IsInputEnabled")))
              .Append(" · 自动存档=").Append(BoolText(ReadStaticValue("SaveSystem", "bAutoSaveActive")))
              .Append(" · 时光流动中=").Append(BoolText(ReadStaticValue("RowTimeWarpBoost", "timeWarpInProgress")))
              .Append(" · 模拟计时暂停=").Append(BoolText(ReadStaticValue("TimeManager", "pauseSimTimer")));
            return sb.ToString();
        }

        /// <summary>
        /// 仅维护者自测用：伪造「时光流动进行中 + UI 输入被禁」的现场，用来验收重启前后清理链。
        /// 只动两个可由重启流程复原的开关，不碰任何存档数据。
        /// </summary>
        public string DirtyForTest()
        {
            var notes = new List<string>();
            if (SetStaticBool("RowTimeWarpBoost", "timeWarpInProgress", true)) notes.Add("已伪造：时光流动进行中");
            object ui = GameUI();
            var m = ui == null ? null : FindMethod(ui.GetType(), "DisableUIInput", 0);
            if (m != null)
            {
                try { m.Invoke(ui, null); notes.Add("已伪造：UI 输入禁用"); }
                catch { }
            }

            // 造几个真实的悬浮弹窗（时光流动结算时 CryExplosion 留下的那种），
            // 它们挂在常驻 UIPopupManager 下、淡出吃 Time.timeScale，正是重启后残留的主角。
            int spawned = SpawnTestPopups(6);
            if (spawned > 0) notes.Add("已伪造：悬浮弹窗 " + spawned + " 个");
            LogInfo("自动重启 → 【测试】伪造残留现场：" + (notes.Count == 0 ? "无可用开关" : Join(notes)) +
                    "；触发一次重启即可验收清理链");
            return DiagnoseCleanup();
        }

        /// <summary>
        /// 仅维护者自测用：调游戏自己的 RowTimeWarpBoost.FreeClaim() 起一次真正的时光流动。
        /// 这是复现「时光流动途中被自动重启打断」唯一可靠的入口 —— 手动点游戏 UI 要等冷却。
        /// 返回找到的实例数。
        /// </summary>
        public int StartTimeFluxForTest()
        {
            var t = TypeOf("RowTimeWarpBoost");
            if (t == null)
            {
                LogInfo("自动重启 → 【测试】未找到 RowTimeWarpBoost，无法起时光流动");
                return 0;
            }
            int used = 0;
            try
            {
                var found = Resources.FindObjectsOfTypeAll(t);
                for (int i = 0; i < found.Length; i++)
                {
                    var mb = found[i] as MonoBehaviour;
                    if (mb == null || !mb.gameObject.activeInHierarchy) continue;
                    var m = FindMethod(t, "FreeClaim", 0);
                    if (m == null) continue;
                    try { m.Invoke(mb, null); used++; }
                    catch { }
                    break; // 只起一次
                }
            }
            catch { }
            if (used == 0)
            {
                // 时光流动的行对象只在加成面板打开时实例化，关着面板就没有实例 ——
                // 此时退化成直接伪造同款现场（标记 + UI 输入 + 悬浮弹窗）。
                LogInfo("自动重启 → 【测试】RowTimeWarpBoost 当前无活动实例，改为直接伪造残留现场");
                DirtyForTest();
                return 0;
            }
            LogInfo("自动重启 → 【测试】已通过游戏接口起时光流动（实例 " + used + " 个）；" +
                    "1~2 秒后触发重启即可复现被打断的现场");
            return used;
        }

        /// <summary>伪造残留用：在屏幕中央撒几个悬浮弹窗。返回成功创建的数量。</summary>
        private static int SpawnTestPopups(int count)
        {
            object ui = GameUI();
            if (ui == null) return 0;
            object popups = ReadMember(ui.GetType(), ui, "Popups");
            if (popups == null) return 0;
            var m = FindMethod(popups.GetType(), "ShowFloatingPopup", 5);
            if (m == null) return 0;
            int n = 0;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    var pos = new Vector3(Screen.width * 0.5f + i * 24f, Screen.height * 0.5f, 0f);
                    m.Invoke(popups, new object[] { "CTS 残留测试 " + (i + 1), pos, 600f, 40f, false });
                    n++;
                }
                catch { }
            }
            return n;
        }

        /// <summary>
        /// UIPopupManager 下「可见」的弹窗数（用于验收清理链是否真的清掉了）。
        /// 只数 activeSelf 为真的：池里的空壳是常驻的，不代表屏幕上还有东西。
        /// </summary>
        private static int PopupCount()
        {
            try
            {
                object ui = GameUI();
                object popups = ui == null ? null : ReadMember(ui.GetType(), ui, "Popups");
                var mb = popups as MonoBehaviour;
                if (mb == null) return 0;
                var tr = mb.transform;
                int n = 0;
                for (int i = 0; i < tr.childCount; i++)
                {
                    var child = tr.GetChild(i);
                    if (child != null && child.gameObject.activeSelf) n++;
                }
                return n;
            }
            catch { return 0; }
        }

        private static string Join(List<string> notes)
        {
            return string.Join(" · ", notes.ToArray());
        }

        private static string BoolText(object v)
        {
            if (v is bool) return ((bool)v) ? "开" : "关";
            return "未知";
        }

        /// <summary>GameController.UI（常驻 UIManager）。每一 tick / 每次调用都重新解析，不跨调用缓存。</summary>
        private static object GameUI()
        {
            var gc = TypeOf("GameController");
            return gc == null ? null : ReadMember(gc, null, "UI");
        }

        private static object ReadStaticValue(string typeName, string member)
        {
            var t = TypeOf(typeName);
            if (t == null) return null;
            var f = t.GetField(member, All);
            if (f != null)
            {
                try { return f.GetValue(null); } catch { return null; }
            }
            var p = t.GetProperty(member, All);
            if (p == null) return null;
            try { return p.GetValue(null, null); } catch { return null; }
        }

        /// <summary>写静态 bool 字段/属性。返回 true 表示确实改了值（用于日志去噪）。</summary>
        private static bool SetStaticBool(string typeName, string member, bool value)
        {
            var t = TypeOf(typeName);
            if (t == null) return false;
            try
            {
                var f = t.GetField(member, All);
                if (f != null && f.FieldType == typeof(bool))
                {
                    if ((bool)f.GetValue(null) == value) return false;
                    f.SetValue(null, value);
                    return true;
                }
                var p = t.GetProperty(member, All);
                if (p != null && p.PropertyType == typeof(bool) && p.CanWrite)
                {
                    if ((bool)p.GetValue(null, null) == value) return false;
                    p.SetValue(null, value, null);
                    return true;
                }
                if (p != null && p.PropertyType == typeof(bool)) return false; // 只读属性：不动
            }
            catch { }
            return false;
        }

        private static bool CallStatic(string typeName, string method, int paramCount)
        {
            var t = TypeOf(typeName);
            if (t == null) return false;
            var m = FindMethod(t, method, paramCount);
            if (m == null) return false;
            try
            {
                m.Invoke(null, paramCount == 0 ? null : new object[paramCount]);
                return true;
            }
            catch { return false; }
        }

        /// <summary>把 HUD 切到指定状态。优先 4 参 SetStateWithCallback（绕开 timeWarpInProgress 门禁）。</summary>
        private static bool SetHudState(object hud, string stateName)
        {
            if (hud == null) return false;
            var t = hud.GetType();
            MethodInfo m = FindMethod(t, "SetStateWithCallback", 4) ?? FindMethod(t, "SetStateWithCallback", 3);
            if (m == null) m = FindMethod(t, "SetState", 3);
            if (m == null) return false;

            var ps = m.GetParameters();
            if (ps.Length < 1) return false;
            var enumT = ps[0].ParameterType;
            if (!enumT.IsEnum) return false;

            object state;
            try { state = Enum.Parse(enumT, stateName); }
            catch { return false; }

            // 已经是这个状态就不用再切（避免重复播动画、重复刷日志）
            object cur = ReadMember(t, hud, "state");
            if (cur != null && cur.ToString() == stateName) return false;

            object[] args;
            if (ps.Length >= 4) args = new object[] { state, -1f, true, null };
            else if (ps.Length == 3) args = new object[] { state, -1f, true };
            else args = new object[] { state };

            try
            {
                m.Invoke(hud, args);
                return true;
            }
            catch { return false; }
        }

        private static int ActivePanelCount(Type panelT)
        {
            if (panelT == null) return 0;
            try
            {
                var f = panelT.GetField("activeBasePanels", All);
                var list = f?.GetValue(null) as IList;
                return list == null ? 0 : list.Count;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 关闭所有常驻面板。不直接调游戏的 UIBasePanel.CloseAllPanels()：
        /// 它遍历 activeBasePanels 时若遇到已销毁的条目会抛 NullReferenceException，
        /// 后面的 ActivePanel = null 就执行不到。这里逐个判断再收尾，保证状态一致。
        /// ClosePanel() 内部会 Time.timeScale = 1f —— 必须排在 AscensionSaveCommand 之前。
        /// </summary>
        private static int CloseAllPanels()
        {
            var t = TypeOf("UIBasePanel");
            if (t == null) return 0;
            int closed = 0;
            try
            {
                var f = t.GetField("activeBasePanels", All);
                var list = f?.GetValue(null) as IList;
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var panel = list[i];
                        if (panel == null) continue;
                        var mb = panel as MonoBehaviour;
                        if (mb == null || !mb) continue;
                        var m = FindMethod(panel.GetType(), "ClosePanel", 0);
                        if (m == null) continue;
                        try { m.Invoke(panel, null); closed++; }
                        catch { }
                    }
                }
                var activeF = t.GetField("ActivePanel", All);
                if (activeF != null && activeF.GetValue(null) != null) activeF.SetValue(null, null);
            }
            catch { }
            return closed;
        }

        private static bool ClearPopups()
        {
            object ui = GameUI();
            if (ui == null) return false;
            object popups = ReadMember(ui.GetType(), ui, "Popups");
            if (popups == null) return false;
            var m = FindMethod(popups.GetType(), "ClearAllPopups", 0);
            if (m == null) return false;
            try
            {
                m.Invoke(popups, null);
                return true;
            }
            catch { return false; }
        }

        /// <summary>复位 GameViewAscension 的相机快照（StartUniverse.RebootSequenceCR 收尾同样处理）。</summary>
        private static bool ResetAscensionCamera()
        {
            var viewT = TypeOf("GameViewAscension");
            var utilT = TypeOf("VectorUtility");
            if (viewT == null) return false;
            bool changed = false;
            try
            {
                var posF = viewT.GetField("lastAscensionCamPos", All);
                var nanF = utilT?.GetField("NaNVector", All);
                if (posF != null && nanF != null)
                {
                    object nan = nanF.GetValue(null);
                    object cur = posF.GetValue(null);
                    if (cur == null || !cur.Equals(nan))
                    {
                        posF.SetValue(null, nan);
                        changed = true;
                    }
                }
            }
            catch { }
            try
            {
                var zoomF = viewT.GetField("lastAscensionZoom", All);
                if (zoomF != null)
                {
                    float cur = (float)zoomF.GetValue(null);
                    if (Math.Abs(cur - 50f) > 0.001f)
                    {
                        zoomF.SetValue(null, 50f);
                        changed = true;
                    }
                }
            }
            catch { }
            return changed;
        }

        // ================= 重启 =================

        /// <summary>时光流动是否正在播放（PayoutCR 期间没人把它复位）。</summary>
        private bool TimeWarpInProgress()
        {
            try
            {
                object v = ReadStaticValue("RowTimeWarpBoost", "timeWarpInProgress");
                return v is bool b && b;
            }
            catch { return false; }
        }

        private const float TimeWarpMaxWaitSeconds = 60f;   // 最多等这么久，超时仍按原流程重启
        private float _timeWarpWaitAt;
        private bool _timeWarpWaitedLogged;

        private void TriggerReboot(string how)
        {
            // 【当场复核，不吃缓存】Tick 里 _ascending 要到后面才刷新，自动触发那一段读到的是旧值，
            // 于是"手动重启正在进行"时它照样认为可以重启 → 双重重启 → 状态被打坏。
            // 这里直接问游戏：正在飞升吗？重启计数变了没有？
            // 【已停用】这里原本有两条「当场复核」守卫（IsAscending / 重启计数变大就跳过），
            // 命中时只记日志、不重启，实际导致「时间到了也不重启」（真机反馈）。
            // 重复重启的问题改由 90 秒冷却 + 闸门解决，不再在触发点静默拦截。
            // 仅保留一条最小保护：正在飞升中就不要叠加第二次（记日志但不锁死后续）。
            try
            {
                if (IsAscending())
                {
                    LogInfo("自动重启 → 游戏正在飞升中，本次跳过（" + how + "）");
                    return;
                }
            }
            catch { }

            // 【时光流动中不要重启】时光流动（RowTimeWarpBoost / PayoutCR）播放期间打断它，
            // 会让重启后的 UI 动画状态错乱（真机现象：重启后整个界面乱掉）。
            // 已有清理只是把 timeWarpInProgress 置 false，动画本身仍被打断，所以这里改成「等它播完」。
            if (TimeWarpInProgress())
            {
                if (_timeWarpWaitAt <= 0f) _timeWarpWaitAt = Time.realtimeSinceStartup;
                float waited = Time.realtimeSinceStartup - _timeWarpWaitAt;
                if (waited < TimeWarpMaxWaitSeconds)
                {
                    if (!_timeWarpWaitedLogged)
                    {
                        _timeWarpWaitedLogged = true;
                        LogInfo("自动重启 → 时光流动进行中，先等它播放结束再重启（避免打断动画导致界面错乱）");
                    }
                    return;
                }
                LogInfo("自动重启 → 时光流动已持续 " + waited.ToString("0") + " 秒仍未见结束，按原流程强制清理后重启");
            }
            else
            {
                _timeWarpWaitAt = 0f;
                _timeWarpWaitedLogged = false;
            }

            var ar = TypeOf("AssendReset");
            MethodInfo m = ar == null ? null : FindMethod(ar, "AscensionSaveCommand", 2);
            if (m == null)
            {
                if (!_pendingWarned)
                {
                    _pendingWarned = true;
                    Warn("自动重启 → 未找到 AssendReset.AscensionSaveCommand，无法重启");
                }
                return;
            }

            _pendingFromCount = RebootCount;
            _pendingBuy = true;
            _pendingWarned = false;
            _startRequested = false;
            _boughtBeforeStart = false;
            _loadReadyFrames = 0;
            _lastRebootAt = Time.realtimeSinceStartup;
            _dryRunLogged = false;

            // 清掉场景切换不会带走的东西（HUD 面板 / 悬浮弹窗 / 时光流动标记 / 相机）。
            // 必须排在 Invoke 之前：AscensionSaveCommand 会把 Time.timeScale 置 0，
            // 之后 LeanTween 驱动的关闭动画就再也跑不完了。
            PrepareCleanReboot();

            // ⚠ 顺序：先置 pending 再调用。BigResetWithoutTransition 会立刻让 stat_ascend +1，
            //    也就是重启计数在调用点就变了。AscensionSaveCommand 返回 void，Invoke 的结果
            //    不是成功判据 —— 成功与否由后续 tick 的 isAscending / RebootCount 读数决定。
            AutomationGate.MarkReboot();   // 打点：此后一段时间内其它模块必须停手

            // 【优先走游戏官方重启序列】原来用 AscensionSaveCommand(skipReboot:true) 跳过官方流程，
            // 重启后停在「半重启」状态：官方负责的重置/结算没跑。
            // 此时自动购买每买一次都经 AfterBuy → SaveSystem.QueueSave() 把这个不一致状态存进存档，
            // 下次重算时 stat_doober 的 int 镜像溢出（int.MinValue）→ 罗吉特变负数、界面错乱。
            // 只开重启（没人存档）或只开购买（状态一致）都不出问题，只有叠加才坏。
            // 注意：StartUniverse.RebootUniverse() 是「开始新模拟」的入口，不是飞升。
            // 之前用它替代升命令，结果游戏根本不重启、飞升罐状态也乱（真机日志证据）。
            LogInfo("自动重启 → 触发飞升（AscensionSaveCommand skipReboot:true）");
            Invoke(m, null, new object[] { true, false });
            LastAction = how + "触发重启（跳过动画）";
            LogInfo("自动重启 → 已触发重启（" + how + " · 跳过动画 · 飞升罐 " + Num(Fills) + " / " + Num(FillsNeeded) +
                    " · 熵比特 " + Num(Entrobits) + " · 想法比特 " + Num(Ideabits) + "）");
        }

        /// <summary>重启后的收尾：等新场景就绪 → 走游戏自己的「开始新宇宙」→ isAscending 回 false 后买一轮。</summary>
        private void StepPendingReboot()
        {
            float elapsed = Time.realtimeSinceStartup - _lastRebootAt;
            _ascending = IsAscending();

            if (!_ascending)
            {
                _pendingBuy = false;
                _startRequested = false;
                // time 模式的计时起点：本次重启完成（收尾结束）时刻。
                _lastRebootDoneUtc = DateTime.UtcNow;
                _gateReason = "";
                // 收尾复位：自动存档 / UI 输入 / 计时 / 相机（快路径上游戏自己不会补）
                FinishCleanReboot();
                if (!Enabled)
                {
                    LogInfo("自动重启 → 重启已收尾；自动重启已关闭，跳过现实升级购买");
                    return;
                }
                BuyRoundAndLog();
                return;
            }

            if (elapsed > SettleTimeoutSeconds)
            {
                if (!_pendingWarned)
                {
                    _pendingWarned = true;
                    Warn("自动重启 → 重启后 " + (int)SettleTimeoutSeconds + " 秒仍停在飞升界面（isAscending=true），" +
                         "放弃本次收尾；请手动点「开始新宇宙」");
                }
                _pendingBuy = false;
                return;
            }

            TryStartNewUniverse();
        }

        /// <summary>
        /// 替玩家走游戏自己的收尾路径：
        /// 与 TuningAutomation.ContinueFullAutoAscensionThroughUI 一致 —— 等 TransitionUI.bLoadComplete，
        /// 再多观察一帧，然后通过 AscensionUI.startUniverseButton 上的 StartUniverse 调 OnPressedYes()。
        /// （那句会：发 startEntropy/startIdeas → 约 3 秒动画 → RebootUniverse() → isAscending=false。）
        /// </summary>
        private void TryStartNewUniverse()
        {
            if (_startRequested) return;

            if (!IsLoadComplete())
            {
                _loadReadyFrames = 0;
                return;
            }
            _loadReadyFrames++;
            if (_loadReadyFrames < 2) return;

            if (DidStartUniverse())
            {
                // 玩家或游戏内自动化已经点了，不重复点。
                _startRequested = true;
                return;
            }

            var su = FindStartUniverse();
            if (su == null)
            {
                if (!_pendingWarned)
                {
                    _pendingWarned = true;
                    Warn("自动重启 → 找不到 StartUniverse（开始新宇宙按钮），需要手动点一下");
                }
                return;
            }

            var m = FindMethod(su.GetType(), "OnPressedYes", 0);
            if (m == null)
            {
                if (!_pendingWarned)
                {
                    _pendingWarned = true;
                    Warn("自动重启 → StartUniverse.OnPressedYes 未找到，需要手动点「开始新宇宙」");
                }
                return;
            }

            TryBuyBeforeStart();

            _startRequested = true;
            Invoke(m, su, null);
            LastAction = "重启后已开始新宇宙";
            LogInfo("自动重启 → 新场景已就绪，已替玩家开始新宇宙");
        }

        /// <summary>
        /// 开始新宇宙之前先把这一轮现实升级买掉。
        /// 理由：新宇宙启动路径会走到 Calculator.OnInvalidateGameplayInstance，那里执行
        /// <c>double c = _bank.c; _bank = Cry.MakeC(c);</c> —— MakeC 会把除 c 以外的槽全部清零，
        /// 熵比特(bank.d)/想法比特(bank.g) 一旦到那时还没花就没了。飞升界面里 bank.d/g 才是确定在手的。
        /// CanPlayerAffordItem + BuyItem 与游戏自己的购买按钮同一对接口，不会凭空造钱。
        /// </summary>
        private void TryBuyBeforeStart()
        {
            if (!AutoBuyReality || _boughtBeforeStart) return;
            double d = ReadBankSlot("d");
            double g = ReadBankSlot("g");
            if (d <= 0 && g <= 0) return;
            _boughtBeforeStart = true;
            if (DryRun)
            {
                LogInfo("自动重启 → 干跑：本会在开始新宇宙前买一轮现实升级（熵比特 " + Num(d) + " · 想法比特 " + Num(g) + "）");
                return;
            }
            string note;
            int n = BuyRealityRound(out note);
            if (n > 0)
            {
                LastAction = "开始新宇宙前已买 " + n + " 项现实升级";
                LogInfo("自动重启 → 开始新宇宙前已买 " + n + " 项现实升级 · 例：" + note);
            }
        }

        private static bool IsLoadComplete()
        {
            try
            {
                var f = TypeOf("TransitionUI")?.GetField("bLoadComplete", All);
                if (f != null)
                {
                    object v = f.GetValue(null);
                    if (v is bool) return (bool)v;
                }
                var pf = TypeOf("Preloader")?.GetField("bLoadComplete", All);
                if (pf != null)
                {
                    object v = pf.GetValue(null);
                    if (v is bool) return (bool)v;
                }
            }
            catch { }
            return false;
        }

        private static bool DidStartUniverse()
        {
            try
            {
                var gc = TypeOf("GameController");
                object ui = gc?.GetField("UI", All)?.GetValue(null);
                if (ui == null) return false;
                object asc = ReadMember(ui.GetType(), ui, "ascension");
                if (asc == null) return false;
                object v = ReadMember(asc.GetType(), asc, "didStartUniverse");
                return v is bool && (bool)v;
            }
            catch { return false; }
        }

        private static object FindStartUniverse()
        {
            // 1) 游戏自己的入口：GameController.UI.ascension.startUniverseButton 上的组件
            try
            {
                var gc = TypeOf("GameController");
                object ui = gc?.GetField("UI", All)?.GetValue(null);
                if (ui != null)
                {
                    object asc = ReadMember(ui.GetType(), ui, "ascension");
                    if (asc != null)
                    {
                        object btn = ReadMember(asc.GetType(), asc, "startUniverseButton");
                        var go = btn as GameObject;
                        if (go != null)
                        {
                            var suT = TypeOf("StartUniverse");
                            if (suT != null)
                            {
                                var comp = go.GetComponent(suT);
                                if (comp != null) return comp;
                            }
                        }
                    }
                }
            }
            catch { }

            // 2) 兜底：场景里的实例（按钮可能被隐藏，但组件还在）
            try
            {
                var suT = TypeOf("StartUniverse");
                if (suT == null) return null;
                var found = Resources.FindObjectsOfTypeAll(suT);
                if (found != null)
                {
                    for (int i = 0; i < found.Length; i++)
                    {
                        var mb = found[i] as MonoBehaviour;
                        if (mb != null) return mb;
                    }
                }
            }
            catch { }
            return null;
        }

        // ================= 购买 =================

        /// <summary>
        /// 常态买一轮现实升级（与重启流程共用 BuyRealityRound：CanPlayerAffordItem + BuyItem）。
        /// 买着了就打日志；买不着时 60 秒最多提示一次，避免刷屏。
        /// </summary>
        private void TickRealityBuy()
        {
            if (DryRun) return;
            string note;
            int n = BuyRealityRound(out note);
            if (n > 0)
            {
                LastAction = "已买 " + n + " 项现实升级";
                _realityLogAt = Time.realtimeSinceStartup;
                LogInfo("自动重启 → 现实升级：买了 " + n + " 项 · 例：" + note);
                return;
            }
            if (Time.realtimeSinceStartup - _realityLogAt < 60f) return;
            _realityLogAt = Time.realtimeSinceStartup;
            LogInfo("自动重启 → 现实升级：暂时买不起" +
                    (string.IsNullOrEmpty(note) ? "" : "（" + note + "）") +
                    "（熵比特 " + Num(ReadBankSlot("d")) + " · 想法比特 " + Num(ReadBankSlot("g")) + "）");
        }

        /// <summary>manual 命令用：立刻买一轮并把结果写成一句话。</summary>
        public string BuyRealityNow()
        {
            if (DryRun) return "干跑：跳过现实升级购买";
            string note;
            int n = BuyRealityRound(out note);
            return "现实升级购买：买了 " + n + " 项" + (string.IsNullOrEmpty(note) ? "" : " · 例：" + note) +
                   "（熵比特 " + Num(ReadBankSlot("d")) + " · 想法比特 " + Num(ReadBankSlot("g")) +
                   " · 已解锁可负担见诊断）";
        }

        private void BuyRoundAndLog()
        {
            if (!AutoBuyReality)
            {
                LastAction = "重启完成 · 现实升级自动购买已关闭";
                LogInfo("自动重启 → 重启完成，但「重启后买现实升级」已关闭，跳过购买");
                return;
            }
            string note;
            int n = BuyRealityRound(out note);
            if (n > 0)
            {
                LastAction = "已买 " + n + " 项现实升级";
                LogInfo("自动重启 → 已买 " + n + " 项现实升级 · 例：" + note);
            }
            else
            {
                LastAction = "重启完成 · 暂时买不起现实升级";
                LogInfo("自动重启 → 重启完成，" + (string.IsNullOrEmpty(note) ? "暂时买不起任何现实升级" : note) +
                        "（熵比特 " + Num(ReadBankSlot("d")) + " · 想法比特 " + Num(ReadBankSlot("g")) + "）");
            }
        }

        /// <summary>写一行中文购买诊断（每个出口都写，保证「最近一轮」永远可读）。</summary>
        private void SetBuyDiagnostic(int bought)
        {
            RealityBuyDiagnostic = "现实购买：模式 " + NormalizeBuyMode(RealityBuyMode) +
                                   " · 优先表 " + (string.IsNullOrEmpty(OrderSource) ? "none" : OrderSource) +
                                   " · 买入 " + bought + " 项 · " +
                                   (FallbackToCost ? "已降价兜底" : "未降价兜底");
        }

        /// <summary>
        /// 买一轮现实引擎升级，按 RealityBuyMode 分派：
        ///   auto     —— 先按优先表（系统推荐）顺序买；推荐序列里一个都买不起时，
        ///               退到「剩余里价格最低且买得起」的继续买，并把 FallbackToCost 置 true；
        ///   priority —— 只按优先表顺序买，买不起就停，绝不降价兜底；
        ///   cost     —— 候选按价格从低到高买，不看推荐顺序。
        /// 每轮最多 MaxBuysPerRound 次，任何异常都只写日志不抛出（沿用本文件既有风格）。
        /// </summary>
        private int BuyRealityRound(out string summary)
        {
            summary = "";
            FallbackToCost = false;
            string mode = NormalizeBuyMode(RealityBuyMode);

            object calc = GetSingleton("Calculator");
            if (calc == null)
            {
                summary = "计算器未找到";
                SetBuyDiagnostic(0);
                return 0;
            }
            var ct = calc.GetType();
            var affordM = FindMethod(ct, "CanPlayerAffordItem", 2);
            var buyM = FindMethod(ct, "BuyItem", 6);
            if (affordM == null || buyM == null)
            {
                summary = "购买接口未找到";
                SetBuyDiagnostic(0);
                return 0;
            }

            EnsureOrder(true);
            if (_order == null || _order.Count == 0)
            {
                summary = "没有可买的现实引擎条目";
                SetBuyDiagnostic(0);
                return 0;
            }

            var itemType = TypeOf("ItemInfo");
            int bought = 0;
            var examples = new List<string>();

            // _order 的结构：前 _orderRecommended 项是游戏推荐（推荐序列），其后是按价格补的剩余项。
            //   priority —— 只扫推荐序列，买不起就停（绝不看剩余项）；
            //   cost     —— 完全按价格（剩余项本来就是价格序，直接对全表排序统一处理）；
            //   auto     —— 先扫推荐序列；推荐序列一个都买不起时，才退到剩余里价格最低且买得起的。
            List<object> recommended;
            List<object> rest;
            if (mode == "cost")
            {
                recommended = new List<object>(_order);
                SortByCost(itemType, recommended);
                rest = new List<object>();
            }
            else
            {
                int cut = _orderRecommended;
                if (cut < 0) cut = 0;
                if (cut > _order.Count) cut = _order.Count;
                recommended = _order.GetRange(0, cut);
                rest = _order.GetRange(cut, _order.Count - cut);
                // 推荐来源缺失时（OrderSource=cost/none）整张表就是价格序，按「推荐序列」整体处理。
                if (recommended.Count == 0 && rest.Count > 0)
                {
                    recommended = rest;
                    rest = new List<object>();
                }
            }

            try
            {
                for (int round = 0; round < MaxBuysPerRound; round++)
                {
                    object pick = FirstAffordable(affordM, calc, recommended);
                    if (pick == null)
                    {
                        // priority：推荐序列买不起就停，绝不动剩余项。
                        if (mode != "auto") break;
                        // auto：推荐序列一个都买不起 → 退到剩余里价格最低且买得起的继续买。
                        pick = FirstAffordable(affordM, calc, rest);
                        if (pick == null) break;   // 剩余里也没有买得起的 → 收工（绝不空转）
                        FallbackToCost = true;
                    }
                    if (!DoBuy(buyM, calc, pick)) break;
                    bought++;
                    RealityBought++;
                    if (examples.Count < 3)
                    {
                        string type = ReadEnumName(itemType, pick, "type");
                        string title = ReadStringField(itemType, pick, "title");
                        examples.Add(type + (string.IsNullOrEmpty(title) ? "" : "(" + title + ")"));
                    }
                }
            }
            catch (Exception ex)
            {
                Warn("现实购买：本轮异常已吞掉 · " + ex.Message);
            }

            summary = examples.Count == 0 ? "" : string.Join("、", examples.ToArray());
            SetBuyDiagnostic(bought);
            return bought;
        }

        /// <summary>
        /// 在给定序列里找第一个买得起的条目；没有就返回 null（调用方据此决定 break，绝不空转）。
        /// 完全无副作用：Afford 内部吞掉所有反射异常并返回 false。
        /// </summary>
        private static object FirstAffordable(MethodInfo affordM, object calc, List<object> items)
        {
            if (items == null) return null;
            for (int i = 0; i < items.Count; i++)
            {
                if (Afford(affordM, calc, items[i])) return items[i];
            }
            return null;
        }

        /// <summary>重建优先表（缓存 OrderCacheSeconds）。</summary>
        private void EnsureOrder(bool force)
        {
            if (!force && _order != null && Time.realtimeSinceStartup - _orderAt < OrderCacheSeconds) return;
            string source;
            int recommended;
            _order = BuildOrder(out source, out recommended);
            OrderSource = source;
            _orderRecommended = recommended;
            _orderAt = Time.realtimeSinceStartup;
        }

        /// <summary>
        /// 优先表来源优先级：
        ///   1) reboot-list —— RealityRebootConversion.resetPurchasesFor / resetPurchasesIfNotAfford
        ///      （游戏自己的重启购买清单；实测对 ASCENSION 条目交集为空，故通常是空的）
        ///   2) priority    —— AutoBase.GetPriorityRE（需要 AutoSim 实例 + 非空 priorityConfig）
        ///   3) cost        —— 价格从低到高（兜底）
        ///   4) none        —— 没有任何 ASCENSION 条目
        /// 前三者都拿到时，清单外的条目仍然排在后面（避免漏买）。
        /// recommended 回报「前多少项来自游戏推荐」，其后的都是按价格补的剩余项。
        /// </summary>
        private List<object> BuildOrder(out string source, out int recommended)
        {
            source = "none";
            recommended = 0;
            var itemType = TypeOf("ItemInfo");
            if (itemType == null) return new List<object>();

            var items = new List<object>();
            foreach (var it in EnumerateItems())
            {
                if (ReadEnumName(itemType, it, "category") != "ASCENSION") continue;
                if (ReadEnumName(itemType, it, "nodeType") != "BASE") continue;
                string type = ReadEnumName(itemType, it, "type");
                if (string.IsNullOrEmpty(type) || AscensionIgnore.Contains(type)) continue;
                items.Add(it);
            }
            if (items.Count == 0) return items;

            // 1) 游戏重启清单
            var rebootTypes = ReadRebootListTypes();
            if (rebootTypes.Count > 0)
            {
                var byType = new Dictionary<string, object>(StringComparer.Ordinal);
                for (int i = 0; i < items.Count; i++)
                {
                    byType[ReadEnumName(itemType, items[i], "type")] = items[i];
                }
                var ordered = new List<object>();
                for (int i = 0; i < rebootTypes.Count; i++)
                {
                    object hit;
                    if (byType.TryGetValue(rebootTypes[i], out hit) && !ordered.Contains(hit)) ordered.Add(hit);
                }
                if (ordered.Count > 0)
                {
                    source = "reboot-list";
                    recommended = ordered.Count;
                    var rest = new List<object>();
                    for (int i = 0; i < items.Count; i++)
                    {
                        if (!ordered.Contains(items[i])) rest.Add(items[i]);
                    }
                    SortByCost(itemType, rest);
                    ordered.AddRange(rest);
                    return ordered;
                }
            }

            // 2) 游戏优先级（AutoBase.GetPriorityRE）
            object abase = FindAutoSim();
            if (abase != null)
            {
                var at = abase.GetType();
                object cfg = ReadMember(at, abase, "priorityConfig");
                var pm = FindMethod(at, "GetPriorityRE", 1);
                if (cfg != null && pm != null)
                {
                    var keys = new List<KeyValuePair<int, object>>(items.Count);
                    for (int i = 0; i < items.Count; i++)
                    {
                        object r = Invoke(pm, abase, new object[] { items[i] });
                        int prio = r == null ? -1 : Convert.ToInt32(r, CultureInfo.InvariantCulture);
                        keys.Add(new KeyValuePair<int, object>(prio, items[i]));
                    }
                    bool distinct = false;
                    for (int i = 1; i < keys.Count; i++)
                    {
                        if (keys[i].Key != keys[0].Key) { distinct = true; break; }
                    }
                    if (distinct)
                    {
                        var costs = new Dictionary<object, double>();
                        for (int i = 0; i < items.Count; i++) costs[items[i]] = CostKey(itemType, items[i]);
                        keys.Sort(delegate(KeyValuePair<int, object> a, KeyValuePair<int, object> b)
                        {
                            if (a.Key != b.Key) return a.Key.CompareTo(b.Key);
                            double ca, cb;
                            costs.TryGetValue(a.Value, out ca);
                            costs.TryGetValue(b.Value, out cb);
                            return ca.CompareTo(cb);
                        });
                        source = "priority";
                        var ordered = new List<object>(keys.Count);
                        for (int i = 0; i < keys.Count; i++) ordered.Add(keys[i].Value);
                        recommended = ordered.Count;
                        return ordered;
                    }
                }
            }

            // 3) 价格兜底
            source = "cost";
            var byCost = new List<object>(items);
            SortByCost(itemType, byCost);
            return byCost;
        }

        /// <summary>游戏重启清单里的条目 type（RealityRebootConversion 的两个私有 string[]）。</summary>
        private static List<string> ReadRebootListTypes()
        {
            var result = new List<string>();
            try
            {
                var t = TypeOf("RealityRebootConversion");
                if (t == null) return result;
                object inst = GetSingleton("RealityRebootConversion");
                if (inst == null) return result;
                string[] fields = { "resetPurchasesFor", "resetPurchasesIfNotAfford" };
                for (int i = 0; i < fields.Length; i++)
                {
                    var arr = ReadMember(t, inst, fields[i]) as Array;
                    if (arr == null) continue;
                    for (int j = 0; j < arr.Length; j++)
                    {
                        string s = arr.GetValue(j) as string;
                        if (!string.IsNullOrEmpty(s) && !result.Contains(s)) result.Add(s);
                    }
                }
            }
            catch { }
            return result;
        }

        private static void SortByCost(Type itemType, List<object> items)
        {
            if (items == null || items.Count < 2) return;
            var keys = new Dictionary<object, double>();
            for (int i = 0; i < items.Count; i++) keys[items[i]] = CostKey(itemType, items[i]);
            items.Sort(delegate(object a, object b)
            {
                double ka, kb;
                keys.TryGetValue(a, out ka);
                keys.TryGetValue(b, out kb);
                return ka.CompareTo(kb);
            });
        }

        /// <summary>
        /// 价格量级（log10）：取 Cry 所有币种槽里非零的最大者（a/b 是 BigDouble，c..h 是 double）。
        /// 现实引擎条目按币种不同落在不同槽（熵比特 d / 想法比特 g / 元比特 c），跨币种只能按量级比较。
        /// </summary>
        private static double CostKey(Type itemType, object item)
        {
            try
            {
                object cost = ReadMember(itemType, item, "cost");
                if (cost == null) return double.MaxValue;
                var ct = cost.GetType();
                double best = 0;
                best = Math.Max(best, Log10Of(ReadMember(ct, cost, "a")));
                best = Math.Max(best, Log10Of(ReadMember(ct, cost, "b")));
                string[] slots = { "c", "d", "e", "f", "g", "h" };
                for (int i = 0; i < slots.Length; i++)
                {
                    double v = ReadNumber(ct, cost, slots[i]);
                    if (!double.IsNaN(v) && v > 0) best = Math.Max(best, Math.Log10(v));
                }
                return best <= 0 ? 0 : best;
            }
            catch { return double.MaxValue; }
        }

        private static double Log10Of(object bigDouble)
        {
            if (bigDouble == null) return 0;
            var t = bigDouble.GetType();
            double mant = ReadNumber(t, bigDouble, "Mantissa");
            double exp = ReadNumber(t, bigDouble, "Exponent");
            if (double.IsNaN(mant) || mant <= 0) return 0;
            return exp + Math.Log10(mant);
        }

        // ================= 诊断（debugReboot） =================

        public string Diagnose()
        {
            Refresh();
            EnsureOrder(true);

            var sb = new StringBuilder();
            sb.AppendLine("===== 自动重启诊断 =====");
            sb.AppendLine("开关：Enabled=" + Enabled + " · AutoBuyReality=" + AutoBuyReality + " · DryRun=" + DryRun +
                          " · 收尾中=" + _pendingBuy);
            sb.AppendLine("触发模式：" + ModeLabel(_mode) + "（" + NormalizeMode(_mode) + "） · 时间设定=" +
                          Math.Max(0, TimeMinutes) + " 分钟 · 倒计时=" +
                          (TimeLeftSeconds < 0 ? "不适用/已满足" : TimeLeftSeconds + " 秒") +
                          " · 填充目标=" + (FillsTarget > 0 ? FillsTarget.ToString() : "跟随游戏(" + Num(FillsNeeded) + ")") +
                          " · 阈值=" + Num(FillThreshold()) + " · 起算点=" + BaseText());
            sb.AppendLine("就绪判定：" + (Ready ? "是" : "否") + "（来源 " + ReadySource + "） · " +
                          "飞升罐 " + Num(Fills) + " / " + Num(FillsNeeded) +
                          "（GetCombinedFillCount > GetFillsToReboot）");
            sb.AppendLine("系统建议：" + (SuggestReady ? "已出现" : "未出现") + "（来源 " + _suggestSource +
                          " · AlertPlayerToReboot = 存在现在买不起、重启后马上买得起的升级）");
            sb.AppendLine("重启可得：熵比特 " + Num(Entrobits) + " · 想法比特 " + Num(Ideabits) +
                          "（GetEntroBitsOnReboot / GetIdeaBitsOnReboot）");
            sb.AppendLine("重启计数（stat_ascend）：" + RebootCount + " · isAscending=" + IsAscending() +
                          " · 加载完成=" + IsLoadComplete() + " · 已开始新宇宙=" + DidStartUniverse());
            sb.AppendLine("当前现实币：熵比特 " + Num(ReadBankSlot("d")) + " · 想法比特 " + Num(ReadBankSlot("g")) +
                          "（Calculator.bank.d / bank.g）");
            sb.AppendLine("本会话已买现实升级：" + RealityBought + " 项 · 顺序来源：" + OrderSource +
                          " · 冷却剩余：" + CdLeft() + " 秒");
            sb.AppendLine("购买模式：" + BuyModeLabel(RealityBuyMode) + "（" + NormalizeBuyMode(RealityBuyMode) +
                          "） · 上一轮降价兜底=" + FallbackToCost +
                          (string.IsNullOrEmpty(RealityBuyDiagnostic) ? "" : " · " + RealityBuyDiagnostic));

            int n = _order == null ? 0 : _order.Count;
            var head = new StringBuilder();
            object calc = GetSingleton("Calculator");
            var ct = calc == null ? null : calc.GetType();
            var affordM = ct == null ? null : FindMethod(ct, "CanPlayerAffordItem", 2);
            int affordable = 0;
            var itemType = TypeOf("ItemInfo");
            for (int i = 0; i < n; i++)
            {
                if (affordM != null && Afford(affordM, calc, _order[i])) affordable++;
                if (i < 8) head.Append(ReadEnumName(itemType, _order[i], "type")).Append(i == 7 ? "" : ", ");
            }
            sb.AppendLine("优先表前 8 项：" + (head.Length == 0 ? "（空）" : head.ToString()));
            sb.AppendLine("可负担条目数：" + affordable + " / 共 " + n + " 条 ASCENSION（BASE）条目");
            return sb.ToString();
        }

        private string CdLeft()
        {
            double left = RebootCooldownSeconds - (Time.realtimeSinceStartup - _lastRebootAt);
            if (left <= 0) return "0";
            return left.ToString("0", CultureInfo.InvariantCulture);
        }

        private static double ReadBankSlot(string field)
        {
            object calc = GetSingleton("Calculator");
            if (calc == null) return 0;
            object bank = ReadMember(calc.GetType(), calc, "bank");
            if (bank == null) return 0;
            return ToDouble(ReadMember(bank.GetType(), bank, field));
        }

        // ================= 反射工具（AutoBuy 的助手是 private，这里各留一份） =================

        private void LogInfo(string msg)
        {
            if (_log != null) _log.LogInfo("[CTS Agent] " + msg);
        }

        private void Warn(string msg)
        {
            if (_log != null) _log.LogWarning("[CTS Agent] " + msg);
        }

        private static string Num(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "0";
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static Type TypeOf(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(name, false);
                if (t != null) return t;
            }
            return null;
        }

        private static object GetSingleton(string typeName)
        {
            try
            {
                var t = TypeOf(typeName);
                if (t == null) return null;
                for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    string[] props = { "instance", "Instance" };
                    for (int i = 0; i < props.Length; i++)
                    {
                        var p = cur.GetProperty(props[i], All);
                        if (p == null) continue;
                        try
                        {
                            var v = p.GetValue(null, null);
                            if (v != null) return v;
                        }
                        catch { }
                    }
                    string[] fields = { "instance", "_instance", "Instance" };
                    for (int i = 0; i < fields.Length; i++)
                    {
                        var f = cur.GetField(fields[i], All);
                        if (f == null) continue;
                        try
                        {
                            var v = f.GetValue(null);
                            if (v != null) return v;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>AutoSim 实例（MonoBehaviour，玩家没开游戏内自动化时可能为 null）。</summary>
        private static object FindAutoSim()
        {
            // AutoSimComplete 是 AutoSim 的子类，带静态 instance 且 DontDestroyOnLoad。
            object complete = GetSingleton("AutoSimComplete");
            if (complete != null) return complete;

            var t = TypeOf("AutoSim");
            if (t == null) return null;
            try
            {
                var found = Resources.FindObjectsOfTypeAll(t);
                if (found == null) return null;
                for (int i = 0; i < found.Length; i++)
                {
                    var mb = found[i] as MonoBehaviour;
                    if (mb != null && mb.gameObject.activeInHierarchy) return mb;
                }
            }
            catch { }
            return null;
        }

        private static MethodInfo FindMethod(Type t, string name, int paramCount)
        {
            if (t == null) return null;
            try
            {
                for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    var ms = cur.GetMethods(All);
                    for (int i = 0; i < ms.Length; i++)
                    {
                        if (ms[i].Name != name) continue;
                        if (ms[i].GetParameters().Length != paramCount) continue;
                        return ms[i];
                    }
                }
            }
            catch { }
            return null;
        }

        private static object Invoke(MethodInfo m, object target, object[] args)
        {
            if (m == null) return null;
            try
            {
                return m.Invoke(m.IsStatic ? null : target, args);
            }
            catch { return null; }
        }

        private static object ReadMember(Type t, object owner, string name)
        {
            try
            {
                var f = t.GetField(name, All);
                if (f != null) return f.GetValue(f.IsStatic ? null : owner);
                var p = t.GetProperty(name, All);
                if (p != null) return p.GetValue(owner, null);
            }
            catch { }
            return null;
        }

        private static double ReadNumber(Type t, object owner, string name)
        {
            try
            {
                object v = ReadMember(t, owner, name);
                if (v == null) return 0;
                return Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            catch { return 0; }
        }

        private static string ReadEnumName(Type t, object item, string field)
        {
            try
            {
                var f = t.GetField(field, All);
                return f?.GetValue(item)?.ToString() ?? "";
            }
            catch { return ""; }
        }

        private static string ReadStringField(Type t, object item, string field)
        {
            try
            {
                var f = t.GetField(field, All);
                return f?.GetValue(item) as string ?? "";
            }
            catch { return ""; }
        }

        private static IEnumerable<object> EnumerateItems()
        {
            IEnumerable<object> result = null;
            try
            {
                var t = TypeOf("ItemInfo");
                var p = t?.GetProperty("items", All);
                var dict = p?.GetValue(null, null) as IDictionary;
                if (dict != null)
                {
                    var list = new List<object>(dict.Count);
                    foreach (DictionaryEntry e in dict) list.Add(e.Value);
                    result = list;
                }
            }
            catch { }
            return result ?? new List<object>();
        }

        private static bool Afford(MethodInfo affordM, object calc, object item)
        {
            try
            {
                object r = affordM.Invoke(calc, new object[] { item, 1 });
                return r is bool && (bool)r;
            }
            catch { return false; }
        }

        private static bool DoBuy(MethodInfo buyM, object calc, object item)
        {
            try
            {
                // 参数：item, buy, increment, cutTo, sound, fireOnItemBought
                // sound=true 与真人点击一致；cutTo=false 不切视图（不在 UI 里抢焦点）。
                object r = buyM.Invoke(calc, new object[] { item, 1, true, false, true, true });
                return r is bool && (bool)r;
            }
            catch { return false; }
        }

        /// <summary>
        /// BigDouble → double。BreakInfinity.BigDouble 是 struct（Mantissa / Exponent 属性），
        /// 不能 Convert.ToDouble；这里按 10^Exponent 还原，超出 double 范围时夹到 1e300 量级。
        /// </summary>
        private static double ToDouble(object v)
        {
            if (v == null) return 0;
            if (v is double) return (double)v;
            if (v is float) return (float)v;
            if (v is int) return (int)v;
            if (v is long) return (long)v;
            var t = v.GetType();
            double mant = ReadNumber(t, v, "Mantissa");
            double exp = ReadNumber(t, v, "Exponent");
            if (double.IsNaN(mant) || mant == 0) return 0;
            if (exp > 300) exp = 300;
            if (exp < -300) exp = -300;
            return mant * Math.Pow(10.0, exp);
        }

        /// <summary>
        /// 重启条件清单：每行 "名称|是否满足(1/0)|当前值/说明"，供界面逐条显示，
        /// 让用户直接看到「到底卡在哪一条」。
        /// </summary>
        // ---- 供界面「重启条件摘要」使用的只读探针（都做异常兜底）----
        public bool IsAscendingNow() { try { return IsAscending(); } catch { return false; } }
        public bool TimeWarpNow() { try { return TimeWarpInProgress(); } catch { return false; } }
        public bool TimeConditionMet() { try { return TimeLeftSecondsRaw() <= 0; } catch { return true; } }
        public bool FillsConditionMet() { try { return FillsNeeded > 0 && Fills >= FillsNeeded; } catch { return false; } }
        public double CooldownLeftSeconds()
        {
            try
            {
                float lastAny = Math.Max(_lastRebootAt, _lastAnyRebootAt);
                double left = RebootCooldownSeconds - (Time.realtimeSinceStartup - lastAny);
                return left < 0 ? 0 : left;
            }
            catch { return 0; }
        }

        public string RebootChecklist()
        {
            var sb = new System.Text.StringBuilder();
            Action<string, bool, string> add = (name, ok, detail) =>
                sb.Append(name).Append('|').Append(ok ? "1" : "0").Append('|').Append(detail ?? "").Append((char)10);

            add("功能开关", Enabled, Enabled ? "已开启" : "已关闭");
            add("非干跑模式", !DryRun, DryRun ? "当前是干跑，只记录不执行" : "正常执行");

            bool ascending = false;
            try { ascending = IsAscending(); } catch { }
            add("游戏未在飞升中", !ascending, ascending ? "正在飞升，稍后重试" : "正常");

            bool warp = false;
            try { warp = TimeWarpInProgress(); } catch { }
            add("时光流动未播放", !warp, warp ? "时光流动中，等播完再重启" : "无");

            string gateReason;
            bool gated = AutomationGate.Blocked(out gateReason);
            add("闸门放行", !gated, gated ? gateReason : "放行");

            float lastAny = Math.Max(_lastRebootAt, _lastAnyRebootAt);
            double cdLeft = RebootCooldownSeconds - (Time.realtimeSinceStartup - lastAny);
            if (cdLeft < 0) cdLeft = 0;
            add("冷却结束", cdLeft <= 0, cdLeft <= 0 ? "已结束" : "还需 " + cdLeft.ToString("0") + " 秒");

            double left = TimeLeftSecondsRaw();
            add("重启时间已到", left <= 0, left <= 0 ? "已到" : "还需 " + FormatLeft(left));

            add("飞升罐已满", FillsNeeded > 0 && Fills >= FillsNeeded, Num(Fills) + " / " + Num(FillsNeeded));

            return sb.ToString();
        }

        private static bool IsAscending()
        {
            try
            {
                var t = TypeOf("GameController");
                var f = t?.GetField("isAscending", All);
                if (f != null)
                {
                    object v = f.GetValue(null);
                    if (v is bool) return (bool)v;
                }
            }
            catch { }
            return false;
        }

        private static int ReadPrestigeCount()
        {
            try
            {
                var t = TypeOf("Calculator");
                var m = FindMethod(t, "GetMainSimPrestigeCount", 0);
                if (m == null) return 0;
                object r = m.Invoke(null, null);
                return r == null ? 0 : Convert.ToInt32(r, CultureInfo.InvariantCulture);
            }
            catch { return 0; }
        }
    }
}


