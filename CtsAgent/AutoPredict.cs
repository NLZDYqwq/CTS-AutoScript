using System;
using System.Globalization;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using UnityEngine;

namespace CtsAgent
{
    /// <summary>
    /// 预测矩阵（自动研究 + 满级自动升级）。
    ///
    /// ── 做什么 ──
    /// 游戏自己已经写好一套完整的自动化组件
    /// <c>TuningAutomation_PredictionMatrix : MonoBehaviour</c>（全局命名空间，public），
    /// 内含 <c>RunPredictionMatrixAutomation()</c>：
    ///   snapshot.Capture → PredictionMatrixRecommendation.Evaluate →
    ///   ClaimHolders / Refine（升级）/ StartResearch / ContinueResearch。
    /// 也就是说「按系统推荐自动切换研究目标、生产满了自动升级、顺手领 Holder」的判据全在游戏里，
    /// 我们唯一要做的事就是让那个组件活在场景里，并把它的开关打开。
    ///
    /// 实机探测（Resources.FindObjectsOfTypeAll）命中 0 个实例 —— 它不在当前场景里，
    /// 所以自己建一个常驻 GameObject（DontDestroyOnLoad）挂上去，再调它的
    /// SetAutoPredictionMatrix(true) 打开。
    ///
    /// ── 怎么做的 ──
    /// 1) EnsureHosted：找类型 → 先复用游戏自己的静态 Instance（若游戏某处已经挂了）→
    ///    没有就 new GameObject + DontDestroyOnLoad + AddComponent(非泛型) → SetAutoPredictionMatrix(Enabled)。
    /// 2) Tick：Enabled 时每 0.5 秒 EnsureHosted + 刷新读数；每 1 秒把开关重新置 true
    ///    （游戏换场景 / 重启后组件可能掉状态）。Enabled 变 false 时把开关置 false 一次。
    /// 3) RunOnce：反射调私有 RunPredictionMatrixAutomation() 跑一步，给「立即执行」和测试用。
    ///
    /// ── 安全 ──
    /// 全反射实现，不 using 任何游戏类型（游戏更新改名也只是这段功能失效，不会让插件加载失败）。
    /// 全部动作发生在 Unity 主线程（Plugin.Update 调用 Tick），不开线程。
    /// 每次 Tick 都重新解析游戏对象，不跨 tick 缓存会随场景销毁的引用（唯一的缓存是自建的宿主，
    /// 用 Unity 的 == 重载判活，销毁后自动重建）。
    /// </summary>
    internal sealed class AutoPredict
    {
        private const BindingFlags All =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static;

        /// <summary>游戏里那套自动化组件的全名（全局命名空间，没有 namespace 前缀）。</summary>
        private const string HostTypeName = "TuningAutomation_PredictionMatrix";

        /// <summary>读数 + 宿主保活检查间隔（秒）。</summary>
        private const float ReadoutSeconds = 0.5f;

        /// <summary>开关重新置 true 的间隔（秒），防游戏重启后掉状态。</summary>
        private const float KeepAliveSeconds = 1f;

        /// <summary>同一条警告的节流间隔（秒）。</summary>
        private const float WarnSeconds = 30f;

        /// <summary>「有能升级的就直接升级」的扫描间隔（秒）。</summary>
        private const float PromoteScanSeconds = 0.5f;

        private readonly ManualLogSource _log;

        // ---------------- 开关（由 Plugin 从配置灌入） ----------------
        /// <summary>AutoPredict/Enabled。</summary>
        public bool Enabled;

        // ---------------- 透出给 status 的读数 ----------------
        /// <summary>宿主组件是否已经就位（游戏自己的实例或本插件创建的）。</summary>
        public bool Linked;
        /// <summary>当前研究目标的中文名（manager.ActiveResearch 的 ItemInfo.DisplayName）；空 = 没有在跑的研究。</summary>
        public string Unit = "";
        /// <summary>当前目标的等级。</summary>
        public int Level;
        /// <summary>当前目标的等级上限。</summary>
        public int MaxLevel;
        /// <summary>当前目标是否可以升级（IsPromotionReady 且未永久满级）。</summary>
        public bool PromoteReady;
        /// <summary>当前目标到满级的进度（0..1）。</summary>
        public double Progress;
        /// <summary>预测矩阵累计完成的升级次数。</summary>
        public int Upgrades;
        /// <summary>已解锁的 Holder 数量。</summary>
        public int Holders;
        /// <summary>预测速度倍率（PredictionMatrixResearchManager.PredictionSpeed）。</summary>
        public double Speed;
        /// <summary>本插件「满级就直接升级」通道累计触发的强化次数。</summary>
        public int Promotions;
        /// <summary>升级后触发推荐重算的累计次数（一个扫描周期内最多 +1，不论这一轮升了几个单位）。</summary>
        public int RecalcAfterPromote;
        /// <summary>最近一次重算结果，含时间（如「21:35:04 已重算」）；空 = 还没重算过。</summary>
        public string LastRecalc = "";

