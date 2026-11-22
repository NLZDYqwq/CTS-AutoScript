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
        /// 已买过的生成器再次购买，要求「单件收入 ≥ 当前总收入的 30%」才插队。
        /// 依据：低于此说明买了对到达时间几乎无影响（实测买 11 次后边际已 &lt;2%）。
        /// </summary>
        private const double InvestMarginLog = -0.5228787452803376;   // log10(0.3)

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
            if (!UseNewPlannerFlag) return false;
            // 硬门禁：只在活动场景启用。主模拟 / 恐龙 / 超越一律走旧路径。
            if (!string.Equals(SimType, "event", StringComparison.Ordinal)) return false;
            if (_nodes == null || _nodes.Length == 0) return false;
            PlannerActive = true;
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
        internal static PlanChoice PlanPickPure(
            int n,
            bool[] inGoal, bool[] locked, bool[] afford, bool[] repeatable,
            int[] unmet, bool[] extOk, bool[] costExternal, double[] waitLog)
        {
            var none = new PlanChoice { NodeIndex = -1, WaitLog = double.NegativeInfinity, Reason = "无可买动作" };
            if (n <= 0) return none;

            // ---- 1. 立刻可买的研究节点：目标绝对优先 ----
            // 这条规则来自离线实测：tea 的 g_wild_tea_plant 成本仅 15、永远「立刻可买」，
            // 若让生成器插队它会连买 11 次以上，而该推进的目标一直搁置。
            for (int i = 0; i < n; i++)
            {
                if (!inGoal[i] || locked[i] || !afford[i]) continue;
                if (unmet[i] != 0 || !extOk[i]) continue;
                if (costExternal[i]) continue;
                return new PlanChoice
                {
                    NodeIndex = i,
                    IsGenerator = false,
                    WaitLog = double.NegativeInfinity,
                    Reason = "立刻可买的研究节点（目标绝对优先）",
                };
            }

            // ---- 2. 立刻可买的生成器 ----
            for (int i = 0; i < n; i++)
            {
                if (!repeatable[i] || !afford[i]) continue;
                if (unmet[i] != 0 || !extOk[i]) continue;
                if (costExternal[i]) continue;
                return new PlanChoice
                {
                    NodeIndex = i,
                    IsGenerator = true,
                    WaitLog = double.NegativeInfinity,
                    Reason = "立刻可买的生成器（提升收入）",
                };
            }

            // ---- 3/4. 都要等待：比较「等生成器」与「等目标」 ----
            int bestR = -1;
            double bestRWait = double.PositiveInfinity;
            int bestG = -1;
            double bestGWait = double.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                if (locked[i] || unmet[i] != 0 || !extOk[i]) continue;
                if (costExternal[i]) continue;
                double w = waitLog[i];
                if (double.IsPositiveInfinity(w) || double.IsNaN(w) || w <= NegInf) continue;
                if (inGoal[i])
                {
                    if (w < bestRWait) { bestRWait = w; bestR = i; }
                }
                else if (repeatable[i])
                {
                    if (w < bestGWait) { bestGWait = w; bestG = i; }
                }
            }

            if (bestR < 0 && bestG < 0)
            {
                none.Reason = "没有可推进的动作（前置未满足或收入不足）";
                return none;
            }
            if (bestR < 0)
            {
                return new PlanChoice
                {
                    NodeIndex = bestG, IsGenerator = true, WaitLog = bestGWait,
                    Reason = "没有可买的目标，等最便宜的生成器",
                };
            }
            if (bestG < 0)
            {
                return new PlanChoice
                {
                    NodeIndex = bestR, IsGenerator = false, WaitLog = bestRWait,
                    Reason = "没有可买的生成器，等最便宜的目标",
                };
            }
            if (bestGWait < bestRWait - InvestSpeedupLog)
            {
                return new PlanChoice
                {
                    NodeIndex = bestG, IsGenerator = true, WaitLog = bestGWait,
                    Reason = "等生成器比等目标快 2 倍以上",
                };
            }
            return new PlanChoice
            {
                NodeIndex = bestR, IsGenerator = false, WaitLog = bestRWait,
                Reason = "等目标更快",
            };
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
            }
            return PlanPickPure(n, _planInGoal, _planLocked, _planAfford, _planRepeatable,
                                _planUnmet, _planExtOk, _planCostExt, _planWait);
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
