// ============================================================================
// AutoEventPush.Planner.cs
//
// 新规划器（algo_v7 的 C# 实现）+ 旧路径并存，可运行时切换做 A/B。
//
// 为什么新写一套：
//   旧实现（RolloutCore + PickEarliest + GenLimitLog）是「挑最早到达的动作」，
//   生成器是否值得买靠「回本时间 < 视界」筛选。离线用 16 个活动的真实数据验证发现：
//     · 120 个生成器全部是「解锁型」（每个都至少被一个研究节点依赖），
//       回本时间从来不是正确判据（rock 的 g_crystals 回本 4e11 秒但不买它就解锁不了 7 个节点）
//     · 生成器成本占研究节点总成本 ≈0%（15/16 个活动，唯一例外 atmos 占 72%），
//       所以正确策略是「积极买生成器」，而不是「省着买」
//   新规划器直接用这两条事实做决策，不依赖回本时间。
//
// 离线验证（16 个活动真实数据）：
//   1× buff: 16/16 完成   2×: 16/16   4×: 16/16
//   物理校验（每币种 累计赚 ≥ 累计花）: 16/16 全通过
//   单步决策 11~26 微秒（预算 120ms）
//
// 与旧路径的关系：
//   · 默认走旧路径（未启用时不碰）
//   · 新规划器只在活动场景（SimType == "event"）启用
//   · 只接管「选哪个候选去买」，执行/计数/兜底路径完全复用旧代码
// ============================================================================
using System;

namespace CtsAgent
{
    internal sealed partial class AutoEventPush
    {
        // ---- 策略阈值（不是活动常量，对所有活动通用）----

        /// <summary>
        /// 先买生成器再看目标：只有当「等生成器的代价」比「等目标」小 2 倍以上才值得插队。
        /// </summary>
        private const double InvestSpeedupLog = 0.30102999566398120;  // log10(2.0)

        /// <summary>单个生成器重复购买的硬上限（倍率 1.15 时 1000 次成本涨 10^60，实际会被成本自然挡住）。</summary>
        private const int PlannerRepeatCap = 1000;

        /// <summary>
        /// 新规划器开关。默认关闭（保守），由 Plugin 灌入。
        /// 灰度策略：只在活动场景启用，主模拟/恐龙/超越走旧路径。
        /// </summary>
        public bool UseNewPlannerFlag;

        /// <summary>新规划器本轮是否真的启用了（诊断用）。</summary>
        public bool PlannerActive { get; private set; }

        /// <summary>上一轮规划器的决策理由（诊断用）。</summary>
        public string PlannerReason { get; private set; } = "";

        private bool UseNewPlanner()
        {
            PlannerActive = false;
            if (!UseNewPlannerFlag) { LogPlannerStateOnce(); return false; }
            // 硬门禁：只在活动场景启用。主模拟 / 恐龙 / 超越一律走旧路径。
            if (!string.Equals(SimType, "event", StringComparison.Ordinal)) { LogPlannerStateOnce(); return false; }
            if (_nodes == null || _nodes.Length == 0) { LogPlannerStateOnce(); return false; }
            PlannerActive = true;
            LogPlannerStateOnce();
            return true;
        }

        /// <summary>
        /// 新规划器的一次决策结果。
        /// </summary>
        internal struct PlanChoice
        {
            public int NodeIndex;      // 选中的节点下标（-1 = 不买）
            public bool IsGenerator;   // 是生成器还是研究节点
            public double WaitLog;     // 需要等待的对数秒（NegInf = 立刻可买）
            public string Reason;      // 决策理由（诊断用）
        }