        // ---------------- 内部状态 ----------------
        private Component _host;
        /// <summary>宿主是不是本插件新建的（false = 复用了游戏自己的实例）。</summary>
        private bool _ownsHost;
        private float _readoutTimer = ReadoutSeconds;
        private float _keepAliveTimer = KeepAliveSeconds;
        private string _warnReason = "";
        private float _warnAt = -99999f;
        private bool _enabledSeen;
        private bool _takeoverLogged;
        private float _promoteTimer = PromoteScanSeconds;

        public AutoPredict(ManualLogSource log)
        {
            _log = log;
        }

        // ================= 主线程 Tick =================

        public void Tick(float dt)
        {
            string gateReason;
            if (AutomationGate.Blocked(out gateReason)) return;   // 重启/转场期间谁都不许动游戏
            if (!Enabled)
            {
                _enabledSeen = false;
                // 只在「从开到关」那一刻交还一次，避免每帧反复写游戏字段。
                if (_takeoverLogged)
                {
                    _takeoverLogged = false;
                    ApplySwitch(false);
                    LogInfo("预测矩阵 → 已交还控制（开关关闭）");
                }
                _readoutTimer = ReadoutSeconds;
                _keepAliveTimer = KeepAliveSeconds;
            }
            else
            {
                if (!_enabledSeen)
                {
                    _enabledSeen = true;
                    // 刚打开：立刻挂宿主 + 开开关，不等第一个 0.5 秒。
                    _readoutTimer = ReadoutSeconds;
                    _keepAliveTimer = KeepAliveSeconds;
                }

                _readoutTimer += dt;
                if (_readoutTimer >= ReadoutSeconds)
                {
                    _readoutTimer = 0f;
                    EnsureHosted();
                    RefreshState();
                }

                _promoteTimer += dt;
                if (_promoteTimer >= PromoteScanSeconds)
                {
                    _promoteTimer = 0f;
                    PromoteReadyUnits();
                }

                if (_host != null)
                {
                    _keepAliveTimer += dt;
                    if (_keepAliveTimer >= KeepAliveSeconds)
                    {
                        _keepAliveTimer = 0f;
                        // 游戏换场景 / 重启后组件可能掉状态，定期把开关压回 true。
                        ApplySwitch(true);
                    }
                }
                else
                {
                    RefreshState();
                }
            }
        }

        /// <summary>
        /// runFunction 的手动执行：反射调用私有 RunPredictionMatrixAutomation() 跑一步
        /// （游戏自己的完整判据：领 Holder / 升级 / 开始研究 / 继续研究）。返回中文结果。
        /// </summary>
        public string RunOnce()
        {
            try
            {
                if (_host == null) EnsureHosted();

                if (_host == null)
                {
                    string msg = "预测矩阵：宿主未就位（找不到 TuningAutomation_PredictionMatrix，或 AddComponent 失败）";
                    WarnThrottled("nohost", msg);
                    return msg;
                }

                MethodInfo run = FindMethod(_host.GetType(), "RunPredictionMatrixAutomation", 0);
                if (run == null)
                {
                    string msg = "预测矩阵：未找到 RunPredictionMatrixAutomation（游戏版本可能已改），无法手动执行";
                    WarnThrottled("nomethod", msg);
                    return msg;
                }

                Invoke(run, _host, null);
                PromoteReadyUnits();
                RefreshState();
                string text = Describe();
                LogInfo("立即预测矩阵 → " + text);
                return text;
            }
            catch (Exception e)
            {
                string msg = "预测矩阵执行失败：" + e.Message;
                WarnThrottled("run", msg);
                return msg;
            }
        }

        // ================= 宿主 =================

