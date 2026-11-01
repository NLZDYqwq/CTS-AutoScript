using System;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;

namespace CtsAgent
{
    /// <summary>自动领奖励的模式。数值与前端/协议一致（off=0）。</summary>
    internal enum AutoMode
    {
        Off = 0,
        FreeOnly = 1,     // 仅自动使用免费
        AdOnly = 2,       // 仅自动看广告
        DarwinOnly = 3,   // 仅自动使用达尔文元素
        PassOnly = 4,     // 仅自动使用通行证
    }

    /// <summary>一次自动决策的结果（便于日志与前端显示）。</summary>
    internal enum AutoAction
    {
        None,
        ClaimFree,      // 领取一次性免费
        UsePass,        // 用通行证免费获得
        UseDarwin,      // 花达尔文元素
        WatchAd,        // 看广告（当前游戏版本各路径实际不存在，保留语义）
        SkipNoPass,     // 无通行证且模式不允许其他手段 → 跳过
        SkipNoDarwin,   // 达尔文低于护栏 → 跳过
        SkipNotReady,   // 面板/状态未就绪
    }

    /// <summary>
    /// 自动领奖励：加速 / 机器人 / 离线奖励。
    ///
    /// ── 设计约束（务必遵守）──
    /// 1) 只调用游戏自身的按钮回调方法（与真人点按钮完全同一条路径），
    ///    不自己加 buff、不改数值、不写存档。
    /// 2) 免费机会不可再生：kfreeboost* 一旦写 true 就永久失去，
    ///    所以决策与执行分离，并支持 DryRun（只决策不执行）。
    /// 3) 全部在主线程（Update 内）调用。
    /// </summary>
    /// <summary>
    /// 机器人充值策略（契约里的 setNanobotRecharge）。
    ///   wait   = 只等游戏自己的免费冷却，绝不花资源；
    ///   pass   = 冷却中用通行证(noAds)立刻续满；
    ///   darwin = 冷却中花达尔文续满（受 DarwinFloor 护栏）；
    ///   auto   = 免费冷却快好了就干等（阈值 NanobotAutoWaitSeconds），否则通行证 → 达尔文。
    /// </summary>
    internal enum NanobotRechargeMode
    {
        Wait = 0,
        Pass = 1,
        Darwin = 2,
        Auto = 3,
    }

    internal sealed class AutoReward
    {
        private const BindingFlags All =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static;

        /// <summary>同一动作最小间隔（秒）。避免面板连弹。 */
        private const float MinActionInterval = 2f;
        /// <summary>失败后的退避时间（秒）。</summary>
        private const float FailBackoff = 30f;
        /// <summary>没有可做动作时的检查间隔（秒）。*/
        private const float IdleCheckInterval = 1f;

        private readonly ManualLogSource _log;

        public AutoMode BoostMode = AutoMode.Off;
        public AutoMode NanobotMode = AutoMode.Off;
        public AutoMode OfflineMode = AutoMode.Off;

        /// <summary>达尔文元素花费护栏：余额低于此值不花。</summary>
        public int DarwinFloor = 100;

        /// <summary>干跑：只记录「本来会做什么」，不真正触发。</summary>
        public bool DryRun = true;

        /// <summary>
        /// 【测试专用】强制把「有无通行证」当作指定值参与决策。
        /// null = 用真实状态。
        /// 存在的理由：真实通行证由服务器签发，本地改 noAdsActive 会被游戏每帧覆盖，
        /// 没法可靠地验证「无通行证」分支。这个开关只影响本插件的判断，不触碰任何游戏状态。
        /// </summary>
        public bool? DebugForcePass;

        // ---- 运行时状态（供状态回报）----
        public string LastAction = "";
        public string BoostState = "";
        public double BoostMinutesLeft;
        public bool FreeBoostAvailable;
        /// <summary>加速续满：开启后连续购买，直到加速计时器到上限（并自动关闭游戏内弹窗）。</summary>
        public bool BoostFillUp;

        /// <summary>加速计时器上限（分钟），游戏侧由 UpgradeStatsDDOL.maxBoostHours 决定。</summary>
        public double MaxBoostMinutes { get { return ReadMaxMinutes(); } }
        public int NanobotCharges;
        public bool NanobotNeedsRecharge;
        public bool HasPass;
        public double Darwinium;