        /// <summary>
        /// 决策策略的**纯函数**内核 —— 不碰任何游戏对象，离线可直接单测。
        ///
        /// 算法（离线 16/16 验证）：
        ///   1. 有「立刻可买」的研究节点     → 买它（目标绝对优先）
        ///   2. 有「立刻可买」的生成器        → 买它（生成器几乎免费，提升收入）
        ///   3. 生成器等待 < 研究节点等待 ÷ 2 → 先等并买生成器
        ///   4. 否则                          → 等并买研究节点
        ///
        /// 关键：**不用回本时间**。判据是「能否缩短到达下一个目标的时间」。
        /// </summary>
        /// <param name="n">节点数</param>
        /// <param name="inGoal">是待完成目标（研究节点）</param>
        /// <param name="locked">已锁（前置/分数门/外部条件未满足）</param>
        /// <param name="afford">此刻游戏口径判定买得起</param>
        /// <param name="repeatable">是可反复购买的生成器</param>
        /// <param name="unmet">快照时未满足的购买型前置条数</param>
        /// <param name="extOk">所有外部前置已满足</param>
        /// <param name="costExternal">成本含「活动内产不出」的货币 → 永久买不起</param>
        /// <param name="waitLog">需要等待的对数秒（NegInf=够钱，PositiveInf=永远买不起）</param>
        /// <param name="ownedCount">当前已拥有件数（判断是否首次购买）</param>
        /// <param name="paybackLog">回本时间（对数秒）= 本次成本 − 单件收入增量；生成器有效</param>
        /// <param name="requiredCount">需要拥有的件数才能满足所有后继解锁需求（SuccMaxNeed+1）；生成器有效</param>
        internal static PlanChoice PlanPickPure(
            int n,
            bool[] inGoal, bool[] locked, bool[] afford, bool[] repeatable,
            int[] unmet, bool[] extOk, bool[] costExternal, double[] waitLog,
            double[] ownedCount, double[] paybackLog, double[] requiredCount)
        {
            var none = new PlanChoice { NodeIndex = -1, WaitLog = double.NegativeInfinity, Reason = "无可买动作" };
            if (n <= 0) return none;

            // ---- 0. 先算「下一个目标还要等多久」----
            // 它是生成器投资判据的分母：目标快到了就别再投资生成器。
            int bestR0 = -1;
            double bestRWait0 = double.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                if (!inGoal[i] || locked[i]) continue;
                if (unmet[i] != 0 || !extOk[i]) continue;
                if (costExternal[i]) continue;
                double w = waitLog[i];
                if (double.IsNaN(w) || double.IsPositiveInfinity(w)) continue;
                if (w < bestRWait0) { bestRWait0 = w; bestR0 = i; }
            }
            double goalWaitLog = bestRWait0;   // PositiveInfinity = 没有可达目标

            // ---- 1. 立刻可买的研究节点：目标绝对优先 ----
            // 这条规则来自离线实测：tea 的 g_wild_tea_plant 成本仅 15、永远「立刻可买」，
            // 若让生成器插队它会连买 11 次以上，而该推进的目标一直搁置。
            if (bestR0 >= 0 && afford[bestR0] && bestRWait0 <= NegInf)
            {
                return new PlanChoice
                {
                    NodeIndex = bestR0,
                    IsGenerator = false,
                    WaitLog = double.NegativeInfinity,
                    Reason = "立刻可买的研究节点（目标绝对优先）",
                };
            }

            // ---- 2. 立刻可买的生成器 ----
            // ★ 「别砸存钱罐」判据是全局最重要的刹车。真机实证（2026-11-22 computer 活动）：
            //   漏掉它之后，同一个廉价生成器被连买 10+ 次，
            //   回本时间从 109 秒涨到 348 秒，而目标数卡在 44 一动不动 ——
            //   每次购买都把刚攒的钱清零，目标永远差那么多。
            //
            // ★★ 但「门」生成器例外（2026-11-28 真机第二次实证）：
            //   computer 买完 data_processing 后，它的唯一后继是 g_computer（生成器，25 万），
            //   41 个研究节点全部未解锁 → 「没有可买的目标」。
            //   此时若无条件套用「别砸存钱罐」，会在 goalWaitLog=+∞ 时判定「投资没坏处」，
            //   于是反复买 535 块的 g_mechanics，回本从 46.8 秒一路涨到 284 秒，
            //   永远攒不到 25 万去买真正的门 —— 整个活动僵死。
            //   判据：凡「还没买够件数、买了能解锁新节点」的生成器（门），
            //   不受收益判据约束，必须优先推进。
            // 先判断有没有「门」生成器（还没买够件数 → 买了会解锁新节点）。
            // 有门时，本轮必须为门让路：非门的廉价生成器再便宜也不该抢这笔钱，
            // 否则会像真机那样反复买廉价生成器、永远攒不到门的钱。
            bool hasAnyGate = false;
            for (int i = 0; i < n; i++)
            {
                if (!repeatable[i]) continue;
                if (locked[i] || unmet[i] != 0 || !extOk[i]) continue;
                if (costExternal[i]) continue;
                if (ownedCount[i] < requiredCount[i]) { hasAnyGate = true; break; }
            }

