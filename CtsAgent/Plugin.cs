using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
namespace CtsAgent{
    /// <summary>
    /// 《从细胞到奇点》极简代理插件（CTS Agent v1.0.0）
    /// ──────────────── 设计原则（务必遵守）────────────────
    /// 本插件只做两件事：
    /// 1) 模拟玩家点击。调用游戏自身的 TapEmptySpace.ExecuteTriggerBackgroundTap()，
    /// 与真人点击走完全相同的代码路径（含 PlayFabWrapper.UpdateLastActiveTime()
    /// 活跃上报），因此行为与手点一致。
    /// 2) 提供一个本地命名管道服务端，供外部桌面程序（CtsStudio）控制。
    /// ★ 本插件不包含任何购买 / 解锁 / 改数值的功能，今后也不会加入。
    /// 事故记录（继承自原插件 CtsAuto v0.5，2026-09-29）：
    /// 早期版本为"自动买下所有买得起的东西"，直接遍历了 ItemInfo._items
    /// 全表并调用 Calculator.BuyItem()。但该表的 CategoryType 包含
    /// ACHIEVEMENT(成就) / TROPHY(奖杯) / GOAL(目标) / STORY_EVENT(剧情)
    /// / RESEARCH(研究) 等非升级条目，导致成就与奖励被一并解锁。
    /// 该功能已彻底删除。
    /// 教训：任何"遍历游戏对象表"的操作，必须先按类别白名单严格过滤，
    /// 且绝不能在未验证类别语义的情况下批量调用游戏的事务方法。
    /// 相比原插件（CtsAuto）的差异：
    /// - 删除了全部 IMGUI 面板、全部热键（F8/F9/F10/F11）；
    /// - 删除了全部存档读取 / 对比 / 诊断代码（已移到独立桌面程序）；
    /// - 新增命名管道 IPC（见 AgentServer.cs），配置项精简为 4 项，
    /// Enabled 默认 false（加载后不自动点击，必须由桌面程序显式 start）。
    /// ────────────────────────────────────────────────
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public partial class CtsAgentPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "local.cts.agent";
        public const string PluginName = "CTS AutoScript";
        public const string PluginVersion = "1.3.4";
        internal static ManualLogSource Log;
        // 速率上下限：与原 Plugin.cs:102-106 的 AcceptableValueRange(1f, 50f) 一致
        private const float MinCps = 1f;
        private const float MaxCps = 50f;
        // ---------------- 配置项（精简为 4 项，见 README） ----------------
        private ConfigEntry<bool> _cfgEnabled;
        private ConfigEntry<float> _cfgClicksPerSecond;
        private ConfigEntry<bool> _cfgRespectTapLimit;
        private ConfigEntry<bool> _cfgUseSceneInstance;
        // 旧版「用户手选点击货币」的配置项已废弃：货币改由当前模拟动态推导（见 CurrencyTable）。
        // 仍保留这个 ConfigEntry 只为兼容老配置文件的读取与清理，不再参与任何点击决策。
        private ConfigEntry<string> _cfgTapTargets;
        /// <summary>自动点进度条节点（活动里蜜蜂那种）的开关。</summary>
        private ConfigEntry<bool> _cfgTapProgressBar;
        // ---------------- 运行状态 ----------------
        // 说明：以下 _running / _rate / _respectLimit 是「运行时真值」，
        // 配置项只作为持久化载体；桌面程序的命令先改运行时真值，再延迟落盘。
        private bool _running;
        private float _rate = 10f;
        private bool _respectLimit = true;
        // 点击目标货币：**由当前模拟动态推导**，不再由用户手选。
        // 口径来源 CurrencyTable：main=evo,idea / dino=sci,dino / beyond=evo,idea,sci / event=活动前 N 个币。
        // 每次点击前现算（见 TapTargetsNow），所以换模拟、换活动会自动跟随，不需要任何持久化配置。
        // 多选轮转游标：每次 DoTap 后前进一格
        private int _targetCursor;
        // 游戏当前仿真类型缓存（main / dino / beyond / event / invalid）
        private string _simType = "";
        // 主模拟守卫：因切到非主模拟而被「暂存暂停」的函数 id。
        // 只在内存里，绝不回写 ConfigEntry（用户的开关设置必须原样保留）。
        private readonly HashSet<string> _simSuppressed = new HashSet<string>();
        // 仅用于维护者自测（debugSim 命令）：强制指定仿真类型，覆盖 ReadSimType 的采样结果。
        // null = 不覆盖。玩家不会用到，正式运行时永远为 null。
        private string _simTypeOverride;
        private float _simTimer;
        private long _simSkips;
        private float _tapTimer;
        private long _tapCount;
        private long _verifiedTaps;
        private long _notReadySkips;
        private long _limitSkips;
        private long _failCount;
        private string _lastError = "";
        // 速率统计（移植自原 Plugin.cs:71-73）
        private float _rateWindow;
        private int _rateCount;
        private int _lastRate;
        // bank 采样（移植自原 Plugin.cs:75-78）。
        // 原实现把采到的量级存进 _bankLog10 供 IMGUI 显示；本插件改为直接存格式化文本，
        // 并按「当前点击目标」对应槽位采样（见 BankSlotOfTarget），
        // _lastDeltaLog / _lastTapGainLog 保留原语义（本次点击收益 / 点击后绝对量级）。
        private double _lastTapGainLog = double.NaN;
        private double _lastDeltaLog = double.NaN;
        private string _lastTapGainKey = "";