        // ---- 机器人（契约 3/4）----
        /// <summary>
        /// 机器人总开关（autoNanobot.on 写这里）。
        /// 与老的 NanobotMode 并存：任一开启即视为「机器人启用」，老命令的手感不变。
        /// </summary>
        public bool NanobotEnabled;
        /// <summary>机器人充值策略（setNanobotRecharge）。</summary>
        public NanobotRechargeMode NanobotRecharge = NanobotRechargeMode.Auto;
        /// <summary>auto 策略的等待阈值（秒）：免费冷却剩余时间小于它就直接等，不花资源。</summary>
        public int NanobotAutoWaitSeconds = 300;
        /// <summary>机器人当前游戏状态文本：READY / ACTIVE / COOLDOWN（取不到时为空串）。</summary>
        public string NanobotState = "";
        /// <summary>机器人冷却剩余秒数（state=COOLDOWN 时有意义）。</summary>
        public double NanobotCooldownSeconds;
        /// <summary>「Trigger 在本次仿真里无效」只提示一次，避免每 30 秒刷一条日志。</summary>
        private bool _nanobotTriggerNoopLogged;

        private float _timer;
        private float _boostCooldown;

        // 游戏刚载入时 UIWatchVideo.minutesLeft 还是 0，直接当「已过期」会白买一次。
        // 见 0 之后先等一个 tick 再确认。
        private bool _boostZeroPending;
        private float _nanoCooldown;
        private float _offlineCooldown;

        public AutoReward(ManualLogSource log)
        {
            _log = log;
        }

        /// <summary>机器人功能是否启用（新总开关或老 NanobotMode 任一开启）。</summary>
        public bool NanobotActive
        {
            get { return NanobotEnabled || NanobotMode != AutoMode.Off; }
        }

        public bool AnyEnabled
        {
            get { return BoostMode != AutoMode.Off || NanobotActive || OfflineMode != AutoMode.Off; }
        }

        /// <summary>
        /// 状态刷新：即使三个模式全关也要跑，否则前端看不到
        /// 「有没有通行证 / 达尔文多少 / 机器人剩几次」这些只读信息。
        /// </summary>
        public void TickStatusOnly(float dt)
        {
            _statusTimer += dt;
            if (_statusTimer < StatusInterval) return;
            _statusTimer = 0f;
            RefreshState();
        }

        private float _statusTimer;
        private const float StatusInterval = 1f;

        // ================= 主入口 =================

        /// <summary>每帧调用（主线程）。</summary>
        public void Tick(float dt)
        {
            string gateReason;
            if (AutomationGate.Blocked(out gateReason)) return;   // 重启/转场期间谁都不许动游戏
            _timer += dt;
            if (_timer < IdleCheckInterval)
            {
                return;
            }
            _timer = 0f;

            _boostCooldown = Mathf.Max(0f, _boostCooldown - IdleCheckInterval);
            _nanoCooldown = Mathf.Max(0f, _nanoCooldown - IdleCheckInterval);
            _offlineCooldown = Mathf.Max(0f, _offlineCooldown - IdleCheckInterval);

            RefreshState();

            if (BoostMode != AutoMode.Off && _boostCooldown <= 0f)
            {
                StepBoost();
            }
            if (NanobotActive && _nanoCooldown <= 0f)
            {
                StepNanobot();
            }
            if (OfflineMode != AutoMode.Off && _offlineCooldown <= 0f)
            {
                StepOffline();
            }
        }

        // ================= 立即执行一次（runFunction 命令） =================

        /// <summary>
        /// 立即跑一次加速函数。先刷新状态再执行，语义与 Tick 里的自动执行完全一致
        /// （包括 DryRun 短路、去抖 _boostZeroPending、加速面板关闭）。
        /// 反射失败已在 StepBoost 内部 catch，这里再兜一层，绝不让异常穿出 Tick/Cmd。
        /// </summary>
        public void RunBoostOnce()
        {
            try
            {
                RefreshState();
                StepBoost();
            }
            catch (Exception e)
            {
                _log?.LogWarning("[CTS Agent] 立即执行加速异常: " + e.Message);
            }
        }

        /// <summary>立即跑一次机器人函数（READY 且有余量则启动，否则按充值策略处理冷却）。</summary>
        public void RunNanobotOnce()
        {
            try
            {
                RefreshState();
                StepNanobot();
            }
            catch (Exception e)
            {
                _log?.LogWarning("[CTS Agent] 立即执行机器人异常: " + e.Message);
            }
        }

        /// <summary>立即跑一次离线奖励领取。</summary>
        public void RunOfflineOnce()
        {
            try
            {
                RefreshState();
                StepOffline();
            }
            catch (Exception e)
            {
                _log?.LogWarning("[CTS Agent] 立即执行离线奖励异常: " + e.Message);
            }
        }

        // ================= 状态采集 =================

