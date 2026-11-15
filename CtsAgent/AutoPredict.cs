using System;
using System.Collections.Generic;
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
    /// 4) PromoteReadyUnits：每 0.5 秒扫一遍「已满级可强化」的单位直接 TryPromote（不等游戏推荐排期）；
    ///    本轮升级过时，用游戏自带的 takeControl 推荐评估 + 公开切换入口让「升级后的推荐」立刻生效
    ///    （不这么做的话，游戏的自动化要等当前矩阵做完一级才允许换目标 —— 见 ApplyPromotionRecommendation）。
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
        /// <summary>
        /// 升级后「让游戏推荐立即生效」的开关。默认 true（产品行为 = 常开）。
        /// 验收/排障专用：下方 debugPredictReselect 命令可在运行时置 false，退回旧行为
        /// （只调 RunPredictionMatrixAutomation 重算 —— 当前游戏版本下改不了目标，见该方法注释）。
        /// 若要转成正式用户配置，需要在 Plugin.cs 的 Config.Bind 里加 AutoPredict/ReselectAfterPromote，
        /// 并在 ApplyAutoPredictConfig() 里灌进来。
        /// </summary>
        public bool ReselectAfterPromote = true;
        /// <summary>升级后「让游戏推荐立即生效」通道累计成功切换研究目标的次数。</summary>
        public int Reselects;
        /// <summary>最近一次升级后立即切换目标的结果（如「21:35:04 已切到 想法」）；空 = 还没切过。</summary>
        public string LastReselect = "";
        /// <summary>最近一次直接升级的时间与单位（如「21:35:04 想法 → Lv0/20」）；空 = 还没升级过。</summary>
        public string LastPromote = "";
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
        /// <summary>本轮扫描成功升级的时刻（Time.realtimeSinceStartup），给「升级后+0.00 秒就切换」取证用。</summary>
        private float _lastPromoteAt = -1f;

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
        /// 只要本轮发生过任何一次成功升级，就在整轮扫描结束后做两件事：
        /// 1) 先用游戏自带的 takeControl 推荐评估 + 公开切换入口，让「升级后的推荐」立即生效
        ///    （<see cref="ApplyPromotionRecommendation"/>）。不这么做的话，游戏的自动化要等当前矩阵
        ///    做完一级才允许换目标，刚升级完的矩阵会白等几小时才被研究。
        /// 2) 再保留原有的一次 <see cref="RecalculateRecommendation"/>（维持既有行为与计数器；
        ///    该调用本身在当前游戏版本下改不了目标，原因见 ApplyPromotionRecommendation 注释）。
        /// 用 promoted 标志位把「升级循环」与「重算 / 切换」分开：一次扫出 5 个可升级单位也只处理 1 次。
        /// </summary>
        private void PromoteReadyUnits()
        {
            try
            {
                object manager = GetManager();
                if (manager == null) return;

                Type unitType = TypeOf("PredictionMatrixUnitType");
                if (unitType == null) return;

                bool promoted = false;   // 本轮扫描是否至少成功升级过一个单位（决定扫描后是否重算/切换）
                List<object> promotedUnits = null;   // 本轮刚升级的单位（决定「推荐立即生效」要不要动游戏目标）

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
                    _lastPromoteAt = Time.realtimeSinceStartup;
                    string name = UnitName(manager, unit);
                    if (string.IsNullOrEmpty(name)) name = unit.ToString();
                    LastPromote = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) +
                                  " " + name + " → Lv" + level + "/" + max;
                    if (promotedUnits == null) promotedUnits = new List<object>(2);
                    promotedUnits.Add(unit);
                    LogInfo("预测矩阵 → 直接升级：" + name + " Lv" + level + "/" + max +
                            " 已满 · 已强化到下一阶段（本插件累计 " + Promotions + " 次）");
                    RefreshState();
                }

                // 整轮扫描结束、循环外：本轮升过级才处理一次（不在循环里每升一级调一次）。
                if (promoted)
                {
                    // 关键修复：让「升级后的系统推荐」立即落地，不等当前矩阵做完一级。
                    if (ReselectAfterPromote) ApplyPromotionRecommendation(promotedUnits);
                    // 保留原有的一次重算（计数器 / 自动化上下文照旧；它本身改不了目标）。
                    RecalculateRecommendation();
                }
            }
            catch { }
        }

        /// <summary>
        /// 让游戏自动化「走一步」：反射调私有 RunPredictionMatrixAutomation()（0 参数）。
        ///
        /// ⚠ 当前游戏版本（2026-11-11）的反编译证实：这个入口不是「重新挑目标」的入口，而是自动化的一次 tick：
        ///   RunPredictionMatrixAutomation → PredictionMatrixRecommendation.Evaluate
        ///   → ForAutomation → 建议动作 switch。
        /// ForAutomation 有防打断门控：当前活动研究还没「完成一级」（ObservedCompletedLevels 没涨）时，
        /// 任何换目标的建议都会被压成 ContinueResearch，而 switch 里 ContinueResearch 是空操作。
        /// 所以只有当「当前研究刚好完成一级 / 当前没有在跑的研究 / 当前目标可强化」时它才会真正换目标；
        /// 升级后调用它并不能把正在跑的矩阵换掉 —— 真正让推荐立即生效的是 ApplyPromotionRecommendation()。
        /// 这里保留调用只为维持既有行为（每轮扫描最多 1 次、失败只节流告警、RecalcAfterPromote 计数照旧）。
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

        // ================= 升级后让系统推荐立即生效（修「切走要等当前矩阵做完」） =================

        /// <summary>
        /// 升级后让「系统推荐」立即落地（这是修「自动升级后要等当前矩阵做完一级才换目标」的关键）。
        ///
        /// ── 为什么只调 RunPredictionMatrixAutomation 不够（当前游戏版本 2026-11-11 反编译） ──
        /// 那个入口是「自动化的一个 tick」：
        ///   TuningAutomation_PredictionMatrix.RunPredictionMatrixAutomation()
        ///   → PredictionMatrixRecommendation.Evaluate(snapshot, schedulingContext)
        ///   → ForAutomation(state, EvaluateSuggestion(state), context, takeControl:false)。
        /// ForAutomation 有防打断门控：当前活动研究还没「完成一级」（ObservedCompletedLevels 没涨）时，
        /// 建议里的换目标会被压成 ContinueResearch，而 switch 里 ContinueResearch 是空操作。
        /// 因此旧的重算调用在「另一个矩阵正在跑」时什么都不改 —— 必须等那个矩阵做完一级才放行
        /// （一级可能就是几小时）。这就是用户报的「升级后要等好几个小时才补上」。
        ///
        /// ── 这里怎么做 ──
        /// 1) 用游戏自带的 PredictionMatrixRecommendation.Evaluate(snapshot, context, takeControl:true) 取一次
        ///    「不受该门控影响」的推荐（takeControl 是游戏自己给自动化留的强制接管开关，游戏原代码里
        ///    RunPredictionMatrixAutomation 调 Evaluate 时用的是默认 false）。推荐本身仍由游戏自己的
        ///    PredictionMatrixGoalPlanner 计算，插件不自己写推荐规则。
        /// 2) 只在「推荐动作 = StartResearch、推荐单位就是本轮刚升级完的单位、且它不是当前在跑的目标」时，
        ///    用游戏自己的公开切换入口 PredictionMatrixResearchManager.TryStartResearch(unit) 切换。
        ///    该入口内部先 PauseActiveResearch(旧单位)：把已积累进度写回旧单位 ItemInfo.progress 再清状态，
        ///    之后才为新单位起 horizon_research_timer —— 不扣资源、不重置旧单位进度（不丢存档级数据）。
        /// 3) 其它建议（ContinueResearch / Refine / ClaimHolders / None）一律不动游戏状态，交回游戏的
        ///    0.25 秒自动化循环处理。
        /// 全程 try/catch：失败只节流告警，绝不影响升级本身。
        /// </summary>
        private void ApplyPromotionRecommendation(List<object> promotedUnits)
        {
            try
            {
                if (promotedUnits == null || promotedUnits.Count == 0) return;

                object manager = GetManager();
                object matrix = GetPredictionMatrix();
                if (manager == null || matrix == null) return;

                object recommendation = EvaluateGameRecommendation(matrix, manager);
                if (recommendation == null) return;

                string action = ReadString(recommendation, "Action");
                object unit = ReadMember(recommendation, "Unit");
                if (string.IsNullOrEmpty(action) || unit == null) return;
                if (action != "StartResearch")
                {
                    // 不是「升级后推荐改目标」的场景（ContinueResearch/Refine/ClaimHolders/None）：不动游戏。
                    return;
                }
                if (!ContainsUnit(promotedUnits, unit)) return;

                object active = ReadMember(manager, "ActiveResearch");
                if (active != null && Equals(active, unit))
                {
                    // 推荐的就是正在跑的目标，无需切换。
                    return;
                }

                // 切换前先记下旧目标的累计进度（作者口径秒数），切换后再读一次，用于证明「不丢进度」。
                double oldProgress = active == null ? 0.0
                    : ToDouble(InvokeInstance(manager, "GetCurrentCompletedResearchWork", 1, active));
                double oldTarget = active == null ? 0.0
                    : ToDouble(InvokeInstance(manager, "GetCurrentResearchWorkTarget", 1, active));

                if (!ToBool(InvokeInstance(manager, "TryStartResearch", 1, unit)))
                {
                    WarnThrottled("reselect_fail",
                        "预测矩阵 → 升级后立即改目标失败：游戏拒绝 TryStartResearch（" +
                        UnitLabel(manager, unit) + "），已交回游戏自动化");
                    return;
                }

                Reselects++;
                string name = UnitLabel(manager, unit);
                string from = active == null ? "原本无在跑" : ("旧目标 " + UnitLabel(manager, active));
                LastReselect = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) +
                               " 已切到 " + name;

                // 进度不丢的实证：切换后旧目标的累计进度应保持不变（允许 0.5 秒浮点/采样误差）。
                string progressText = "";
                if (active != null)
                {
                    double after = ToDouble(InvokeInstance(manager, "GetCurrentCompletedResearchWork", 1, active));
                    string verdict = Math.Abs(after - oldProgress) <= 0.5 ? "未丢" : "⚠疑似丢失";
                    progressText = " · 旧目标进度 " + Num(oldProgress) + "/" + Num(oldTarget) +
                                   " 秒 → 切换后 " + Num(after) + " 秒（" + verdict + "）";
                    if (verdict != "未丢")
                    {
                        WarnThrottled("reselect_progress",
                            "预测矩阵 → 升级后切换目标后旧目标进度不一致：" + from + " " +
                            Num(oldProgress) + " → " + Num(after) + " 秒");
                    }
                }

                float elapsed = _lastPromoteAt >= 0f ? (Time.realtimeSinceStartup - _lastPromoteAt) : -1f;
                string elapsedText = elapsed >= 0f
                    ? "（升级后 +" + elapsed.ToString("0.00", CultureInfo.InvariantCulture) + " 秒，同一轮扫描内）"
                    : "";
                LogInfo("预测矩阵 → 升级后立即改研究目标：" + from + " → " + name + elapsedText +
                        progressText + " · 累计 " + Reselects + " 次");
                RefreshState();
            }
            catch (Exception e)
            {
                WarnThrottled("reselect", "预测矩阵 → 升级后立即改目标失败：" + e.Message);
            }
        }

        /// <summary>
        /// 用游戏自己的推荐算法算一次「现在该干什么」，取「不受 ForAutomation 反抖门控」的版本。
        /// 优先 PredictionMatrixRecommendation.Evaluate(snapshot, context, takeControl:true)；
        /// 该重载不存在（旧版本游戏）时退回 EvaluateSuggestion(snapshot)。
        /// 只读（不改游戏状态/不扣资源），失败只节流告警并返回 null。
        /// </summary>
        private object EvaluateGameRecommendation(object matrix, object manager)
        {
            Type snapshotType = TypeOf("PredictionMatrixRecommendationSnapshot");
            Type recoType = TypeOf("PredictionMatrixRecommendation");
            if (snapshotType == null || recoType == null)
            {
                WarnThrottled("reco_type",
                    "预测矩阵 → 未找到游戏的推荐类型（PredictionMatrixRecommendation/Snapshot），升级后不强制换目标");
                return null;
            }

            object snapshot;
            try { snapshot = Activator.CreateInstance(snapshotType); }
            catch (Exception e)
            {
                WarnThrottled("reco_new", "预测矩阵 → 创建推荐快照失败：" + e.Message);
                return null;
            }
            if (snapshot == null) return null;

            MethodInfo capture = FindMethod(snapshotType, "Capture", 2);
            if (capture == null)
            {
                WarnThrottled("reco_capture",
                    "预测矩阵 → 未找到推荐快照 Capture(matrix, manager)（游戏版本可能已改），升级后不强制换目标");
                return null;
            }
            Invoke(capture, snapshot, new object[] { matrix, manager });
            if (!ToBool(ReadMember(snapshot, "IsReady")))
            {
                WarnThrottled("reco_ready",
                    "预测矩阵 → 游戏推荐快照未就绪（主模拟/存档尚未绑定），升级后不强制换目标");
                return null;
            }

            MethodInfo eval = FindMethod(recoType, "Evaluate", 3);
            if (eval != null)
            {
                Type contextType = TypeOf("PredictionMatrixSchedulingContext");
                object context = null;
                if (contextType != null)
                {
                    try { context = Activator.CreateInstance(contextType); }
                    catch { }
                }
                if (context != null)
                {
                    object rec = InvokeStatic(eval, new object[] { snapshot, context, true }, "reco_eval");
                    if (rec != null) return rec;
                }
            }

            MethodInfo suggestion = FindMethod(recoType, "EvaluateSuggestion", 1);
            if (suggestion != null)
            {
                object rec = InvokeStatic(suggestion, new object[] { snapshot }, "reco_suggest");
                if (rec != null) return rec;
            }

            WarnThrottled("reco_entry",
                "预测矩阵 → 未找到游戏的推荐评估入口（Evaluate / EvaluateSuggestion），升级后不强制换目标");
            return null;
        }

        /// <summary>反射调静态方法；失败只节流告警，返回 null。</summary>
        private object InvokeStatic(MethodInfo m, object[] args, string reason)
        {
            if (m == null) return null;
            try { return m.Invoke(null, args); }
            catch (TargetInvocationException tie)
            {
                WarnThrottled(reason, "预测矩阵 → 调游戏推荐评估失败：" +
                    (tie.InnerException != null ? tie.InnerException.Message : tie.Message));
                return null;
            }
            catch (Exception e)
            {
                WarnThrottled(reason, "预测矩阵 → 调游戏推荐评估失败：" + e.Message);
                return null;
            }
        }

        /// <summary>枚举值/对象是否在列表里（boxed enum 走 Equals 值相等）。</summary>
        private static bool ContainsUnit(List<object> units, object unit)
        {
            if (units == null || unit == null) return false;
            for (int i = 0; i < units.Count; i++)
            {
                if (Equals(units[i], unit)) return true;
            }
            return false;
        }

        /// <summary>单位显示名：ItemInfo.DisplayName → Name → 枚举名。</summary>
        private string UnitLabel(object manager, object unit)
        {
            if (unit == null) return "未知";
            string name = UnitName(manager, unit);
            return string.IsNullOrEmpty(name) ? unit.ToString() : name;
        }

        // ================= 验收辅助（debugPredictAdvance，仅测试用） =================

        /// <summary>
        /// 仅验收/排障用（对应桌面命令 debugPredictAdvance）：用游戏自己的
        /// PredictionMatrixResearchManager.AdvanceActiveResearch(seconds) 把「当前活动研究」推进到满级
        /// （游戏自己的时间跳跃入口，会真实完成研究等级并写存档），用来在真机上构造
        /// 「某单位刚满级可强化 + 另一个单位在跑」的现场做 A/B 取证。
        /// seconds &lt;= 0 时自动算到当前单位满级（+5 秒余量）。失败只节流告警并返回说明，不外抛。
        /// </summary>
        public string DebugAdvance(double seconds)
        {
            try
            {
                object manager = GetManager();
                if (manager == null) return "预测矩阵：manager 未就位（主模拟可能还没加载完）";
                RefreshState();

                object active = ReadMember(manager, "ActiveResearch");
                if (active == null) return "预测矩阵：当前没有在跑的研究，无法推进（" + Describe() + "）";
                string before = UnitLabel(manager, active) + " Lv" + Level + "/" + MaxLevel;

                double advance = seconds;
                if (advance <= 0.0)
                {
                    TimeSpan toMax = ToTimeSpan(InvokeInstance(manager, "GetActiveResearchTimeToMaximum", 0, null));
                    if (toMax <= TimeSpan.Zero || toMax == TimeSpan.MaxValue || toMax.TotalSeconds > 1.0e9)
                    {
                        return "预测矩阵：剩余时间估算不可用（" + before + "），请显式传入要推进的秒数";
                    }
                    advance = toMax.TotalSeconds + 5.0;
                }
                if (advance > 86400.0 * 30.0) advance = 86400.0 * 30.0;

                int levels = ToInt(InvokeInstance(manager, "AdvanceActiveResearch", 1, advance));
                RefreshState();
                string after = string.IsNullOrEmpty(Unit) ? "当前无在跑（等游戏自动化选下一个）" : (Unit + " Lv" + Level + "/" + MaxLevel);
                string text = "预测矩阵验收：推进 " + Num(advance) + " 秒 → 完成 " + levels +
                              " 级；" + before + " → " + after;
                LogInfo(text);
                return text;
            }
            catch (Exception e)
            {
                WarnThrottled("advance", "预测矩阵验收推进失败：" + e.Message);
                return "预测矩阵验收推进失败：" + e.Message;
            }
        }

        /// <summary>TimeSpan 读取：拿不到就返回 Zero。</summary>
        private static TimeSpan ToTimeSpan(object v)
        {
            if (v is TimeSpan) return (TimeSpan)v;
            return TimeSpan.Zero;
        }

        /// <summary>秒数 → 「x 分 y 秒 / x 小时 y 分」可读文本。</summary>
        private static string TimeText(TimeSpan t)
        {
            if (t == TimeSpan.MaxValue) return "无法估算";
            double sec = t.TotalSeconds;
            if (sec < 0) sec = 0;
            if (sec < 90) return sec.ToString("0.#", CultureInfo.InvariantCulture) + " 秒";
            if (sec < 5400) return (sec / 60.0).ToString("0.#", CultureInfo.InvariantCulture) + " 分钟";
            return (sec / 3600.0).ToString("0.##", CultureInfo.InvariantCulture) + " 小时";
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
                            " · 最近重算=" + (string.IsNullOrEmpty(LastRecalc) ? "无" : LastRecalc) +
                            " · 升级后立即切换=" + Reselects + " 次" +
                            " · 最近切换=" + (string.IsNullOrEmpty(LastReselect) ? "无" : LastReselect);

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

        /// <summary>一行中文诊断：宿主 / 类型 / 目标 / 等级 / 可升级 / 升级数 / 游戏静态开关态 / 升级后切换情况。</summary>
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

            // 当前目标这一级还要多久：「旧行为要等当前矩阵做完一级」到底要等多久，用这个值取证。
            string remainingText = "无";
            try
            {
                object manager = GetManager();
                object active = ReadMember(manager, "ActiveResearch");
                if (manager != null && active != null)
                {
                    remainingText = TimeText(ToTimeSpan(InvokeInstance(manager, "GetRemainingTime", 1, active)));
                }
            }
            catch { }

            return "预测矩阵诊断（" + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "）" +
                   " · 开关=" + (Enabled ? "开" : "关") +
                   " · 组件类型=" + typeText + " · 宿主=" + hostText +
                   " · 目标=" + unitText + " · 可升级=" + (PromoteReady ? "是" : "否") +
                   " · 进度=" + progressText + " · 本级剩余=" + remainingText +
                   " · 已完成升级=" + Upgrades +
                   " · Holder=" + Holders + " · 速度=" + Num(Speed) +
                   " · 游戏静态开关态=" + staticText +
                   " · 直接升级=" + Promotions + " 次" +
                   " · 最近升级=" + (string.IsNullOrEmpty(LastPromote) ? "无" : LastPromote) +
                   " · 升级后重算=" + RecalcAfterPromote + " 次" +
                   " · 最近重算=" + (string.IsNullOrEmpty(LastRecalc) ? "无" : LastRecalc) +
                   " · 升级后立即切换=" + (ReselectAfterPromote ? "开" : "关") + "/" + Reselects + " 次" +
                   " · 最近切换=" + (string.IsNullOrEmpty(LastReselect) ? "无" : LastReselect) +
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