        // ---- 收入口径自检（debugIncomeCheck）----
        private readonly double[] _incomeCheckBanks = { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
        private double _incomeCheckAt;
        private bool _incomeCheckValid;
        /// <summary>
        /// 本次模拟下「点击实测确实入账过」的槽位集合（a/b/e/f 的字母）。
        /// 换模拟/换场景时清空，因为不同场景点击入账的槽位不同。
        /// 推图模型用它过滤点击收入，避免把 CalTap*Value 的理论值当成真实收入。
        /// </summary>
        private readonly HashSet<string> _tapGainSlots = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// 活动推图是否使用新规划器（algo_v7 的 C# 实现）。
        ///
        /// ★ 默认关闭（2026-11-28 复盘）：旧路径用 <c>RolloutAfterBuy</c> 做多步前瞻比较，
        ///   那是**全局口径**——它把「买了这个之后一路买下去」完整模拟，天然算得上升级的
        ///   乘数效应（数据实证：math 最高 ×4e20、plague ×2e32，中位 3~135 倍）。
        ///   新规划器只有廉价的局部判据（回本/ETA），恰恰会像用户指出的那样
        ///   「为了把买升级的时间缩短 20% 而推迟一个 ×100 的升级」。
        ///   实测复现：把「一步前瞻总完成时间」写成算法（algo_v9）后，
        ///   16 个活动只剩 14/16、多个活动时间爆到几百年~上亿年。
        ///   旧路径另外已有 <c>IsGateGenerator</c>/<c>GateRemaining</c>（门不受回本窗口约束）
        ///   与 P1-4「目标全锁时不买纯收益型」的防僵死守卫，正是新规划器重新发明且做差的部分。
        ///
        /// 保留本开关仅供 A/B 与排查（debugSetPlanner 1/0），默认走旧路径。
        /// </summary>
        private bool _useNewPlanner = false;
        private string _tapGainSlotsSim = "";

        /// <summary>
        /// 「点击目标 → 最近一次**实测入账**的 bank 槽位」。
        /// 正常应与 <see cref="BankSlotOfTarget"/>（该币种在游戏数据里的槽位）一致；
        /// 不一致说明点击器类型映射错了（活动场景里 Sci/Dino 点击器会对调，见 CurrencyTable）。
        /// debugCurrency 会把它打出来做「三处口径自洽」的自证；换模拟时清空。
        /// </summary>
        private readonly Dictionary<string, string> _tapSlotByTarget = new Dictionary<string, string>(StringComparer.Ordinal);
        private string _tapSlotSim = "";
        private bool _tapSlotMismatchWarned;

        /// <summary>记录一次「点击目标 → 实测入账槽位」，并在与币种槽位不一致时告警一次（每个模拟一次）。</summary>
        private void NoteTapSlotBinding(string target, string slotKey)
        {
            if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(slotKey)) return;
            if (!string.Equals(_tapSlotSim, _simType, StringComparison.Ordinal))
            {
                _tapSlotByTarget.Clear();
                _tapSlotSim = _simType ?? "";
                _tapSlotMismatchWarned = false;
            }
            _tapSlotByTarget[target] = slotKey;
            string expect = BankSlotOfTarget(target);
            if (!_tapSlotMismatchWarned && expect.Length > 0
                && !string.Equals(expect, slotKey, StringComparison.Ordinal))
            {
                _tapSlotMismatchWarned = true;
                Log.LogWarning("[CTS Agent] 点击槽位自检不一致：目标 " + target + " 的币种槽位=Cry." + expect +
                               "，但点击实测入账=Cry." + slotKey +
                               "（点击器类型映射与游戏当前场景不符；活动场景应 Sci/Dino 对调）");
            }
        }

        /// <summary>记录一次「实测入账的槽位」（由 DoTap 的 bank 前后差值确认）。</summary>
        private void NoteTapGainSlot(string slotKey)
        {
            if (string.IsNullOrEmpty(slotKey)) return;
            if (!string.Equals(_tapGainSlotsSim, _simType, StringComparison.Ordinal))
            {
                _tapGainSlots.Clear();
                _tapGainSlotsSim = _simType ?? "";
            }
            _tapGainSlots.Add(slotKey);
        }