        private void RefreshState()
        {
            try
            {
                var wv = GetStaticInstance("UIWatchVideo", "instance");
                if (wv != null)
                {
                    var t = wv.GetType();
                    object ml = t.GetField("minutesLeft", All)?.GetValue(wv);
                    double minutes = ml == null ? 0 : Convert.ToDouble(ml);
                    if (double.IsNaN(minutes) || double.IsInfinity(minutes)) minutes = 0;
                    BoostMinutesLeft = minutes;
                    object to = t.GetField("timeOut", All)?.GetValue(wv);
                    bool timeOut = to is bool && (bool)to;
                    BoostState = timeOut ? "expired" : "active";
                }
                else
                {
                    BoostState = "unknown";
                }

                FreeBoostAvailable = IsFreeBoostAvailable();

                var btm = GetSingleton("BoostTimerManager");
                if (btm != null)
                {
                    var t = btm.GetType();
                    object rc = t.GetField("remainingCharges", All)?.GetValue(btm);
                    NanobotCharges = rc == null ? 0 : Convert.ToInt32(rc);
                    var need = t.GetMethod("DoPlayerNeedRecharge", All);
                    object nr = null;
                    try { nr = need?.Invoke(btm, null); } catch { }
                    NanobotNeedsRecharge = nr is bool && (bool)nr;
                    RefreshNanobotRuntime(t, btm);
                }

                HasPass = DebugForcePass.HasValue ? DebugForcePass.Value : ReadNoAdsActive();
                _ = 0;
                Darwinium = ReadDarwinium();
            }
            catch (Exception e)
            {
                _log?.LogWarning("[CTS Agent] 自动奖励状态采集异常: " + e.Message);
            }
        }

        /// <summary>
        /// 当前世界的一次性免费加速是否还没用掉。
        /// 四个世界各有独立键：kfreeboost / kfreeboostDino / kfreeboostBeyond / kfreeboostEventGame。
        /// 缺键（HasKey=false）视为「还没用过」，即免费可用。
        /// </summary>
        private bool IsFreeBoostAvailable()
        {
            try
            {
                string key = FreeBoostKeyForCurrentWorld();
                if (string.IsNullOrEmpty(key)) return false;
                return !PlayerPrefs.HasKey(key) || PlayerPrefs.GetInt(key, 0) == 0;
            }
            catch { return false; }
        }

        /// <summary>按当前仿真挑出对应的免费加速键（与游戏 ADBoostButton 的分支一致）。</summary>
        private static string FreeBoostKeyForCurrentWorld()
        {
            try
            {
                var lteC = TypeOf("LteController");
                if (lteC != null && GetStaticInstance("LteController", "instance") != null) return "kfreeboostDino";
                var lteB = TypeOf("LteBeyond");
                if (lteB != null && GetStaticInstance("LteBeyond", "instance") != null) return "kfreeboostBeyond";
                var ev = TypeOf("EventController");
                if (ev != null && GetStaticInstance("EventController", "instance") != null) return "kfreeboostEventGame";
                return "kfreeboost";
            }
            catch { return "kfreeboost"; }
        }

        private bool ReadNoAdsActive()
        {
            try
            {
                var som = GetSingleton("SpecialOfferManager");
                if (som == null) return false;
                object v = som.GetType().GetField("noAdsActive", All)?.GetValue(som);
                return v is bool && (bool)v;
            }
            catch { return false; }
        }

        private double ReadDarwinium()
        {
            try
            {
                var calc = GetSingleton("Calculator");
                if (calc == null) return 0;
                var bankP = calc.GetType().GetProperty("bank", All);
                var bank = bankP?.GetValue(calc, null);
                if (bank == null) return 0;
                var cF = bank.GetType().GetField("c", All);
                var cP = bank.GetType().GetProperty("c", All);
                object c = null;
                if (cP != null) { try { c = cP.GetValue(bank, null); } catch { } }
                if (c == null && cF != null) c = cF.GetValue(bank);
                return c == null ? 0 : Convert.ToDouble(c);
            }
            catch { return 0; }
        }

        // ================= 加速 =================