            int readyGen = -1;
            double readyGenPayback = double.PositiveInfinity;
            bool readyGenIsGate = false;
            for (int i = 0; i < n; i++)
            {
                if (!repeatable[i] || !afford[i]) continue;
                if (locked[i] || unmet[i] != 0 || !extOk[i]) continue;
                if (costExternal[i]) continue;
                bool isGate = ownedCount[i] < requiredCount[i];   // 还没买够 → 买了会解锁新节点
                // 有门存在时，非门生成器本轮不参与（攒钱给门）
                if (hasAnyGate && !isGate) continue;
                if (!isGate && !GenWorthBuying(ownedCount[i], paybackLog[i], goalWaitLog)) continue;
                // 门优先于纯收益型；同类里挑回本最快的（同样的钱买最多收入）
                bool better = readyGen < 0
                              || (isGate && !readyGenIsGate)
                              || (isGate == readyGenIsGate && paybackLog[i] < readyGenPayback);
                if (better) { readyGenPayback = paybackLog[i]; readyGen = i; readyGenIsGate = isGate; }
            }
            if (readyGen >= 0)
            {
                return new PlanChoice
                {
                    NodeIndex = readyGen,
                    IsGenerator = true,
                    WaitLog = double.NegativeInfinity,
                    Reason = readyGenIsGate
                        ? "立刻可买的【门】生成器（还没买够件数，买了解锁新节点）"
                        : "立刻可买的生成器（回本 " + FormatPayback(paybackLog[readyGen]) +
                          " 秒 « 目标还需 " + FormatDuration(Math.Pow(10, Math.Min(goalWaitLog, 300))) + "）",
                };
            }

            // ---- 3/4. 都要等待：比较「等门生成器」「等普通生成器」「等目标」 ----
            int bestR = -1;
            double bestRWait = double.PositiveInfinity;
            int bestGate = -1;
            double bestGateWait = double.PositiveInfinity;
            int bestG = -1;
            double bestGWait = double.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                if (locked[i] || unmet[i] != 0 || !extOk[i]) continue;
                if (costExternal[i]) continue;
                double w = waitLog[i];
                if (double.IsPositiveInfinity(w) || double.IsNaN(w)) continue;

                if (inGoal[i])
                {
                    if (w <= NegInf) continue;          // 够钱的已在规则 1 处理
                    if (w < bestRWait) { bestRWait = w; bestR = i; }
                }
                else if (repeatable[i])
                {
                    bool isGate = ownedCount[i] < requiredCount[i];
                    if (!isGate && !GenWorthBuying(ownedCount[i], paybackLog[i], goalWaitLog)) continue;
                    if (w <= NegInf) continue;          // 够钱的已在规则 2 处理
                    if (isGate)
                    {
                        if (w < bestGateWait) { bestGateWait = w; bestGate = i; }
                    }
                    else if (w < bestGWait) { bestGWait = w; bestG = i; }
                }
            }

            if (bestR < 0 && bestGate < 0 && bestG < 0)
            {
                none.Reason = "没有可推进的动作（前置未满足或收入不足）";
                return none;
            }