        /// <summary>
        /// 把实测入账槽位拼成模型要的格式（"a,b" 这种）。槽位顺序按 BankKeys。
        /// 还没点过（集合为空）时返回空串，模型侧退回「适用槽位」的保守口径。
        /// </summary>
        private string TapGainSlotsFromProbe()
        {
            if (!string.Equals(_tapGainSlotsSim, _simType, StringComparison.Ordinal)) return "";
            if (_tapGainSlots.Count == 0) return "";
            var parts = new List<string>(4);
            for (int i = 0; i < BankKeys.Length; i++)
            {
                if (_tapGainSlots.Contains(BankKeys[i])) parts.Add(BankKeys[i]);
            }
            return string.Join(",", parts.ToArray());
        }
        private string _bankLog10Text = "";
        /// <summary>每个已选目标当前量级，形如 "evo:1.61e168,idea:2.57e152"（多选时前端要分别显示）。</summary>
        private string _bankLog10Map = "";
        /// <summary>「当前模拟的货币及数量」，形如 "熵 1.61e168;想法 2.57e152"（名称由后端决定）。</summary>
        private string _banksText = "";
        /// <summary>罗吉特（Logits）当前值；取不到时保持 0。</summary>
        private double _logitsValue;
        private float _bankTimer;
        // 非 EVO 货币的飘字提示异常只记前几次，避免刷爆日志
        private int _popupWarnCount;
        private const int PopupWarnLimit = 3;
        /// <summary>【测试用】debugForceBoost 注入的加速分钟数；需 > 960 才会被判成 OVERDRIVE(×4)。</summary>
        private const double BoostInjectMinutes = 1200.0;
        // ---------------- 管道 / 状态快照 ----------------
        private AgentServer _server;
        /// <summary>
        /// 插件日志 → 宿主日志页的桥。宿主每秒发 agentLog 命令拉走新增行。
        /// null 表示注册失败（此时日志页只有宿主自己的日志）。
        /// </summary>
        private PluginLog _logBridge;
        private float _statusTimer;
        private bool _statusDirty = true;
        // ---------------- 配置延迟落盘 ----------------
        // 桌面程序的速率滑杆会在拖动过程中连续发 setRate，
        // 而 BepInEx 的 ConfigEntry.Value 赋值会立即写磁盘，故做 1.5s 去抖。
        private bool _configDirty;
        private float _configTimer;
        private const float ConfigFlushSeconds = 1.5f;
        /// <summary>自动领奖励（加速 / 机器人 / 离线奖励）。全部在主线程 Tick。</summary>
        private AutoReward _autoReward;
        private ConfigEntry<string> _cfgAutoBoost;
        private ConfigEntry<string> _cfgAutoNanobot;
        private ConfigEntry<string> _cfgAutoOffline;
        private ConfigEntry<bool> _cfgAutoDryRun;
        private ConfigEntry<int> _cfgDarwinFloor;
        /// <summary>
        /// 自动领奖励的**权威总开关**。
        ///
        /// ★ 以前没有这个字段，「是否开启」是拿子模式反推的（BoostFillUp || OfflineMode != Off）。
        ///   结果改一下「自动加速」的子模式，总开关就自己变亮 ——
        ///   真机现象：自动领奖励明明关着，点一下「仅免费」它就自动开了。
        ///   现在总开关独立存储，子模式只表示「开着时怎么做」，不再能把它顶开。
        /// </summary>
        private ConfigEntry<bool> _cfgAutoRewardOn;
        private ConfigEntry<bool> _cfgBoostFillUp;
        private ConfigEntry<bool> _cfgNanobotEnabled;
        private ConfigEntry<string> _cfgNanobotRecharge;
        /// <summary>
        /// autoReward 关闭前记住的「三模式」（只在内存，不落盘）：
        /// 契约要求 autoReward.on=false 时把 AutoBoost/AutoOffline 关掉并记住原模式，
        /// 再次 on 时恢复，而不是永远回落到达尔文。
        /// </summary>
        private string _lastBoostModeText = "3";
        private string _lastOfflineModeText = "3";
        /// <summary>自动购买（进化/技术 + 生命/文明）。</summary>
        private AutoBuy _autoBuy;
        private ConfigEntry<bool> _cfgBuyUpgrade;
        private ConfigEntry<bool> _cfgBuyGarden;
        private ConfigEntry<int> _cfgGardenAmount;
        private ConfigEntry<float> _cfgGardenInterval;
        private ConfigEntry<bool> _cfgGardenAutoOrder;
        private ConfigEntry<string> _cfgGardenOrderMode;
        private ConfigEntry<bool> _cfgGardenPush;
        private ConfigEntry<string> _cfgGardenJson;
        private ConfigEntry<bool> _cfgGardenSyncAuto;
        private ConfigEntry<float> _cfgUpgradeInterval;
        private AutoReboot _autoReboot;
        private ConfigEntry<bool> _cfgRebootEnabled;
        private ConfigEntry<bool> _cfgRebootAutoBuy;
        /// <summary>现实升级购买模式（AutoReboot/RealityBuyMode）：auto / priority / cost。</summary>
        private ConfigEntry<string> _cfgRealityBuyMode;
        private ConfigEntry<string> _cfgRebootMode;
        private ConfigEntry<int> _cfgRebootTimeMinutes;
        private ConfigEntry<int> _cfgRebootFillsTarget;
        private AutoPredict _autoPredict;
        private ConfigEntry<bool> _cfgPredictEnabled;
        private AutoEventPush _autoEventPush;
        private ConfigEntry<bool> _cfgEventPushEnabled;
        // ================= 生命周期 =================
        /// <summary>插件 dll 所在目录（BepInEx/plugins）。</summary>
        internal static string PluginDirectory()        {
            try {
                System.Reflection.Assembly asm = System.Reflection.Assembly.GetExecutingAssembly();
                string loc = asm == null ? null : asm.Location;
                return string.IsNullOrEmpty(loc) ? null : System.IO.Path.GetDirectoryName(loc);
            }
            catch {
                return null;
            }
        }
        /// <summary>停用标记文件路径：放在这里就让插件下次开机不加载。</summary>
        internal static string DisableMarkerPath()        {
            string dir = PluginDirectory();
            return string.IsNullOrEmpty(dir) ? null : System.IO.Path.Combine(dir, "CtsAgent.disabled");
        }
        private static bool DisabledByMarker()        {
            try {
                string m = DisableMarkerPath();
                return !string.IsNullOrEmpty(m) && System.IO.File.Exists(m);
            }
            catch {
                return false;
            }
        }
        private void Awake()        {
            Log = Logger;
            // 【停用标记】插件出问题导致游戏打不开时，宿主可以在插件目录放一个
            // CtsAgent.disabled 文件把它整个关掉（不注册补丁、不连管道、不碰任何游戏对象）。
            // 必须放在最前面：此时插件还没做任何事，游戏能照常启动。
            if (DisabledByMarker()) {
                Log.LogWarning("[CTS Agent] 检测到 CtsAgent.disabled 标记，插件本次不加载。" + "删除该文件即可恢复（宿主「设置 → 游戏内插件」也能切换）。");
                return;
            }
            // 插件日志 → 宿主日志页：注册一个只收本插件日志源的监听器，
            // 宿主每秒用 agentLog 命令拉走新增行（普通 / 详细两档由 PluginLog 标注）。
            try {
                _logBridge = new PluginLog(Log);
                // 注意：这里的 Logger 是 BaseUnityPlugin.Logger（ManualLogSource），
                // 监听器集合在静态类 BepInEx.Logging.Logger 上，必须写全名。
                BepInEx.Logging.Logger.Listeners.Add(_logBridge);
            }
            catch (Exception e) {
                _logBridge = null;
                Log.LogWarning($"[CTS Agent] 日志桥注册失败，日志页将只显示宿主日志: {e.Message}");
            }
            // ---- 配置绑定（移植自原 Plugin.cs:99-112，Enabled 默认值由 true 改为 false）----
            _cfgEnabled = Config.Bind("AutoTap", "Enabled", false,
            "自动点击总开关。默认 false：插件加载后不自动点击，必须由桌面程序发送 start 命令启动。" +
            "桌面程序的 start/stop 会改写并持久化此项。");
            _cfgClicksPerSecond = Config.Bind("AutoTap", "ClicksPerSecond", 10f,
            new ConfigDescription(
            "每秒点击次数。游戏自身限流为 50 次/秒（Calculator.tapLimitCounter 每秒重置，上限 50），" +
            "超过 50 的部分会被游戏直接忽略。建议 5~20 接近真人手速。",
            new AcceptableValueRange<float>(MinCps, MaxCps)));
            _cfgRespectTapLimit = Config.Bind("AutoTap", "RespectGameTapLimit", true, "遵守游戏自身的每秒 50 次上限（推荐开启）");
            _cfgUseSceneInstance = Config.Bind("AutoTap", "UseSceneInstance", true, "优先调用场景中真实存在的 TapEmptySpace 实例（更贴近真人点击）");
            // 已废弃：点击货币不再由用户选择，改由当前模拟动态推导（见 TapTargetsNow / CurrencyTable）。
            // 仍注册这一项是为了让老配置文件里的 TapTargets 键能被正常读取与清理，不参与任何点击决策。
            _cfgTapTargets = Config.Bind("AutoTap", "TapTargets", "",
            "要点击哪些货币：evo,idea,sci,dino 的逗号分隔子集（空 = 点全部适用货币）。" +
            "会与当前模拟适用的货币取交集，选了当前模拟没有的币种会被自动忽略。");
            _cfgTapProgressBar = Config.Bind("AutoTap", "ProgressBarAuto", true,
            "自动点进度条节点（活动里蜜蜂那种「点一下才跑条、跑满给货币」的节点）。" +
            "关闭后只做普通点击，不碰进度条节点。");
            // ---- 自动领奖励配置（默认全关；DryRun 默认 true，先观察再放行真实点击）----
            _cfgAutoBoost = Config.Bind("AutoReward", "AutoBoost", "off",
            "自动加速模式：off / 1 仅免费 / 2 仅广告 / 3 仅达尔文 / 4 仅通行证。" +
            "模式 2 / 3 在有通行证时优先用通行证（游戏无广告入口，无通行证时模式 2 停手）。" +
            "所有模式都会先吃掉一次性免费机会。");
            _cfgAutoNanobot = Config.Bind("AutoReward", "AutoNanobot", "off", "自动机器人模式，取值同 AutoBoost。");
            _cfgAutoOffline = Config.Bind("AutoReward", "AutoOffline", "off", "自动领取离线/待机奖励，取值同 AutoBoost。");
            _cfgAutoDryRun = Config.Bind("AutoReward", "DryRun", true,
            "干跑模式：只记录「本来会做什么」写日志，不真正触发。" +
            "免费加速机会不可再生（用掉即永久失去），首次启用请先观察日志确认判断正确再关闭此项。");
            _cfgDarwinFloor = Config.Bind("AutoReward", "DarwinFloor", 100, "达尔文元素花费护栏：余额低于此值时不花费。");
            _cfgAutoRewardOn = Config.Bind("AutoReward", "AutoRewardOn", false,
            "自动领奖励总开关。关闭时下面的加速/离线/机器人全部不生效；" +
            "子模式只记录「开着时怎么做」，不会被改子模式顶开。");
            _cfgBoostFillUp = Config.Bind("AutoReward", "BoostFillUp", false,
            "加速续满：开启后不等加速过期，连续购买直到加速计时器到达上限（每次 +240 分钟），" +
            "并在每次购买后自动关闭游戏弹出的加速面板。按当前模式的花费路径扣资源。");
            _cfgNanobotEnabled = Config.Bind("AutoReward", "NanobotEnabled", false,
            "机器人总开关：开启后只要机器人状态是 READY 且还有剩余次数，就调用游戏自己的 " +
            "BoostTimerManager.Trigger() 把机器人用起来（READY 启动既不消耗次数也不消耗资源，" +
            "次数只在冷却期用通行证 / 达尔文充值时才 -=1）。");
            _cfgNanobotRecharge = Config.Bind("AutoReward", "NanobotRecharge", "auto",
            "机器人冷却期的充值策略：wait 只等免费冷却 / pass 用通行证 / darwin 用达尔文（受护栏）/ " +
            "auto 免费冷却优先，其次通行证，最后达尔文。");
            // ---- 自动购买配置 ----
            _cfgBuyUpgrade = Config.Bind("AutoBuy", "UpgradeEnabled", false,
            "自动购买「进化 / 技术」里的升级。只购买 CategoryType 为 UPGRADE / UPGRADE_TECH 的条目，" +
            "绝不触碰成就 / 奖杯 / 目标 / 剧情等类别（旧版事故的红线）。");
            _cfgBuyGarden = Config.Bind("AutoBuy", "GardenEnabled", false, "自动购买「生命 / 文明」。具体买哪些、买多少由 GardenConfigJson 决定。");
            _cfgGardenAmount = Config.Bind("AutoBuy", "GardenDefaultAmount", 0, "生命/文明的默认每次购买数量：1 / 10 / 100，0 表示 max。");
            _cfgGardenInterval = Config.Bind("AutoBuy", "GardenIntervalSeconds", 1f, "生命/文明的自动购买间隔（秒）。");
            _cfgGardenAutoOrder = Config.Bind("AutoBuy", "GardenAutoOrder", false, "旧开关：true 等价于 GardenOrderMode = cost（保留兼容）。");
            _cfgGardenPush = Config.Bind("AutoBuy", "GardenPush", false, "推图模式：地图上还没有任何数量的生命/文明条目无视购买间隔、直接买到最大（解锁门仍遵守游戏规则）。");
            _cfgGardenOrderMode = Config.Bind("AutoBuy", "GardenOrderMode", "manual",
            "生命/文明购买顺序：manual = 按逐项配置的「次序」；cost = 按成本从低到高；" +
            "efficiency = 按性价比（每秒产量增量 ÷ 花费）从高到低。非 manual 时忽略「次序」，未配置的条目也参与购买。");
            _cfgGardenJson = Config.Bind("AutoBuy", "GardenConfigJson", "",
            "逐项配置（JSON）：{\"type\":{\"a\":数量,\"c\":上限,\"s\":是否选中,\"o\":次序}}。" +
            "由桌面程序写入，a=0 表示 max，c=0 表示无上限。");
            _cfgGardenSyncAuto = Config.Bind("AutoBuy", "GardenSyncAuto", true,
            "生命/文明逐项配置自动同步：开启后条目集合由游戏研究树上真实存在的生命/文明条目推导，" +
            "新条目自动补默认值、消失的条目自动移除；已记录条目的数量/上限/次序/已选原样保留。" +
            "开启函数时同步一次，之后每 10 分钟巡检一次。");
            _cfgUpgradeInterval = Config.Bind("AutoBuy", "UpgradeIntervalSeconds", 1.0f, "进化 / 技术的扫描间隔（秒）。升级侧没有数量语义：每轮每项只买 1 级。");
            _cfgRebootEnabled = Config.Bind("AutoReboot", "Enabled", false,
            "自动重启总开关。默认 false。判定成立（游戏自己的推荐重启）时触发重启（跳过动画），" +
            "重启完成后把熵比特 / 想法比特用来购买现实引擎（ASCENSION）升级。");
            _cfgRebootAutoBuy = Config.Bind("AutoReboot", "AutoBuyReality", true, "重启完成后是否自动购买现实引擎升级。默认 true。");
            _cfgRealityBuyMode = Config.Bind("AutoReboot", "RealityBuyMode", "auto",
            "现实升级的购买模式：auto = 先按系统推荐顺序买，推荐项都买不起时再按价格从低到高买（默认）；" +
            "priority = 只按系统推荐顺序买，买不起就停手；cost = 只看价格，从低到高买。");
            _cfgRebootMode = Config.Bind("AutoReboot", "Mode", "auto",
            "自动重启的触发条件模式：auto = 游戏自己判定可重启就重启（默认，原行为）；" +
            "time = 现实时间，从上一次重启完成后（从未重启过则从开关开启时刻）经过 TimeMinutes 分钟后再重启；" +
            "fills = 飞升罐总填充数达到 FillsTarget（0 表示跟随游戏当前要求 GetFillsToReboot）后重启。" +
            "time / fills 只是多加一道条件门，绝不绕过游戏自身的可重启合法性。");
            _cfgRebootTimeMinutes = Config.Bind("AutoReboot", "TimeMinutes", 60, "time 模式的等待分钟数（整数）。从上一次重启完成时刻起算；从未重启过则以开关开启时刻起算。");
            _cfgRebootFillsTarget = Config.Bind("AutoReboot", "FillsTarget", 0,
            "fills 模式的目标填充数（整数）。0 = 跟随游戏当前要求（GetFillsToReboot）；" +
            "实际阈值为 max(本值, 游戏要求)。");
            _cfgPredictEnabled = Config.Bind("AutoPredict", "Enabled", false,
            "预测矩阵。默认 false。打开后接管游戏自带的预测矩阵推荐算法：" +
            "自动按系统推荐切换研究目标，并在可以升级（生产满了）时自动升级，顺带领取可领取的 Holder。");
            _cfgEventPushEnabled = Config.Bind("AutoEventPush", "Enabled", false,
            "活动推图。默认 false。打开后用最短时间把当前模拟研究树里所有可买节点各买至少一次（owned>0 即算清空）：" +
            "滚动式前瞻启发式——每 0.5 秒推演「现在买某个够钱买的节点」与「什么都不买继续攒钱」两条路的清空总用时，取更小者执行，" +
            "因此允许为更早清空而不买便宜节点、攒钱买升级。干跑由 AutoReward/DryRun 统一控制。");
            // ---- 运行时真值初始化 ----
            _running = _cfgEnabled.Value;
            _rate = Mathf.Clamp(_cfgClicksPerSecond.Value, MinCps, MaxCps);
            _respectLimit = _cfgRespectTapLimit.Value;
            // 点击货币不再从配置读：每次点击前按当前模拟现算（TapTargetsNow）。
            // 游戏窗口失焦时 Unity 默认会停掉 Update；而桌面程序必然会把焦点抢走，
            // 一旦 Update 停摆，管道命令无处执行、自动点击也会停。故强制后台运行。
            try {
                Application.runInBackground = true;
            }
            catch (Exception e) {
                Log.LogWarning($"[CTS Agent] 设置 runInBackground 失败（忽略）: {e.Message}");
            }
            // ---- 自动领奖励 ----
            _autoReward = new AutoReward(Log);
            ApplyAutoRewardConfig();
            // ---- 自动购买 ----
            _autoBuy = new AutoBuy(Log);
            _autoBuy.OnGardenConfigChanged = PersistGardenConfig;
            ApplyAutoBuyConfig();
            // ---- 自动重启（现实引擎）----
            _autoReboot = new AutoReboot(Log);
            ApplyAutoRebootConfig();
            // ---- 预测矩阵（自动研究 + 满级自动升级）----
            _autoPredict = new AutoPredict(Log);
            ApplyAutoPredictConfig();
            // ---- 活动推图（前瞻启发式规划器）----
            _autoEventPush = new AutoEventPush(Log);
            ApplyAutoEventPushConfig();
            // ---- 命名管道服务端 ----
            try {
                _server = new AgentServer(AgentServer.DefaultPipeName, Log, PluginVersion);
                PublishStatus();
                _server.Start();
            }
            catch (Exception e) {
                _server = null;
                Log.LogError($"[CTS Agent] 命名管道服务启动失败，插件将以「无外部控制」模式运行: {e}");
            }
            Log.LogInfo("==================================================");
            Log.LogInfo($"  {PluginName} v{PluginVersion}  已加载");
            Log.LogInfo("  功能范围：仅自动点击（无购买 / 无解锁 / 不改数值）");
            Log.LogInfo($"  命名管道：{AgentServer.DefaultPipeName}");
            Log.LogInfo($"  初始状态：{(_running ? "运行中" : "已停止")}  速率 {_rate:0.##}/s  遵守游戏限流 {_respectLimit}");
            Log.LogInfo("==================================================");
        }
        /// <summary>【测试专用】debugOfflineForce 置位，下一帧在主线程里真的弹一次离线面板。</summary>
        private int _forceIdlePopupMinutes;
        /// <summary>
        /// 生命/文明逐项配置的同步请求：命令线程只置位，真正的探测与比对在 Update 的主线程里做
        /// （Probe.GardenTypes → EvolutionTypes → Resources.FindObjectsOfTypeAll 只能主线程调用）。
        /// </summary>
        private bool _gardenSyncPending;
        /// <summary>
        /// 每帧主循环。
        /// 与原 Plugin.cs:143-233 的差异：
        ///   - 删除全部热键处理与自动诊断 / 自动存档对比；
        ///   - 命令出队提前到时间基准判断之前（dt 为 0 时也必须能响应命令）；
        ///   - 自动点击的节流算法逐字保留。
        /// </summary>
        /// <summary>
        /// 罗吉特看门狗：Beyond 里罗吉特存在 stat_doober.owned 上，出现过被写成
        /// 负数天文量级（真机：-7.1e163）导致界面显示错乱的情况。这里每 5 秒巡检一次，
        /// 一旦发现无效值就回滚到上一个正常值（没有则置 0）并记日志，避免坏值越滚越大。
        /// </summary>
        /// <summary>
        /// 把一行写进持久化诊断文件（%APPDATA%\CtsStudio\badlogits.log）。
        /// 不能只写 BepInEx 日志：那本日志会在游戏重启时被清空，坏值现场就丢了。
        /// </summary>
        private static void AppendDiagnosticFile(string line)        {
            try {
                string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CtsStudio");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "badlogits.log"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + Environment.NewLine);
            }
            catch {
            }
        }
        /// <summary>
        /// 把 stat_doober 的镜像字段校正到同一个值（owned / ownedDouble / OwnedInt）。
        /// 真机证据：坏值现场 OwnedInt = -2147483648（int.MinValue），是整数溢出后的残留。
        /// BigDouble 这类复杂类型不碰，交给游戏自己按 owned 重算。
        /// </summary>
        private static void RepairDooberFields(double value)        {
            Type itemType = FindType("ItemInfo");
            if (itemType == null) return;
            MethodInfo find = null;
            try {
                find = itemType.GetMethod("FindItem", BindingFlags.Public | BindingFlags.Static, null, new[] {
                    typeof(string) }
                , null);
            }
            catch {
            }
            if (find == null) return;
            object item = null;
            try {
                item = find.Invoke(null, new object[] {
                    "stat_doober" }
                );
            }
            catch {
            }
            if (item == null) return;
            Type t = item.GetType();
            int intVal = value >= int.MaxValue ? int.MaxValue : (value <= 0 ? 0 : (int)value);
            SetFieldIfPresent(t, item, "owned", value);
            SetFieldIfPresent(t, item, "ownedDouble", value);
            SetFieldIfPresent(t, item, "OwnedInt", intVal);
        }
        private static void SetFieldIfPresent(Type t, object obj, string name, object value)        {
            try {
                FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return;
                if (f.FieldType == typeof(int)) f.SetValue(obj, Convert.ToInt32(value));
                else if (f.FieldType == typeof(double)) f.SetValue(obj, Convert.ToDouble(value));
                else if (f.FieldType == typeof(float)) f.SetValue(obj, (float)Convert.ToDouble(value));
                // 其它类型（BigDouble 等）不动
            }
            catch {
            }
        }
        private void GuardLogits(float dt)        {
            // 【默认关闭】真机对照：插件停用时罗吉特完全正常，启用就出现负数坏值；
            // 而 stat_doober 有 owned / ownedDouble / OwnedInt / BigOwned 多处镜像，
            // 很可能 owned 的读取会触发一次同步换算，在巨量数值下把 int 镜像写爆。
            // 既然它只用于展示，默认完全不读；需要时把 ReadLogitsEnabled 设为 true。
            if (!ReadLogitsEnabled) return;
            _logitsGuardTimer += dt;
            if (_logitsGuardTimer < 5f) return;
            _logitsGuardTimer = 0f;
            // 变动日记：每 30 秒记一行当前值（正常值也记），用于事后看「什么时候开始不对劲」，
            // 因为看门狗只在负数/NaN/Inf 时才会动作，光是"数值离谱"它不会触发。
            _logitsJournalTimer += 5f;
            if (_logitsJournalTimer >= 30f) {
                _logitsJournalTimer = 0f;
                double cur;
                try {
                    cur = ReadLogits();
                }
                catch {
                    cur = double.NaN;
                }
                AppendDiagnosticFile("journal  sim=" + (_simType ?? "?") +
                " logits=" + cur.ToString("R", System.Globalization.CultureInfo.InvariantCulture) +
                " uptime=" + Time.realtimeSinceStartup.ToString("0"));
            }
            double v;
            try {
                v = ReadLogits();
            }
            catch {
                return;
            }
            bool bad = double.IsNaN(v) || double.IsInfinity(v) || v < 0;
            if (!bad) {
                if (v > 0) _lastGoodLogits = v;
                return;
            }
            // 【坏值现场】只在真正出问题时打一次，用来判断是「游戏自己写坏」还是「我们读错字段」：
            // 罗吉特很可能是 BigDouble（尾数+指数）存储，而 stat_doober.owned 是 double 镜像，
            // 两次坏值都是随机尾数的负数，符合「按错误类型读写二进制位」的特征。
            try {
                Log.LogWarning("[CTS Agent] 罗吉特坏值现场 · 场景=" + (_simType ?? "?") +
                " · 运行 " + Time.realtimeSinceStartup.ToString("0") + " 秒" +
                " · 坏值=" + v.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                Log.LogWarning("[CTS Agent] stat_doober 字段：" + Probe.Fields("stat_doober"));
            }
            catch (Exception e) {
                Log.LogWarning("[CTS Agent] 坏值现场采集失败：" + e.Message);
            }
            // 同一份现场写进持久化文件，游戏重启也不会丢
            AppendDiagnosticFile("BADVALUE sim=" + (_simType ?? "?") +
            " uptime=" + Time.realtimeSinceStartup.ToString("0") +
            " bad=" + v.ToString("R", System.Globalization.CultureInfo.InvariantCulture) +
            " lastGood=" + _lastGoodLogits.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            try {
                AppendDiagnosticFile("BADVALUE stat_doober: " + Probe.Fields("stat_doober"));
            }
            catch {
            }
            double fix = _lastGoodLogits > 0 ? _lastGoodLogits : 0;
            // 默认只诊断不写回：真机显示修复后 5 秒内会再次变坏且数值放大，
            // 高度怀疑「我们写 owned、游戏按 OwnedInt(int.MinValue) 反算回来」的回写循环。
            // 想恢复写回行为：把 GuardLogitsWriteBack 设为 true。
            if (!GuardLogitsWriteBack) {
                if (!_guardSuppressLogged) {
                    _guardSuppressLogged = true;
                    AppendDiagnosticFile("guard 只记录不写回（若需写回请启用 GuardLogitsWriteBack）");
                }
                return;
            }
            // 【四个字段一起校正】stat_doober 有 owned / ownedDouble / OwnedInt 等多处镜像，
            // 只写 owned 会让 OwnedInt 停留在 int.MinValue（溢出残留），界面仍可能显示乱码。
            try {
                RepairDooberFields(fix);
            }
            catch (Exception e) {
                Log.LogWarning("[CTS Agent] 修正 stat_doober 其余字段失败：" + e.Message);
            }
            try {
                AdjustLogits("set " + fix.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                Log.LogWarning("[CTS Agent] 罗吉特异常（" + v.ToString("R", System.Globalization.CultureInfo.InvariantCulture) +
                "），已回滚到 " + fix.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (Exception e) {
                Log.LogWarning("[CTS Agent] 罗吉特回滚失败：" + e.Message);
            }
        }
        /// <summary>是否允许看门狗写回修复值。默认关闭（先确认是不是我们把它放大的）。</summary>
        internal static bool GuardLogitsWriteBack = false;
        /// <summary>是否允许读取罗吉特（stat_doober.owned）。默认关闭，见 GuardLogits 注释。</summary>
        internal static bool ReadLogitsEnabled = false;
        private bool _guardSuppressLogged;
        private string _startProbeBanks;
        private float _logitsGuardTimer;
        private float _logitsJournalTimer;
        private double _lastGoodLogits = -1;
        private void Update()        {
            // ---- 时间基准（移植自原 Plugin.cs:164-172）----
            float dt = Time.unscaledDeltaTime;
            if (dt <= 0f) {
                dt = Time.deltaTime;
            }
            // ★ 桌面程序的命令必须先于一切时间判断被取出执行：
            //   即使 dt 为 0（暂停 / timeScale=0 / 首帧），也要能 start/stop/单次点击。
            DrainAgentCommands();
            if (_forceIdlePopupMinutes > 0) {
                int forceMinutes = _forceIdlePopupMinutes;
                _forceIdlePopupMinutes = 0;
                Log.LogInfo("[CTS Agent] 【测试】" + AutoReward.ForceIdlePopup(forceMinutes));
            }
            // ★ 逐项配置同步同样只在这里做：命令线程只置位 _gardenSyncPending，
            //   探测走 Probe.GardenTypes → Resources.FindObjectsOfTypeAll，必须主线程。
            if (_gardenSyncPending) {
                _gardenSyncPending = false;
                RunGardenSyncNow();
            }
            if (dt <= 0f) {
                return;
            }
            _cacheAge += dt;
            _readyCacheAge += dt;
            // ---- 速率统计（移植自原 Plugin.cs:193-200）----
            _rateWindow += dt;
            if (_rateWindow >= 1f) {
                _lastRate = _rateCount;
                _rateCount = 0;
                _rateWindow = 0f;
            }
            // ---- bank 采样（移植自原 Plugin.cs:202-208，低频，供状态回报）----
            // 采样「本次将要点击的目标」对应的槽位；收益确认在 DoTap 里单独做全槽位采样。
            _bankTimer += dt;
            if (_bankTimer >= 0.5f) {
                _bankTimer = 0f;
                string cur = CurrentTapTarget();
                _bankLog10Text = FormatLog10(ReadBankSlotLog10(BankSlotOfTarget(cur)));
                _bankLog10Map = BuildBankLog10Map();
                _banksText = BuildBanks();
                // 罗吉特读的是静态方法（无存档、无写入），但同样只在采样块里读，不每帧读。
                try {
                    GuardLogits(0.5f);
                }
                catch {
                }
                try {
                    AutomationGate.SimIsBeyond = (_simType == "beyond");
                }
                catch {
                }
                // 重启检测放在这里（每 0.5 秒），不依赖 AutoReboot.Tick —— 后者在
                // 「本周期已完成一次重启」后会提前 return，检测会失效（真机：首次正常、之后每次都提前买）。
                try {
                    if (_autoReboot != null) _autoReboot.PollRebootForGate();
                }
                catch {
                }
                // 重启后等「新宇宙真的开始」：以银行存款发生变化为判据（比固定秒数可靠，
                // 能覆盖停在「开始模拟」界面那段时间）。开始后放行，其余模块才会恢复。
                try {
                    if (AutomationGate.AwaitingStart) {
                        string probe = BuildBanks();
                        if (_startProbeBanks == null) _startProbeBanks = probe;
                        else if (probe != _startProbeBanks) {
                            AutomationGate.ConfirmStart();
                            _startProbeBanks = null;
                        }
                    }
                    else {
                        _startProbeBanks = null;
                    }
                }
                catch {
                }
                // 本块每 0.5 秒执行一次，传 0.5 而不是帧间隔 dt
                double logits = ReadLogits();
                _logitsValue = (double.IsNaN(logits) || double.IsInfinity(logits)) ? 0d : logits;
            }
            // ---- 当前仿真类型采样（决定哪些货币「有效」）----
            // 0.5 秒一次足够：仿真切换是玩家主动操作，不是每帧变化。
            _simTimer += dt;
            if (_simTimer >= 0.5f) {
                _simTimer = 0f;
                _simType = _simTypeOverride ?? ReadSimType();
                CurrencyTable.SetSimHint(_simType);
                UpdateSimGuard();
            }
            // ---- 状态快照发布（后台管道线程读它）----
            _statusTimer += dt;
            if (_statusDirty || _statusTimer >= 0.25f) {
                PublishStatus();
            }
            // ---- 配置延迟落盘 ----
            if (_configDirty) {
                _configTimer += dt;
                if (_configTimer >= ConfigFlushSeconds) {
                    FlushConfig();
                }
            }
            // ---- 自动领奖励（独立于自动点击，两者可同时开）----
            // 状态刷新始终进行：前端要能看到通行证/达尔文/机器人状态，即使功能全关。
            if (_autoReward != null) {
                if (_autoReward.AnyEnabled) {
                    _autoReward.Tick(dt);
                }
                else {
                    _autoReward.TickStatusOnly(dt);
                }
            }
            // ---- 自动购买（进化/技术、生命/文明）----
            if (_autoBuy != null && _autoBuy.AnyEnabled) {
                _autoBuy.Tick(dt);
            }
            // ---- 自动重启（现实引擎）----
            // 关闭时 Tick 只刷新读数（前端要看到就绪进度），动作只在 Enabled 且非 DryRun 时发生。
            // 全部在主线程执行：不新开线程，也不缓存会随场景销毁的 Unity 对象。
            if (_autoReboot != null) {
                _autoReboot.Tick(dt);
            }
            // ---- 预测矩阵（自动研究 + 满级自动升级）----
            // 只负责把游戏自己的 TuningAutomation_PredictionMatrix 挂到常驻对象上并打开开关，
            // 具体「按推荐切目标 / 满了升级 / 领 Holder」的判据全在游戏里跑。
            if (_autoPredict != null) {
                _autoPredict.Tick(dt);
            }
            // ---- 活动推图（第 8 个函数）----
            // 决策节流在 AutoEventPush 内部（0.5 秒一次），这里只负责每帧把当前采样灌进去；
            // 全部在主线程执行，且每次决策都重建快照，不跨场景持有游戏对象引用。
            if (_autoEventPush != null) {
                SyncAutoEventPushContext();
                _autoEventPush.Tick(dt);
            }
            // ---- 自动点击（节流算法逐字移植自原 Plugin.cs:210-232）----
            if (!_running) {
                return;
            }
            float cps = Mathf.Clamp(_rate, MinCps, MaxCps);
            float interval = 1f / cps;
            _tapTimer += dt;
            if (_tapTimer < interval) {
                return;
            }
            // 用减法保留节拍精度；若因卡顿积压过多则直接丢弃，避免爆发式连点
            _tapTimer -= interval;
            if (_tapTimer > interval * 3f) {
                _tapTimer = 0f;
            }
            DoTap(false);
        }
        private void OnDestroy()        {
            try {
                StopAllFunctions("插件销毁");
            }
            catch {
            }
            FlushConfig();
            StopServer();
            UnhookLogBridge();
        }
        private void OnApplicationQuit()        {
            // 游戏退出前必须先停掉所有自动化：自动购买/推图如果正在调用游戏方法，
            // 关闭过程中会卡住（真机现象：退出时卡死）。顺序：先停功能，再停管道，最后刷配置。
            StopAllFunctions("游戏即将退出");
            FlushConfig();
            StopServer();
            UnhookLogBridge();
        }
        /// <summary>
        /// 把全部功能一次性关掉（宿主关闭、游戏退出、或宿主主动发 stopAllFunctions 时调用）。
        /// 返回实际被关掉的功能数。异常逐个吞掉：退出路径上宁可漏一个也不能抛。
        /// </summary>
        private int StopAllFunctions(string reason)        {
            string[] ids = {
                FunctionAutoTap, FunctionAutoReward, FunctionAutoNanobot, FunctionAutoBuyUpgrade,
                FunctionAutoBuyGarden, FunctionAutoReboot, FunctionAutoPredict, FunctionAutoEventPush,
            }
            ;
            int stopped = 0;
            for (int i = 0;
            i < ids.Length;
            i++) {
                try {
                    if (ApplyFunctionSwitch(ids[i], false) == null) stopped++;
                }
                catch (Exception e) {
                    Log.LogWarning("[CTS Agent] 关闭功能 " + ids[i] + " 失败：" + e.Message);
                }
            }
            try {
                FlushConfig();
            }
            catch {
            }
            if (stopped > 0) Log.LogInfo("[CTS Agent] 已关闭全部自动化功能（" + reason + "）：" + stopped + " 项");
            return stopped;
        }
        /// <summary>
        /// 注销日志桥。BepInEx 的监听器集合是静态的，不注销会在插件重载后留下野引用。
        /// </summary>
        private void UnhookLogBridge()        {
            var bridge = _logBridge;
            _logBridge = null;
            if (bridge == null) {
                return;
            }
            try {
                BepInEx.Logging.Logger.Listeners.Remove(bridge);
            }
            catch (Exception e) {
                Log.LogWarning($"[CTS Agent] 注销日志桥时出错（忽略）: {e.Message}");
            }
        }
        private void StopServer()        {
            var server = _server;
            _server = null;
            if (server == null) {
                return;
            }
            try {
                server.Stop();
            }
            catch (Exception e) {
                Log.LogWarning($"[CTS Agent] 关闭管道服务端时出错（忽略）: {e.Message}");
            }
        }
    }
}