        private void StepBoost()
        {
            try
            {
                var btn = GetStaticInstance("ADBoostButton", "instance");
                if (btn == null) { SetAction(AutoAction.SkipNotReady, "加速按钮不存在"); _boostCooldown = IdleCheckInterval; return; }

                // 已到上限：不再购买，避免白白消耗达尔文 / 通行证次数。
                double maxMinutes = ReadMaxMinutes();
                if (maxMinutes > 0 && ReadMinutesLeft() >= maxMinutes - 1)
                {
                    if (!string.IsNullOrEmpty(LastAction)) LastAction = "";
                    _boostCooldown = IdleCheckInterval;
                    return;
                }

                // 刚进游戏时 minutesLeft 还没算出来（读到 0），先等一个 tick 再判定，
                // 否则每次启动都会把「其实是满的」误判成过期，白买一次。
                double leftNow = ReadMinutesLeft();
                if (leftNow <= 0)
                {
                    if (!_boostZeroPending)
                    {
                        _boostZeroPending = true;
                        _boostCooldown = Mathf.Max(MinActionInterval, 1f);
                        return;
                    }
                }
                else
                {
                    _boostZeroPending = false;
                }

                // 续满模式：不等过期，直接连续买到上限。
                if (BoostFillUp)
                {
                    FillUpBoost(btn);
                    _boostCooldown = Mathf.Max(MinActionInterval, 1f);
                    return;
                }

                // ★ 普通模式只在「加速已过期」时才续，不在还有余量时往上叠。
                //   否则每 2 秒白拿 240 分钟，会瞬间堆满上限（实测踩过：4 次调用把 0 堆到 960 分钟）。
                bool expired = BoostState == "expired" || BoostMinutesLeft <= 0;
                if (!expired)
                {
                    // 加速仍在生效：无需动作。清掉上一次的动作残留，
                    // 否则前端会一直显示「已用通行证」，看起来像刚执行过。
                    if (LastAction.StartsWith("UsePass") || LastAction.StartsWith("UseDarwin") ||
                        LastAction.StartsWith("ClaimFree"))
                    {
                        LastAction = "";
                    }
                    _boostCooldown = IdleCheckInterval;
                    return;
                }

                var act = Decide(BoostMode, FreeBoostAvailable, HasPass, Darwinium, true);
                if (act == AutoAction.None) { _boostCooldown = IdleCheckInterval; return; }

                Execute(btn, act, "加速");
                _boostCooldown = MinActionInterval;
            }
            catch (Exception e)
            {
                _log?.LogWarning("[CTS Agent] 自动加速异常: " + e.Message);
                _boostCooldown = FailBackoff;
            }
        }

        /// <summary>
        /// 续满模式：每次都重新判定用哪种资源，一路买到加速计时器到上限。
        /// 每次成功购买游戏都会重弹决策面板（RewardSucess 末尾的 ShowActiveBoost），
        /// 所以买完必须显式关掉它，否则界面会一直挂在那里。
        /// </summary>
        private void FillUpBoost(object btn)
        {
            double maxMinutes = ReadMaxMinutes();
            double startMinutes = ReadMinutesLeft();
            _log?.LogInfo("[CTS Agent] 加速续满：当前 " + Math.Round(startMinutes) + " 分钟 / 上限 "
                + Math.Round(maxMinutes) + " 分钟，模式 " + BoostMode + "，达尔文 " + Darwinium
                + "，通行证 " + (HasPass ? "有" : "无") + "，免费 " + (FreeBoostAvailable ? "有" : "无"));
            int presses = 0;
            AutoAction last = AutoAction.None;
            string skipDetail = "";

            for (int i = 0; i < 32; i++)
            {
                double left = ReadMinutesLeft();
                if (maxMinutes > 0 && left >= maxMinutes - 1) break;

                var act = Decide(BoostMode, FreeBoostAvailable, HasPass, Darwinium, true);
                if (act != AutoAction.ClaimFree && act != AutoAction.UsePass && act != AutoAction.UseDarwin)
                {
                    skipDetail = act == AutoAction.SkipNoPass ? "无通行证可用"
                        : act == AutoAction.SkipNoDarwin ? "达尔文低于护栏 " + DarwinFloor
                        : "没有可用的续费资源";
                    break;
                }
                if (act == AutoAction.UseDarwin && !DarwinAllowed())
                {
                    skipDetail = "达尔文低于护栏 " + DarwinFloor;
                    break;
                }
                if (DryRun)
                {
                    SetAction(act, "加速：干跑（未执行）");
                    return;
                }

                Execute(btn, act, "加速");
                last = act;
                presses++;
                Darwinium = ReadDarwinium();
                FreeBoostAvailable = IsFreeBoostAvailable();
            }

            CloseBoostPanel(btn);

            double now = ReadMinutesLeft();
            string detail = "加速：续满 " + Math.Round(startMinutes) + "→" + Math.Round(now) + " 分钟（" + presses + " 次）";
            if (presses == 0)
            {
                if (skipDetail.Length > 0) SetAction(AutoAction.SkipNoPass, detail + "，" + skipDetail);
                else LastAction = "";
                return;
            }
            if (skipDetail.Length > 0) detail += "，" + skipDetail;
            SetAction(last, detail);
        }

        /// <summary>读取加速剩余分钟（直接问 UIWatchVideo，比状态快照更即时）。</summary>
        private double ReadMinutesLeft()
        {
            try
            {
                object wv = GetStaticInstance("UIWatchVideo", "instance");
                if (wv == null) return BoostMinutesLeft;
                object v = wv.GetType().GetField("minutesLeft", All)?.GetValue(wv);
                if (v == null) return BoostMinutesLeft;
                double d = Convert.ToDouble(v);
                if (double.IsNaN(d) || double.IsInfinity(d)) return BoostMinutesLeft;
                BoostMinutesLeft = d;
                return d;
            }
            catch { return BoostMinutesLeft; }
        }