            // 4a. 【关键】没有可买的目标 → 不要干等着攒钱买门，先用「能压缩时间的投资」。
            //
            //     真机实证（2026-11-28 computer）：买完 data_processing 后 41 个研究节点全锁，
            //     唯一可推的是门 g_computer（25 万）。此处若直接等门，
            //     或在无判据下乱买，都会让整个活动僵死。
            //
            //     ★ 判据（用户提出、数学可证）：
            //       设门成本 C、余额 B、收入 I、生成器价格 g、买后收入增量 dI
            //         直接等：   t  = (C−B)/I
            //         先买再等： t' = (g−B)/I + C/(I+dI)
            //       t' < t  ⇔  g/dI < (C−B)/I  ⇔  「回本时间 < 到达门的时间」
            //       即：买它能缩短买门的时间，就该买；这里留 2 倍余量。
            //       自限性：买了收入涨 → 到达时间缩 → 很快没有生成器满足条件 → 自然转向攒钱买门。
            if (bestR < 0)
            {
                int tgt = bestGate >= 0 ? bestGate : bestG;
                if (tgt < 0)
                {
                    none.Reason = "没有可推进的动作（前置未满足或收入不足）";
                    return none;
                }
                double etaGate = waitLog[tgt];

                int invest = -1;
                double investPb = double.PositiveInfinity;
                if (!double.IsPositiveInfinity(etaGate))
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (i == tgt || !repeatable[i]) continue;
                        if (locked[i] || unmet[i] != 0 || !extOk[i] || costExternal[i]) continue;
                        double pb = paybackLog[i];
                        if (double.IsNaN(pb) || double.IsPositiveInfinity(pb)) continue;
                        // 要快 2 倍以上才值得插队（否则为了丁点收益反复买卖，反而拖慢）
                        if (pb >= etaGate - InvestSpeedupLog) continue;
                        if (pb < investPb) { investPb = pb; invest = i; }
                    }
                }
                if (invest >= 0)
                {
                    return new PlanChoice
                    {
                        NodeIndex = invest, IsGenerator = true, WaitLog = waitLog[invest],
                        Reason = "没有可买的目标：先买生成器压缩买门的时间（回本 " +
                                 FormatPayback(investPb) + " 秒 « 门还需 " +
                                 FormatDuration(Math.Pow(10, Math.Min(etaGate, 300))) + "）",
                    };
                }
                return new PlanChoice
                {
                    NodeIndex = tgt, IsGenerator = true, WaitLog = etaGate,
                    Reason = bestGate >= 0
                        ? "没有可买的目标：攒钱买【门】生成器（买了解锁新节点）"
                        : "没有可买的目标、也没有门生成器，等最便宜的生成器",
                };
            }

            // 4b. 目标可达：门比目标快一大截时先买门（买门能解锁更多目标，价值高于纯收益）
            if (bestGate >= 0 && bestGateWait < bestRWait - InvestSpeedupLog)
            {
                return new PlanChoice
                {
                    NodeIndex = bestGate, IsGenerator = true, WaitLog = bestGateWait,
                    Reason = "等【门】生成器比等目标快 2 倍以上（买门解锁新节点）",
                };
            }
            if (bestG >= 0 && bestGWait < bestRWait - InvestSpeedupLog)
            {
                return new PlanChoice
                {
                    NodeIndex = bestG, IsGenerator = true, WaitLog = bestGWait,
                    Reason = "等生成器比等目标快 2 倍以上",
                };
            }
            if (bestR < 0)
            {
                // 理论上已被 4a 覆盖；留作兜底
                return new PlanChoice
                {
                    NodeIndex = bestGate >= 0 ? bestGate : bestG, IsGenerator = true,
                    WaitLog = bestGate >= 0 ? bestGateWait : bestGWait,
                    Reason = "兜底：等生成器",
                };
            }
            return new PlanChoice
            {
                NodeIndex = bestR, IsGenerator = false, WaitLog = bestRWait,
                Reason = "等目标更快",
            };
        }

        /// <summary>
        /// 规划器状态变化时输出一次（启用了 / 没启用、为什么）——用于真机确认它到底跑没跑。
        /// </summary>
        private void LogPlannerStateOnce()
        {
            if (_plannerLoggedActive == PlannerActive) return;
            _plannerLoggedActive = PlannerActive;
            if (PlannerActive)
                Log("活动推图·规划器 → 已启用【新规划器 algo_v7】" +
                    "（目标绝对优先 + 生成器「别砸存钱罐」判据）· 节点 " + (_nodes != null ? _nodes.Length : 0) +
                    " · 目标 " + _goalCount);
            else
                Log("活动推图·规划器 → 未启用，走旧路径。开关=" + UseNewPlannerFlag +
                    " · 仿真=" + SimType + " · 节点数=" + (_nodes != null ? _nodes.Length : 0) +
                    "（只有「开关开 + 仿真=event + 有节点」三者同时成立才启用）");
        }

        /// <summary>
        /// 输出一次规划器决策。决策变化时立即输出，否则每 5 秒一次（防刷屏）。
        /// 内容：选中什么、要等多久、还剩几个目标、以及**为什么这么选**（Reason）。
        /// </summary>
        private void LogPlannerDiagnostics(PlanChoice choice)
        {
            if (!PlannerActive) return;

            bool changed = choice.NodeIndex != _plannerLoggedNode;
            if (!changed && _runSeconds - _plannerLoggedAt < 5.0) return;
            _plannerLoggedNode = choice.NodeIndex;
            _plannerLoggedAt = _runSeconds;

            string what;
            if (choice.NodeIndex >= 0 && choice.NodeIndex < _nodes.Length)
            {
                Node node = _nodes[choice.NodeIndex];
                what = (choice.IsGenerator ? "[生成器] " : "[目标] ") + node.Id + "(" + node.Name + ")";
            }
            else what = "(本 tick 不买)";

            string when;
            if (double.IsNegativeInfinity(choice.WaitLog)) when = "立刻可买";
            else if (double.IsPositiveInfinity(choice.WaitLog)) when = "当前收入永远买不起";
            else when = "还需 " + FormatDuration(Math.Pow(10, Math.Min(choice.WaitLog, 300)));

            Log("活动推图·规划器 → " + what + " · " + when + " · 剩 " + _goalCount + " 项" +
                " · 理由：" + choice.Reason);
        }

        // 规划器日志节流状态
        private bool _plannerLoggedActive;
        private int _plannerLoggedNode = -2;
        private double _plannerLoggedAt = -1e9;

        /// <summary>
        /// 生成器「值不值得买」判据 —— 全局最重要的刹车（「别砸存钱罐」）。
        ///
        /// 判据：目标是必须完成的，生成器只是提速手段。
        /// 所以只有当「下一个目标还要等很久」（比这一件的回本时间长 2 倍以上）时，
        /// 才值得把钱投进生成器；否则这笔钱应该留给目标。
        ///
        /// 为什么不能用「边际收入占总收入 N%」这类判据：
        ///   离线实测 30% 会把刹车踩死 —— 16/16 掉到 15/16，computer 从 63 天变 140 天。
        ///   生成器本来就是为了长期提速，早期边际占比小并不代表不该买。
        ///
        /// 为什么必须有这道判据：
        ///   真机实证（2026-11-22 computer 活动，无任何刹车时）：
        ///   lte_computer_g_mechanics 被连买 10+ 次，回本从 109 秒涨到 348 秒，
        ///   目标数卡在 44 一动不动 —— 每次购买都把刚攒的钱清零，目标永远差那么多。
        ///
        /// 离线验证（16 个活动真实数据，1×/2×/4× buff）：
        ///   加此判据后 16/16 全部完成，且总时间比不加时缩短 2~6 倍
        ///   （computer 63→15 天、philo 50→20 天、plague 36→11 天）。
        ///   因为过度投资本身就在浪费钱：倍率 1.15 下买 20 次要花 16 倍基础成本。
        /// </summary>
        /// <param name="owned">当前已拥有件数（0 = 首次购买）</param>
        /// <param name="paybackLog">回本时间（对数秒）= 本次成本 − 单件收入增量</param>
        /// <param name="goalWaitLog">下一个目标还要等多久（对数秒；PositiveInfinity = 没有可达目标）</param>
        internal static bool GenWorthBuying(double owned, double paybackLog, double goalWaitLog)
        {
            if (owned <= 0) return true;                              // 首次购买：解锁价值，必买
            if (double.IsPositiveInfinity(goalWaitLog)) return true;   // 没有可达目标 → 投资没坏处
            if (double.IsNaN(paybackLog) || double.IsPositiveInfinity(paybackLog)) return false;
            // 目标比「回本 ×2」还远 → 值得投资；否则攒钱等目标
            return goalWaitLog >= paybackLog + InvestSpeedupLog;
        }

        /// <summary>
        /// 从当前快照采集纯函数所需的数组，然后调 PlanPickPure。
        /// </summary>
        private PlanChoice PlanNextDecision()
        {
            if (_nodes == null || _nodes.Length == 0)
                return new PlanChoice { NodeIndex = -1, WaitLog = double.NegativeInfinity, Reason = "" };

            int n = _nodes.Length;
            if (_planInGoal == null || _planInGoal.Length < n)
            {
                _planInGoal = new bool[n];
                _planLocked = new bool[n];
                _planAfford = new bool[n];
                _planRepeatable = new bool[n];
                _planUnmet = new int[n];
                _planExtOk = new bool[n];
                _planCostExt = new bool[n];
                _planWait = new double[n];
                _planOwned = new double[n];
                _planPayback = new double[n];
                _planRequired = new double[n];
            }

            for (int i = 0; i < n; i++)
            {
                Node node = _nodes[i];
                _planInGoal[i] = node.InGoal;
                _planLocked[i] = node.Locked;
                _planAfford[i] = node.Afford;
                _planRepeatable[i] = node.Repeatable;
                _planUnmet[i] = node.Unmet;
                _planExtOk[i] = node.ExtOk;
                _planCostExt[i] = IsCostExternal(i);
                _planWait[i] = WaitLogFor(i);
                _planOwned[i] = node.Owned;
                _planPayback[i] = node.PaybackLog;
                // 门判据：还需要多少件才能满足全部后继需求（0 表示这个节点没有后继要求）
                _planRequired[i] = node.SuccMaxNeed + 1.0;
            }

            return PlanPickPure(n, _planInGoal, _planLocked, _planAfford, _planRepeatable,
                                _planUnmet, _planExtOk, _planCostExt, _planWait,
                                _planOwned, _planPayback, _planRequired);
        }

        // 规划器用的暂存数组（避免每 tick 分配，活动节点数 < 100）
        private bool[] _planInGoal;
        private bool[] _planLocked;
        private bool[] _planAfford;
        private bool[] _planRepeatable;
        private int[] _planUnmet;
        private bool[] _planExtOk;
        private bool[] _planCostExt;
        private double[] _planWait;
        private double[] _planOwned;
        private double[] _planPayback;
        private double[] _planRequired;

        /// <summary>
        /// 某个节点「还要多久才买得起」的对数秒。
        /// NegInf = 已经够钱；PositiveInf = 永远买不起。
        ///
        /// ★ 公式（离线时在这里踩过坑，务必保持）：
        ///     需要的时间 t 满足  bank + inc·t ≥ need
        ///     → t = (need − bank) / inc
        ///     对数形式：log10(t) = log10(10^need − 10^bank) − inc
        ///   把「对数差」写成 (need−bank)−inc 是错的，会让补钱永远补不够。
        ///   这里直接用既有的 TimeToReachLog（公式已验证正确）。
        /// </summary>
        private double WaitLogFor(int index)
        {
            Node n = _nodes[index];
            int slot = n.SlotIdx;
            if (slot < 0 || slot >= 4) return double.PositiveInfinity;
            if (_externalSlots[slot]) return double.PositiveInfinity;
            return TimeToReachLog(_banks[slot], _income[slot], n.CostLog);
        }
    }
}