        /// <summary>
        /// 让 TuningAutomation_PredictionMatrix 活在场景里并把开关压成 Enabled。
        /// 拿不到类型 / AddComponent 失败只写日志，绝不抛异常。
        /// </summary>
        private void EnsureHosted()
        {
            try
            {
                Type type = TypeOf(HostTypeName);
                if (type == null)
                {
                    Linked = false;
                    WarnThrottled("notype",
                        "预测矩阵 → 未找到游戏类型 " + HostTypeName + "（本版本游戏可能没有该组件），暂不接管");
                    return;
                }

                if (_host == null)
                {
                    _host = FindExistingInstance(type);
                    _ownsHost = false;
                }

                if (_host == null)
                {
                    _host = CreateHost(type);
                    if (_host == null)
                    {
                        Linked = false;
                        return;
                    }
                    _ownsHost = true;
                }

                Linked = true;
                ApplySwitch(Enabled);

                if (!_takeoverLogged && Enabled)
                {
                    _takeoverLogged = true;
                    LogInfo("预测矩阵 → 已接管游戏推荐算法（每 0.25 秒按推荐切换研究目标，满了自动升级）" +
                            (_ownsHost ? " · 宿主由本插件创建" : " · 复用游戏自己的组件"));
                }
            }
            catch (Exception e)
            {
                Linked = false;
                WarnThrottled("ensure", "预测矩阵 → 挂载宿主失败: " + e.Message);
            }
        }