        /// <summary>
        /// 关掉 ADBoostButton 当前持有的决策面板。
        /// 面板私有字段 view 会被游戏自己置 null；这里关完也置 null，
        /// 否则下一次 ShowActiveBoost 会因为 view != null 而直接 return（旧面板残留）。
        /// </summary>
        private void CloseBoostPanel(object btn)
        {
            try
            {
                var t = btn.GetType();
                var f = t.GetField("view", All);
                if (f == null) { _log?.LogWarning("[CTS Agent] 加速面板字段 view 未找到，无法自动关闭"); return; }
                object view = f.GetValue(btn);
                if (view == null) { _log?.LogInfo("[CTS Agent] 加速面板已由游戏关闭"); return; }
                Invoke(view.GetType(), view, "ClosePanel");
                f.SetValue(btn, null);
                _log?.LogInfo("[CTS Agent] 加速面板已关闭：" + view.GetType().Name);
            }
            catch (Exception e)
            {
                _log?.LogWarning("[CTS Agent] 关闭加速面板失败: " + e.Message);
            }
        }

        private static double ReadMaxMinutes()
        {
            try
            {
                var t = TypeOf("UIWatchVideo");
                object v = t?.GetField("MaxMinutes", All)?.GetValue(null);
                return v == null ? 4320 : Convert.ToDouble(v);
            }
            catch { return 4320; }
        }

        // ================= 机器人 =================

        private void StepNanobot()
        {
            try
            {
                var btm = GetSingleton("BoostTimerManager");
                if (btm == null) { _nanoCooldown = FailBackoff; return; }
                var t = btm.GetType();

                // 每 tick 直接读一次游戏状态，避免「1 秒一次的状态刷新」与动作决策错位
                RefreshNanobotRuntime(t, btm);

                // ① 就绪 + 还有次数：把机器人用起来。
                //    游戏自身的入口是 BoostTimerManager.Trigger()：READY 分支只把 state 切成 ACTIVE，
                //    不扣 remainingCharges、不花任何资源（recon/BoostTimerManager.cs:342-418 的 :384-415）。
                if (NanobotState == "READY" && NanobotCharges > 0)
                {
                    _nanoCooldown = UseNanobotReady(btm, t) ? MinActionInterval : FailBackoff;
                    return;
                }

                if (!NanobotNeedsRecharge)
                {
                    // 不在冷却中（state != COOLDOWN / 机器人正在跑）就不需要补充，这是正常等待，不写 LastAction
                    _nanoCooldown = IdleCheckInterval;
                    return;
                }

                // ② 冷却中：按策略充值。
                //    机器人没有独立的「免费领取」按钮：免费体现在 remainingCharges 里，
                //    因此「先用免费」= 有剩余次数时直接用通行证/达尔文路径都不会消耗额外资源。
                //    新总开关打开时用新策略，否则完全走老 NanobotMode 的决策（老命令手感不变）。
                var act = NanobotEnabled
                    ? DecideNanobotRecharge()
                    : Decide(NanobotMode, false, HasPass, Darwinium, false);
                if (act == AutoAction.None) { _nanoCooldown = IdleCheckInterval; return; }

                ExecuteNanobot(btm, act);
                _nanoCooldown = MinActionInterval;
            }
            catch (Exception e)
            {
                _log?.LogWarning("[CTS Agent] 自动机器人异常: " + e.Message);
                _nanoCooldown = FailBackoff;
            }
        }

        /// <summary>
        /// 用掉「已就绪」的机器人：调游戏自身的 BoostTimerManager.Trigger()。
        /// recon 证据：BoostTimerManager.cs:342-418，READY 分支（:384-415）只切状态，不扣次数；
        /// 冷却中的充值路径（OnPressedNoAds/OnPressedPremium → RewardSucess :730-740）才扣 remainingCharges。
        /// 主仿真里游戏会直接 return（:350-353），此时不重试，避免每 30 秒白刷一次反射。
        /// </summary>
        private bool UseNanobotReady(object btm, Type t)
        {
            if (DryRun)
            {
                SetAction(AutoAction.ClaimFree, "机器人：已就绪，干跑（未启动）");
                return true;
            }

            var before = NanobotState;
            Invoke(t, btm, "Trigger");
            NanobotState = ReadNanobotState(t, btm);

            if (NanobotState == before)
            {
                if (!_nanobotTriggerNoopLogged)
                {
                    _nanobotTriggerNoopLogged = true;
                    _log?.LogInfo("[CTS Agent] 机器人 Trigger 未改变状态（当前仿真可能不允许启动机器人），之后只做冷却充值");
                }
                SetAction(AutoAction.ClaimFree, "机器人：就绪但未启动（当前仿真不允许）");
                return false;
            }

            SetAction(AutoAction.ClaimFree, "机器人：已启动");
            return true;
        }

