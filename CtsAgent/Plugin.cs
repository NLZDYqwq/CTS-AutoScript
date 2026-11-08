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
    public class CtsAgentPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "local.cts.agent";
        public const string PluginName = "CTS AutoScript";
        public const string PluginVersion = "1.3.2";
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
        // ================= 桌面程序命令执行（全部在主线程） =================
        /// <summary>
        /// 从线程安全队列取出桌面程序的命令并在主线程执行。
        /// 每帧最多处理 <see cref="MaxCommandsPerFrame"/> 条，避免刷命令卡住渲染。
        /// </summary>
        private void DrainAgentCommands()        {
            var server = _server;
            if (server == null) {
                return;
            }
            for (int i = 0;
            i < MaxCommandsPerFrame;
            i++) {
                AgentCommand cmd;
                if (!server.TryDequeue(out cmd)) {
                    return;
                }
                try {
                    ExecuteCommand(cmd);
                }
                catch (Exception e) {
                    cmd.Error = e.GetType().Name + ": " + e.Message;
                    Log.LogError($"[CTS Agent] 执行命令 {cmd.Cmd} 异常: {e}");
                }
                finally {
                    // 先把最新状态发布出去，再唤醒等待响应的后台线程：
                    // 「先 volatile 写状态、后 volatile 写完成标志」保证客户端读到的是新状态。
                    PublishStatus();
                    cmd.Complete();
                }
            }
        }
        private const int MaxCommandsPerFrame = 16;
        /// <summary>在主线程执行一条命令。注意：本方法全程只碰 Unity 主线程可碰的对象。</summary>
        private void ExecuteCommand(AgentCommand cmd)        {
            switch (cmd.Cmd) {
                case "start": _running = true;
                FlushConfig();
                _statusDirty = true;
                Log.LogInfo("[CTS Agent] 桌面程序：启动自动点击");
                break;
                case "stop": _running = false;
                FlushConfig();
                _statusDirty = true;
                Log.LogInfo("[CTS Agent] 桌面程序：停止自动点击");
                break;
                case "singleTap": DoTap(true);
                _statusDirty = true;
                break;
                case "setRate": {
                    double value;
                    if (!cmd.TryGetDouble(out value)) {
                        cmd.Error = "setRate 缺少合法的数值字段 value";
                        break;
                    }
                    _rate = Mathf.Clamp((float)value, MinCps, MaxCps);
                    MarkConfigDirty();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：速率调整为 {_rate:0.##}/s");
                }
                break;
                case "setRespectLimit": {
                    bool value;
                    if (!cmd.TryGetBool(out value)) {
                        cmd.Error = "setRespectLimit 缺少合法的布尔字段 value";
                        break;
                    }
                    _respectLimit = value;
                    MarkConfigDirty();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：遵守游戏限流 = {value}");
                }
                break;
                case "setTapTargets": case "setTapTarget": {
                    // 用户手选「要点击哪些货币」（逗号分隔，取值 evo/idea/sci/dino）。
                    // 与「当前模拟适用哪些货币」取交集：选了当前模拟没有的币种会被自动忽略，
                    // 所以切场景不需要用户重新选。空串 = 不限制（点全部适用货币）。
                    string norm = NormalizeTapTargets(cmd.Value);
                    if ((cmd.Value ?? "").Trim().Length > 0 && norm.Length == 0) {
                        cmd.Error = "setTapTargets 取值非法: " + cmd.Value + "（可用 evo/idea/sci/dino，逗号分隔）";
                        break;
                    }
                    if (_cfgTapTargets != null) _cfgTapTargets.Value = norm;
                    MarkConfigDirty();
                    _statusDirty = true;
                    cmd.Data = "点击货币 = " + (norm.Length == 0 ? "全部适用" : norm);
                    Log.LogInfo("[CTS Agent] 桌面程序：点击货币 = " +
                    (norm.Length == 0 ? "全部适用" : norm) +
                    "（当前生效：" + EffectiveTapTargets() + "）");
                }
                break;
                case "setTapProgressBar": {
                    bool v;
                    if (!cmd.TryGetBool(out v)) {
                        cmd.Error = "setTapProgressBar 缺少布尔字段 value";
                        break;
                    }
                    if (_cfgTapProgressBar != null) _cfgTapProgressBar.Value = v;
                    MarkConfigDirty();
                    _statusDirty = true;
                    cmd.Data = "自动点进度条 = " + (v ? "开" : "关");
                    Log.LogInfo("[CTS Agent] 桌面程序：自动点进度条 = " + (v ? "开" : "关"));
                }
                break;
                case "status": case "refreshStatus": _statusDirty = true;
                break;
                case "ping": break;
                case "setAutoBoost": case "setAutoNanobot": case "setAutoOffline": {
                    var mode = ParseAutoMode(cmd.Value);
                    if (cmd.Value != null && mode == AutoMode.Off && !string.Equals(cmd.Value.Trim(), "off", StringComparison.OrdinalIgnoreCase) && cmd.Value.Trim() != "0") {
                        cmd.Error = cmd.Cmd + " 的取值非法: " + cmd.Value + "（可用 off/1/2/3/4）";
                        break;
                    }
                    if (cmd.Cmd == "setAutoBoost") _cfgAutoBoost.Value = ModeToText(mode);
                    else if (cmd.Cmd == "setAutoNanobot") _cfgAutoNanobot.Value = ModeToText(mode);
                    else _cfgAutoOffline.Value = ModeToText(mode);
                    MarkConfigDirty();
                    // 落盘：重启后保留用户选的模式
                    ApplyAutoRewardConfig();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：{cmd.Cmd} = {mode}");
                }
                break;
                case "setAutoDryRun": {
                    bool v;
                    if (!cmd.TryGetBool(out v)) {
                        cmd.Error = "setAutoDryRun 缺少布尔字段 value";
                        break;
                    }
                    _cfgAutoDryRun.Value = v;
                    ApplyAutoRewardConfig();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：干跑模式 = {v}");
                }
                break;
                case "setRebootAutoBuy": {
                    bool v;
                    // 契约：接受 1 / true / on 与 0 / false / off（TryGetBool 只认前两种写法，这里补 on/off）。
                    string raw = (cmd.Value ?? "").Trim().ToLowerInvariant();
                    if (raw == "on") v = true;
                    else if (raw == "off") v = false;
                    else if (!cmd.TryGetBool(out v)) {
                        cmd.Error = "setRebootAutoBuy 缺少数值字段 value（1/true/on 或 0/false/off）";
                        break;
                    }
                    _cfgRebootAutoBuy.Value = v;
                    ApplyAutoRebootConfig();
                    MarkConfigDirty();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：重启后自动买现实升级 = {v}");
                }
                break;
                case "setRealityBuyMode": {
                    // 现实升级购买模式（独立命令，不进 setFunction 表）。
                    if (string.IsNullOrEmpty(cmd.Value)) {
                        cmd.Error = "setRealityBuyMode 缺少字段 value（auto / priority / cost）";
                        break;
                    }
                    string raw = cmd.Value.Trim().ToLowerInvariant();
                    if (raw != "auto" && raw != "priority" && raw != "cost") {
                        cmd.Error = "setRealityBuyMode 的取值非法: " + cmd.Value + "（可用 auto / priority / cost）";
                        break;
                    }
                    _cfgRealityBuyMode.Value = raw;
                    ApplyAutoRebootConfig();
                    MarkConfigDirty();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：现实升级购买模式 = {raw}");
                }
                break;
                case "debugReality": {
                    // 只读诊断：现实升级购买模式 / 优先表来源 / 上一轮买了什么 / 是否降价兜底。
                    if (_autoReboot == null) {
                        cmd.Error = "自动重启未初始化";
                        break;
                    }
                    Log.LogInfo("[CTS Agent] " + _autoReboot.Diagnose());
                    _statusDirty = true;
                }
                break;
                case "setRebootMode": {
                    if (string.IsNullOrEmpty(cmd.Value)) {
                        cmd.Error = "setRebootMode 缺少字段 value（auto / time / fills）";
                        break;
                    }
                    string raw = cmd.Value.Trim().ToLowerInvariant();
                    if (raw != "auto" && raw != "time" && raw != "fills") {
                        cmd.Error = "setRebootMode 的取值非法: " + cmd.Value + "（可用 auto / time / fills）";
                        break;
                    }
                    _cfgRebootMode.Value = raw;
                    ApplyAutoRebootConfig();
                    MarkConfigDirty();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：自动重启触发模式 = {raw}");
                }
                break;
                case "setRebootTime": {
                    double v;
                    if (!cmd.TryGetDouble(out v)) {
                        cmd.Error = "setRebootTime 缺少数值字段 value（整数分钟）";
                        break;
                    }
                    _cfgRebootTimeMinutes.Value = Mathf.Max(0, (int)Math.Round(v));
                    ApplyAutoRebootConfig();
                    MarkConfigDirty();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：时间模式 = {_cfgRebootTimeMinutes.Value} 分钟");
                }
                break;
                case "setRebootFillsTarget": {
                    double v;
                    if (!cmd.TryGetDouble(out v)) {
                        cmd.Error = "setRebootFillsTarget 缺少数值字段 value（整数，0 = 跟随游戏）";
                        break;
                    }
                    _cfgRebootFillsTarget.Value = Mathf.Max(0, (int)Math.Round(v));
                    ApplyAutoRebootConfig();
                    MarkConfigDirty();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：填充模式目标 = {_cfgRebootFillsTarget.Value}");
                }
                break;
                case "setPredictAuto": {
                    bool v;
                    // 契约：接受 1 / true / on 与 0 / false / off（TryGetBool 只认前两种写法，这里补 on/off）。
                    string raw = (cmd.Value ?? "").Trim().ToLowerInvariant();
                    if (raw == "on") v = true;
                    else if (raw == "off") v = false;
                    else if (!cmd.TryGetBool(out v)) {
                        cmd.Error = "setPredictAuto 缺少数值字段 value（1/true/on 或 0/false/off）";
                        break;
                    }
                    _cfgPredictEnabled.Value = v;
                    ApplyAutoPredictConfig();
                    MarkConfigDirty();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：预测矩阵 = {(v ? "开" : "关")}");
                }
                break;
                case "setDarwinFloor": {
                    double v;
                    if (!cmd.TryGetDouble(out v)) {
                        cmd.Error = "setDarwinFloor 缺少数值字段 value";
                        break;
                    }
                    _cfgDarwinFloor.Value = Mathf.Max(0, (int)v);
                    ApplyAutoRewardConfig();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：达尔文护栏 = {_cfgDarwinFloor.Value}");
                }
                break;
                case "setBoostFillUp": {
                    bool v;
                    if (!cmd.TryGetBool(out v)) {
                        cmd.Error = "setBoostFillUp 缺少布尔字段 value";
                        break;
                    }
                    _cfgBoostFillUp.Value = v;
                    ApplyAutoRewardConfig();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：加速续满 = {v}");
                }
                break;
                case "setFunction": {
                    string id = ResolveFunctionId(cmd);
                    if (id == null) {
                        cmd.Error = "setFunction 缺少函数 id（可用 id/on 字段，或 value=\"<id>\"）";
                        break;
                    }
                    bool? on = ResolveFunctionOn(cmd);
                    if (on == null) {
                        cmd.Error = "setFunction 缺少布尔字段 on";
                        break;
                    }
                    string err = ApplyFunctionSwitch(id, on.Value);
                    if (err != null) {
                        cmd.Error = err;
                        break;
                    }
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：函数 {id} = {on.Value}");
                }
                break;
                case "runFunction": {
                    string id = ResolveFunctionId(cmd);
                    if (id == null) {
                        cmd.Error = "runFunction 缺少函数 id（可用 id 字段，或 value=\"<id>\"）";
                        break;
                    }
                    string err = RunFunctionOnce(id);
                    if (err != null) {
                        cmd.Error = err;
                        break;
                    }
                    _statusDirty = true;
                }
                break;
                case "setNanobotRecharge": {
                    if (cmd.Value == null) {
                        cmd.Error = "setNanobotRecharge 缺少字段 value";
                        break;
                    }
                    string raw = cmd.Value.Trim().ToLowerInvariant();
                    if (raw != "wait" && raw != "pass" && raw != "darwin" && raw != "auto") {
                        cmd.Error = "setNanobotRecharge 的取值非法: " + cmd.Value + "（可用 wait/pass/darwin/auto）";
                        break;
                    }
                    _cfgNanobotRecharge.Value = raw;
                    ApplyAutoRewardConfig();
                    _statusDirty = true;
                    Log.LogInfo("[CTS Agent] 桌面程序：机器人充值策略 = " + raw);
                }
                break;
                case "setAutoUpgrade": {
                    bool v;
                    if (!cmd.TryGetBool(out v)) {
                        cmd.Error = "setAutoUpgrade 缺少布尔字段 value";
                        break;
                    }
                    _cfgBuyUpgrade.Value = v;
                    ApplyAutoBuyConfig();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：自动购买升级 = {v}");
                }
                break;
                case "setAutoGarden": {
                    bool v;
                    if (!cmd.TryGetBool(out v)) {
                        cmd.Error = "setAutoGarden 缺少布尔字段 value";
                        break;
                    }
                    _cfgBuyGarden.Value = v;
                    ApplyAutoBuyConfig();
                    // 开启时立刻比对一次研究树，新条目不必再等前端「应用配置」。
                    if (v) QueueGardenSync();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：自动购买生命/文明 = {v}");
                }
                break;
                case "setGardenAmount": {
                    double v;
                    if (!cmd.TryGetDouble(out v)) {
                        cmd.Error = "setGardenAmount 缺少数值字段 value";
                        break;
                    }
                    _cfgGardenAmount.Value = Mathf.Max(0, (int)v);
                    ApplyAutoBuyConfig();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：生命/文明默认购买数量 = {_cfgGardenAmount.Value}");
                }
                break;
                case "setGardenInterval": {
                    double v;
                    if (!cmd.TryGetDouble(out v)) {
                        cmd.Error = "setGardenInterval 缺少数值字段 value";
                        break;
                    }
                    _cfgGardenInterval.Value = Mathf.Clamp((float)v, 0.2f, 60f);
                    ApplyAutoBuyConfig();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：生命/文明购买间隔 = {_cfgGardenInterval.Value}s");
                }
                break;
                case "setGardenAutoOrder": {
                    bool on = cmd.Value != null && (cmd.Value == "1" || string.Equals(cmd.Value, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(cmd.Value, "on", StringComparison.OrdinalIgnoreCase));
                    _cfgGardenOrderMode.Value = on ? "cost" : "manual";
                    _cfgGardenAutoOrder.Value = on;
                    ApplyAutoBuyConfig();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：生命/文明购买顺序 = {_autoBuy.OrderMode}");
                }
                break;
                case "setGardenOrderMode": {
                    string raw = (cmd.Value ?? "").Trim().ToLowerInvariant();
                    string mode;
                    if (raw == "cost") mode = "cost";
                    else if (raw == "efficiency" || raw == "eff") mode = "efficiency";
                    else if (raw == "manual" || raw == "order" || raw == "") mode = "manual";
                    else if (raw == "1" || raw == "true" || raw == "on") mode = "cost";
                    else if (raw == "0" || raw == "false" || raw == "off") mode = "manual";
                    else {
                        cmd.Error = "setGardenOrderMode 只接受 manual / cost / efficiency";
                        break;
                    }
                    _cfgGardenOrderMode.Value = mode;
                    _cfgGardenAutoOrder.Value = mode != "manual";
                    ApplyAutoBuyConfig();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：生命/文明购买顺序 = {mode}");
                }
                break;
                case "setUpgradeInterval": {
                    double v;
                    if (!cmd.TryGetDouble(out v)) {
                        cmd.Error = "setUpgradeInterval 缺少数值字段 value";
                        break;
                    }
                    _cfgUpgradeInterval.Value = Mathf.Clamp((float)v, 0.2f, 60f);
                    ApplyAutoBuyConfig();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：升级扫描间隔 = {_cfgUpgradeInterval.Value}s");
                }
                break;
                case "setGardenPush": {
                    bool on;
                    if (!cmd.TryGetBool(out on)) {
                        cmd.Error = "setGardenPush 缺少布尔字段 value（true / false）";
                        break;
                    }
                    _cfgGardenPush.Value = on;
                    ApplyAutoBuyConfig();
                    MarkConfigDirty();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：推图模式 = {(on ? "开" : "关")}");
                }
                break;
                case "setGardenConfig": {
                    if (cmd.Value == null) {
                        cmd.Error = "setGardenConfig 缺少字段 value";
                        break;
                    }
                    _cfgGardenJson.Value = cmd.Value;
                    ApplyAutoBuyConfig();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：生命/文明逐项配置已更新（{_autoBuy.GardenConfig.Count} 项）");
                }
                break;
                case "setGardenSyncAuto": {
                    // 接受 true / on / 1 与 false / off / 0（契约原文，TryGetBool 只认 true/false/1/0）
                    bool on;
                    string raw = cmd.Value == null ? "" : cmd.Value.Trim();
                    if (string.Equals(raw, "on", StringComparison.OrdinalIgnoreCase)) cmd.Value = "true";
                    else if (string.Equals(raw, "off", StringComparison.OrdinalIgnoreCase)) cmd.Value = "false";
                    if (!cmd.TryGetBool(out on)) {
                        cmd.Error = "setGardenSyncAuto 的取值非法：" + (raw.Length == 0 ? "（空）" : raw) +
                        "（可用 true/on/1 或 false/off/0）";
                        break;
                    }
                    if (_cfgGardenSyncAuto != null) _cfgGardenSyncAuto.Value = on;
                    ApplyAutoBuyConfig();
                    // 刚打开时立刻同步一次，前端下一次 status 轮询就能看到结果。
                    if (on) QueueGardenSync();
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：逐项配置自动同步 = {(on ? "开" : "关")}");
                }
                break;
                case "syncGardenList": {
                    // 契约：只排队，实际执行在 Update 主线程；结果由下一次 status 轮询读取。
                    if (_autoBuy == null) {
                        cmd.Error = "自动购买模块尚未就绪，无法同步逐项配置";
                        break;
                    }
                    QueueGardenSync();
                    cmd.Data = "已排队";
                    _statusDirty = true;
                }
                break;
                case "debugDumpItems": {
                    // 【测试专用】把全表条目导出成文本，供人工核对「进化 / 技术」与「生命 / 文明」的归属。
                    try {
                        string path = System.IO.Path.Combine(
                        System.IO.Directory.GetCurrentDirectory(), "CtsAgent-items.txt");
                        System.IO.File.WriteAllText(path, AutoBuy.DumpAllItems(),
                        new System.Text.UTF8Encoding(false));
                        Log.LogInfo("[CTS Agent] 条目表已导出：" + path);
                    }
                    catch (Exception e) {
                        cmd.Error = "导出失败: " + e.Message;
                    }
                }
                break;
                case "debugPush": {
                    // 【测试专用】说明推图模式此刻为什么买 / 不买。
                    Log.LogInfo("[CTS Agent] " + _autoBuy.DiagnosePush());
                }
                break;
                case "debugLogits": {
                    // 【测试专用】读写「罗吉特 / Logits」（游戏把它存在 stat_doober.owned 上），改完立即存档。
                    // 用法：value 空 = 查询；"set 719" = 设为 719；"add 500" / "+500" = 加 500。
                    try {
                        Log.LogInfo("[CTS Agent] " + AdjustLogits(cmd.Value));
                    }
                    catch (Exception e) {
                        cmd.Error = "罗吉特读写失败: " + e.Message;
                    }
                }
                break;
                case "debugItem": {
                    // 【测试专用】逐条说明某个条目为什么买 / 不买。
                    if (cmd.Value == null) {
                        cmd.Error = "debugItem 缺少字段 value（逗号分隔的 type）";
                        break;
                    }
                    Log.LogInfo("[CTS Agent] 条目诊断：\n" + AutoBuy.Diagnose(cmd.Value));
                }
                break;
                case "debugFields": {
                    // 【测试专用】反射导出 ItemInfo 的字段 / 属性，用于确认数据驱动的过滤口径。
                    string v = (cmd.Value ?? "").Trim();
                    if (v.StartsWith("@types:", StringComparison.Ordinal)) {
                        Log.LogInfo("[CTS Agent] 类型清单：" + Probe.Types(v.Substring(7)));
                    }
                    else if (v == "@uieval") {
                        Log.LogInfo("[CTS Agent] 进化列表：" + Probe.EvolutionItems());
                    }
                    else if (v.StartsWith("@objs:", StringComparison.Ordinal)) {
                        Log.LogInfo("[CTS Agent] 场景对象：" + Probe.Objects(v.Substring(6)));
                    }
                    else {
                        Log.LogInfo("[CTS Agent] 字段诊断：\n" + Probe.Fields(v));
                    }
                }
                break;
                case "debugClearBoost": {
                    // ⚠ 仅用于自动化测试：真正关掉加速（回到 1 倍收入）。
                    //
                    // ★ 这里必须调游戏自己的 DEBUGResetAll2XBoostTimers(0)：
                    //   minutesLeft 只是**派生值**——UIWatchVideo.UpdateStatus() 每秒用
                    //   `intMinBoost - timeSenceLastDate()` 重算一次并覆盖回去，
                    //   所以直接写 minutesLeft 完全无效（实测踩过：写了 0，界面仍显示「2天3小时」）。
                    //   该方法会把 minBoost / minBoostDino / minBoostEvent 全置 0 并把
                    //   ADBoostButton.isBoosted 置 false，从而 DayCheck() 返回 true →
                    //   timeOut=true → Constants.BOOST_PRODUCTION=0 → PRODUCTION_RATE=1 倍。
                    try {
                        var wv = AutoReward.GetSingletonPublic("UIWatchVideo");
                        if (wv == null) {
                            cmd.Error = "UIWatchVideo 未找到";
                            break;
                        }
                        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                        var resetM = wv.GetType().GetMethod("DEBUGResetAll2XBoostTimers", F);
                        if (resetM == null) {
                            cmd.Error = "DEBUGResetAll2XBoostTimers 未找到";
                            break;
                        }
                        resetM.Invoke(wv, new object[] {
                            0.0 }
                        );
                        // 顺手把 isBoosted 也压一次，避免 FixedUpdate 在本帧内还没跑到。
                        try {
                            var btn = AutoReward.GetSingletonPublic("ADBoostButton");
                            var bf = btn == null ? null : btn.GetType().GetField("isBoosted", F | BindingFlags.Static);
                            if (bf != null) bf.SetValue(null, false);
                        }
                        catch {
                        }
                        _statusDirty = true;
                        string rateText = "?";
                        try {
                            var constT = FindType("Constants");
                            var prF = constT == null ? null : constT.GetField("PRODUCTION_RATE",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                            if (prF != null) rateText = Convert.ToString(prF.GetValue(null), CultureInfo.InvariantCulture);
                        }
                        catch {
                        }
                        Log.LogInfo("[CTS Agent] 【测试】已真正关闭加速（DEBUGResetAll2XBoostTimers(0)）· PRODUCTION_RATE=" + rateText);
                    }
                    catch (Exception e) {
                        cmd.Error = "清空加速失败: " + ((e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message);
                    }
                }
                break;
                case "debugForceBoost": {
                    // ⚠ 仅用于自动化测试：把加速直接打到 OVERDRIVE（= 4 倍收入），
                    // 用来在「有 buff」条件下做实测对比。不是面向用户的功能。
                    // 游戏判定（ADBoostButton.TryGetBoostStatus）：isBoosted && minutesLeft > 960 → OVERDRIVE(×4)，
                    // isBoosted 且未超 960 → BOOST(×2)。BackgroundBoost(overdrive:true) 只加时长、不扣资源。
                    try {
                        var btn = AutoReward.GetSingletonPublic("ADBoostButton");
                        if (btn == null) {
                            cmd.Error = "ADBoostButton 未找到";
                            break;
                        }
                        var wv = AutoReward.GetSingletonPublic("UIWatchVideo");
                        if (wv == null) {
                            cmd.Error = "UIWatchVideo 未找到";
                            break;
                        }
                        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                        var wvT = wv.GetType();
                        var minutesField = wvT.GetField("minutesLeft", F);
                        var timeOutField = wvT.GetField("timeOut", F);
                        var boostM = btn.GetType().GetMethod("BackgroundBoost", F);
                        double ReadLeft() {
                            try {
                                if (minutesField == null) return 0;
                                object v = minutesField.GetValue(wv);
                                return v == null ? 0 : Convert.ToDouble(v, CultureInfo.InvariantCulture);
                            }
                            catch {
                                return 0;
                            }
                        }
                        if (boostM == null) {
                            cmd.Error = "BackgroundBoost 未找到";
                            break;
                        }
                        // ★ 首选游戏自己的 DEBUGResetAll2XBoostTimers(分钟数)：
                        //   它把 minBoost / minBoostDino / minBoostEvent 统一设成指定分钟数，
                        //   DayCheck() 于是返回 false → timeOut=false → isBoosted=true →
                        //   minutesLeft = 设定值 > 960 → BoostStatus=OVERDRIVE → PRODUCTION_RATE=4x。
                        //   比反复按 BackgroundBoost 稳（后者累加路径会把余量停在一个奇怪的值上）。
                        var resetM = wvT.GetMethod("DEBUGResetAll2XBoostTimers", F);
                        int presses = 0;
                        if (resetM != null) {
                            resetM.Invoke(wv, new object[] {
                                BoostInjectMinutes }
                            );
                        }
                        else {
                            for (int i = 0;
                            i < 40;
                            i++) {
                                if (ReadLeft() > 965.0) break;
                                // 已进 OVERDRIVE 区间
                                boostM.Invoke(btn, new object[] {
                                    true }
                                );
                                presses++;
                            }
                        }
                        // ADBoostButton.FixedUpdate 只在 `!watchVideo.timeOut` 时才把 isBoosted 置真。
                        if (timeOutField != null) timeOutField.SetValue(wv, false);
                        double left = ReadLeft();
                        // 顺带把游戏自己判定的 BoostStatus 打出来（NONE / BOOST / OVERDRIVE），
                        // 否则「注入成功但没生效」时无从判断是时长不够还是别的门没过。
                        string statusText = "?";
                        string rateText = "?";
                        try {
                            var bsProp = btn.GetType().GetProperty("BoostStatus", F);
                            if (bsProp != null) statusText = Convert.ToString(bsProp.GetValue(null), CultureInfo.InvariantCulture);
                            var constT = FindType("Constants");
                            var prF = constT == null ? null : constT.GetField("PRODUCTION_RATE",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                            if (prF != null) rateText = Convert.ToString(prF.GetValue(null), CultureInfo.InvariantCulture);
                        }
                        catch {
                        }
                        _statusDirty = true;
                        Log.LogInfo("[CTS Agent] 【测试】已注入加速 · 调用 " + presses + " 次 · 当前余量 " +
                        left.ToString("0", CultureInfo.InvariantCulture) + " 分钟" +
                        " · timeOut=" + (timeOutField == null ? "?" : timeOutField.GetValue(wv).ToString()) +
                        " · BoostStatus=" + statusText +
                        " · PRODUCTION_RATE=" + rateText +
                        (left > 960.0 ? " → 目标 OVERDRIVE(×4)" : " → 不足 960，只会是 BOOST(×2)"));
                    }
                    catch (Exception e) {
                        cmd.Error = "注入加速失败: " + ((e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message);
                    }
                }
                break;
                case "debugOffline": {
                    // 【测试专用】打印离线奖励运行时状态：面板是否开着是「要不要领」的唯一依据。
                    try {
                        var tm = AutoReward.GetSingletonPublic("TimeManager");
                        if (tm == null) {
                            cmd.Error = "TimeManager 未找到";
                            break;
                        }
                        var t = tm.GetType();
                        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                        object view = t.GetField("view", F)?.GetValue(tm);
                        object away = t.GetField("secondAwayFromGame", F)?.GetValue(tm);
                        object tried = t.GetField("timesTried", F)?.GetValue(tm);
                        double sense = 0;
                        var m = t.GetMethod("timeSenceLastDate", F);
                        if (m != null) {
                            try {
                                sense = Convert.ToDouble(m.Invoke(tm, null));
                            }
                            catch {
                            }
                        }
                        Log.LogInfo("[CTS Agent] 离线诊断：面板=" + (view == null ? "无" : view.GetType().Name) +
                        " · secondAway=" + away + " · timesTried=" + tried +
                        " · 距上次计时=" + sense.ToString("0", CultureInfo.InvariantCulture) + " 秒");
                    }
                    catch (Exception e) {
                        cmd.Error = "离线诊断失败: " + (e.InnerException?.Message ?? e.Message);
                    }
                }
                break;
                case "debugOfflineForce": {
                    // 【测试专用】把 idleAway 回拨 N 分钟（默认 5，上限 10）并弹一次真实离线面板。
                    // 只置标志，真正调用放到主线程 Update 里做。
                    int minutes = 5;
                    if (cmd.Value != null) int.TryParse(cmd.Value.Trim(), out minutes);
                    if (minutes < 1) minutes = 1;
                    if (minutes > 10) minutes = 10;
                    _forceIdlePopupMinutes = minutes;
                    Log.LogInfo("[CTS Agent] 【测试】已请求回拨 " + minutes + " 分钟后弹离线面板");
                }
                break;
                case "debugDecide": {
                    // 【测试专用】把 Decide / DecideOffline 在 8 组组合下的结果直接打出来。
                    // 纯函数，不读也不改任何游戏状态，因此结果是确定的、可复现的。
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine("===== 决策矩阵（加速 / 机器人，免费不可用时）=====");
                    foreach (var free in new[] {
                        true, false }
                    ) {
                        foreach (var pass in new[] {
                            true, false }
                        ) {
                            foreach (var m in new[] {
                                AutoMode.FreeOnly, AutoMode.AdOnly, AutoMode.DarwinOnly, AutoMode.PassOnly }
                            ) {
                                var r = AutoReward.Decide(m, free, pass, 1000, true);
                                sb.AppendLine($"  免费={free,-5} 通行证={pass,-5} 模式{(int)m} → {r}");
                            }
                        }
                    }
                    sb.AppendLine("===== 决策矩阵（离线奖励）=====");
                    foreach (var pass in new[] {
                        true, false }
                    ) {
                        foreach (var m in new[] {
                            AutoMode.FreeOnly, AutoMode.AdOnly, AutoMode.DarwinOnly, AutoMode.PassOnly }
                        ) {
                            var r = AutoReward.DecideOffline(m, pass, 1000);
                            sb.AppendLine($"  通行证={pass,-5} 模式{(int)m} → {r}");
                        }
                    }
                    Log.LogInfo(sb.ToString());
                    _statusDirty = true;
                }
                break;
                case "debugForcePass": {
                    // 【测试专用】强制指定「有无通行证」参与决策，不修改任何游戏状态。
                    // value: "true" / "false" / "auto"
                    string v = (cmd.Value ?? "").Trim().ToLowerInvariant();
                    if (v == "auto" || v == "") {
                        _autoReward.DebugForcePass = null;
                    }
                    else if (v == "true" || v == "1") {
                        _autoReward.DebugForcePass = true;
                    }
                    else if (v == "false" || v == "0") {
                        _autoReward.DebugForcePass = false;
                    }
                    else {
                        cmd.Error = "debugForcePass 取值应为 true / false / auto";
                        break;
                    }
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 【测试】通行证判定覆盖 = {v}");
                }
                break;
                case "debugReboot": {
                    // 只读诊断：打印就绪判定各分项、当前现实币、优先表前 8 项、可负担条目数、来源。
                    // 不触发重启、不花钱、不改任何游戏状态。
                    if (_autoReboot == null) {
                        cmd.Error = "自动重启未初始化";
                        break;
                    }
                    string dump = _autoReboot.Diagnose();
                    foreach (string line in (dump ?? "").Split(new char[] {
                        (char)10 }
                    )) {
                        Log.LogInfo("[CTS Agent] " + line);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugCleanup": {
                    // 只读诊断：重启清理链依赖的游戏 API 是否都在 + 当前运行时状态
                    // （timeScale / 常驻面板数 / UI 输入 / 自动存档 / 时光流动标记 / 模拟计时暂停）。
                    // 不清理、不改任何游戏状态。
                    if (_autoReboot == null) {
                        cmd.Error = "自动重启未初始化";
                        break;
                    }
                    // value = "dirty"：伪造「时光流动进行中 + UI 输入被禁 + 悬浮弹窗」的现场；
                    // value = "flux" ：调游戏自己的 RowTimeWarpBoost.FreeClaim() 起一次真的时光流动；
                    // 两者都用于验收重启前后的清理链。留空 = 只读诊断。
                    string mode = (cmd.Value ?? "").Trim().ToLowerInvariant();
                    string dump;
                    if (mode == "dirty") dump = _autoReboot.DirtyForTest();
                    else if (mode == "flux") {
                        _autoReboot.StartTimeFluxForTest();
                        dump = _autoReboot.DiagnoseCleanup();
                    }
                    else dump = _autoReboot.DiagnoseCleanup();
                    foreach (string line in (dump ?? "").Split(new char[] {
                        (char)10 }
                    )) {
                        Log.LogInfo("[CTS Agent] " + line);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugBuyReality": // 手动买一轮现实升级（验证用，不触发重启）。
                Log.LogInfo("[CTS Agent] 自动重启 → " + _autoReboot.BuyRealityNow());
                _statusDirty = true;
                break;
                case "debugPredict": {
                    // 只读诊断：宿主是否就位、组件类型是否找到、目标 / 等级 / 可升级 / 升级数、游戏静态开关态。
                    // 不触发研究、不升级、不改任何游戏状态。
                    if (_autoPredict == null) {
                        cmd.Error = "预测矩阵未初始化";
                        break;
                    }
                    Log.LogInfo("[CTS Agent] " + _autoPredict.Diagnose());
                    _statusDirty = true;
                }
                break;
                case "setEventPush": {
                    // 与 setFunction 等价，只是少打一层 id：value 接受 1/0、true/false、on/off。
                    bool on;
                    // 契约：接受 1 / true / on 与 0 / false / off（TryGetBool 只认前两种写法，这里补 on/off）。
                    string raw = (cmd.Value ?? "").Trim().ToLowerInvariant();
                    if (raw == "on") on = true;
                    else if (raw == "off") on = false;
                    else if (!cmd.TryGetBool(out on)) {
                        cmd.Error = "setEventPush 缺少布尔字段 value（1/true/on 或 0/false/off）";
                        break;
                    }
                    string err = ApplyFunctionSwitch(FunctionAutoEventPush, on);
                    if (err != null) {
                        cmd.Error = err;
                        break;
                    }
                    _statusDirty = true;
                    Log.LogInfo($"[CTS Agent] 桌面程序：活动推图 = {on}");
                }
                break;
                case "stopAllFunctions": {
                    int n = StopAllFunctions("宿主请求停机");
                    Log.LogInfo("[CTS Agent] stopAllFunctions：已关闭 " + n + " 项功能");
                }
                break;
                case "debugEta": {
                    // 只读诊断：把「预计清空用时」的每一层中间量与最终取值来源一次说清，
                    // 用来证明倒计时是否还在多层口径之间跳变。不买、不改任何游戏状态。
                    if (_autoEventPush == null) {
                        cmd.Error = "活动推图未初始化";
                        break;
                    }
                    SyncAutoEventPushContext();
                    foreach (string line in _autoEventPush.DiagnoseEta().Split('\n')) {
                        string t = line.TrimEnd('\r');
                        if (t.Length > 0) Log.LogInfo("[CTS Agent] " + t);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugEventPush": {
                    // 只读诊断：快照口径 + 各槽 bank/income 对数 + goal 前 8 项 + 当前决策 + 预计清空用时。
                    // 不买、不升级、不改任何游戏状态（RunOnce 不在这里调用）。
                    if (_autoEventPush == null) {
                        cmd.Error = "活动推图未初始化";
                        break;
                    }
                    SyncAutoEventPushContext();
                    foreach (string line in _autoEventPush.Diagnose()) {
                        Log.LogInfo("[CTS Agent] " + line);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugEventInventory": {
                    if (_autoEventPush == null) {
                        cmd.Error = "活动推图未初始化";
                        break;
                    }
                    foreach (string line in _autoEventPush.EventInventory()) Log.LogInfo("[CTS Agent] " + line);
                    _statusDirty = true;
                }
                break;
                case "debugListEvents": {
                    // 只读：列出游戏里全部可用活动的 key（= LTEData.LTE_Name），
                    // 供调试页「进入任意活动」填值用。不切场景、不改存档。
                    try {
                        object server = AutoReward.GetSingletonPublic("LteServer");
                        if (server == null) {
                            cmd.Error = "LteServer 未就绪（可能还没进过任何场景）";
                            break;
                        }
                        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                        object mdb = server.GetType().GetField("masterLteData", F)?.GetValue(server);
                        if (mdb == null) {
                            cmd.Error = "masterLteData 为空";
                            break;
                        }
                        var list = mdb.GetType().GetField("lteData", F)?.GetValue(mdb) as System.Collections.IList;
                        if (list == null) {
                            cmd.Error = "lteData 不是列表";
                            break;
                        }
                        var names = new List<string>(list.Count);
                        Log.LogInfo("[CTS Agent] 活动列表：共 " + list.Count + " 个");
                        for (int i = 0;
                        i < list.Count;
                        i++) {
                            object d = list[i];
                            if (d == null) continue;
                            Type dt = d.GetType();
                            string name = (dt.GetField("LTE_Name", F)?.GetValue(d) as string ?? "").Trim();
                            if (name.Length == 0) continue;
                            int cc = 0;
                            try {
                                cc = Convert.ToInt32(dt.GetField("currencyCount", F)?.GetValue(d) ?? 0, CultureInfo.InvariantCulture);
                            }
                            catch {
                            }
                            names.Add(name);
                            Log.LogInfo("[CTS Agent]   " + i + ". " + name + " · 币种 " + cc);
                        }
                        Log.LogInfo("[CTS Agent] 进入方式：debugEnterEventKey <key>（例如 " +
                        (names.Count > 0 ? names[0] : "pollen") + "）");
                    }
                    catch (Exception e) {
                        cmd.Error = "列出活动失败: " + ((e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugEnterEventKey": {
                    // ⚠ 仅用于自动化测试：进入**指定**活动（value = 活动 key，见 debugListEvents）。
                    // 游戏自己的入口：LteServer.ForceEvent(eventKey) 设「下次强制加载哪个活动」，
                    // 再由 LteServer.OnPressedJoin() 存盘 + 切 EventGame 场景。
                    string key = (cmd.Value ?? "").Trim();
                    if (key.Length == 0) {
                        cmd.Error = "缺少活动 key（先用 debugListEvents 查）";
                        break;
                    }
                    try {
                        Type t = FindType("LteServer");
                        if (t == null) {
                            cmd.Error = "找不到 LteServer 类型";
                            break;
                        }
                        MethodInfo force = t.GetMethod("ForceEvent",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                        null, new[] {
                            typeof(string) }
                        , null);
                        if (force == null) {
                            cmd.Error = "LteServer.ForceEvent(string) 缺失";
                            break;
                        }
                        force.Invoke(null, new object[] {
                            key }
                        );
                        // ★ 关键：ForceEvent 只是置标志（forceEventOnce / forcedEventName），
                        //   真正读取它的是 LoadEventParamsImpl()。不调这一步，进场景后加载的仍是
                        //   「当前活动」——实测踩过：ForceEvent("computer") 后进场景仍是 pollen 树。
                        MethodInfo reload = t.GetMethod("ForceReloadEventParams",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        if (reload != null) reload.Invoke(null, null);
                        MethodInfo join = t.GetMethod("OnPressedJoin",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        if (join == null) {
                            cmd.Error = "LteServer.OnPressedJoin 缺失";
                            break;
                        }
                        join.Invoke(null, null);
                        // 读回真实生效的活动 id，避免「命令说成功了、其实还是旧活动」。
                        string applied = "?";
                        try {
                            object server = AutoReward.GetSingletonPublic("LteServer");
                            object lte = server == null ? null : server.GetType() .GetField("lte", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) ?.GetValue(server);
                            var idF = lte == null ? null : lte.GetType().GetField("id",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (idF != null) applied = Convert.ToString(idF.GetValue(lte), CultureInfo.InvariantCulture);
                        }
                        catch {
                        }
                        Log.LogInfo("[CTS Agent] 【测试】已请求进入活动 " + key +
                        "（当前 lte.id=" + applied + "）→ EventGame");
                    }
                    catch (Exception e) {
                        cmd.Error = "进入活动失败: " + ((e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugPushTrace": {
                    // 只读审计：跑一轮真实决策，打印每个候选的预测用时与最终选择。
                    if (_autoEventPush == null) {
                        cmd.Error = "活动推图未初始化";
                        break;
                    }
                    SyncAutoEventPushContext();
                    foreach (string line in _autoEventPush.TraceCandidates()) {
                        Log.LogInfo("[CTS Agent] " + line);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugProf": {
                    // 只读性能探针：逐个字段测「读一遍全表」的耗时排名（value = 采样条数，默认 400）。
                    if (_autoEventPush == null) {
                        cmd.Error = "活动推图未初始化";
                        break;
                    }
                    SyncAutoEventPushContext();
                    foreach (string line in _autoEventPush.ProfReads(cmd.Value)) {
                        Log.LogInfo("[CTS Agent] " + line);
                    }
                }
                break;
                case "debugProgbar": {
                    // 只读诊断：列出所有「进度条型」节点（nodeType=PROGRESS_BAR）的运行状态。
                    // 活动里这类节点（例如 pollen 的蜜蜂）需要点一下才会跑条，跑满给货币；
                    // 这里把 progress / running / 每次结算收益 全部打出来，作为「自动点击 + 算法建模」的口径依据。
                    // 不购买、不改状态。
                    try {
                        Type defsT = FindType("ItemDefs");
                        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                        object defsObj = defsT == null ? null : defsT.GetField("defs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                        Array defs = defsObj as Array;
                        if (defs == null) {
                            cmd.Error = "ItemDefs.defs 读不到";
                            break;
                        }
                        int shown = 0, total = 0;
                        Log.LogInfo("[CTS Agent] 进度条节点诊断：全表 " + defs.Length + " 项");
                        for (int i = 0;
                        i < defs.Length;
                        i++) {
                            object it = defs.GetValue(i);
                            if (it == null) continue;
                            Type t = it.GetType();
                            object nt = t.GetField("nodeType", F)?.GetValue(it);
                            if (nt == null || !string.Equals(nt.ToString(), "PROGRESS_BAR", StringComparison.Ordinal)) continue;
                            total++;
                            if (shown >= 20) continue;
                            shown++;
                            string id = t.GetField("type", F)?.GetValue(it) as string ?? "?";
                            object ownedV = t.GetProperty("owned", F)?.GetValue(it, null);
                            object progV = t.GetProperty("progress", F)?.GetValue(it, null);
                            object runV = t.GetProperty("running", F)?.GetValue(it, null);
                            object dVar3 = t.GetField("_dVar3", F)?.GetValue(it);
                            Log.LogInfo("[CTS Agent]   " + id + " · owned=" + (ownedV ?? "?") +
                            " · progress=" + (progV ?? "?") +
                            " · running=" + (runV ?? "?") +
                            " · dVar3=" + (dVar3 ?? "?"));
                        }
                        Log.LogInfo("[CTS Agent] 进度条节点合计 " + total + " 个（上面最多列 20 个）");
                        // 额外：把第一个活动进度条节点的 uiView 类型与公开方法打出来，
                        // 用于确认「点击/启动跑条」到底走的是哪个入口。
                        try {
                            for (int i = 0;
                            i < defs.Length;
                            i++) {
                                object it = defs.GetValue(i);
                                if (it == null) continue;
                                Type t = it.GetType();
                                object nt = t.GetField("nodeType", F)?.GetValue(it);
                                if (nt == null || !string.Equals(nt.ToString(), "PROGRESS_BAR", StringComparison.Ordinal)) continue;
                                string id = t.GetField("type", F)?.GetValue(it) as string ?? "";
                                if (!id.StartsWith("lte_", StringComparison.Ordinal)) continue;
                                object view = t.GetField("uiView", F)?.GetValue(it);
                                if (view == null) {
                                    Log.LogInfo("[CTS Agent] uiView 诊断：" + id + " 的 uiView 为空");
                                    break;
                                }
                                Type vt = view.GetType();
                                var names = new List<string>();
                                foreach (MethodInfo mi in vt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)) {
                                    if (mi.IsSpecialName) continue;
                                    if (mi.DeclaringType == typeof(object)) continue;
                                    names.Add(mi.DeclaringType.Name + "." + mi.Name + "(" + mi.GetParameters().Length + ")");
                                }
                                var ifaces = new List<string>();
                                foreach (Type ii in vt.GetInterfaces()) ifaces.Add(ii.Name);
                                Log.LogInfo("[CTS Agent] uiView 诊断：" + id + " · 类型=" + vt.FullName +
                                " · 父类=" + (vt.BaseType == null ? "?" : vt.BaseType.FullName) +
                                " · 接口=" + string.Join(",", ifaces.ToArray()));
                                Log.LogInfo("[CTS Agent] uiView 全部方法（含继承）：" + string.Join(" | ", names.ToArray()));
                                // 节点上挂着哪些 Button / 事件组件？点击大概率走它们的 onClick。
                                Component cc = view as Component;
                                if (cc != null) {
                                    var btns = cc.GetComponentsInChildren<UnityEngine.UI.Button>(true);
                                    var txt = new List<string>();
                                    for (int bi = 0;
                                    bi < btns.Length;
                                    bi++) {
                                        if (btns[bi] == null) continue;
                                        txt.Add(btns[bi].name + "(onClick=" + btns[bi].onClick.GetPersistentEventCount() + ")");
                                    }
                                    Log.LogInfo("[CTS Agent] uiView 子按钮：" + (txt.Count == 0 ? "无" : string.Join(", ", txt.ToArray())));
                                    // 可疑入口的完整签名（TryTriggerItem 极可能就是「点一下开始跑条」）
                                    foreach (string want in new[] {
                                        "TryTriggerItem", "GetTriggerMask", "buyItem", "onBuyButtonDown", "RestartProgBarImpl" }
                                    ) {
                                        foreach (MethodInfo mi in vt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)) {
                                            if (!string.Equals(mi.Name, want, StringComparison.Ordinal)) continue;
                                            var ps = new List<string>();
                                            foreach (ParameterInfo pi in mi.GetParameters()) ps.Add(pi.ParameterType.Name + " " + pi.Name);
                                            string ret = mi.ReturnType.IsEnum ? "enum:" + mi.ReturnType.Name : mi.ReturnType.Name;
                                            Log.LogInfo("[CTS Agent] 签名 " + want + " → " + ret + " (" + string.Join(", ", ps.ToArray()) + ")");
                                        }
                                    }
                                }
                                break;
                            }
                        }
                        catch (Exception e2) {
                            Log.LogInfo("[CTS Agent] uiView 诊断失败：" + e2.Message);
                        }
                    }
                    catch (Exception e) {
                        cmd.Error = "进度条诊断失败: " + ((e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugTapNode": {
                    // 【测试/诊断】对指定条目所在的 UI 节点发一次真实 UI 点击，
                    // 用来验证「进度条节点必须点一下才跑条」到底靠哪个事件入口。
                    // value = 条目 id（例如 lte_pollen_g_bees）。
                    string wantId = (cmd.Value ?? "").Trim();
                    if (wantId.Length == 0) {
                        cmd.Error = "需要条目 id";
                        break;
                    }
                    try {
                        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                        Type defsT = FindType("ItemDefs");
                        object defsObj = defsT?.GetField("defs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                        Array defs = defsObj as Array;
                        if (defs == null) {
                            cmd.Error = "ItemDefs.defs 读不到";
                            break;
                        }
                        object target = null;
                        for (int i = 0;
                        i < defs.Length;
                        i++) {
                            object it = defs.GetValue(i);
                            if (it == null) continue;
                            if (string.Equals(it.GetType().GetField("type", F)?.GetValue(it) as string, wantId, StringComparison.Ordinal)) {
                                target = it;
                                break;
                            }
                        }
                        if (target == null) {
                            cmd.Error = "找不到条目 " + wantId;
                            Log.LogInfo("[CTS Agent] 节点点击失败：找不到条目 " + wantId);
                            break;
                        }
                        Type tt = target.GetType();
                        object view = tt.GetField("uiView", F)?.GetValue(target);
                        if (view == null) {
                            cmd.Error = "该条目没有 uiView（可能不在当前场景显示）";
                            Log.LogInfo("[CTS Agent] 节点点击失败：" + wantId + " 没有 uiView（不在当前场景显示）");
                            break;
                        }
                        Component comp = view as Component;
                        if (comp == null) {
                            cmd.Error = "uiView 不是 Component";
                            break;
                        }
                        Transform tr = comp.transform;
                        Vector3 screen;
                        Canvas cv = comp.GetComponentInParent<Canvas>();
                        if (cv != null && cv.renderMode == RenderMode.ScreenSpaceOverlay) screen = tr.position;
                        else {
                            Camera cam = cv != null && cv.worldCamera != null ? cv.worldCamera : Camera.main;
                            screen = cam != null ? cam.WorldToScreenPoint(tr.position) : tr.position;
                        }
                        object runBefore = tt.GetProperty("running", F)?.GetValue(target, null);
                        object progBefore = tt.GetProperty("progress", F)?.GetValue(target, null);
                        var es = UnityEngine.EventSystems.EventSystem.current;
                        if (es == null) {
                            cmd.Error = "EventSystem 不存在";
                            Log.LogInfo("[CTS Agent] 节点点击失败：EventSystem 不存在");
                            break;
                        }
                        var ped = new UnityEngine.EventSystems.PointerEventData(es);
                        ped.position = new Vector2(screen.x, screen.y);
                        ped.pressPosition = ped.position;
                        ped.button = UnityEngine.EventSystems.PointerEventData.InputButton.Left;
                        ped.clickCount = 1;
                        var hits = new List<UnityEngine.EventSystems.RaycastResult>();
                        es.RaycastAll(ped, hits);
                        var execDown = UnityEngine.EventSystems.ExecuteEvents.pointerDownHandler;
                        var execUp = UnityEngine.EventSystems.ExecuteEvents.pointerUpHandler;
                        var execClick = UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler;
                        int fired = 0;
                        for (int i = 0;
                        i < hits.Count && i < 3;
                        i++) {
                            GameObject go = hits[i].gameObject;
                            if (go == null) continue;
                            UnityEngine.EventSystems.ExecuteEvents.Execute(go, ped, execDown);
                            UnityEngine.EventSystems.ExecuteEvents.Execute(go, ped, execUp);
                            UnityEngine.EventSystems.ExecuteEvents.Execute(go, ped, execClick);
                            fired++;
                            Log.LogInfo("[CTS Agent] 点击命中 " + i + "：" + go.name +
                            "（在场=" + go.activeInHierarchy + "）");
                        }
                        object runAfter = tt.GetProperty("running", F)?.GetValue(target, null);
                        object progAfter = tt.GetProperty("progress", F)?.GetValue(target, null);
                        Log.LogInfo("[CTS Agent] 节点点击诊断 " + wantId + "：屏幕=(" +
                        screen.x.ToString("0", CultureInfo.InvariantCulture) + "," +
                        screen.y.ToString("0", CultureInfo.InvariantCulture) + ") · 命中 " + fired +
                        " 个 · running " + runBefore + "→" + runAfter +
                        " · progress " + progBefore + "→" + progAfter);
                        // 屏幕坐标不可靠时（树视图平移会把节点推到屏幕外），直接调 UI 自己的点击入口。
                        // UIProgbarItem.TryTriggerItem(Int32 actionIndex, Boolean bGamepadTriggered) 就是
                        // 节点被点击时走的方法；GetTriggerMask() 给出当前允许的 action 位掩码。
                        try {
                            var mMask = comp.GetType().GetMethod("GetTriggerMask",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            object mask = mMask != null ? mMask.Invoke(comp, null) : null;
                            Log.LogInfo("[CTS Agent] 节点触发掩码 " + wantId + " = " + mask);
                            var mTry = comp.GetType().GetMethod("TryTriggerItem",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (mTry == null) {
                                Log.LogInfo("[CTS Agent] TryTriggerItem 不存在");
                            }
                            else {
                                for (int ai = 0;
                                ai < 8;
                                ai++) {
                                    object rb = tt.GetProperty("running", F)?.GetValue(target, null);
                                    object pb = tt.GetProperty("progress", F)?.GetValue(target, null);
                                    object ok = mTry.Invoke(comp, new object[] {
                                        ai, false }
                                    );
                                    object ra = tt.GetProperty("running", F)?.GetValue(target, null);
                                    object pa = tt.GetProperty("progress", F)?.GetValue(target, null);
                                    Log.LogInfo("[CTS Agent] TryTriggerItem(" + ai + ") = " + ok +
                                    " · running " + rb + "→" + ra + " · progress " + pb + "→" + pa);
                                }
                            }
                        }
                        catch (Exception e4) {
                            Log.LogInfo("[CTS Agent] TryTriggerItem 失败：" +
                            ((e4 as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e4.Message));
                        }
                        // 兜底：RestartProgBar 系列
                        try {
                            object runB2 = tt.GetProperty("running", F)?.GetValue(target, null);
                            var mRestart = comp.GetType().GetMethod("RestartProgBarImpl",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) ?? comp.GetType().GetMethod("RestartProgBarForUI",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (mRestart == null) {
                                Log.LogInfo("[CTS Agent] 重开跑条：" + comp.GetType().Name + " 上没有 RestartProgBar* 方法");
                            }
                            else {
                                if (mRestart.GetParameters().Length == 0) mRestart.Invoke(comp, null);
                                else mRestart.Invoke(comp, new object[] {
                                    false }
                                );
                                object runA2 = tt.GetProperty("running", F)?.GetValue(target, null);
                                object progA2 = tt.GetProperty("progress", F)?.GetValue(target, null);
                                Log.LogInfo("[CTS Agent] 重开跑条 " + wantId + "：调用 " + mRestart.Name +
                                " · running " + runB2 + "→" + runA2 +
                                " · progress " + progBefore + "→" + progA2);
                            }
                        }
                        catch (Exception e3) {
                            Log.LogInfo("[CTS Agent] 重开跑条失败：" +
                            ((e3 as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e3.Message));
                        }
                    }
                    catch (Exception e) {
                        cmd.Error = "节点点击失败: " + ((e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugPanels": {
                    // 只读：列出当前常驻的 UIBasePanel（活动里「徽章排名加成」「确认」这类挡操作的面板）。
                    // 不关闭、不改状态。
                    try {
                        Type t = FindType("UIBasePanel");
                        if (t == null) {
                            cmd.Error = "UIBasePanel 未找到";
                            break;
                        }
                        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                        object active = t.GetField("ActivePanel", S)?.GetValue(null);
                        Log.LogInfo("[CTS Agent] 面板诊断：ActivePanel=" +
                        (active == null ? "无" : active.GetType().FullName));
                        object listObj = t.GetField("activeBasePanels", S)?.GetValue(null);
                        var list = listObj as System.Collections.IList;
                        if (list == null) {
                            Log.LogInfo("[CTS Agent] activeBasePanels 读不到");
                            break;
                        }
                        Log.LogInfo("[CTS Agent] 面板诊断：共 " + list.Count + " 个");
                        for (int i = 0;
                        i < list.Count;
                        i++) {
                            Component p = list[i] as Component;
                            if (p == null) {
                                Log.LogInfo("[CTS Agent]   [" + i + "] （已销毁）");
                                continue;
                            }
                            Log.LogInfo("[CTS Agent]   [" + i + "] " + p.GetType().Name +
                            " · 激活=" + p.gameObject.activeInHierarchy);
                        }
                    }
                    catch (Exception e) {
                        cmd.Error = "面板诊断失败: " + ((e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugClosePanels": {
                    // 【测试/功能】关掉所有挡操作的常驻面板。
                    // ★ 不用游戏自己的 CloseAllPanels()：它遍历不判 null，
                    //   列表里混进已销毁对象时会 NullReferenceException 并中断后续赋值
                    //   （ActivePanel 就永远清不掉）——项目里已经踩过这个坑。
                    //   这里自己遍历、过滤 destroyed，并在最后手动把 ActivePanel 置空。
                    try {
                        int closed = CloseBlockingPanels(out int destroyed);
                        Log.LogInfo("[CTS Agent] 关闭面板：关掉 " + closed + " 个 · 跳过已销毁 " + destroyed);
                    }
                    catch (Exception e) {
                        cmd.Error = "关闭面板失败: " + ((e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugEventPushNode": {
                    // 只读探针：把某条目 unitIncomeLog 的每一步（output / _baseIncomeRate / readIncomeRate /
                    // PayoutMultiplier() / owned / multiplier）读出来，定位收入来源到底断在哪一环。
                    // value = 条目 id（如 t_man_space）；留空则只打印用法与规模。
                    if (_autoEventPush == null) {
                        cmd.Error = "活动推图未初始化";
                        break;
                    }
                    SyncAutoEventPushContext();
                    foreach (string line in _autoEventPush.ProbeNode(cmd.Value)) {
                        Log.LogInfo("[CTS Agent] " + line);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugSim": {
                    // ⚠ 仅用于自动化测试：强制把「当前仿真类型」改成指定值，用来验收主模拟守卫
                    // （真实切模拟要进游戏点半天，且事件模拟还有时间限制）。
                    // value 为空 / "auto" / "clear" = 取消覆盖、回到真实采样。
                    // 只改采样结果，不动任何游戏状态，也不写 ConfigEntry。
                    string want = (cmd.Value ?? "").Trim().ToLowerInvariant();
                    if (want == "" || want == "auto" || want == "clear" || want == "reset") {
                        _simTypeOverride = null;
                        Log.LogInfo("[CTS Agent] 仿真采样已恢复真实值");
                    }
                    else if (want == "main" || want == "dino" || want == "beyond" || want == "event" || want == "invalid") {
                        _simTypeOverride = want;
                        Log.LogInfo("[CTS Agent] 仿真采样已覆盖为 " + DescribeSim(want) + "（仅测试用）");
                    }
                    else {
                        cmd.Error = "debugSim 只接受 main / dino / beyond / event / invalid / auto";
                        break;
                    }
                    _simTimer = 0f;
                    _simType = _simTypeOverride ?? ReadSimType();
                    CurrencyTable.SetSimHint(_simType);
                    UpdateSimGuard();
                    _statusDirty = true;
                }
                break;
                case "debugEnterEvent": {
                    // ⚠ 仅用于自动化测试：等价于玩家点「参加活动」——LteServer.OnPressedJoin()
                    // 先存盘再切到 EventGame 场景。用来在真实活动场景里验收活动适配。
                    Log.LogInfo("[CTS Agent] " + EnterEventScene());
                    _statusDirty = true;
                }
                break;
                case "debugHud": {
                    // 只读探针：dump 当前场景里所有激活的 TMP 文本原文（保留 <sprite ...> 标记）。
                    // 用于定位游戏顶栏乱码（方块 / "e" / "▷"）到底出自哪段文本、
                    // 是游戏数据缺名（活动货币 key 为空）还是精灵不在图集里。
                    // value = 最多打印条数（默认 40）。
                    int hudLimit = 40;
                    if (!string.IsNullOrEmpty(cmd.Value)) int.TryParse(cmd.Value.Trim(), out hudLimit);
                    foreach (string line in Probe.HudDump(hudLimit)) {
                        Log.LogInfo("[CTS Agent] " + line);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugCurrency": {
                    // 只读诊断：打印当前模拟推导出的货币口径（数量 / 适用目标 / 每个目标的槽位与名字 / 量级）。
                    // 不改任何游戏状态，参数可为空。
                    CurrencyTable.SetSimHint(_simType);
                    foreach (string line in DiagnoseCurrency().Split(new char[] {
                        (char)10 }
                    )) {
                        Log.LogInfo("[CTS Agent] " + line);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugEventData": {
                    // 只读诊断：打印活动数据（LTEData）样例与货币名的翻译命中情况，
                    // 用来给「活动模拟的货币名」取真证据。
                    // 不切场景、不改存档、不写 ConfigEntry。
                    // value 可为空；给数字则作为样例条数（1..32，默认 8）。
                    int limit = 8;
                    string raw = (cmd.Value ?? "").Trim();
                    if (raw.Length > 0) {
                        int want;
                        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out want)) {
                            limit = Math.Max(1, Math.Min(want, 32));
                        }
                    }
                    foreach (string line in DiagnoseEventData(limit).Split(new char[] {
                        (char)10 }
                    )) {
                        Log.LogInfo("[CTS Agent] " + line);
                    }
                    _statusDirty = true;
                }
                break;
                case "debugSetPass": {
                    // ⚠ 仅用于自动化测试：临时给/去掉通行证时长，验证四种模式的组合行为。
                    // 这是维护者自测工具，不是面向用户的功能。
                    double mins;
                    if (!cmd.TryGetDouble(out mins)) {
                        cmd.Error = "debugSetPass 缺少数值字段 value（分钟，可为负）";
                        break;
                    }
                    try {
                        var som = AutoReward.GetSingletonPublic("SpecialOfferManager");
                        if (som == null) {
                            cmd.Error = "SpecialOfferManager 未找到";
                            break;
                        }
                        var t = som.GetType();
                        var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                        // 直接改写 noAdsActive 字段。
                        // 说明：真实通行证由服务器签发，GiftNoAds* 只能本地加时长、无法真正撤销；
                        // 这里绕过服务器，仅用于验证「无通行证」分支的行为。
                        // ⚠ 只改内存字段，不落盘、不改存档，重启游戏即恢复真实状态。
                        var f = t.GetField("noAdsActive", flags);
                        if (f == null) {
                            cmd.Error = "noAdsActive 字段不存在";
                            break;
                        }
                        f.SetValue(som, mins > 0);
                        // 兜底：若是属性则走 setter
                        if (f == null) {
                            var p = t.GetProperty("noAdsActive", flags);
                            p?.SetValue(som, mins > 0, null);
                        }
                        _statusDirty = true;
                        Log.LogInfo($"[CTS Agent] 【测试】noAdsActive 模拟为 {(mins > 0)}");
                    }
                    catch (Exception e) {
                        cmd.Error = "调整通行证失败: " + (e.InnerException?.Message ?? e.Message);
                    }
                }
                break;
                case "gardenList": {
                    // 分页列出生命 / 文明条目，供前端「自动购买」页逐项配置。
                    // value 形如 "life,0,100" 或 "civ,1,100"（类型,页,每页数）。
                    string v = cmd.Value ?? "life,0,100";
                    var parts = v.Split(',');
                    bool life = parts.Length < 1 || parts[0].Trim() != "civ";
                    int pg = 0, sz = 100;
                    if (parts.Length > 1) int.TryParse(parts[1], out pg);
                    if (parts.Length > 2) int.TryParse(parts[2], out sz);
                    string result;
                    try {
                        result = Probe.GardenList(pg, sz, life);
                    }
                    catch (Exception ex) {
                        cmd.Error = "gardenList 失败: " + (ex.InnerException?.Message ?? ex.Message);
                        break;
                    }
                    // 结果已被分页约束；仍做上限保护，超过则截断并提示
                    if (result.Length > 3500) {
                        result = result.Substring(0, 3400) + "\nTRUNCATED";
                    }
                    cmd.Data = result;
                    // 通过独立 payload 字段回传
                    _statusDirty = true;
                }
                break;
                case "agentLog": // 宿主每秒拉一次插件日志（只回传上次拉取之后的新行）。
                // 直接在主线程 drain 一个内存队列，不做任何游戏侧操作。
                try {
                    string lines = _logBridge == null ? "" : _logBridge.Drain();
                    // 没有新日志也回一个空数组：这样走的是 payload 短响应，
                    // 而不是把整份 status JSON 再传一遍（每秒一次，浪费带宽）。
                    cmd.Data = string.IsNullOrEmpty(lines) ? "[]" : lines;
                }
                catch (Exception ex) {
                    cmd.Error = "agentLog 失败: " + ex.Message;
                }
                break;
                case "probe": // 只读探测：把加速 / 机器人 / 离线奖励 / 通行证的真实结构写进日志。
                // 不修改任何游戏状态，供开发期确定反射目标。
                try {
                    Log.LogInfo(Probe.Run());
                }
                catch (Exception ex) {
                    Log.LogError("[CTS Agent] 探针失败: " + ex);
                }
                _statusDirty = true;
                break;
                default: cmd.Error = "未知命令: " + cmd.Cmd;
                Log.LogWarning($"[CTS Agent] 收到未知命令: {cmd.Cmd}");
                break;
            }
        }
        /// <summary>把配置项同步到 AutoReward 运行时对象。</summary>
        private void ApplyAutoRewardConfig()        {
            if (_autoReward == null) return;
            // 总开关关着时，子模式一律按 Off 生效（配置里仍保留用户选的值，开的时候直接用）。
            // 这样「关着的时候改子模式」不会让任何自动化跑起来。
            bool masterOn = _cfgAutoRewardOn != null && _cfgAutoRewardOn.Value;
            _autoReward.BoostMode = masterOn ? ParseAutoMode(_cfgAutoBoost?.Value) : AutoMode.Off;
            _autoReward.OfflineMode = masterOn ? ParseAutoMode(_cfgAutoOffline?.Value) : AutoMode.Off;
            _autoReward.NanobotMode = ParseAutoMode(_cfgAutoNanobot?.Value);
            _autoReward.DryRun = _cfgAutoDryRun == null || _cfgAutoDryRun.Value;
            _autoReward.DarwinFloor = _cfgDarwinFloor == null ? 100 : _cfgDarwinFloor.Value;
            _autoReward.BoostFillUp = _cfgBoostFillUp != null && _cfgBoostFillUp.Value;
            _autoReward.NanobotEnabled = _cfgNanobotEnabled != null && _cfgNanobotEnabled.Value;
            _autoReward.NanobotRecharge = ParseNanobotRecharge(_cfgNanobotRecharge?.Value);
            // 干跑是全局语义（AutoReward/DryRun 是唯一真源），自动重启必须跟着一起变。
            ApplyAutoRebootConfig();
        }
        private static string ModeToText(AutoMode m)        {
            return m == AutoMode.Off ? "off" : ((int)m).ToString();
        }
        /// <summary>机器人充值策略解析。无法识别时一律回落 auto（不主动花钱，只等免费冷却）。</summary>
        private static NanobotRechargeMode ParseNanobotRecharge(string text)        {
            if (string.IsNullOrWhiteSpace(text)) {
                return NanobotRechargeMode.Auto;
            }
            switch (text.Trim().ToLowerInvariant()) {
                case "wait": case "0": return NanobotRechargeMode.Wait;
                case "pass": case "1": return NanobotRechargeMode.Pass;
                case "darwin": case "2": return NanobotRechargeMode.Darwin;
                default: return NanobotRechargeMode.Auto;
            }
        }
        private static string RechargeModeToText(NanobotRechargeMode m)        {
            switch (m) {
                case NanobotRechargeMode.Wait: return "wait";
                case NanobotRechargeMode.Pass: return "pass";
                case NanobotRechargeMode.Darwin: return "darwin";
                default: return "auto";
            }
        }
        /// <summary>把自动重启配置同步到 AutoReboot 运行时对象。</summary>
        private void ApplyAutoRebootConfig()        {
            if (_autoReboot == null) return;
            // 守卫抑制期间必须真的停模块，否则「自动关闭」只停在 UI 上；配置项本身不动。
            _autoReboot.Enabled = _cfgRebootEnabled != null && _cfgRebootEnabled.Value && !_simSuppressed.Contains(FunctionAutoReboot);
            _autoReboot.AutoBuyReality = _cfgRebootAutoBuy == null || _cfgRebootAutoBuy.Value;
            // 现实升级购买模式：auto=先按系统推荐、买不起再按价格（默认）；priority=只按推荐；cost=只按价格。
            _autoReboot.ApplyConfig(_cfgRealityBuyMode == null ? "auto" : _cfgRealityBuyMode.Value);
            // 触发模式：Mode 在 AutoReboot 侧自带规范化，非法值回落 auto。
            _autoReboot.Mode = _cfgRebootMode == null ? "auto" : _cfgRebootMode.Value;
            _autoReboot.TimeMinutes = _cfgRebootTimeMinutes == null ? 60 : Mathf.Max(0, _cfgRebootTimeMinutes.Value);
            _autoReboot.FillsTarget = _cfgRebootFillsTarget == null ? 0 : Mathf.Max(0, _cfgRebootFillsTarget.Value);
            // 干跑真源唯一：AutoReward.DryRun（Config：AutoReward/DryRun）。
            _autoReboot.DryRun = _autoReward == null || _autoReward.DryRun;
        }
        /// <summary>把预测矩阵配置同步到 AutoPredict 运行时对象。</summary>
        private void ApplyAutoPredictConfig()        {
            if (_autoPredict == null) return;
            _autoPredict.Enabled = _cfgPredictEnabled != null && _cfgPredictEnabled.Value && !_simSuppressed.Contains(FunctionAutoPredict);
        }
        /// <summary>把活动推图配置同步到 AutoEventPush 运行时对象（活动推图不受主模拟守卫约束）。</summary>
        private void ApplyAutoEventPushConfig()        {
            if (_autoEventPush == null) return;
            _autoEventPush.Enabled = _cfgEventPushEnabled != null && _cfgEventPushEnabled.Value;
        }
        /// <summary>
        /// 把当前采样值灌进活动推图：仿真类型 / 干跑（唯一真源 AutoReward.DryRun）/ 点击速率 / 自动购买是否在抢。
        /// 规划器自己不读插件配置，也不缓存会随场景销毁的游戏对象。
        /// </summary>
        private void SyncAutoEventPushContext()        {
            if (_autoEventPush == null) return;
            _autoEventPush.SimType = _simType;
            _autoEventPush.DryRun = _autoReward == null || _autoReward.DryRun;
            _autoEventPush.ClicksPerSecond = Mathf.Clamp(_rate, MinCps, MaxCps);
            _autoEventPush.AutoBuyUpgradeOn = _autoBuy != null && _autoBuy.UpgradeEnabled;
        }
        // ================= 主模拟守卫（autoReboot / autoPredict 只在主模拟生效） =================
        /// <summary>守卫覆盖的函数 id；其它函数不受影响。</summary>
        private static readonly string[] SimGuardedFunctions = {
            FunctionAutoReboot, FunctionAutoPredict }
        ;
        /// <summary>函数的中文显示名（只用于面向用户的日志 / 错误文案）。</summary>
        private static string FunctionDisplayName(string id)        {
            switch (id) {
                case FunctionAutoTap: return "自动点击";
                case FunctionAutoReward: return "自动领奖励";
                case FunctionAutoNanobot: return "自动机器人";
                case FunctionAutoBuyUpgrade: return "购买 · 进化技术";
                case FunctionAutoBuyGarden: return "购买 · 生命文明";
                case FunctionAutoReboot: return "自动重启";
                case FunctionAutoPredict: return "预测矩阵";
                case FunctionAutoEventPush: return "活动推图";
                default: return id;
            }
        }
        /// <summary>该函数的配置值是否为开（磁盘上的用户设置，不受守卫影响）。</summary>
        private bool ConfigEnabled(string id)        {
            switch (id) {
                case FunctionAutoReboot: return _cfgRebootEnabled != null && _cfgRebootEnabled.Value;
                case FunctionAutoPredict: return _cfgPredictEnabled != null && _cfgPredictEnabled.Value;
                case FunctionAutoEventPush: return _cfgEventPushEnabled != null && _cfgEventPushEnabled.Value;
                default: return false;
            }
        }
        /// <summary>
        /// 守卫闸门：主模拟一律放行；非主模拟下只有「没被守卫抑制」的才放行。
        /// （被抑制 = 切走那一刻它是开着的，需要等回到主模拟才恢复。）
        /// </summary>
        private bool SimGuardAllows(string id)        {
            // 采样未就绪时放行，避免启动瞬间把用户的操作挡在门外。
            if (string.IsNullOrEmpty(_simType) || _simType == "invalid") return true;
            return _simType == "main" || !_simSuppressed.Contains(id);
        }
        /// <summary>确实处于「非主模拟」且已采样到明确值（"" / "invalid" 不算）。</summary>
        private bool SimBlocked()        {
            return _simType != "main" && _simType != "" && _simType != "invalid";
        }
        /// <summary>
        /// 每次 _simType 采样后调用：非主模拟时把「开着的」守卫函数暂停（记进 _simSuppressed），
        /// 回到主模拟时把记过的恢复。绝不改 ConfigEntry —— 用户的开关设置原样留在磁盘上。
        /// 未知（"" / "invalid"）时不表态：采样还没就绪，既不抑制也不恢复。
        /// </summary>
        private void UpdateSimGuard()        {
            // 采样未就绪（插件刚加载、或游戏正在换场景）时保持现状，等拿到明确值再判，
            // 否则每次启动都会白抑制一次、多打一对无意义日志。
            if (string.IsNullOrEmpty(_simType) || _simType == "invalid") return;
            if (_simType != "main") {
                string simName = DescribeSim(_simType);
                bool changed = false;
                foreach (string id in SimGuardedFunctions) {
                    if (!ConfigEnabled(id)) continue;
                    // 切走时本来就关着：不抑制，也不在切回时打开
                    if (!_simSuppressed.Add(id)) continue;
                    // 已在里面：不重复写日志
                    Log.LogInfo("[CTS Agent] 当前为 " + simName + "，已暂停" + FunctionDisplayName(id) + "（该功能仅在主模拟可用）");
                    changed = true;
                }
                if (changed) {
                    ApplyAutoRebootConfig();
                    ApplyAutoPredictConfig();
                    _statusDirty = true;
                }
                return;
            }
            if (_simSuppressed.Count > 0) {
                foreach (string id in SimGuardedFunctions) {
                    if (!_simSuppressed.Remove(id)) continue;
                    // 抑制期间用户若自己关掉了开关，这里只清标记、不报「恢复」（切走时本来关闭的也不该被打开）。
                    if (ConfigEnabled(id)) {
                        Log.LogInfo("[CTS Agent] 已回到主模拟，恢复 " + FunctionDisplayName(id));
                    }
                }
                ApplyAutoRebootConfig();
                ApplyAutoPredictConfig();
                _statusDirty = true;
            }
        }
        /// <summary>把自动购买配置同步到 AutoBuy 运行时对象。</summary>
        private void ApplyAutoBuyConfig()        {
            if (_autoBuy == null) return;
            // 【互斥】自动重启与自动购买不能同时开。
            // 真机二分：只开购买正常、只开重启正常，两个一起开 5 次里 4 次把罗吉特写成负数、
            // 界面错乱（OwnedInt 溢出成 int.MinValue）。三道闸门都没挡住，说明是两者叠加时的深层交互，
            // 在定位到根因之前先做确定性隔离：重启开着就暂停购买。
            _autoBuy.UpgradeEnabled = _cfgBuyUpgrade != null && _cfgBuyUpgrade.Value;
            _autoBuy.GardenEnabled = _cfgBuyGarden != null && _cfgBuyGarden.Value;
            _autoBuy.GardenDefaultAmount = _cfgGardenAmount == null ? 0 : _cfgGardenAmount.Value;
            _autoBuy.GardenInterval = _cfgGardenInterval == null ? 1f : _cfgGardenInterval.Value;
            string orderMode = _cfgGardenOrderMode == null ? "manual" : (_cfgGardenOrderMode.Value ?? "manual").Trim().ToLowerInvariant();
            if (orderMode != "cost" && orderMode != "efficiency") orderMode = "manual";
            // 老配置迁移：只有旧开关为 true 且新模式没设置过时才按成本排序。
            if (orderMode == "manual" && _cfgGardenAutoOrder != null && _cfgGardenAutoOrder.Value) orderMode = "cost";
            _autoBuy.GardenOrderMode = orderMode;
            _autoBuy.GardenAutoOrder = orderMode != "manual";
            _autoBuy.GardenPush = _cfgGardenPush != null && _cfgGardenPush.Value;
            _autoBuy.GardenSyncAuto = _cfgGardenSyncAuto == null || _cfgGardenSyncAuto.Value;
            _autoBuy.UpgradeInterval = _cfgUpgradeInterval == null ? 1f : _cfgUpgradeInterval.Value;
            _autoBuy.GardenConfig.Clear();
            string json = _cfgGardenJson?.Value;
            if (!string.IsNullOrWhiteSpace(json)) {
                foreach (var kv in ParseGardenConfig(json)) {
                    _autoBuy.GardenConfig[kv.Key] = kv.Value;
                }
            }
        }
        // ================= 函数注册表（契约 3/4） =================
        // 8 个函数 id 固定不变，status.functions 也按这个顺序输出（autoEventPush 排最后）。
        private const string FunctionAutoTap = "autoTap";
        private const string FunctionAutoReward = "autoReward";
        private const string FunctionAutoNanobot = "autoNanobot";
        private const string FunctionAutoBuyUpgrade = "autoBuyUpgrade";
        private const string FunctionAutoBuyGarden = "autoBuyGarden";
        private const string FunctionAutoReboot = "autoReboot";
        private const string FunctionAutoPredict = "autoPredict";
        private const string FunctionAutoEventPush = "autoEventPush";
        private static bool IsKnownFunction(string id)        {
            return id == FunctionAutoTap || id == FunctionAutoReward || id == FunctionAutoNanobot || id == FunctionAutoBuyUpgrade || id == FunctionAutoBuyGarden || id == FunctionAutoReboot || id == FunctionAutoPredict || id == FunctionAutoEventPush;
        }
        /// <summary>
        /// 解析 setFunction / runFunction 的函数 id。
        /// 新通道用独立的 id 字段；老通道（MainWindow.SendAgent）只透传 cmd + value，id 会被编进 value，
        /// 因此 value 既支持裸 id（"autoTap"），也支持内联 JSON（{"id":"autoTap","on":true}）。
        /// </summary>
        private static string ResolveFunctionId(AgentCommand cmd)        {
            if (!string.IsNullOrWhiteSpace(cmd.Id)) {
                return cmd.Id.Trim();
            }
            string value = cmd.Value;
            if (string.IsNullOrWhiteSpace(value)) {
                return null;
            }
            string text = value.Trim();
            if (text.StartsWith("{", StringComparison.Ordinal)) {
                string id;
                string err;
                if (MiniJson.TryGetStringField(text, "id", out id, out err) && !string.IsNullOrWhiteSpace(id)) {
                    return id.Trim();
                }
                return null;
            }
            return text;
        }
        /// <summary>解析 setFunction 的开关值：优先独立 on 字段，其次 value（bool 文本或内联 JSON 的 on）。</summary>
        private static bool? ResolveFunctionOn(AgentCommand cmd)        {
            if (cmd.On != null) {
                return cmd.On;
            }
            string value = cmd.Value;
            if (string.IsNullOrWhiteSpace(value)) {
                return null;
            }
            string text = value.Trim();
            if (text.StartsWith("{", StringComparison.Ordinal)) {
                bool b;
                bool has;
                string err;
                return MiniJson.TryGetBoolField(text, "on", out b, out has, out err) && has ? (bool?)b : null;
            }
            bool parsed;
            return cmd.TryGetBool(out parsed) ? (bool?)parsed : null;
        }
        /// <summary>
        /// setFunction 的落地：把函数开关映射到现有配置项 / 运行时字段（契约 4 的语义表）。
        /// 返回 null 表示成功，否则是给前端的错误文案。
        /// </summary>
        private string ApplyFunctionSwitch(string id, bool on)        {
            switch (id) {
                case FunctionAutoTap: // autoTap 复用 start/stop 的 Running，并同步落盘，避免重启后不一致。
                _running = on;
                if (_cfgEnabled != null) {
                    _cfgEnabled.Value = on;
                }
                MarkConfigDirty();
                return null;
                case FunctionAutoReward: // 权威总开关：状态由它决定，不再从子模式反推
                // （否则改「自动加速」的子模式会把总开关顶开，真机 bug）。
                // 权威总开关：状态由它决定，不再从子模式反推
                // （否则改「自动加速」的子模式会把总开关顶开，真机 bug）。
                if (_cfgAutoRewardOn != null) _cfgAutoRewardOn.Value = on;
                if (on) {
                    // 加速续满打开；AutoBoost / AutoOffline 若还是 off 则恢复上次记住的模式（默认 3 达尔文）。
                    if (ParseAutoMode(_cfgAutoBoost?.Value) == AutoMode.Off) {
                        _cfgAutoBoost.Value = _lastBoostModeText;
                    }
                    if (ParseAutoMode(_cfgAutoOffline?.Value) == AutoMode.Off) {
                        _cfgAutoOffline.Value = _lastOfflineModeText;
                    }
                    if (_cfgBoostFillUp != null) _cfgBoostFillUp.Value = true;
                }
                else {
                    // ★ 关闭时**不再把 AutoBoost / AutoOffline 改写成 off**。
                    //   以前这么做（并在内存里记住上次模式），结果：
                    //     · 每次关闭都会冲掉用户在关闭状态下选好的模式；
                    //     · 退出游戏时 StopAllFunctions 会对所有函数再关一次，
                    //       于是磁盘上的选择被覆盖，重启后又要重选（真机 bug）。
                    //   现在「关不关」完全由总开关决定（见 ApplyAutoRewardConfig 里
                    //   masterOn=false 时生效模式一律按 Off），子模式只记录用户偏好，原样保留。
                    if (_cfgBoostFillUp != null) _cfgBoostFillUp.Value = false;
                }
                MarkConfigDirty();
                ApplyAutoRewardConfig();
                return null;
                case FunctionAutoNanobot: // 只动新总开关，不碰 NanobotRecharge（契约 4）。
                // 老的 NanobotMode 会影子顶开总开关（NanobotActive = 新开关 || 老模式 != off），
                // 所以两个分支都把老模式压回 off：关闭必须真的关得掉，打开也不需要恢复某个老模式。
                _cfgNanobotEnabled.Value = on;
                if (_cfgAutoNanobot != null) {
                    _cfgAutoNanobot.Value = "off";
                }
                MarkConfigDirty();
                ApplyAutoRewardConfig();
                return null;
                case FunctionAutoBuyUpgrade: _cfgBuyUpgrade.Value = on;
                ApplyAutoBuyConfig();
                return null;
                case FunctionAutoBuyGarden: _cfgBuyGarden.Value = on;
                ApplyAutoBuyConfig();
                // 开启时立刻比对一次研究树，新条目不必再等前端「应用配置」。
                if (on) QueueGardenSync();
                return null;
                case FunctionAutoReboot: if (on && SimBlocked()) {
                    return "只有主模拟才能开启" + FunctionDisplayName(id) + "（当前：" + DescribeSim(_simType) + "）";
                }
                _cfgRebootEnabled.Value = on;
                ApplyAutoRebootConfig();
                return null;
                case FunctionAutoPredict: if (on && SimBlocked()) {
                    return "只有主模拟才能开启" + FunctionDisplayName(id) + "（当前：" + DescribeSim(_simType) + "）";
                }
                _cfgPredictEnabled.Value = on;
                ApplyAutoPredictConfig();
                return null;
                case FunctionAutoEventPush: _cfgEventPushEnabled.Value = on;
                ApplyAutoEventPushConfig();
                // 开启后立刻跑一轮（只读推演 + 一次决策），前端不必等 0.5 秒才看到状态。
                if (on) _autoEventPush.RunOnce();
                return null;
                default: return "未知函数 id: " + id +
                "（可用 autoTap / autoReward / autoNanobot / autoBuyUpgrade / autoBuyGarden / autoReboot / autoPredict / autoEventPush）";
            }
        }
        /// <summary>
        /// runFunction 的落地：立即把某个函数跑一遍。
        /// DryRun 打开时一律不真正触发（验收标准明确要求）：AutoReward 内部本来就有干跑短路，
        /// 点击 / 购买由这里显式挡掉。返回 null 表示成功，否则是给前端的错误文案。
        /// </summary>
        private string RunFunctionOnce(string id)        {
            if (!IsKnownFunction(id)) {
                return "未知函数 id: " + id +
                "（可用 autoTap / autoReward / autoNanobot / autoBuyUpgrade / autoBuyGarden / autoReboot / autoPredict / autoEventPush）";
            }
            bool dryRun = _autoReward == null || _autoReward.DryRun;
            switch (id) {
                case FunctionAutoTap: if (dryRun) {
                    Log.LogInfo("[CTS Agent] 干跑：跳过这次手动点击");
                    return null;
                }
                DoTap(true);
                return null;
                case FunctionAutoReward: if (_autoReward == null) {
                    return "自动领奖励未初始化";
                }
                _autoReward.RunBoostOnce();
                _autoReward.RunOfflineOnce();
                return null;
                case FunctionAutoNanobot: if (_autoReward == null) {
                    return "自动领奖励未初始化";
                }
                _autoReward.RunNanobotOnce();
                return null;
                case FunctionAutoBuyUpgrade: if (_autoBuy == null) {
                    return "自动购买未初始化";
                }
                if (dryRun) {
                    Log.LogInfo("[CTS Agent] 干跑：跳过这次升级购买");
                    return null;
                }
                Log.LogInfo("[CTS Agent] 立即购买升级：" + _autoBuy.BuyUpgradesOnce() + " 项");
                return null;
                case FunctionAutoBuyGarden: if (_autoBuy == null) {
                    return "自动购买未初始化";
                }
                if (dryRun) {
                    Log.LogInfo("[CTS Agent] 干跑：跳过这次生命/文明购买");
                    return null;
                }
                Log.LogInfo("[CTS Agent] 立即购买生命/文明：" + _autoBuy.BuyGardenOnce() + " 项");
                return null;
                case FunctionAutoReboot: if (!SimGuardAllows(id)) {
                    return "当前为" + DescribeSim(_simType) + "，该功能只在主模拟可用";
                }
                if (_autoReboot == null) {
                    return "自动重启未初始化";
                }
                // 干跑由 AutoReboot 自己判定（与 _autoReward.DryRun 同源），这里只负责把结果写进日志。
                Log.LogInfo("[CTS Agent] 立即自动重启：" + _autoReboot.RunOnce());
                return null;
                case FunctionAutoPredict: if (!SimGuardAllows(id)) {
                    return "当前为" + DescribeSim(_simType) + "，该功能只在主模拟可用";
                }
                if (_autoPredict == null) {
                    return "预测矩阵未初始化";
                }
                // 干跑与开关无关：这一步只是问游戏自己的推荐算法「现在该做什么」并执行一次，
                // 不花钱、不升级（升级只在游戏判定 Refine 时发生），所以不需要额外的干跑门。
                Log.LogInfo("[CTS Agent] 立即预测矩阵：" + _autoPredict.RunOnce());
                return null;
                case FunctionAutoEventPush: if (_autoEventPush == null) {
                    return "活动推图未初始化";
                }
                // 手动跑一轮决策：开关没开时只做只读推演（不买），干跑时 AutoEventPush 自己挡掉真买。
                SyncAutoEventPushContext();
                _autoEventPush.RunOnce();
                Log.LogInfo("[CTS Agent] 立即活动推图：" + _autoEventPush.Plan);
                return null;
            }
            return null;
        }
        /// <summary>
        /// 解析逐项配置。为避免引入 JSON 依赖，这里用一个极简解析：
        /// {"type":{"a":N,"c":N,"s":true,"o":N}, ...}
        /// 解析失败的条目直接忽略（宁可少买，不可乱买）。
        /// </summary>
        private static Dictionary<string, AutoBuy.GardenItemCfg> ParseGardenConfig(string json)        {
            var result = new Dictionary<string, AutoBuy.GardenItemCfg>(StringComparer.Ordinal);
            try {
                int i = 0;
                while (i < json.Length) {
                    int q1 = json.IndexOf('"', i);
                    if (q1 < 0) break;
                    int q2 = json.IndexOf('"', q1 + 1);
                    if (q2 < 0) break;
                    string type = json.Substring(q1 + 1, q2 - q1 - 1);
                    int brace = json.IndexOf('{', q2);
                    if (brace < 0) break;
                    int close = json.IndexOf('}', brace);
                    if (close < 0) break;
                    string body = json.Substring(brace + 1, close - brace - 1);
                    var cfg = new AutoBuy.GardenItemCfg();
                    cfg.Amount = ReadJsonInt(body, "a", 0);
                    cfg.Cap = ReadJsonInt(body, "c", 0);
                    cfg.Selected = ReadJsonBool(body, "s", true);
                    cfg.Order = ReadJsonInt(body, "o", 0);
                    result[type] = cfg;
                    i = close + 1;
                }
            }
            catch (Exception e) {
                Log.LogWarning("[CTS Agent] 解析 GardenConfigJson 失败（忽略）: " + e.Message);
            }
            return result;
        }
        private static int ReadJsonInt(string body, string key, int fallback)        {
            string pat = "\"" + key + "\"";
            int k = body.IndexOf(pat, StringComparison.Ordinal);
            if (k < 0) return fallback;
            int colon = body.IndexOf(':', k);
            if (colon < 0) return fallback;
            int end = colon + 1;
            while (end < body.Length && (char.IsWhiteSpace(body[end]) || body[end] == ' ')) end++;
            int start = end;
            while (end < body.Length && (char.IsDigit(body[end]) || body[end] == '-')) end++;
            if (end <= start) return fallback;
            int v;
            return int.TryParse(body.Substring(start, end - start), out v) ? v : fallback;
        }
        private static bool ReadJsonBool(string body, string key, bool fallback)        {
            string pat = "\"" + key + "\"";
            int k = body.IndexOf(pat, StringComparison.Ordinal);
            if (k < 0) return fallback;
            int colon = body.IndexOf(':', k);
            if (colon < 0) return fallback;
            string rest = body.Substring(colon + 1).TrimStart();
            if (rest.StartsWith("true", StringComparison.OrdinalIgnoreCase)) return true;
            if (rest.StartsWith("false", StringComparison.OrdinalIgnoreCase)) return false;
            return fallback;
        }
        /// <summary>解析模式取值：off / 1 / 2 / 3 / 4（大小写不敏感；非法值按 off 处理）。</summary>
        private static AutoMode ParseAutoMode(string raw)        {
            if (string.IsNullOrWhiteSpace(raw)) return AutoMode.Off;
            string s = raw.Trim().ToLowerInvariant();
            if (s == "off" || s == "0" || s == "false" || s == "none") return AutoMode.Off;
            int n;
            if (int.TryParse(s, out n) && n >= 1 && n <= 4) return (AutoMode)n;
            switch (s) {
                case "free": return AutoMode.FreeOnly;
                case "ad": return AutoMode.AdOnly;
                case "darwin": return AutoMode.DarwinOnly;
                case "pass": return AutoMode.PassOnly;
            }
            return AutoMode.Off;
        }
        private void MarkConfigDirty()        {
            _configDirty = true;
            _configTimer = 0f;
        }
        // ================= 生命/文明逐项配置同步（主线程） =================
        /// <summary>请求一次逐项配置同步；只置位，实际执行在 Update 的主线程。</summary>
        private void QueueGardenSync()        {
            _gardenSyncPending = true;
        }
        /// <summary>
        /// 在主线程执行一次「记录的 vs 研究树探测到的」比对同步。
        /// 同步本身不落盘，有真实变更时 AutoBuy 会回调 <see cref="PersistGardenConfig"/>。
        /// </summary>
        private void RunGardenSyncNow()        {
            if (_autoBuy == null) {
                return;
            }
            try {
                _autoBuy.SyncGardenConfig();
            }
            catch (Exception e) {
                Log.LogWarning($"[CTS Agent] 逐项配置同步失败（忽略）: {e}");
            }
            _statusDirty = true;
        }
        /// <summary>
        /// 把 AutoBuy.GardenConfig 序列化回 AutoBuy/GardenConfigJson 并立刻落盘。
        /// JSON 形状必须与 <see cref="ParseGardenConfig"/> 的解析口径一致：
        /// {"type":{"a":数量,"c":上限,"s":是否选中,"o":次序}}，条目体内不允许出现嵌套花括号
        /// （解析器用 IndexOf('}') 截取条目体）。
        /// </summary>
        private void PersistGardenConfig()        {
            if (_autoBuy == null || _cfgGardenJson == null) {
                return;
            }
            try {
                var sb = new System.Text.StringBuilder();
                sb.Append('{');
                bool first = true;
                foreach (var kv in _autoBuy.GardenConfig) {
                    if (kv.Key == null || kv.Value == null) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    var cfg = kv.Value;
                    sb.Append(MiniJson.Quote(kv.Key)).Append(':').Append('{') .Append("\"a\":").Append(cfg.Amount.ToString(CultureInfo.InvariantCulture)).Append(',') .Append("\"c\":").Append(cfg.Cap.ToString(CultureInfo.InvariantCulture)).Append(',') .Append("\"s\":").Append(cfg.Selected ? "true" : "false").Append(',') .Append("\"o\":").Append(cfg.Order.ToString(CultureInfo.InvariantCulture)) .Append('}');
                }
                sb.Append('}');
                string json = sb.ToString();
                if (!string.Equals(_cfgGardenJson.Value, json, StringComparison.Ordinal)) {
                    _cfgGardenJson.Value = json;
                    Config.Save();
                }
                _statusDirty = true;
            }
            catch (Exception e) {
                Log.LogWarning($"[CTS Agent] 写入逐项配置失败（忽略）: {e.Message}");
            }
        }
        /// <summary>把运行时真值写回 BepInEx 配置（仅在值发生变化时写，避免无谓磁盘 I/O）。</summary>
        private void FlushConfig()        {
            _configDirty = false;
            _configTimer = 0f;
            try {
                if (_cfgEnabled != null && _cfgEnabled.Value != _running) {
                    _cfgEnabled.Value = _running;
                }
                if (_cfgClicksPerSecond != null) {
                    float clamped = Mathf.Clamp(_rate, MinCps, MaxCps);
                    if (Math.Abs(_cfgClicksPerSecond.Value - clamped) > 0.0001f) {
                        _cfgClicksPerSecond.Value = clamped;
                    }
                }
                if (_cfgRespectTapLimit != null && _cfgRespectTapLimit.Value != _respectLimit) {
                    _cfgRespectTapLimit.Value = _respectLimit;
                }
                // 点击货币已改为动态推导，不再回写被废弃的 TapTargets 配置项。
            }
            catch (Exception e) {
                Log.LogWarning($"[CTS Agent] 写入配置失败（忽略）: {e.Message}");
            }
        }
        /// <summary>
        /// 发布一份不可变状态快照供后台管道线程读取。
        /// 只在主线程调用；管道线程只读 volatile 引用，绝不触碰任何 Unity 对象。
        /// </summary>
        private void PublishStatus()        {
            _statusTimer = 0f;
            _statusDirty = false;
            var server = _server;
            if (server == null) {
                return;
            }
            var status = new AgentStatus();
            status.Running = _running;
            status.Rate = _rate;
            status.RespectLimit = _respectLimit;
            status.TapCount = _tapCount;
            status.VerifiedTaps = _verifiedTaps;
            status.NotReadySkips = _notReadySkips;
            status.LimitSkips = _limitSkips;
            status.FailCount = _failCount;
            status.LastError = _lastError ?? "";
            status.LastRate = _lastRate;
            status.BankALog10 = _bankLog10Text ?? "";
            status.BankLog10 = _bankLog10Map ?? "";
            status.Banks = _banksText ?? "";
            status.Logits = _logitsValue;
            status.TapTargets = EffectiveTapTargets();
            status.TapTargetsSelected = NormalizeTapTargets(_cfgTapTargets == null ? "" : _cfgTapTargets.Value);
            status.TapProgressBar = _cfgTapProgressBar == null || _cfgTapProgressBar.Value;
            status.SimType = _simType ?? "";
            status.SimSkips = _simSkips;
            // 货币口径：名字 / 适用集合 / 个数全部按当前模拟推导（见 CurrencyTable）。
            status.CurrencyNames = CurrencyTable.NamesCsv();
            status.CurrencyApplicable = CurrencyTable.ApplicableTargetsCsv();
            status.CurrencyCount = CurrencyTable.CurrentCount();
            status.Version = PluginVersion;
            if (_autoReward != null) {
                // ★ 这里报「用户配置的模式」，不是「当前生效的模式」。
                //   总开关关着时生效模式被强制为 Off（见 ApplyAutoRewardConfig），
                //   若 status 也报生效值，界面就会把你刚选的选项立刻弹回未选中 ——
                //   真机现象：「关闭状态下无法选择」。
                status.AutoBoost = _cfgAutoBoost == null ? "off" : ModeToText(ParseAutoMode(_cfgAutoBoost.Value));
                status.AutoNanobot = ModeToText(_autoReward.NanobotMode);
                status.AutoOffline = _cfgAutoOffline == null ? "off" : ModeToText(ParseAutoMode(_cfgAutoOffline.Value));
                status.DryRun = _autoReward.DryRun;
                status.LastAutoAction = _autoReward.LastAction ?? "";
                status.BoostState = _autoReward.BoostState ?? "";
                status.BoostMinutesLeft = _autoReward.BoostMinutesLeft;
                status.BoostMaxMinutes = _autoReward.MaxBoostMinutes;
                status.FreeBoostAvailable = _autoReward.FreeBoostAvailable;
                status.BoostFillUp = _autoReward.BoostFillUp;
                status.NanobotCharges = _autoReward.NanobotCharges;
                status.NanobotNeedsRecharge = _autoReward.NanobotNeedsRecharge;
                status.HasPass = _autoReward.HasPass;
                status.Darwinium = _autoReward.Darwinium;
            }
            if (_autoBuy != null) {
                status.AutoUpgrade = _autoBuy.UpgradeEnabled;
                status.AutoGarden = _autoBuy.GardenEnabled;
                status.UpgradeBought = _autoBuy.UpgradeBought;
                status.GardenBought = _autoBuy.GardenBought;
                status.GardenAutoOrder = _autoBuy.GardenAutoOrder;
                status.GardenPush = _autoBuy.GardenPush;
                status.GardenOrderMode = _autoBuy.OrderMode;
                status.LastBuyAction = _autoBuy.LastBuyAction ?? "";
                status.GardenSyncAuto = _autoBuy.GardenSyncAuto;
                status.GardenSyncLast = _autoBuy.GardenSyncLast ?? "";
                status.GardenSyncAdded = _autoBuy.GardenSyncAdded;
                status.GardenSyncRemoved = _autoBuy.GardenSyncRemoved;
                status.GardenSyncTotal = _autoBuy.GardenSyncTotal;
                status.GardenSyncReason = _autoBuy.GardenSyncReason ?? "";
            }
            status.NanobotRecharge = _autoReward == null ? "auto" : RechargeModeToText(_autoReward.NanobotRecharge);
            status.UpgradeInterval = _autoBuy == null ? 1.0 : _autoBuy.UpgradeInterval;
            if (_autoReboot != null) {
                status.RebootReady = _autoReboot.Ready;
                status.RebootFills = _autoReboot.Fills;
                status.RebootFillsNeeded = _autoReboot.FillsNeeded;
                status.RebootEntrobits = _autoReboot.Entrobits;
                status.RebootIdeabits = _autoReboot.Ideabits;
                status.RebootCount = _autoReboot.RebootCount;
                status.RealityBought = _autoReboot.RealityBought;
                status.RebootOrderSource = _autoReboot.OrderSource ?? "none";
                status.AutoReboot = _autoReboot.Enabled;
                status.RebootAutoBuy = _autoReboot.AutoBuyReality;
                status.RealityBuyMode = _autoReboot.RealityBuyMode;
                status.AutoRewardOn = _cfgAutoRewardOn != null && _cfgAutoRewardOn.Value;
                status.RealityFallbackToCost = _autoReboot.FallbackToCost;
                status.RebootMode = _autoReboot.Mode;
                status.RebootTimeMinutes = _autoReboot.TimeMinutes;
                status.RebootTimeLeftSeconds = _autoReboot.TimeLeftSeconds;
                status.RebootFillsTarget = _autoReboot.FillsTarget;
            }
            if (_autoPredict != null) {
                status.PredictAuto = _autoPredict.Enabled;
                status.PredictLinked = _autoPredict.Linked;
                status.PredictUnit = _autoPredict.Unit ?? "";
                status.PredictLevel = _autoPredict.Level;
                status.PredictMax = _autoPredict.MaxLevel;
                status.PredictPromoteReady = _autoPredict.PromoteReady;
                status.PredictProgress = _autoPredict.Progress;
                status.PredictUpgrades = _autoPredict.Upgrades;
                status.PredictHolders = _autoPredict.Holders;
                status.PredictSpeed = _autoPredict.Speed;
            }
            if (_autoEventPush != null) {
                status.EventPush = _autoEventPush.Enabled;
                status.EventPushState = _autoEventPush.State ?? "";
                status.EventPushPlan = _autoEventPush.Plan ?? "";
                status.EventPushBought = _autoEventPush.Bought;
                status.EventPushTotal = _autoEventPush.Total;
                // 闭包外（被外部前置/等级/商店挡住）的目标数：不计入分母，只在诊断/界面上单独显示
                status.EventPushLocked = _autoEventPush.EventPushLocked;
                status.EventPushSimLeft = _autoEventPush.SimLeft ?? "";
                status.EventPushInSim = _autoEventPush.InSim;
                status.PluginDir = PluginDirectory() ?? "";
                // 暂时关闭：该字段曾导致管道响应异常（Pipe is broken）。排查后再启用。
                status.RebootChecklist = "";
                // 契约：eventPushRemaining = 预计清空用时（纯时长）；eventPushEta = 预计完成时刻（时钟）。
                // 清空进度由前端用 eventPushBought / eventPushTotal 自行拼，不要挤进 Remaining。
                status.EventPushRemaining = _autoEventPush.Eta ?? "";
                status.EventPushEta = _autoEventPush.FormatEta();
            }
            FillFunctions(status);
            server.Publish(status);
        }
        // ================= status.functions（顺序固定 8 项） =================
        private static AgentStatus.AgentFunction Function(string id, string name, bool on, string state, string detail)        {
            return new AgentStatus.AgentFunction {
                Id = id,
                Name = name,
                On = on,
                State = state ?? "",
                Detail = detail ?? "",
            }
            ;
        }
        /// <summary>
        /// 组装 status.functions：顺序固定 autoTap / autoReward / autoNanobot /
        /// autoBuyUpgrade / autoBuyGarden / autoReboot / autoPredict / autoEventPush，
        /// State / Detail 一律是给人读的中文短句。只读运行时字段，不触发任何游戏调用。
        /// </summary>
        private void FillFunctions(AgentStatus status)        {
            var list = status.Functions;
            list.Clear();
            list.Add(Function(FunctionAutoTap, "自动点击", _running,
            _running ? string.Format("运行中 · {0:0.##} 次/秒", _rate) : "已停止",
            "已点击 " + _tapCount + " 次"));
            bool fillUp = _autoReward != null && _autoReward.BoostFillUp;
            bool offlineOn = _autoReward != null && _autoReward.OfflineMode != AutoMode.Off;
            bool rewardOn = _cfgAutoRewardOn != null && _cfgAutoRewardOn.Value;
            list.Add(Function(FunctionAutoReward, "自动领奖励", rewardOn,
            DescribeRewardState(fillUp, offlineOn),
            DescribeRewardDetail(fillUp, offlineOn)));
            list.Add(Function(FunctionAutoNanobot, "自动机器人",
            _autoReward != null && _autoReward.NanobotActive,
            DescribeNanobotState(),
            DescribeNanobotDetail()));
            bool upgradeOn = _autoBuy != null && _autoBuy.UpgradeEnabled;
            double upgradeInterval = _autoBuy == null ? 1.0 : _autoBuy.UpgradeInterval;
            list.Add(Function(FunctionAutoBuyUpgrade, "购买 · 进化技术", upgradeOn,
            upgradeOn ? string.Format("每 {0:0.0} 秒扫描", upgradeInterval) : "已关闭",
            "已买 " + (_autoBuy == null ? "0" : _autoBuy.UpgradeBought.ToString()) + " 次（进化 / 技术）"));
            bool gardenOn = _autoBuy != null && _autoBuy.GardenEnabled;
            double gardenInterval = _autoBuy == null ? 1.0 : _autoBuy.GardenInterval;
            int gardenAmount = _autoBuy == null ? 0 : _autoBuy.GardenDefaultAmount;
            string amountText = gardenAmount > 0 ? gardenAmount.ToString() : "最大";
            bool gardenPush = gardenOn && _autoBuy != null && _autoBuy.GardenPush;
            list.Add(Function(FunctionAutoBuyGarden, "购买 · 生命文明", gardenOn,
            gardenOn ? string.Format("每 {0:0.0} 秒 · 数量 {1}{2}", gardenInterval, amountText, gardenPush ? " · 推图" : "") : "已关闭",
            (gardenPush ? "推图 · " : "") + "已买 " + (_autoBuy == null ? "0" : _autoBuy.GardenBought.ToString()) + " 项（生命 / 文明）"));
            // autoReboot / autoPredict 的 On 报「实际生效值」：配置值 && 未被主模拟守卫抑制。
            bool rebootCfg = _cfgRebootEnabled != null && _cfgRebootEnabled.Value;
            bool rebootSuppressed = rebootCfg && _simSuppressed.Contains(FunctionAutoReboot);
            bool rebootOn = rebootCfg && !rebootSuppressed;
            list.Add(Function(FunctionAutoReboot, "自动重启", rebootOn,
            rebootSuppressed ? SimSuppressedState : DescribeRebootState(rebootOn),
            SimSuppressedDetail(DescribeRebootDetail(rebootCfg), rebootSuppressed)));
            bool predictCfg = _cfgPredictEnabled != null && _cfgPredictEnabled.Value;
            bool predictSuppressed = predictCfg && _simSuppressed.Contains(FunctionAutoPredict);
            bool predictOn = predictCfg && !predictSuppressed;
            list.Add(Function(FunctionAutoPredict, "预测矩阵", predictOn,
            predictSuppressed ? SimSuppressedState : DescribePredictState(predictOn),
            SimSuppressedDetail(DescribePredictDetail(), predictSuppressed)));
            // 活动推图不受主模拟守卫约束：它本来就要在活动模拟里跑。
            bool eventPushOn = _cfgEventPushEnabled != null && _cfgEventPushEnabled.Value;
            list.Add(Function(FunctionAutoEventPush, "活动推图", eventPushOn,
            _autoEventPush == null ? "已关闭" : (_autoEventPush.State ?? ""),
            _autoEventPush == null ? "" : _autoEventPush.DetailText()));
        }
        /// <summary>被主模拟守卫暂停时的 State 文案（autoReboot / autoPredict 共用）。</summary>
        private const string SimSuppressedState = "已暂停（非主模拟）";
        /// <summary>被主模拟守卫暂停时给 Detail 末尾补一句说明，未暂停时原样返回。</summary>
        private static string SimSuppressedDetail(string detail, bool suppressed)        {
            if (!suppressed) return detail ?? "";
            return (detail ?? "") + " · 非主模拟已暂停";
        }
        /// <summary>预测矩阵的 State：开时追加「· 已接管」。契约只给它 开 / 关 两种主态。</summary>
        private string DescribePredictState(bool on)        {
            if (!on) return "已关闭";
            bool linked = _autoPredict != null && _autoPredict.Linked;
            return linked ? "运行中 · 已接管" : "运行中 · 等待接管";
        }
        /// <summary>预测矩阵的 Detail：目标 / 等级；没有目标时说清在等什么。</summary>
        private string DescribePredictDetail()        {
            if (_autoPredict == null) return "等待游戏解锁";
            string extra = " · 直接升级 " + _autoPredict.Promotions.ToString(CultureInfo.InvariantCulture) + " 次";
            string unit = _autoPredict.Unit;
            if (string.IsNullOrEmpty(unit)) return "等待游戏解锁" + extra;
            return string.Format("目标 {0} · Lv{1}/{2}", unit,
            _autoPredict.Level.ToString(CultureInfo.InvariantCulture),
            _autoPredict.MaxLevel.ToString(CultureInfo.InvariantCulture)) + extra;
        }
        /// <summary>
        /// 自动重启的 State：契约只定义「已关闭」/「运行中」/「等待就绪」三种，
        /// 「重启收尾中」这种中间态放进 Detail，避免前端按两种 state 分支时对不上。
        /// </summary>
        private string DescribeRebootState(bool on)        {
            if (!on) return "已关闭";
            return _autoReboot.Ready ? "运行中" : "等待就绪";
        }
        /// <summary>自动重启的 Detail：就绪进度（飞升罐 3 / 2 · 熵比特 41），必要时追加已买项数。</summary>
        /// <summary>
        /// 把重启条件压成一行摘要，形如「开关✔ 飞升✘ 时光✔ 闸门✘(等待新宇宙) 冷却✘42s 时间✔ 罐✔」。
        /// 全部读取都包在 try 里：这里的任何异常都不能冒出去影响状态推送。
        /// </summary>
        private string RebootConditionSummary()        {
            var sb = new System.Text.StringBuilder();
            Action<string, bool, string> tag = (name, ok, extra) => {
                sb.Append(' ').Append(ok ? '✔' : '✘');
                // ✔/✘ 放在名字前面更省宽度，但可读性差；这里用「名字+符号」
                sb.Length -= 2;
                sb.Append(name).Append(ok ? "✔" : "✘");
                if (!ok && !string.IsNullOrEmpty(extra)) sb.Append('(').Append(extra).Append(')');
            }
            ;
            tag("开关", _cfgRebootEnabled != null && _cfgRebootEnabled.Value, "已关");
            bool ascending = false;
            try {
                ascending = _autoReboot != null && _autoReboot.IsAscendingNow();
            }
            catch {
            }
            tag("飞升", !ascending, "进行中");
            bool warp = false;
            try {
                warp = _autoReboot != null && _autoReboot.TimeWarpNow();
            }
            catch {
            }
            tag("时光", !warp, "播放中");
            string gateReason;
            bool gated = AutomationGate.Blocked(out gateReason);
            tag("闸门", !gated, gateReason);
            double cd = 0;
            try {
                cd = _autoReboot == null ? 0 : _autoReboot.CooldownLeftSeconds();
            }
            catch {
            }
            tag("冷却", cd <= 0, cd.ToString("0") + "s");
            bool timeUp = true;
            try {
                timeUp = _autoReboot == null || _autoReboot.TimeConditionMet();
            }
            catch {
            }
            tag("时间", timeUp, "未到");
            bool fillsOk = false;
            try {
                fillsOk = _autoReboot != null && _autoReboot.FillsConditionMet();
            }
            catch {
            }
            tag("罐", fillsOk, "未满");
            return "条件" + sb.ToString();
        }
        private string DescribeRebootDetail(bool on)        {
            if (_autoReboot == null) return "飞升罐 0 / 0";
            string text = RebootModePrefix() + string.Format("飞升罐 {0} / {1} · 熵比特 {2}",
            NumText(_autoReboot.Fills), NumText(_autoReboot.FillsNeeded), NumText(_autoReboot.Entrobits));
            long bought = _autoReboot.RealityBought;
            if (bought > 0) {
                text += " · 已买 " + bought.ToString() + " 项现实升级";
            }
            if (_autoReboot.PendingBuy) {
                text += " · 重启收尾中";
            }
            // 重启条件逐条摘要：拼进这行已有文案，不改状态协议、不改前端脚本
            // （之前新增状态字段曾把管道写坏，前端回调也曾卡死整个界面）。
            try {
                string cond = RebootConditionSummary();
                if (!string.IsNullOrEmpty(cond)) text += " ｜ " + cond;
            }
            catch {
            }
            return text;
        }
        /// <summary>
        /// 自动重启详情行的模式前缀：auto 返回空串（旧文案一字不改），
        /// time 形如「按时间 · 还需 12 分 · 」，fills 形如「按填充 · 目标 40 · 」。
        /// </summary>
        private string RebootModePrefix()        {
            if (_autoReboot == null) return "";
            string mode = _autoReboot.Mode;
            if (mode == "time") {
                int left = _autoReboot.TimeLeftSeconds;
                if (left < 0) {
                    return "按时间 · 时间已到 · ";
                }
                string leftText = left >= 60 ? ((left + 59) / 60) + " 分" : left + " 秒";
                return "按时间 · 还需 " + leftText + " · ";
            }
            if (mode == "fills") {
                return _autoReboot.FillsTarget > 0 ? "按填充 · 目标 " + _autoReboot.FillsTarget.ToString(CultureInfo.InvariantCulture) + " · " : "按填充 · 跟随游戏 · ";
            }
            return _autoReboot.SuggestReady ? "按系统建议 · 已建议 · " : "按系统建议 · 等系统建议 · ";
        }
        /// <summary>读数格式化：整数不显示小数，大数用三位有效数字，避免详情行过长。</summary>
        private static string NumText(double v)        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "0";
            if (v >= 1e6) return v.ToString("0.00e+0", CultureInfo.InvariantCulture);
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }
        private string DescribeRewardState(bool fillUp, bool offlineOn)        {
            if (fillUp && offlineOn) return "加速续满 + 离线领取";
            if (fillUp) return "仅加速续满";
            if (offlineOn) return "仅离线领取";
            return "已关闭";
        }
        private string DescribeRewardDetail(bool fillUp, bool offlineOn)        {
            if (!fillUp && !offlineOn) return "未启用";
            string last = _autoReward == null ? null : _autoReward.LastAction;
            return string.IsNullOrWhiteSpace(last) ? "尚无动作" : "最近：" + last;
        }
        private string DescribeNanobotState()        {
            if (_autoReward == null) return "未初始化";
            string charges = "余 " + _autoReward.NanobotCharges + " 次";
            // 关闭时主行必须是「已关闭」，次数放副行，否则卡片头上会只剩「余 N 次 / 已关闭」，
            // 和另外四个函数卡的主从关系相反。
            if (!_autoReward.NanobotActive) return "已关闭";
            string state = _autoReward.NanobotState ?? "";
            if (state == "ACTIVE") return "运行中 · " + charges;
            if (state == "COOLDOWN") return charges + " · 充值 " + RechargeModeToText(_autoReward.NanobotRecharge);
            return charges;
        }
        private string DescribeNanobotDetail()        {
            if (_autoReward == null) return "";
            if (!_autoReward.NanobotActive) return "剩余次数 " + _autoReward.NanobotCharges;
            string state = _autoReward.NanobotState ?? "";
            if (state == "READY") {
                return _autoReward.NanobotCharges > 0 ? "已就绪，将立即启动" : "已就绪，等待免费冷却补次数";
            }
            if (state == "ACTIVE") return "机器人运行中";
            if (state == "COOLDOWN") {
                return "冷却中，剩 " + Math.Round(_autoReward.NanobotCooldownSeconds) + " 秒";
            }
            return "状态未知";
        }
        // ================= 点击（移植自原 Plugin.cs，语义不变） =================
        /// <summary>
        /// 执行一次点击。（移植自原 Plugin.cs:240-321，语义保真）
        /// 优先使用场景实例，失败则退回静态方法；
        /// 两条路径最终都会走到游戏自己的 ExecuteTriggerBackgroundTap。
        ///
        /// 多货币（多选）：每次点击按轮转顺序取一个「属于当前仿真」的目标，
        /// 再用它的 ClickerType / CurrencyType 调游戏；不属于当前仿真的目标会被跳过。
        /// 收益确认改为「同时采样 bank.a/b/e/f 四个槽位，取增量最大的那个」，
        /// 因为游戏在「事件场景」下会互换 Dino/Sci 与 e/f 的对应关系
        /// （见 TapClasses.cs:648-671），写死单一槽位会误判为未入账。
        /// </summary>
        /// <summary>
        /// 进度条型节点（nodeType=PROGRESS_BAR）的自动点击。
        ///
        /// 真机实测（pollen 的蜜蜂，dVar3=45 秒）：
        ///   买了之后 <c>running</c> 仍是 false、progress 是 0 —— 不会自己跑；
        ///   调 <c>UIProgbarItem.TryTriggerItem(1, false)</c> 后 running 变 true、进度开始爬升；
        ///   跑满一圈结算完 running 又变回 false，必须再点一次。
        ///   这就是玩家说的「手动点一下它才跑条，跑满了给货币」。
        ///
        /// 这里用的就是节点被点击时走的那同一个方法（TryTriggerItem 的 actionIndex=1 位，
        /// 当前节点触发掩码 11 = 0b1011，说明 1 号动作是允许的），不写任何 ItemInfo 字段。
        /// </summary>
        private void MaintainProgressBarNodes()        {
            const float Interval = 0.5f;
            const int TriggerAction = 1;
            // 实测：1 = 「让进度条跑起来」
            try {
                float now = Time.realtimeSinceStartup;
                if (now - _progbarClickAt < Interval) return;
                _progbarClickAt = now;
                if (_cfgTapProgressBar != null && !_cfgTapProgressBar.Value) return;
                // 用户关了开关
                if (!IsGameReady()) return;
                Array defs = GetProgBarDefs();
                if (defs == null || defs.Length == 0) return;
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                int clicked = 0, ownedCount = 0, runningCount = 0, noView = 0, noMethod = 0, inactiveButPresent = 0;
                for (int i = 0;
                i < defs.Length && clicked < 8;
                i++) {
                    object it = defs.GetValue(i);
                    if (it == null) continue;
                    Type t = it.GetType();
                    object ownedV = t.GetProperty("owned", F)?.GetValue(it, null);
                    double owned = ownedV == null ? 0 : ToDoubleVal(ownedV);
                    if (owned <= 0) continue;
                    ownedCount++;
                    object runV = t.GetProperty("running", F)?.GetValue(it, null);
                    if (runV is bool && (bool)runV) {
                        runningCount++;
                        continue;
                    }
                    // 已经在跑，不用点
                    object view = t.GetField("uiView", F)?.GetValue(it);
                    Component comp = view as Component;
                    if (comp == null) {
                        noView++;
                        continue;
                    }
                    // ★ 不要因为 activeInHierarchy=false 就跳过：实测跑完一圈后节点的 uiView
                    //   会处于「不可见但对象仍在」的状态，而那正是需要再点一下的时刻。
                    //   只要对象还在就直接调用入口。
                    if (!comp.gameObject.activeInHierarchy) {
                        inactiveButPresent++;
                    }
                    MethodInfo tryTrigger = comp.GetType().GetMethod("TryTriggerItem",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (tryTrigger == null) {
                        noMethod++;
                        continue;
                    }
                    try {
                        object ok = tryTrigger.Invoke(comp, new object[] {
                            TriggerAction, false }
                        );
                        if (ok is bool && (bool)ok) {
                            clicked++;
                            if (_progbarLogAt + 10f < now) {
                                _progbarLogAt = now;
                                string id = t.GetField("type", F)?.GetValue(it) as string ?? "?";
                                Log.LogInfo("[CTS Agent] 进度条自动点击：" + id +
                                "（owned=" + owned.ToString("0", CultureInfo.InvariantCulture) +
                                " · 可见=" + comp.gameObject.activeInHierarchy + "）已启动跑条");
                            }
                        }
                    }
                    catch {
                    }
                }
                // 每 15 秒报一次扫描口径，避免「点了没生效」时看不到卡在哪一步
                if (_progbarScanLogAt + 15f < now) {
                    _progbarScanLogAt = now;
                    Log.LogInfo("[CTS Agent] 进度条扫描：候选 " + defs.Length + " · 已拥有 " + ownedCount +
                    " · 已在跑 " + runningCount + " · 无视图 " + noView +
                    " · 无入口 " + noMethod + " · 本轮启动 " + clicked);
                }
            }
            catch (Exception e) {
                Log.LogWarning("[CTS Agent] 进度条自动点击异常: " + e.Message);
            }
        }
        private float _progbarClickAt;
        private float _progbarLogAt;
        private float _progbarScanLogAt;
        private Array _progBarDefsCache;
        private Array _progBarDefsSrc;
        /// <summary>
        /// 缓存「nodeType = PROGRESS_BAR」的全部条目。
        /// ★ 必须跟着 <c>ItemDefs.defs</c> 的**数组引用**一起失效：
        ///   主模拟 3183 项、活动场景只有 681 项，换场景时 defs 会重建，
        ///   旧缓存留着就会出现「活动里一个都找不到」（真机踩过：自动点击一次都没命中）。
        /// </summary>
        private Array GetProgBarDefs()        {
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Type defsT = FindType("ItemDefs");
            object defsObj = defsT?.GetField("defs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
            Array all = defsObj as Array;
            if (all == null) return null;
            if (_progBarDefsCache != null && ReferenceEquals(all, _progBarDefsSrc)) return _progBarDefsCache;
            var keep = new List<object>();
            for (int i = 0;
            i < all.Length;
            i++) {
                object it = all.GetValue(i);
                if (it == null) continue;
                object nt = it.GetType().GetField("nodeType", F)?.GetValue(it);
                if (nt != null && string.Equals(nt.ToString(), "PROGRESS_BAR", StringComparison.Ordinal)) keep.Add(it);
            }
            _progBarDefsSrc = all;
            _progBarDefsCache = keep.ToArray();
            return _progBarDefsCache;
        }
        private static double ToDoubleVal(object v)        {
            try {
                return v == null ? 0 : Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            catch {
                return 0;
            }
        }
        /// <summary>
        /// 关掉所有常驻的 <c>UIBasePanel</c>（「徽章排名加成」「确认」这类挡住操作的面板）。
        ///
        /// ★ 不用游戏自己的 <c>UIBasePanel.CloseAllPanels()</c>：它直接 foreach 列表、
        ///   不判 null，混进已销毁对象就 NullReferenceException 并中断循环，
        ///   导致后面的 <c>ActivePanel = null</c> 永远执行不到（项目里踩过）。
        ///   这里倒序遍历、过滤 destroyed，最后自己把 ActivePanel 置空。
        /// 返回实际关掉的数量，destroyed 为跳过的已销毁数量。
        /// </summary>
        private int CloseBlockingPanels(out int destroyed)        {
            destroyed = 0;
            int closed = 0;
            const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Type t = FindType("UIBasePanel");
            if (t == null) return 0;
            object listObj = t.GetField("activeBasePanels", S)?.GetValue(null);
            var list = listObj as System.Collections.IList;
            if (list == null) return 0;
            for (int i = list.Count - 1;
            i >= 0;
            i--) {
                object obj = list[i];
                var panel = obj as UnityEngine.Object;
                if (panel == null) {
                    destroyed++;
                    continue;
                }
                MethodInfo close = panel.GetType().GetMethod("ClosePanel", F);
                if (close == null) continue;
                try {
                    close.Invoke(panel, null);
                    closed++;
                }
                catch {
                }
            }
            // 游戏自己的清理只做这一步，必须补上（否则下一次 Show 会被旧引用挡住）
            try {
                t.GetField("ActivePanel", S)?.SetValue(null, null);
            }
            catch {
            }
            return closed;
        }
        private void DoTap(bool manual)        {
            try {
                // 顺手维护「进度条型节点」：这类节点买了之后 running 仍是 false，
                // 必须点一下才开始跑条（活动里的蜜蜂就是这种）。放在点击节拍里最自然。
                MaintainProgressBarNodes();
                if (!IsGameReady()) {
                    _notReadySkips++;
                    if (manual) {
                        Log.LogWarning("[CTS Agent] 游戏尚未就绪（GameController.UI 未初始化），已跳过");
                    }
                    return;
                }
                if (_respectLimit && !AllowTapInput()) {
                    _limitSkips++;
                    if (manual) {
                        Log.LogWarning("[CTS Agent] 已达游戏每秒点击上限，本次跳过");
                    }
                    return;
                }
                var pos = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                // 按当前模拟自动轮转：取下一个适用货币（口径见 TapTargetsNow）。
                // 一个适用货币都取不到时返回 null —— 此时不点击、只记一次 simSkip，
                // 因为点了也不会入账（游戏的 UpdateStat 根本不会把该槽位算进当前仿真）。
                string target = NextValidTarget();
                if (target == null) {
                    _simSkips++;
                    if (manual) {
                        Log.LogWarning($"[CTS Agent] 当前仿真为 {DescribeSim(_simType)}，" + "读不到任何适用货币，已跳过本次点击");
                    }
                    return;
                }
                var want = TargetToClickerType(target);
                // 点击前后各采样 bank 的 a/b/e/f，用于精确测量本次点击的真实收益。
                // 两次采样位于同一次 Update 调用内，中间不会插入 Calculator.FixedUpdate，
                // 因此差值纯来自本次点击，不受被动收入干扰。
                ReadAllBanks(out var before);
                bool done = false;
                string via = "";
                Exception tapError = null;
                // ★ 必须先记账再弹提示：游戏自己的 ExecuteTriggerBackgroundTap 在最后一步
                //   调用 GameController.UI.Popups.ShowCurrencyMessage(...)，而 UIPopupManager
                //   对「非 EVO 货币」取不到目标图标时会抛 NullReferenceException
                //   （UIPopupManager.GetCurrencyTarget）。该异常发生在记账
                //   （CreditTapValue / bank 入账）之后，所以钱已到手，只是提示弹不出来。
                //   这里捕获它并视作成功，避免把真实入账的点击记成失败。
                try {
                    if (_cfgUseSceneInstance.Value && want != TapEmptySpace.ClickerType.ALL) {
                        var inst = FindTapInstance(want);
                        if (inst != null && inst.type == want) {
                            // 场景实例的 type 固定、不能改；类型不符时改走静态路径，
                            // 否则点的是实例自身的货币而不是用户选的目标。
                            inst.TriggerBackgroundTap(pos);
                            done = true;
                            via = $"instance({inst.type})";
                        }
                    }
                    if (!done) {
                        // via 必须在调用前写好：游戏在该调用内部抛异常时，后面那句赋值不会执行。
                        via = $"static({want})";
                        TapEmptySpace.ExecuteTriggerBackgroundTap( pos, want, 1.0, TargetToCurrencyType(target));
                    }
                }
                catch (Exception ex) {
                    // 只在「确实已经发生入账」时才吞掉异常（见下方 before/after 比对）；
                    // 这里先记下来，等采样完再决定是否算失败。
                    tapError = ex;
                }
                ReadAllBanks(out var after);
                // 找出本次真正增加的槽位（正常只有一两个）
                double bestDelta = double.NegativeInfinity;
                string bestKey = "";
                for (int i = 0;
                i < BankKeys.Length;
                i++) {
                    double b = before[i], a = after[i];
                    if (double.IsNaN(b) || double.IsNaN(a)) {
                        continue;
                    }
                    double d = a - b;
                    if (d > bestDelta) {
                        bestDelta = d;
                        bestKey = BankKeys[i];
                    }
                }
                if (!double.IsInfinity(bestDelta)) {
                    _lastDeltaLog = bestDelta;
                    if (bestDelta > 0) {
                        _lastTapGainKey = bestKey;
                        // 换算出本次点击后的绝对量级
                        int idx = Array.IndexOf(BankKeys, bestKey);
                        _lastTapGainLog = after[idx];
                    }
                }
                // 入账判定（两种证据，任一成立即算钱已到手）：
                //   ① 银行槽位量级确实增长了 —— 最直接；
                //   ② 异常栈里已经出现 ShowCurrencyMessage / ShowSfx：游戏的分发顺序是
                //      CreditTapValue（入账）→ PlaySfx → ShowCurrencyMessage，所以能走到弹提示
                //      就说明入账早已完成，只是量级差太小（小货币、ALL 随机挑到低量级槽位）
                //      落在双精度噪声里没测出来。
                bool banked = !double.IsInfinity(bestDelta) && bestDelta > 0;
                if (!banked && tapError != null && TapReachedPopup(tapError)) {
                    banked = true;
                }
                if (banked) {
                    _verifiedTaps++;
                    // 量级差测不出来时（bestDelta <= 0），至少把槽位标成当前目标，
                    // 免得日志里显示出上一次点击的旧槽位。
                    if (bestKey.Length == 0) {
                        string wantKey = BankSlotOfTarget(target);
                        _lastTapGainKey = wantKey;
                        if (after != null) {
                            int wi = Array.IndexOf(BankKeys, wantKey);
                            if (wi >= 0) {
                                _lastTapGainLog = after[wi];
                            }
                        }
                    }
                }
                if (tapError != null && !banked) {
                    throw tapError;
                }
                if (tapError != null && _popupWarnCount < PopupWarnLimit) {
                    _popupWarnCount++;
                    Log.LogWarning("[CTS Agent] 点击已入账，但游戏的货币飘字提示抛异常（已知：" +
                    "非 EVO 货币时 UIPopupManager.GetCurrencyTarget 取不到图标）：" +
                    tapError.GetType().Name);
                }
                _tapCount++;
                _rateCount++;
                if (manual) {
                    Log.LogInfo($"[CTS Agent] 手动点击成功，经由 {via}（累计 {_tapCount} 次，" +
                    $"本次收益量级 {FormatLog10(_lastDeltaLog)}，" +
                    $"槽位 {_lastTapGainKey} 当前量级 {FormatLog10(_lastTapGainLog)}）");
                }
            }
            catch (Exception e) {
                _failCount++;
                _lastError = e.GetType().Name + ": " + e.Message;
                if (manual || _failCount <= 3 || _failCount % 200 == 0) {
                    Log.LogError($"[CTS Agent] 点击异常（第 {_failCount} 次）: {e}");
                }
            }
        }
        // ================= 游戏状态读取（全部只读） =================
        /// <summary>场景实例缓存（移植自原 Plugin.cs:91-93）。</summary>
        private static TapEmptySpace _cachedTap;
        private static TapEmptySpace.ClickerType _cachedTapWant;
        private static float _cacheAge = 999f;
        private const float CacheSeconds = 5f;
        /// <summary>
        /// 找场景里的 TapEmptySpace 实例（移植自原 Plugin.cs:325-359）。
        /// want 是本次想点的货币类型：优先找类型完全一致的实例，
        /// 找不到再退回「任意非 None 类型」的实例（游戏内部会按 type 分发，
        /// 因此退回实例的行为依然由游戏自己决定，不会凭空改变货币语义）。
        /// </summary>
        private static TapEmptySpace FindTapInstance(TapEmptySpace.ClickerType want)        {
            if (_cachedTap != null && _cachedTapWant == want && _cacheAge < CacheSeconds) {
                return _cachedTap;
            }
            _cacheAge = 0f;
            TapEmptySpace best = null, fallback = null;
            try {
                foreach (var t in Resources.FindObjectsOfTypeAll<TapEmptySpace>()) {
                    if (t == null || !t.allowTap) {
                        continue;
                    }
                    if (t.type == want) {
                        best = t;
                        break;
                    }
                    if (fallback == null && t.type != TapEmptySpace.ClickerType.None) {
                        fallback = t;
                    }
                }
            }
            catch (Exception e) {
                Log.LogWarning($"[CTS Agent] 搜索 TapEmptySpace 失败: {e.Message}");
            }
            _cachedTap = best ?? fallback;
            _cachedTapWant = want;
            return _cachedTap;
        }
        private static bool? _cachedReady;
        private static float _readyCacheAge;
        /// <summary>
        /// 检查游戏是否已就绪到可以安全点击（移植自原 Plugin.cs:370-400）。
        /// ExecuteTriggerBackgroundTap 的最后一步会访问 GameController.UI.Popups 显示飘字，
        /// 若 UI 尚未初始化就会抛 NullReferenceException（IL 偏移 0x345）。
        /// 货币入账发生在该步之前，因此不影响收益，但会刷错误日志，故提前拦截。
        /// </summary>
        private static bool IsGameReady()        {
            if (_cachedReady.HasValue && _readyCacheAge < 0.5f) {
                return _cachedReady.Value;
            }
            _readyCacheAge = 0f;
            bool ready = false;
            try {
                var gc = FindType("GameController");
                if (gc != null) {
                    var uiField = gc.GetField("UI", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (uiField != null) {
                        var ui = uiField.GetValue(null);
                        ready = ui != null && !(ui is UnityEngine.Object uo && uo == null);
                    }
                }
            }
            catch {
                ready = false;
            }
            _cachedReady = ready;
            return ready;
        }
        private static MethodInfo _allowTapMethod;
        /// <summary>读取游戏的点击限流判定（移植自原 Plugin.cs:405-429，不会推进计数器以外的状态）。</summary>
        private static bool AllowTapInput()        {
            try {
                var calc = GetCalculator();
                if (calc == null) {
                    return true;
                }
                if (_allowTapMethod == null) {
                    _allowTapMethod = calc.GetType().GetMethod("AllowTapInput", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                if (_allowTapMethod == null) {
                    return true;
                }
                return (bool)_allowTapMethod.Invoke(calc, null);
            }
            catch {
                return true;
            }
        }
        private static object _calcInstance;
        private static PropertyInfo _bankProp;
        private static readonly Dictionary<string, PropertyInfo> _bankSlotProps = new Dictionary<string, PropertyInfo>();
        /// <summary>e / f 是 double 字段而非属性，故属性查不到时回落到字段。</summary>
        private static readonly Dictionary<string, FieldInfo> _bankSlotFields = new Dictionary<string, FieldInfo>();
        private static PropertyInfo _mantissaProp;
        private static PropertyInfo _exponentProp;
        /// <summary>bank 里承载货币的槽位字母，顺序与 ReadAllBanks 的输出一一对应。</summary>
        private static readonly string[] BankKeys = {
            "a", "b", "e", "f" }
        ;
        private static object GetCalculator()        {
            if (_calcInstance != null && !(_calcInstance is UnityEngine.Object uo && uo == null)) {
                return _calcInstance;
            }
            _calcInstance = GetSingletonInstance("Calculator");
            return _calcInstance;
        }
        /// <summary>读取 bank 中某个槽位（"a"/"b"/"e"/"f"）的量级 log10(value)；失败返回 NaN。</summary>
        private static double ReadBankSlotLog10(string key)        {
            try {
                var calc = GetCalculator();
                if (calc == null) {
                    return double.NaN;
                }
                var ct = calc.GetType();
                if (_bankProp == null) {
                    _bankProp = ct.GetProperty("bank", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                if (_bankProp == null) {
                    return double.NaN;
                }
                var bank = _bankProp.GetValue(calc, null);
                if (bank == null) {
                    return double.NaN;
                }
                // Cry 的成员不统一：a / b 是 BigDouble 属性，而 e / f 是 double 公有字段
                // （已用 Mono.Cecil 核对 Assembly-CSharp：Cry 有 _a/_b + backingA/B 与
                //   属性 a、b，另有 c/d/e/f/g/h 六个 double 字段）。只取属性会漏掉 e/f。
                object slot = null;
                PropertyInfo slotProp;
                if (!_bankSlotProps.TryGetValue(key, out slotProp)) {
                    slotProp = bank.GetType().GetProperty(key, BindingFlags.Public | BindingFlags.Instance);
                    _bankSlotProps[key] = slotProp;
                }
                if (slotProp != null) {
                    slot = slotProp.GetValue(bank, null);
                }
                else {
                    FieldInfo slotField;
                    if (!_bankSlotFields.TryGetValue(key, out slotField)) {
                        slotField = bank.GetType().GetField(key, BindingFlags.Public | BindingFlags.Instance);
                        _bankSlotFields[key] = slotField;
                    }
                    if (slotField == null) {
                        return double.NaN;
                    }
                    slot = slotField.GetValue(bank);
                }
                if (slot == null) {
                    return double.NaN;
                }
                // 已经是原生浮点的槽位（e / f）：直接取 log10
                if (slot is double rawDouble) {
                    return rawDouble > 0 && !double.IsNaN(rawDouble) ? Math.Log10(rawDouble) : double.NaN;
                }
                if (slot is float rawFloat) {
                    return rawFloat > 0 && !float.IsNaN(rawFloat) ? Math.Log10(rawFloat) : double.NaN;
                }
                var big = slot;
                var bt = big.GetType();
                if (_mantissaProp == null) {
                    _mantissaProp = bt.GetProperty("Mantissa", BindingFlags.Public | BindingFlags.Instance);
                }
                if (_exponentProp == null) {
                    _exponentProp = bt.GetProperty("Exponent", BindingFlags.Public | BindingFlags.Instance);
                }
                if (_mantissaProp == null || _exponentProp == null) {
                    return double.NaN;
                }
                double mantissa = Convert.ToDouble(_mantissaProp.GetValue(big, null));
                long exponent = Convert.ToInt64(_exponentProp.GetValue(big, null));
                if (mantissa <= 0 || double.IsNaN(mantissa)) {
                    return double.NaN;
                }
                // BreakInfinity.BigDouble 无法直接转 double（可达 1e160+），
                // 但它暴露 Mantissa / Exponent，故用 exponent + log10(mantissa) 精确表示数量级。
                return exponent + Math.Log10(mantissa);
            }
            catch {
                return double.NaN;
            }
        }
        /// <summary>
        /// 一次采样 bank 的 a/b/e/f 四个槽位（顺序同 <see cref="BankKeys"/>）。
        /// 单次点击的收益确认必须同时看这四个槽位：游戏在「事件场景」下会互换
        /// Dino/Sci 与 e/f 的对应关系（见 TapClasses.cs:648-671），写死单一槽位会误判。
        /// </summary>
        private static void ReadAllBanks(out double[] values)        {
            values = new double[BankKeys.Length];
            for (int i = 0;
            i < BankKeys.Length;
            i++) {
                values[i] = ReadBankSlotLog10(BankKeys[i]);
            }
        }
        /// <summary>
        /// 判断异常是否来自「入账之后」的弹提示/音效阶段。
        /// 游戏 ExecuteTriggerBackgroundTap 的顺序是 CreditTapValue → PlaySfx → ShowCurrencyMessage，
        /// 所以栈里出现弹提示/音效即证明入账已经完成（非 EVO 时 UIPopupManager 取不到图标会 NRE）。
        /// </summary>
        private static bool TapReachedPopup(Exception ex)        {
            for (Exception e = ex;
            e != null;
            e = e.InnerException) {
                string st = e.StackTrace;
                if (string.IsNullOrEmpty(st)) {
                    continue;
                }
                if (st.Contains("ShowCurrencyMessage") || st.Contains("UIPopupManager") || st.Contains("ShowSfx") || st.Contains("PlaySfx")) {
                    return true;
                }
            }
            return false;
        }
        /// <summary>
        /// 某个点击目标所对应的 bank 槽位字母（用于状态回报里显示「该货币当前量级」）。
        /// 槽位由 TapEmptySpace.DoCurrencyHelper 决定，**不随模拟变化**：EVO→a / IDEA→b / SCI→e / DINO→f。
        /// 旧实现在事件场景把 sci/dino 对调成 f/e，与游戏不符，已按 <see cref="CurrencyTable"/> 口径修正。
        /// </summary>
        private static string BankSlotOfTarget(string target)        {
            string slot;
            string name;
            if (CurrencyTable.TryGet(target, out slot, out name)) {
                return slot;
            }
            // 兜底：CurrencyTable 只读反射失败时仍给出恒定槽位。
            switch (target) {
                case "idea": return "b";
                case "sci": return "e";
                case "dino": return "f";
                default: return "a";
            }
        }
        /// <summary>
        /// 采样「每个已选目标」当前的货币量级，拼成 "evo:1.61e168,idea:2.57e152"。
        /// 多选时前端要逐个显示各货币量级；只上报轮转到的那个槽位会全部显示成同一个数。
        /// 取不到值的目标直接省略（前端会显示 —）。
        /// 与 <see cref="BuildBanks"/> 口径一致：先按当前模拟过滤，不适用该模拟的目标不报量级
        /// （否则恐龙模拟下 evo/idea 槽位里残留的旧数字会被前端当成「熵 / 想法」渲染出来）。
        /// </summary>
        private string BuildBankLog10Map()        {
            CurrencyTable.SetSimHint(_simType);
            string[] targets = SplitTargets("");
            var parts = new List<string>(targets.Length);
            for (int i = 0;
            i < targets.Length;
            i++) {
                if (targets[i].Length == 0) {
                    continue;
                }
                string text = FormatLog10(ReadBankSlotLog10(BankSlotOfTarget(targets[i])));
                if (text.Length > 0) {
                    parts.Add(targets[i] + ":" + text);
                }
            }
            return string.Join(",", parts.ToArray());
        }
        /// <summary>
        /// 拼装「当前模拟的货币及数量」，只输出**当前模拟适用**的货币：
        ///   主进化 "熵 1.61e168;想法 2.57e152"
        ///   恐龙   "突变 3.14e40;化石 8.40e39"
        ///   超越   "星尘 …;能量 …;暗物质 …"
        ///   事件   "币一 …;币二 …"（名字取活动数据的本地化译名）
        /// 名称与适用集合全部由 <see cref="CurrencyTable"/> 从当前模拟推导（前端只按 ; 与最后一个空格切分）。
        /// 取不到值的货币整段省略；全取不到返回空串。
        /// 输出只含名称、空格、数字与分号，绝不含引号/反斜杠/换行，故不会破坏 MiniJson 协议。
        /// </summary>
        private string BuildBanks()        {
            CurrencyTable.SetSimHint(_simType);
            var parts = new List<string>(4);
            for (int i = 0;
            i < AllTapTargets.Length;
            i++) {
                string target = AllTapTargets[i];
                string slot;
                string name;
                if (!CurrencyTable.TryGet(target, out slot, out name) || name.Length == 0) {
                    continue;
                }
                string text = FormatLog10(ReadBankSlotLog10(slot));
                if (text.Length == 0) {
                    continue;
                }
                parts.Add(name + " " + text);
            }
            return string.Join(";", parts.ToArray());
        }
        /// <summary>
        /// debugCurrency 的输出（只读）：一行诊断，形如
        /// 货币诊断：仿真 主进化(main) · 数量 2 · 适用 evo,idea · evo=熵(a,1.61e168) idea=想法(b,2.57e152) sci=—(e,—) dino=—(f,—)
        /// 取不到量级写 —，不适用的目标名写 —。
        /// 行尾追加「· 回落 N 个(evo,dino)」：这些槽位的名字是插件自造的（游戏没给真名）。
        /// </summary>
        private string DiagnoseCurrency()        {
            string sim = _simType ?? "";
            string applicable = CurrencyTable.ApplicableTargetsCsv();
            var sb = new StringBuilder(256);
            sb.Append("货币诊断：仿真 ").Append(DescribeSim(sim)) .Append('(').Append(sim.Length > 0 ? sim : "?").Append(')') .Append(" · 数量 ").Append(CurrencyTable.CurrentCount().ToString(CultureInfo.InvariantCulture)) .Append(" · 适用 ").Append(applicable.Length > 0 ? applicable : "—") .Append(" · ");
            for (int i = 0;
            i < AllTapTargets.Length;
            i++) {
                string target = AllTapTargets[i];
                string slot;
                string name;
                bool ok = CurrencyTable.TryGet(target, out slot, out name);
                if (slot.Length == 0) {
                    slot = BankSlotOfTarget(target);
                }
                string level = FormatLog10(ReadBankSlotLog10(slot));
                sb.Append(target).Append('=').Append(ok ? name : "—") .Append('(').Append(slot).Append(',') .Append(level.Length > 0 ? level : "—").Append(") ");
            }
            // 本次实际会点的目标：兜底（所选目标都不适用）时能一眼看出来点了哪个货币。
            sb.Append("· 本次点击 → ").Append(CurrentTapTarget());
            // 行尾追加：哪些目标用的是自造名（游戏没给真名），避免把自造名当成游戏真名。
            sb.Append(" · 回落 ").Append(CurrencyTable.DescribeFallback());
            return sb.ToString().TrimEnd();
        }
        /// <summary>
        /// 只读反射把一条活动数据打印所需的信息一次读齐（样例行与资产概况行共用，避免重复反射）。
        /// 任何成员取不到都退化成空串/0/false/「未知」，绝不抛。
        /// </summary>
        private static EventDataSample ReadEventDataSample(object data, System.Collections.IList prefabs)        {
            var snap = new EventDataSample();
            snap.Name = DebugReadText(data, "LTE_Name").Trim();
            snap.CurrencyCount = DebugReadInt(data, "currencyCount");
            for (int k = 0;
            k < EventCurrencyKeyNames.Length;
            k++) {
                snap.Keys[k] = DebugReadText(data, EventCurrencyKeyNames[k]).Trim();
                if (snap.Keys[k].Length > 0) {
                    snap.HasAnyKey = true;
                }
            }
            for (int k = 0;
            k < EventSpriteMemberNames.Length;
            k++) {
                snap.Sprites[k] = DebugReadMember(data, EventSpriteMemberNames[k]) != null;
                if (snap.Sprites[k]) {
                    snap.HasAnySprite = true;
                }
            }
            snap.HasTitle = DebugReadText(data, "titleTxt").Trim().Length > 0;
            snap.HasSubject = DebugReadText(data, "subjectTxt").Trim().Length > 0;
            snap.Prefab = PrefabStateOf(prefabs, snap.Name);
            return snap;
        }
        /// <summary>四枚 Sprite 字段的有无串，形如「有有有无」（顺序同 EventSpriteMemberNames）。</summary>
        private static string SpriteFlagsOf(EventDataSample snap)        {
            var sb = new StringBuilder(snap.Sprites.Length);
            for (int k = 0;
            k < snap.Sprites.Length;
            k++) {
                sb.Append(snap.Sprites[k] ? '有' : '无');
            }
            return sb.ToString();
        }
        /// <summary>
        /// 图元（ltePrefabData）匹配：列表取不到为「图元未知」，取到但无 lteName 匹配为「图元无」。
        /// 只读遍历，绝不抛。
        /// </summary>
        private static string PrefabStateOf(System.Collections.IList prefabs, string lteName)        {
            if (prefabs == null) {
                return "图元未知";
            }
            if (lteName.Length == 0) {
                return "图元无";
            }
            try {
                for (int i = 0;
                i < prefabs.Count;
                i++) {
                    object p = prefabs[i];
                    if (p == null) {
                        continue;
                    }
                    if (string.Equals(DebugReadText(p, "lteName").Trim(), lteName, StringComparison.Ordinal)) {
                        return "图元有";
                    }
                }
            }
            catch {
                // 诊断用：遍历失败按「未知」处理
                return "图元未知";
            }
            return "图元无";
        }
        /// <summary>活动数据里的货币 key 字段名，下标即第几号币（0 基）。</summary>
        private static readonly string[] EventCurrencyKeyNames = {
            "currencyOneKey", "currencyTwoKey", "currencyThreeKey", "currencyFourKey" }
        ;
        /// <summary>活动数据样例里的币序中文标签（与 EventCurrencyKeyNames 对位）。</summary>
        private static readonly string[] EventCurrencyLabels = {
            "一", "二", "三", "四" }
        ;
        /// <summary>活动数据里四个币图标（Sprite）字段名，下标与 EventCurrencyKeyNames 对位。</summary>
        private static readonly string[] EventSpriteMemberNames = {
            "currencyOne", "currencyTwo", "currencyThree", "currencyFour" }
        ;
        /// <summary>翻译链自检用的三个已知键（Calculator 与 TimeManager.ShowIdlePopup 都有调用点）。</summary>
        private static readonly string[] TranslationSelfCheckKeys = {
            "d_entropy", "d_ideas", "w_welcome_back" }
        ;
        /// <summary>
        /// debugEventData 的输出（只读）：活动数据的真证据，用来核对「活动模拟货币名」的口径。
        /// 每行形如：
        /// 活动数据：共 137 个 · 当前 loadedData=有（3 种）
        /// 活动数据样例：SummerEvent 币数 3 · 一 evt_currency_1 → 夏日贝壳（命中） · 二 evt_currency_2 → 珍珠（命中）
        /// 翻译为空或等于 key 记为「未命中」；masterLteData / lteData 取不到只打印一行不可用。
        /// 末尾固定追加「翻译链自检」一行（不可用分支同样打印），给 I2.Loc 反射链留实机证据。
        /// 全部反射读取并包在 try/catch 里，绝不抛异常；不切场景、不改存档、不写 ConfigEntry。
        /// </summary>
        /// <summary>debugEventData 单条活动的只读快照：一次反射读齐，供样例行与资产概况行复用（不重复反射）。</summary>
        private sealed class EventDataSample        {
            public string Name = "";
            public int CurrencyCount;
            public string[] Keys = new string[EventCurrencyKeyNames.Length];
            public bool[] Sprites = new bool[EventSpriteMemberNames.Length];
            public bool HasAnyKey;
            public bool HasAnySprite;
            public bool HasTitle;
            public bool HasSubject;
            public string Prefab = "图元未知";
        }
        private static string DiagnoseEventData(int maxSamples)        {
            var lines = new List<string>(maxSamples + 2);
            try {
                object server = GetSingletonInstance("LteServer");
                object master = DebugReadMember(server, "masterLteData");
                if (master == null) {
                    lines.Add("活动数据：不可用（masterLteData=null）");
                    AppendTranslationSelfCheck(lines);
                    return string.Join(((char)10).ToString(), lines.ToArray());
                }
                // lteData 是 List<LTEData>（不是数组）：先按 IList 取，取不到再回落 Array。
                System.Collections.IList all = DebugReadList(master, "lteData");
                if (all == null) {
                    lines.Add("活动数据：不可用（lteData=null）");
                    AppendTranslationSelfCheck(lines);
                    return string.Join(((char)10).ToString(), lines.ToArray());
                }
                // ltePrefabData 在循环外取一次复用；取不到为 null，图元状态一律打「未知」。
                System.Collections.IList prefabs = DebugReadList(master, "ltePrefabData");
                var samples = new List<EventDataSample>(maxSamples);
                int named = 0;
                int withCurrency = 0;
                int keylessButSprite = 0;
                for (int i = 0;
                i < all.Count;
                i++) {
                    object data = all[i];
                    if (data == null) {
                        continue;
                    }
                    EventDataSample snap = ReadEventDataSample(data, prefabs);
                    if (snap.Name.Length == 0) {
                        continue;
                    }
                    named++;
                    if (snap.CurrencyCount > 0) {
                        withCurrency++;
                    }
                    if (snap.CurrencyCount <= 0 && !snap.HasAnyKey && snap.HasAnySprite) {
                        keylessButSprite++;
                    }
                    if (samples.Count < maxSamples) {
                        samples.Add(snap);
                    }
                }
                object loaded = DebugReadMember(server, "loadedData");
                var head = new StringBuilder(96);
                head.Append("活动数据：共 ").Append(named.ToString(CultureInfo.InvariantCulture)).Append(" 个 · 当前 loadedData=");
                if (loaded == null) {
                    head.Append("无");
                }
                else {
                    int count = DebugReadInt(loaded, "currencyCount");
                    if (count <= 0) {
                        count = CountEventCurrencies(loaded);
                    }
                    head.Append("有（").Append(count.ToString(CultureInfo.InvariantCulture)).Append(" 种）");
                }
                lines.Add(head.ToString());
                for (int i = 0;
                i < samples.Count;
                i++) {
                    EventDataSample snap = samples[i];
                    var sb = new StringBuilder(260);
                    sb.Append("活动数据样例：").Append(snap.Name) .Append(" 币数 ").Append(snap.CurrencyCount.ToString(CultureInfo.InvariantCulture));
                    bool any = false;
                    for (int k = 0;
                    k < snap.Keys.Length;
                    k++) {
                        string key = snap.Keys[k];
                        if (key.Length == 0) {
                            continue;
                        }
                        string name = CurrencyTable.TranslateKeyForDiagnostics(key);
                        sb.Append(" · ").Append(EventCurrencyLabels[k]).Append(' ').Append(key) .Append(" → ").Append(name.Length > 0 ? name : "—") .Append(name.Length > 0 ? "（命中）" : "（未命中）");
                        any = true;
                    }
                    if (!any) {
                        sb.Append(" · 四枚货币 key 全为空");
                    }
                    sb.Append(" · sprite ").Append(SpriteFlagsOf(snap));
                    sb.Append(" · 标题").Append(snap.HasTitle ? "有" : "无") .Append("/内容").Append(snap.HasSubject ? "有" : "无");
                    sb.Append(" · ").Append(snap.Prefab);
                    lines.Add(sb.ToString());
                }
                if (samples.Count == 0) {
                    lines.Add("活动数据样例：无（LTE_Name 全为空）");
                }
                var sum = new StringBuilder(160);
                sum.Append("活动资产概况：条目 ").Append(named.ToString(CultureInfo.InvariantCulture)) .Append(" · currencyCount>0 的 ").Append(withCurrency.ToString(CultureInfo.InvariantCulture)) .Append(" · 四枚 key 全空但 sprite 非空的 ").Append(keylessButSprite.ToString(CultureInfo.InvariantCulture)) .Append(" · ltePrefabData 条目 ") .Append(prefabs == null ? "—" : prefabs.Count.ToString(CultureInfo.InvariantCulture));
                lines.Add(sum.ToString());
            }
            catch (Exception e) {
                lines.Add("活动数据：不可用（" + (e.InnerException?.Message ?? e.Message) + "）");
            }
            AppendTranslationSelfCheck(lines);
            return string.Join(((char)10).ToString(), lines.ToArray());
        }
        /// <summary>
        /// 翻译链自检：用 CurrencyTable 的 GetTranslation 反射链翻三个已知键，判断活动分支之外那条
        /// I2.Loc 反射链是否真的通。无论什么情况都只追加 1~2 行，绝不抛。
        /// 形如：翻译链自检：d_entropy → 熵（命中） · d_ideas → 想法（命中） · w_welcome_back → 欢迎回来（命中）
        /// </summary>
        private static void AppendTranslationSelfCheck(List<string> lines)        {
            if (lines == null) {
                return;
            }
            try {
                var sb = new StringBuilder(160);
                sb.Append("翻译链自检：");
                int hit = 0;
                for (int i = 0;
                i < TranslationSelfCheckKeys.Length;
                i++) {
                    string key = TranslationSelfCheckKeys[i];
                    string name = (CurrencyTable.TranslateKeyForDiagnostics(key) ?? "").Trim();
                    bool ok = name.Length > 0 && !string.Equals(name, key, StringComparison.Ordinal);
                    if (ok) {
                        hit++;
                    }
                    if (i > 0) {
                        sb.Append(" · ");
                    }
                    sb.Append(key).Append(" → ").Append(name.Length > 0 ? name : "—") .Append(ok ? "（命中）" : "（未命中）");
                }
                lines.Add(sb.ToString());
                if (hit == 0) {
                    lines.Add("翻译链自检：I2.Loc 反射未命中（CurrencyTable 的 GetTranslation 反射失败）");
                }
            }
            catch (Exception e) {
                lines.Add("翻译链自检：不可用（" + (e.InnerException?.Message ?? e.Message) + "）");
            }
        }
        /// <summary>
        /// 只读反射取列表成员：List&lt;T&gt; 等直接按 IList 用；非 IList 的数组兜底拷成 List&lt;object&gt;。
        /// 取不到返回 null（诊断用，绝不抛）。
        /// </summary>
        private static System.Collections.IList DebugReadList(object owner, string name)        {
            object v = DebugReadMember(owner, name);
            if (v == null) {
                return null;
            }
            System.Collections.IList list = v as System.Collections.IList;
            if (list != null) {
                return list;
            }
            Array arr = v as Array;
            if (arr == null) {
                return null;
            }
            var copy = new List<object>(arr.Length);
            for (int i = 0;
            i < arr.Length;
            i++) {
                copy.Add(arr.GetValue(i));
            }
            return copy;
        }
        /// <summary>活动数据的货币 key 有几个非空（currencyCount 取不到时的兜底）。</summary>
        private static int CountEventCurrencies(object data)        {
            int n = 0;
            for (int k = 0;
            k < EventCurrencyKeyNames.Length;
            k++) {
                if (DebugReadText(data, EventCurrencyKeyNames[k]).Trim().Length > 0) {
                    n++;
                }
            }
            return n;
        }
        /// <summary>只读反射取成员：沿继承链先字段后属性，取不到返回 null（诊断用，绝不抛）。</summary>
        private static object DebugReadMember(object owner, string name)        {
            if (owner == null || string.IsNullOrEmpty(name)) {
                return null;
            }
            try {
                var t = owner.GetType();
                while (t != null && t != typeof(object)) {
                    var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (f != null) {
                        return f.GetValue(owner);
                    }
                    var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (p != null) {
                        return p.GetValue(owner, null);
                    }
                    t = t.BaseType;
                }
            }
            catch {
                // 诊断用：取不到就当没有
            }
            return null;
        }
        /// <summary>诊断读字符串成员；取不到返回空串。</summary>
        private static string DebugReadText(object owner, string name)        {
            object v = DebugReadMember(owner, name);
            return v as string ?? "";
        }
        /// <summary>诊断读整型成员；取不到返回 0。</summary>
        private static int DebugReadInt(object owner, string name)        {
            object v = DebugReadMember(owner, name);
            if (v == null) {
                return 0;
            }
            try {
                return Convert.ToInt32(v, CultureInfo.InvariantCulture);
            }
            catch {
                return 0;
            }
        }
        /// <summary>可选的点击目标全集（顺序即界面顺序，也是轮转顺序）。</summary>
        private static readonly string[] AllTapTargets = {
            "evo", "idea", "sci", "dino" }
        ;
        /// <summary>
        /// **当前模拟下应当点击的货币**（逗号分隔，按固定顺序）。
        /// 这是需求「删除最初那版手选货币」后的唯一口径：不再读用户配置、
        /// 不再有写死的「熵/知识/化石」四选一，全部由 <see cref="CurrencyTable"/> 按当前模拟推导：
        ///   main=evo,idea / dino=sci,dino / beyond=evo,idea,sci / event=活动前 N 个币。
        /// 仿真未知（开局几帧 / 读不到）时退回全部四种，避免开局完全点不动；
        /// 这样即使后续探测失败也只会「多试点不适用的货币」而不会彻底罢工。
        /// </summary>
        private string TapTargetsNow()        {
            string sim = _simType;
            try {
                CurrencyTable.SetSimHint(sim);
                string csv = CurrencyTable.ApplicableTargetsCsv();
                if (!string.IsNullOrEmpty(csv)) {
                    return csv;
                }
            }
            catch {
            }
            // 兜底：所有货币都试（不适用者会在 NextValidTarget 里被逐个跳过）
            return string.Join(",", AllTapTargets);
        }
        /// <summary>判断单个目标字符串是否是合法取值。仅兼容旧命令用。</summary>
        private static bool IsLegalTarget(string raw)        {
            if (string.IsNullOrEmpty(raw)) {
                return false;
            }
            string t = raw.Trim().ToLowerInvariant();
            for (int i = 0;
            i < AllTapTargets.Length;
            i++) {
                if (AllTapTargets[i] == t) {
                    return true;
                }
            }
            return false;
        }
        /// <summary>
        /// 把多选串归一化成「逗号分隔、去重、按固定顺序」的规范形式。
        /// 仅用于兼容旧的 setTapTargets 命令与旧配置解析；生产点击路径改走 <see cref="TapTargetsNow"/>。
        /// </summary>
        private static string NormalizeTapTargets(string raw)        {
            var seen = new HashSet<string>();
            if (!string.IsNullOrEmpty(raw)) {
                foreach (string token in raw.Split(new[] {
                    ',', ';', '|', ' ' }
                , StringSplitOptions.RemoveEmptyEntries)) {
                    string t = token.Trim().ToLowerInvariant();
                    if (IsLegalTarget(t)) {
                        seen.Add(t);
                    }
                }
            }
            return JoinTargets(seen);
        }
        /// <summary>把目标集合按固定顺序拼成规范串；空集合返回空串（不再伪造 "evo"）。</summary>
        private static string JoinTargets(HashSet<string> set)        {
            var parts = new List<string>(4);
            for (int i = 0;
            i < AllTapTargets.Length;
            i++) {
                if (set.Contains(AllTapTargets[i])) {
                    parts.Add(AllTapTargets[i]);
                }
            }
            return string.Join(",", parts.ToArray());
        }
        /// <summary>
        /// 实际参与点击的货币 = 「用户手选」∩「当前模拟适用」。
        /// 顺序永远按 AllTapTargets（轮转顺序稳定）；交集为空时退回全部适用货币，
        /// 避免用户选了个当前模拟没有的币种之后彻底点不动。
        /// </summary>
        private string EffectiveTapTargets()        {
            string applicable = TapTargetsNow();
            string selected = NormalizeTapTargets(_cfgTapTargets == null ? "" : _cfgTapTargets.Value);
            if (selected.Length == 0) return applicable;
            var app = new HashSet<string>(applicable.Split(','));
            var keep = new List<string>(4);
            string[] sel = selected.Split(',');
            for (int i = 0;
            i < AllTapTargets.Length;
            i++) {
                string t = AllTapTargets[i];
                if (app.Contains(t) && Array.IndexOf(sel, t) >= 0) keep.Add(t);
            }
            return keep.Count == 0 ? applicable : string.Join(",", keep.ToArray());
        }
        /// <summary>把多选串拆成目标数组（已归一化；空串时用「手选 ∩ 适用」的口径）。</summary>
        private string[] SplitTargets(string raw)        {
            string norm = NormalizeTapTargets(raw);
            if (norm.Length == 0) {
                norm = EffectiveTapTargets();
            }
            return norm.Split(',');
        }
        /// <summary>
        /// 取「本次要点击的目标」：按当前模拟适用的货币轮转。
        /// 游标在每次调用时前进一格，保证多种货币被均匀点击。
        /// 货币集合由当前模拟决定（TapTargetsNow），因此不需要「所选目标都不适用」的兜底分支。
        /// 连一个适用货币都取不到时返回 null（调用方跳过本次点击）。
        /// </summary>
        private string NextValidTarget()        {
            string[] all = SplitTargets("");
            if (all.Length == 0) {
                return null;
            }
            int n = all.Length;
            for (int step = 0;
            step < n;
            step++) {
                int idx = (_targetCursor + step) % n;
                string cand = all[idx];
                if (cand.Length == 0) {
                    continue;
                }
                _targetCursor = (idx + 1) % n;
                return cand;
            }
            return null;
        }
        /// <summary>
        /// 「当前该点的目标」（只读，不推进游标），供状态回报显示量级。
        /// 货币集合由当前模拟动态推导（TapTargetsNow），因此不需要单独的兜底分支。
        /// </summary>
        private string CurrentTapTarget()        {
            string[] all = SplitTargets("");
            if (all.Length == 0) {
                return "";
            }
            int n = all.Length;
            for (int step = 0;
            step < n;
            step++) {
                int idx = (_targetCursor + step) % n;
                string cand = all[idx];
                if (!string.IsNullOrEmpty(cand)) {
                    return cand;
                }
            }
            return "";
        }
        /// <summary>仿真类型的可读名（日志用）。</summary>
        internal static string DescribeSim(string sim)        {
            switch (sim) {
                case "main": return "主进化";
                case "dino": return "恐龙";
                case "beyond": return "超越";
                case "event": return "事件";
                default: return "未知";
            }
        }
        /// <summary>
        /// 读取游戏当前仿真类型（GameScene.Simulation 静态属性）。
        /// 返回 main / dino / beyond / event / invalid（取不到时返回 ""）。
        /// 依据 iltypes 反编译：SimulationOrigin{Invalid=0,MainSimulation=1,Dinosaurs=2,Beyond=3,Event=4}。
        /// </summary>
        private static string ReadSimType()        {
            try {
                var t = FindType("GameScene");
                if (t == null) {
                    return "";
                }
                var prop = t.GetProperty("Simulation", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object v;
                if (prop != null) {
                    v = prop.GetValue(null, null);
                }
                else {
                    var f = t.GetField("<Simulation>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    v = f != null ? f.GetValue(null) : null;
                }
                if (v == null) {
                    return "";
                }
                switch (Convert.ToInt32(v, CultureInfo.InvariantCulture)) {
                    case 1: return "main";
                    case 2: return "dino";
                    case 3: return "beyond";
                    case 4: return "event";
                    case 0: return "invalid";
                    default: return "";
                }
            }
            catch {
                return "";
            }
        }
        private static TapEmptySpace.ClickerType TargetToClickerType(string target)        {
            switch (target) {
                case "idea": return TapEmptySpace.ClickerType.Idea;
                case "sci": return TapEmptySpace.ClickerType.Sci;
                case "dino": return TapEmptySpace.ClickerType.Dino;
                default: return TapEmptySpace.ClickerType.Evolution;
            }
        }
        /// <summary>
        /// 静态调用路径的 defaultType 参数：只影响游戏内部 ClickerType.ALL 分支的候选集，
        /// 单一目标时游戏不看这个参数（本插件已不再传 ALL，此参数仅作兼容保留）。
        /// </summary>
        private static CurrencyType TargetToCurrencyType(string target)        {
            switch (target) {
                case "idea": return CurrencyType.IDEA;
                case "sci": return CurrencyType.SCI;
                case "dino": return CurrencyType.DINO;
                default: return CurrencyType.EVO;
            }
        }
        /// <summary>
        /// 把 log10 数量级格式化成可读字符串。
        /// 原 Plugin.cs:540-549 输出形如 "1.234 E43"，此处按 CtsStudio 协议改为 "9.63e43"；
        /// NaN（尚未取到值）时返回空串（原实现返回 "-"，空串更贴合协议里的 lastError/bankALog10 约定）。
        /// </summary>
        private static string FormatLog10(double log10v)        {
            if (double.IsNaN(log10v)) {
                return "";
            }
            double exp = Math.Floor(log10v);
            double mant = Math.Pow(10, log10v - exp);
            return mant.ToString("F2", CultureInfo.InvariantCulture) + "e" + exp.ToString("F0", CultureInfo.InvariantCulture);
        }
        /// <summary>
        /// 只读「罗吉特 / Logits」当前值：纯静态方法调用，不 Set、不存档、无副作用。
        /// 反射查找与 <see cref="AdjustLogits(string)"/> 共用 <see cref="FindLogitsMethod"/>，保证两处口径一致。
        /// 取不到（类型/方法缺失、反射异常）返回 NaN。
        /// </summary>
        private static double ReadLogits()        {
            try {
                MethodInfo getM = FindLogitsMethod("GetLogitsCount");
                if (getM == null) {
                    return double.NaN;
                }
                object raw = getM.Invoke(null, null);
                if (raw == null) {
                    return double.NaN;
                }
                return Convert.ToDouble(raw, CultureInfo.InvariantCulture);
            }
            catch {
                return double.NaN;
            }
        }
        /// <summary>在 DooberAndLogitsDebugMenuController 上找一个公开静态方法；找不到返回 null。</summary>
        private static MethodInfo FindLogitsMethod(string name)        {
            Type menuT = FindType("DooberAndLogitsDebugMenuController");
            return menuT == null ? null : menuT.GetMethod(name, BindingFlags.Public | BindingFlags.Static);
        }
        /// <summary>
        /// 读写「罗吉特 / Logits」：游戏把它存在 stat_doober 的 owned 上，
        /// 官方调试菜单 DooberAndLogitsDebugMenuController 提供 Get/SetLogitsCount，
        /// 改完必须 SaveSystem.SaveGame()，否则退出前会被旧存档覆盖。
        /// </summary>
        private static string AdjustLogits(string value)        {
            Type menuT = FindType("DooberAndLogitsDebugMenuController");
            if (menuT == null) return "罗吉特：未找到 DooberAndLogitsDebugMenuController（游戏版本可能已改）";
            MethodInfo getM = FindLogitsMethod("GetLogitsCount");
            MethodInfo setM = FindLogitsMethod("SetLogitsCount");
            if (getM == null || setM == null) return "罗吉特：游戏缺少 GetLogitsCount / SetLogitsCount";
            double cur;
            try {
                cur = Convert.ToDouble(getM.Invoke(null, null), CultureInfo.InvariantCulture);
            }
            catch (Exception e) {
                return "罗吉特：读取失败（" + e.Message + "）";
            }
            string raw = (value ?? "").Trim();
            if (raw.Length == 0) return "罗吉特：当前 " + cur.ToString("0.###", CultureInfo.InvariantCulture);
            // 支持 "set 719" / "set:719" / "add 500" / "add:500" / "+500" / "-500" 与裸数字
            bool add = raw.StartsWith("+", StringComparison.Ordinal);
            string lower = raw.ToLowerInvariant();
            if (lower.StartsWith("add") && raw.Length > 3 && (raw[3] == ' ' || raw[3] == ':')) {
                add = true;
                raw = raw.Substring(4).Trim();
            }
            else if (lower.StartsWith("set") && raw.Length > 3 && (raw[3] == ' ' || raw[3] == ':')) {
                add = false;
                raw = raw.Substring(4).Trim();
            }
            else if (raw.StartsWith("-", StringComparison.Ordinal) && raw.Length > 1 && raw[1] != '-') {
                // 单独的 "-500" 视为扣减
                add = true;
            }
            double n;
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out n)) return "罗吉特：数值无法解析 '" + value + "'（用法：留空查询 / set 719 / add 500 / +500）";
            double target = add ? cur + n : n;
            if (target < 0) target = 0;
            try {
                setM.Invoke(null, new object[] {
                    target }
                );
            }
            catch (Exception e) {
                return "罗吉特：写入失败（" + e.Message + "）";
            }
            string saved;
            try {
                Type saveT = FindType("SaveSystem");
                MethodInfo saveM = saveT == null ? null : saveT.GetMethod("SaveGame", BindingFlags.Public | BindingFlags.Static);
                if (saveM != null) {
                    saveM.Invoke(null, null);
                    saved = "已存档";
                }
                else saved = "未找到 SaveSystem.SaveGame，尚未存档";
            }
            catch (Exception e) {
                saved = "存档异常（" + e.Message + "）";
            }
            return "罗吉特：" + cur.ToString("0.###", CultureInfo.InvariantCulture) + " → " +
            target.ToString("0.###", CultureInfo.InvariantCulture) + "（" + saved + "）";
        }
        /// <summary>等价于玩家点「参加活动」：LteServer.OnPressedJoin() 存盘后切到 EventGame 场景。</summary>
        private static string EnterEventScene()        {
            try {
                Type t = FindType("LteServer");
                if (t == null) return "进入活动失败：找不到 LteServer 类型";
                MethodInfo m = t.GetMethod("OnPressedJoin", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (m == null) return "进入活动失败：LteServer.OnPressedJoin 缺失";
                m.Invoke(null, null);
                return "已请求进入活动场景（EventGame）";
            }
            catch (Exception ex) {
                Exception inner = (ex as TargetInvocationException)?.InnerException ?? ex;
                return "进入活动失败：" + inner.GetType().Name + " " + inner.Message;
            }
        }
        // ================= 反射工具（移植自原 Plugin.cs:1020-1085） =================
        private static readonly Dictionary<string, Type> TypeCache = new Dictionary<string, Type>();
        private static Type FindType(string name)        {
            Type cached;
            if (TypeCache.TryGetValue(name, out cached)) {
                return cached;
            }
            Type found = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) {
                try {
                    var t = asm.GetType(name, false);
                    if (t != null) {
                        found = t;
                        break;
                    }
                }
                catch {
                    // 某些程序集反射会抛异常，忽略
                }
            }
            TypeCache[name] = found;
            return found;
        }
        /// <summary>沿继承链查找单例的 instance 静态成员。</summary>
        private static object GetSingletonInstance(string typeName)        {
            var t = FindType(typeName);
            if (t == null) {
                return null;
            }
            var cur = t;
            while (cur != null && cur != typeof(object)) {
                try {
                    var p = cur.GetProperty("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                    if (p != null) {
                        return p.GetValue(null, null);
                    }
                    var f = cur.GetField("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                    if (f != null) {
                        return f.GetValue(null);
                    }
                }
                catch {
                    // 忽略并继续向上
                }
                cur = cur.BaseType;
            }
            return null;
        }
    }
}