        /// <summary>先找游戏自己的实例：静态 Instance 属性，再退回场景扫描（含未激活对象）。</summary>
        private Component FindExistingInstance(Type type)
        {
            object inst = ReadStaticMember(type, "Instance");
            var comp = inst as Component;
            if (comp != null) return comp; // Unity 的 == 重载会把已销毁对象判成 null

            try
            {
                var all = Resources.FindObjectsOfTypeAll(type);
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        var c = all[i] as Component;
                        if (c != null) return c;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>新建常驻 GameObject 挂上组件（非泛型 AddComponent，不需要强类型引用）。</summary>
        private Component CreateHost(Type type)
        {
            GameObject go = null;
            try
            {
                go = new GameObject("CTS AutoPredict");
                UnityEngine.Object.DontDestroyOnLoad(go);
                var comp = go.AddComponent(type) as Component;
                if (comp == null)
                {
                    WarnThrottled("addcomp", "预测矩阵 → AddComponent(" + HostTypeName + ") 失败，未接管");
                    try { UnityEngine.Object.Destroy(go); } catch { }
                    return null;
                }
                return comp;
            }
            catch (Exception e)
            {
                WarnThrottled("create", "预测矩阵 → 创建宿主失败: " + e.Message);
                try { if (go != null) UnityEngine.Object.Destroy(go); } catch { }
                return null;
            }
        }

        /// <summary>
        /// 写游戏的开关。优先 SetAutoPredictionMatrix(bool)（它同时更新静态 session 态），
        /// 没有这个方法就退回直接写公开字段 AutoPredictionMatrix。
        /// </summary>
        private void ApplySwitch(bool value)
        {
            if (_host == null) return;
            try
            {
                MethodInfo m = FindMethod(_host.GetType(), "SetAutoPredictionMatrix", 1);
                if (m != null)
                {
                    Invoke(m, _host, new object[] { value });
                    return;
                }
                var f = _host.GetType().GetField("AutoPredictionMatrix", All);
                if (f != null) f.SetValue(_host, value);
            }
            catch (Exception e)
            {
                WarnThrottled("switch", "预测矩阵 → 写开关失败: " + e.Message);
            }
        }

        // ================= 读数 =================

        /// <summary>读 manager / matrix 的当前状态。所有分支都吞异常，失败时保持上一次的值。</summary>
        private void RefreshState()
        {
            try
            {
                object manager = GetManager();
                object matrix = GetPredictionMatrix();

                if (matrix != null)
                {
                    Holders = ToInt(ReadMember(matrix, "UnlockedHolderCount"));
                }

                if (manager == null)
                {
                    if (matrix != null) Upgrades = ToInt(ReadMember(matrix, "TotalCompletedUpgrades"));
                    return;
                }

                Upgrades = ToInt(ReadMember(manager, "TotalCompletedUpgrades"));
                double speed = ToDouble(ReadStaticMember(manager.GetType(), "PredictionSpeed"));
                if (speed > 0) Speed = speed;

                object unit = ReadMember(manager, "ActiveResearch");
                if (unit == null)
                {
                    // 没有在跑的研究：把目标相关的读数清空，Level/Max 归零（前端显示「等待游戏解锁」）。
                    Unit = "";
                    Level = 0;
                    MaxLevel = 0;
                    PromoteReady = false;
                    Progress = 0;
                    return;
                }

                Unit = UnitName(manager, unit);
                Level = ToInt(InvokeInstance(manager, "GetLevel", 1, unit));
                MaxLevel = ToInt(InvokeInstance(manager, "GetMaximumLevel", 1, unit));

                bool ready = ToBool(InvokeInstance(manager, "IsPromotionReady", 1, unit));
                bool maxed = ToBool(InvokeInstance(manager, "IsPermanentlyMaxed", 1, unit));
                PromoteReady = ready && !maxed;

                double progress = ToDouble(InvokeInstance(manager, "GetProgressToMaximum", 1, unit));
                if (double.IsNaN(progress) || double.IsInfinity(progress)) progress = 0;
                if (progress < 0) progress = 0;
                if (progress > 1) progress = 1;
                Progress = progress;
            }
            catch { }
        }

        // ================= 直接升级（场上有能升级的就立刻升级） =================

        /// <summary>
        /// 扫一遍预测矩阵的每个单位：研究等级已经顶到上限（面板进度满 = IsPromotionReady）就立刻 TryPromote，
        /// 不等游戏推荐算法挑时机（它为了收益可能把 Refine 压后）。
        ///
        /// 只要本帧发生过任何一次成功升级，就在整轮扫描结束后重算一次推荐（推荐是按升级前的等级算出来的，
        /// 升级完不重算会让系统继续押着刚升完的那个矩阵，白白压后下一个目标几小时）。
        /// 这里用 promoted 标志位把「升级循环」与「重算」分开：一次扫出 5 个可升级单位也只重算 1 次。
        /// </summary>
        private void PromoteReadyUnits()
        {
            try
            {
                object manager = GetManager();
                if (manager == null) return;

                Type unitType = TypeOf("PredictionMatrixUnitType");
                if (unitType == null) return;

                bool promoted = false;   // 本轮扫描是否至少成功升级过一个单位（决定扫描后是否重算推荐）

                Array values = Enum.GetValues(unitType);
                for (int i = 0; i < values.Length; i++)
                {
                    object unit = values.GetValue(i);
                    if (unit == null) continue;

                    if (!ToBool(InvokeInstance(manager, "IsPromotionReady", 1, unit))) continue;
                    if (ToBool(InvokeInstance(manager, "IsPermanentlyMaxed", 1, unit))) continue;

                    int level = ToInt(InvokeInstance(manager, "GetLevel", 1, unit));
                    int max = ToInt(InvokeInstance(manager, "GetMaximumLevel", 1, unit));

                    if (!ToBool(InvokeInstance(manager, "TryPromote", 1, unit))) continue;

                    promoted = true;
                    Promotions++;
                    string name = UnitName(manager, unit);
                    if (string.IsNullOrEmpty(name)) name = unit.ToString();
                    LogInfo("预测矩阵 → 直接升级：" + name + " Lv" + level + "/" + max +
                            " 已满 · 已强化到下一阶段（本插件累计 " + Promotions + " 次）");
                    RefreshState();
                }

                // 整轮扫描结束、循环外：本轮升过级才重算一次推荐（不在循环里每升一级调一次）。
                if (promoted) RecalculateRecommendation();
            }
            catch { }
        }

        /// <summary>
        /// 让游戏按「升级后的现状」重新算一遍推荐：反射调私有 RunPredictionMatrixAutomation()（0 参数）。
        /// 升级本身不受重算影响 —— 失败只节流告警一次，绝不外抛。
        /// </summary>
        private void RecalculateRecommendation()
        {
            try
            {
                if (_host == null) EnsureHosted();
                if (_host == null)
                {
                    LastRecalc = "宿主未就位";
                    return;
                }

                MethodInfo run = FindMethod(_host.GetType(), "RunPredictionMatrixAutomation", 0);
                if (run == null)
                {
                    WarnThrottled("recalc",
                        "预测矩阵 → 升级后重算推荐失败：未找到 RunPredictionMatrixAutomation（游戏版本可能已改）");
                    return;
                }

                // 这里直接 Invoke 而不是走上面的 Invoke 助手：助手会吞掉异常返回 null，
                // 那样「重算失败」会被当成成功计数。这里自己捕获，失败只节流告警一次。
                try
                {
                    run.Invoke(run.IsStatic ? null : (object)_host, null);
                }
                catch (TargetInvocationException tie)
                {
                    WarnThrottled("recalc", "预测矩阵 → 升级后重算推荐失败：" +
                        (tie.InnerException != null ? tie.InnerException.Message : tie.Message));
                    return;
                }
                catch (Exception e)
                {
                    WarnThrottled("recalc", "预测矩阵 → 升级后重算推荐失败：" + e.Message);
                    return;
                }

                RecalcAfterPromote++;
                LastRecalc = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " 已重算";
                LogInfo("预测矩阵 → 升级后已重算推荐（累计 " + RecalcAfterPromote + " 次）");
            }
            catch (Exception e)
            {
                WarnThrottled("recalc", "预测矩阵 → 升级后重算推荐失败：" + e.Message);
            }
        }

        /// <summary>各单位等级 + 是否可升级，诊断用一行。</summary>
        private string UnitsText()
        {
            try
            {
                object manager = GetManager();
                if (manager == null) return "无（manager 未就位）";

                Type unitType = TypeOf("PredictionMatrixUnitType");
                if (unitType == null) return "无（找不到 PredictionMatrixUnitType）";

                var sb = new StringBuilder();
                Array values = Enum.GetValues(unitType);
                for (int i = 0; i < values.Length; i++)
                {
                    object unit = values.GetValue(i);
                    if (unit == null) continue;

                    int level = ToInt(InvokeInstance(manager, "GetLevel", 1, unit));
                    int max = ToInt(InvokeInstance(manager, "GetMaximumLevel", 1, unit));
                    bool ready = ToBool(InvokeInstance(manager, "IsPromotionReady", 1, unit));
                    bool maxed = ToBool(InvokeInstance(manager, "IsPermanentlyMaxed", 1, unit));

                    string name = UnitName(manager, unit);
                    if (string.IsNullOrEmpty(name)) name = unit.ToString();
                    if (sb.Length > 0) sb.Append(" · ");
                    sb.Append(name).Append(" ").Append(level).Append("/").Append(max);
                    if (maxed) sb.Append("（已永久满级）");
                    else if (ready) sb.Append("（可升级）");
                }
                return sb.Length == 0 ? "无单位" : sb.ToString();
            }
            catch { return "读取失败"; }
        }

        /// <summary>目标中文名：ItemInfo.DisplayName；为空退回 Name。</summary>
        private string UnitName(object manager, object unit)
        {
            object info = InvokeInstance(manager, "GetItemInfo", 1, unit);
            if (info == null) return "";
            string name = ReadString(info, "DisplayName");
            if (string.IsNullOrEmpty(name)) name = ReadString(info, "Name");
            return name ?? "";
        }

        /// <summary>PredictionMatrixResearchManager.Instance（场景对象，可能还没生成）。</summary>
        private object GetManager()
        {
            object inst = GetSingleton("PredictionMatrixResearchManager");
            return inst;
        }

        /// <summary>PredictionMatrix 实例：先问宿主缓存的私有字段，再退回场景扫描。</summary>
        private object GetPredictionMatrix()
        {
            try
            {
                if (_host != null)
                {
                    object cached = ReadMember(_host, "predictionMatrix");
                    if (cached != null) return cached;
                }
            }
            catch { }

            try
            {
                Type t = TypeOf("PredictionMatrix");
                if (t == null) return null;
                var all = Resources.FindObjectsOfTypeAll(t);
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        var c = all[i] as Component;
                        if (c != null) return c;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>一行中文描述（日志 / status.detail 共用）。</summary>
        public string Describe()
        {
            string recalc = " · 升级后重算=" + RecalcAfterPromote + " 次" +
                            " · 最近重算=" + (string.IsNullOrEmpty(LastRecalc) ? "无" : LastRecalc);

            if (string.IsNullOrEmpty(Unit))
            {
                return "已按推荐跑一步 · 等待游戏解锁研究目标（已完成升级 " + Upgrades + " · Holder " + Holders + "）" +
                       recalc;
            }
            string text = "已按推荐跑一步 · 目标 " + Unit + " Lv" + Level + "/" + MaxLevel +
                          " · 已完成升级 " + Upgrades;
            if (PromoteReady) text += " · 可升级";
            return text + recalc;
        }

        // ================= 诊断（debugPredict） =================

        /// <summary>一行中文诊断：宿主 / 类型 / 目标 / 等级 / 可升级 / 升级数 / 游戏静态开关态。</summary>
        public string Diagnose()
        {
            RefreshState();

            Type type = TypeOf(HostTypeName);
            string typeText = type == null ? "未找到" : "已找到";
            string hostText = _host == null ? "未就位" : (_ownsHost ? "就位（本插件创建）" : "就位（复用游戏实例）");

            string staticText = "未知";
            try
            {
                if (type != null)
                {
                    object v = ReadStaticMember(type, "IsAutoPredictionMatrixEnabled");
                    staticText = v == null ? "未知" : (ToBool(v) ? "true" : "false");
                }
            }
            catch { }

            string unitText = string.IsNullOrEmpty(Unit) ? "无（等待游戏解锁）" : (Unit + " Lv" + Level + "/" + MaxLevel);
            string progressText = (Progress * 100.0).ToString("0", CultureInfo.InvariantCulture) + "%";

            return "预测矩阵诊断 · 开关=" + (Enabled ? "开" : "关") +
                   " · 组件类型=" + typeText + " · 宿主=" + hostText +
                   " · 目标=" + unitText + " · 可升级=" + (PromoteReady ? "是" : "否") +
                   " · 进度=" + progressText + " · 已完成升级=" + Upgrades +
                   " · Holder=" + Holders + " · 速度=" + Num(Speed) +
                   " · 游戏静态开关态=" + staticText +
                   " · 直接升级=" + Promotions + " 次" +
                   " · 升级后重算=" + RecalcAfterPromote + " 次" +
                   " · 最近重算=" + (string.IsNullOrEmpty(LastRecalc) ? "无" : LastRecalc) +
                   " · 各单位：" + UnitsText();
        }

        // ================= 反射工具（与 AutoReboot 同风格，各留一份） =================

        private void LogInfo(string msg)
        {
            if (_log != null) _log.LogInfo("[CTS Agent] " + msg);
        }

        private void Warn(string msg)
        {
            if (_log != null) _log.LogWarning("[CTS Agent] " + msg);
        }

        /// <summary>同一原因节流打印（30 秒），避免每帧刷屏；原因变化时立刻打印。</summary>
        private void WarnThrottled(string reason, string msg)
        {
            float now = Time.realtimeSinceStartup;
            if (reason == _warnReason && now - _warnAt < WarnSeconds) return;
            _warnReason = reason;
            _warnAt = now;
            Warn(msg);
        }

        private static string Num(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "0";
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static Type TypeOf(string name)
        {
            try
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    var t = assemblies[i].GetType(name, false);
                    if (t != null) return t;
                }
            }
            catch { }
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

        private static object InvokeInstance(object target, string name, int paramCount, object arg)
        {
            if (target == null) return null;
            var m = FindMethod(target.GetType(), name, paramCount);
            if (m == null) return null;
            object[] args = paramCount == 0 ? null : new object[] { arg };
            return Invoke(m, target, args);
        }

        private static object ReadStaticMember(Type t, string name)
        {
            if (t == null) return null;
            try
            {
                var p = t.GetProperty(name, All);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(null, null);
                var f = t.GetField(name, All);
                if (f != null) return f.GetValue(null);
            }
            catch { }
            return null;
        }

        private static object ReadMember(object target, string name)
        {
            if (target == null) return null;
            try
            {
                var t = target.GetType();
                var p = t.GetProperty(name, All);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(target, null);
                var f = t.GetField(name, All);
                if (f != null) return f.GetValue(target);
            }
            catch { }
            return null;
        }

        private static string ReadString(object target, string name)
        {
            try
            {
                object v = ReadMember(target, name);
                return v == null ? "" : v.ToString();
            }
            catch { return ""; }
        }

        private static int ToInt(object v)
        {
            try
            {
                if (v == null) return 0;
                return Convert.ToInt32(v, CultureInfo.InvariantCulture);
            }
            catch { return 0; }
        }

        private static double ToDouble(object v)
        {
            try
            {
                if (v == null) return 0;
                double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (double.IsNaN(d) || double.IsInfinity(d)) return 0;
                return d;
            }
            catch { return 0; }
        }

        private static bool ToBool(object v)
        {
            try
            {
                if (v == null) return false;
                if (v is bool) return (bool)v;
                return Convert.ToBoolean(v, CultureInfo.InvariantCulture);
            }
            catch { return false; }
        }
    }
}