        /// <summary>按 NanobotRecharge 策略决定冷却中要做什么（None = 只等游戏自己的免费冷却）。</summary>
        private AutoAction DecideNanobotRecharge()
        {
            switch (NanobotRecharge)
            {
                case NanobotRechargeMode.Wait:
                    return AutoAction.None;

                case NanobotRechargeMode.Pass:
                    return HasPass ? AutoAction.UsePass : AutoAction.None;

                case NanobotRechargeMode.Darwin:
                    return DarwinAllowed() ? AutoAction.UseDarwin : AutoAction.None;

                default:
                    // auto：免费冷却优先——马上就要免费续满就干等，否则通行证优先、其次达尔文
                    if (NanobotCooldownSeconds > 0 && NanobotCooldownSeconds <= NanobotAutoWaitSeconds)
                    {
                        return AutoAction.None;
                    }
                    if (HasPass) return AutoAction.UsePass;
                    if (DarwinAllowed()) return AutoAction.UseDarwin;
                    return AutoAction.None;
            }
        }

        /// <summary>读 BoostTimerManager.state（枚举 ACTIVE / COOLDOWN / READY）与静态 timer（冷却剩余秒）。</summary>
        private void RefreshNanobotRuntime(Type t, object btm)
        {
            NanobotState = ReadNanobotState(t, btm);
            try
            {
                object v = t.GetField("timer", All)?.GetValue(null);
                double sec = v == null ? 0 : Convert.ToDouble(v);
                if (double.IsNaN(sec) || double.IsInfinity(sec) || sec < 0) sec = 0;
                NanobotCooldownSeconds = sec;
            }
            catch { NanobotCooldownSeconds = 0; }
        }

        private static string ReadNanobotState(Type t, object btm)
        {
            try
            {
                object v = t.GetField("state", All)?.GetValue(btm);
                return v == null ? "" : v.ToString();
            }
            catch { return ""; }
        }

        // ================= 离线奖励 =================

        private void StepOffline()
        {
            try
            {
                var tm = GetSingleton("TimeManager");
                if (tm == null) { _offlineCooldown = IdleCheckInterval; return; }

                // 只在「离线奖励弹窗真的开着」时领一次。
                // 不能用 secondAwayFromGame 判断：它在 ShowIdlePopup 里写入后从不归零，
                // 领完仍然 >= 阈值，于是每轮都点一次收集，把 amount 反复加进银行。
                if (!IsOfflinePanelOpen())
                {
                    _offlineCooldown = IdleCheckInterval;
                    return;
                }

                var act = DecideOffline(OfflineMode, HasPass, Darwinium);
                if (act == AutoAction.None) { _offlineCooldown = IdleCheckInterval; return; }

                ExecuteOffline(tm, act);
                _offlineCooldown = MinActionInterval;
            }
            catch (Exception e)
            {
                _log?.LogWarning("[CTS Agent] 自动离线奖励异常: " + e.Message);
                _offlineCooldown = FailBackoff;
            }
        }

        /// <summary>
        /// 离线奖励弹窗是否正开着（TimeManager.view 非空）。
        /// 游戏只有 ShowIdlePopup 会写这个字段，OnPressedCollect / RewardSucess 里 CloseDecisionPanel 会置空，
        /// 所以它就是「玩家眼前真的有那张待领面板」的唯一可靠信号。
        /// </summary>
        private bool IsOfflinePanelOpen()
        {
            try
            {
                var tm = GetSingleton("TimeManager");
                if (tm == null) return false;
                object view = tm.GetType().GetField("view", All)?.GetValue(tm);
                return view != null;
            }
            catch { return false; }
        }

        /// <summary>
        /// 【测试专用】把 idleAway 回拨若干分钟后调用游戏自己的 ShowIdlePopup，
        /// 在有限时间内拿到一张真实的离线奖励面板（不伪造 amount）。
        /// 必须在主线程调用：Unity 弹面板不能跨线程。
        /// </summary>
        public static string ForceIdlePopup(int minutes)
        {
            try
            {
                var tm = GetSingleton("TimeManager");
                if (tm == null) return "TimeManager 未找到";
                var t = tm.GetType();
                object keys = t.GetField("currentKeys", All)?.GetValue(tm);
                if (keys == null) return "currentKeys 未找到";
                var kf = keys.GetType().GetField("idleAway", All);
                if (kf == null) return "idleAway 未找到";
                kf.SetValue(keys, Convert.ToString(
                    DateTime.UtcNow.AddMinutes(-minutes),
                    System.Globalization.CultureInfo.InvariantCulture));
                var show = t.GetMethod("ShowIdlePopup", All);
                if (show == null) return "ShowIdlePopup 未找到";
                show.Invoke(tm, null);
                object view = t.GetField("view", All)?.GetValue(tm);
                return "已回拨 " + minutes + " 分钟，面板=" +
                       (view == null ? "无（收益为 0 或被跳过）" : view.GetType().Name);
            }
            catch (Exception e)
            {
                return "触发失败: " + (e.InnerException?.Message ?? e.Message);
            }
        }

        // ================= 决策（纯函数，便于验证）=================

        /// <summary>
        /// 四种模式的统一决策。
        /// 规则：
        ///   1 仅免费   —— 只在免费可用时 ClaimFree，否则 None（永不花资源）
        ///   2 仅广告   —— 先吃免费；之后有通行证用通行证，无通行证停手（游戏无广告入口）
        ///   3 仅达尔文 —— 先吃免费；之后有通行证优先通行证，否则花达尔文（受护栏限制）
        ///   4 仅通行证 —— 先吃免费；之后仅在有通行证时用通行证，否则停手
        /// </summary>
        public static AutoAction Decide(AutoMode mode, bool freeAvailable, bool hasPass, double darwinium, bool freeMatters)
        {
            if (mode == AutoMode.Off) return AutoAction.None;

            // 所有模式都先吃一次性免费机会（离线奖励按 freeMatters=false 跳过这条）
            if (freeMatters && freeAvailable) return AutoAction.ClaimFree;

            switch (mode)
            {
                case AutoMode.FreeOnly:
                    return AutoAction.None;

                case AutoMode.AdOnly:
                    // 加速/机器人/离线在游戏里都没有可调用的广告入口；有通行证则等同通行证免费
                    if (hasPass) return AutoAction.UsePass;
                    return AutoAction.SkipNoPass;

                case AutoMode.DarwinOnly:
                    if (hasPass) return AutoAction.UsePass;
                    if (darwinium <= 0) return AutoAction.SkipNoDarwin;
                    return AutoAction.UseDarwin;

                case AutoMode.PassOnly:
                    if (hasPass) return AutoAction.UsePass;
                    return AutoAction.SkipNoPass;
            }
            return AutoAction.None;
        }

        /// <summary>
        /// 离线奖励的决策。**与加速/机器人不同**：
        /// 加速那边「免费」是一次性红利，先拿掉再谈付费，两者可叠加；
        /// 离线奖励这边「免费领取」与「广告/达尔文/通行证」是**互斥**的——
        /// 一旦免费领了，就不能再用其他方式领，所以不能盲目先吃免费。
        ///
        /// 规则（按用户明确要求）：
        ///   1 仅免费   → 直接领取免费（ClaimFree）
        ///   2 仅广告   → 有通行证用通行证；无通行证停手（游戏无可用广告入口）
        ///   3 仅达尔文 → 有通行证优先通行证；否则花达尔文（受护栏限制）；都不行则停手
        ///   4 仅通行证 → 有通行证用通行证；**无通行证则退回只用免费**（用户明确要求）
        /// </summary>
        public static AutoAction DecideOffline(AutoMode mode, bool hasPass, double darwinium)
        {
            switch (mode)
            {
                case AutoMode.Off:
                    return AutoAction.None;

                case AutoMode.FreeOnly:
                    return AutoAction.ClaimFree;

                case AutoMode.AdOnly:
                    return hasPass ? AutoAction.UsePass : AutoAction.SkipNoPass;

                case AutoMode.DarwinOnly:
                    if (hasPass) return AutoAction.UsePass;
                    return darwinium > 0 ? AutoAction.UseDarwin : AutoAction.SkipNoDarwin;

                case AutoMode.PassOnly:
                    return hasPass ? AutoAction.UsePass : AutoAction.ClaimFree;
            }
            return AutoAction.None;
        }

        /// <summary>达尔文护栏：余额必须高于阈值才允许花费。</summary>
        public bool DarwinAllowed()
        {
            return Darwinium > DarwinFloor;
        }

        // ================= 执行 =================

        private void Execute(object boostButton, AutoAction act, string label)
        {
            if (act == AutoAction.SkipNoPass || act == AutoAction.SkipNoDarwin)
            {
                SetAction(act, label + "：跳过");
                return;
            }

            if (act == AutoAction.UseDarwin && !DarwinAllowed())
            {
                SetAction(AutoAction.SkipNoDarwin, label + "：达尔文低于护栏 " + DarwinFloor);
                return;
            }

            if (DryRun)
            {
                SetAction(act, label + "：干跑（未执行）");
                return;
            }

            var t = boostButton.GetType();
            switch (act)
            {
                case AutoAction.ClaimFree:
                    // 必须先开面板：FirstFreeRewardSucess 内部会 view.ClosePanel()，
                    // 没有面板会 NRE。开面板本身也就是玩家点按钮的第一步。
                    Invoke(t, boostButton, "OnAdBoostButtonPressed");
                    Invoke(t, boostButton, "FirstFreeRewardSucess");
                    SetAction(act, label + "：已领取免费");
                    break;

                case AutoAction.UsePass:
                    Invoke(t, boostButton, "OnPressedNoAds");
                    SetAction(act, label + "：已用通行证");
                    break;

                case AutoAction.UseDarwin:
                    Invoke(t, boostButton, "OnPressedPremium");
                    SetAction(act, label + "：已花达尔文");
                    break;
            }
        }

        private void ExecuteNanobot(object mgr, AutoAction act)
        {
            if (act == AutoAction.SkipNoPass || act == AutoAction.SkipNoDarwin) { SetAction(act, "机器人：跳过"); return; }
            if (act == AutoAction.UseDarwin && !DarwinAllowed()) { SetAction(AutoAction.SkipNoDarwin, "机器人：达尔文低于护栏"); return; }
            if (DryRun) { SetAction(act, "机器人：干跑（未执行）"); return; }

            var t = mgr.GetType();
            switch (act)
            {
                case AutoAction.UsePass:
                    Invoke(t, mgr, "OnPressedNoAds");
                    SetAction(act, "机器人：已用通行证");
                    break;
                case AutoAction.UseDarwin:
                    Invoke(t, mgr, "OnPressedPremium");
                    SetAction(act, "机器人：已花达尔文");
                    break;
                case AutoAction.ClaimFree:
                    // 机器人无独立免费按钮，此分支理论上不会进入
                    SetAction(act, "机器人：无免费入口");
                    break;
            }
        }

        private void ExecuteOffline(object tm, AutoAction act)
        {
            if (act == AutoAction.SkipNoPass || act == AutoAction.SkipNoDarwin) { SetAction(act, "离线奖励：跳过"); return; }
            if (act == AutoAction.UseDarwin && !DarwinAllowed()) { SetAction(AutoAction.SkipNoDarwin, "离线奖励：达尔文低于护栏"); return; }
            if (DryRun) { SetAction(act, "离线奖励：干跑（未执行）"); return; }

            var t = tm.GetType();
            switch (act)
            {
                case AutoAction.ClaimFree:
                    Invoke(t, tm, "OnPressedCollect");
                    SetAction(act, "离线奖励：已领取");
                    break;
                case AutoAction.UsePass:
                    Invoke(t, tm, "OnPressedNoAds");
                    SetAction(act, "离线奖励：已用通行证");
                    break;
                case AutoAction.UseDarwin:
                    Invoke(t, tm, "OnPressedUsePremium");
                    SetAction(act, "离线奖励：已花达尔文");
                    break;
            }
        }

        private void SetAction(AutoAction act, string detail)
        {
            LastAction = act + " | " + detail;
            _log?.LogInfo("[CTS Agent] 自动奖励 → " + LastAction + (DryRun ? "（干跑模式）" : ""));
        }

        private void Invoke(Type t, object target, string method)
        {
            var m = t.GetMethod(method, All);
            if (m == null)
            {
                _log?.LogWarning("[CTS Agent] 方法不存在: " + t.Name + "." + method);
                return;
            }
            try { m.Invoke(target, null); }
            catch (Exception e)
            {
                _log?.LogWarning("[CTS Agent] 调用 " + method + " 失败: " + (e.InnerException?.Message ?? e.Message));
            }
        }

        // ================= 反射工具 =================

        private static Type TypeOf(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(name, false);
                if (t != null) return t;
            }
            return null;
        }

        private static object GetStaticInstance(string typeName, string fieldName)
        {
            try
            {
                var t = TypeOf(typeName);
                if (t == null) return null;
                for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    var p = cur.GetProperty("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (p != null) { try { var v = p.GetValue(null, null); if (v != null) return v; } catch { } }
                    var f = cur.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                            ?? cur.GetField("_instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (f != null) { try { var v = f.GetValue(null); if (v != null) return v; } catch { } }
                }
            }
            catch { }
            return null;
        }

        /// <summary>供 Plugin 复用（调试命令需要访问特殊单例）。</summary>
        public static object GetSingletonPublic(string typeName)
        {
            return GetStaticInstance(typeName, "instance");
        }

        private static object GetSingleton(string typeName)
        {
            return GetStaticInstance(typeName, "instance");
        }
    }
}