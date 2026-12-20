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
    // 活动推图（autoEventPush）：滚动式前瞻启发式规划器。
    // 每 0.5 秒重建一次状态快照（不跨 tick 缓存任何随场景销毁的游戏对象），对「现在买某个够钱买的节点」
    // 与「什么都不买、继续攒钱」各做一次前向推演（Rollout），取清空剩余目标所需时间更小的分支。
    // 允许为了更早清空而不买便宜物品、攒钱买升级。
    internal sealed partial class AutoEventPush
    {
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        private const int RolloutMaxSteps = 4000;
        // 生成器给推演追加的步数额度上限（= 抬高前的 RolloutMaxSteps，保持生成器侧的历史口径）：
        // 只把「目标步数」放宽到 RolloutMaxSteps，避免预算被生成器购买吃光导致单 tick 卡死。
        private const int GenStepCap = 400;
        // 单次决策的耗时预算（毫秒）：超了就放弃本轮推演走「等」分支，绝不卡住游戏主线程
        private const double DecisionBudgetMs = 120.0;
        /// <summary>
        /// 总时长为「无法估算」时，生成器回本门槛退回的默认窗口（秒）。
        /// ★ 仅作为**最后兜底**：只在「无活动截止时间（H=∞）且不投资基线也不可估算」时才会触达
        ///   （即主模拟/恐龙/超越这类走 Legacy 旧路径的场景）。活动场景里窗口由
        ///   <see cref="SolvePlanHorizon"/> 给出（A 模式 T* / B 模式 H），不会用到这个常数。
        /// </summary>
        private const double DefaultGenWindowSeconds = 600.0;
        /// <summary>
        /// 自洽时间视界的不动点迭代次数（Legacy 旧路径专用，Rollout 内部在「基线不可估算」时用）。
        /// 统一目标（路线 A）在活动里改用 SolvePlanHorizon 的可行性区间搜索替代这段不动点迭代；
        /// 旧路径保留它以保证主模拟/74 项离线基准逐位不变。
        /// 每次迭代是一次完整推演，实测：3 次会把 900 目标基准测到 166ms（超 120ms 预算），2 次能压回预算内。
        /// </summary>
        private const int HorizonFixedPointIters = 2;
        /// <summary>
        /// 生成器/门的「投资插队」倍率门槛：只有当它比目标快 2 倍以上才值得插队
        /// （= log10(2)）。用于全锁状态下判断「买它能压缩多少到达门的时间」。
        /// </summary>
        private const double InvestSpeedupLog = 0.30102999566398120;
        private static readonly int[] EmptyInts = new int[0];
        private static readonly double[] EmptyDoubles = new double[0];
        private const float DecisionIntervalSeconds = 0.5f;
        // 同一 tick 内批量购买生成器：推演说该买多个生产器时，一次买齐（不必每买一个都等下一拍 0.5 秒）。
        private const int MaxGeneratorBatchPerTick = 8;
        private const double GeneratorBatchBudgetMs = 90.0;
        private const float BuyLogSeconds = 5f;
        private const float WarnLogSeconds = 600f;   // 抢购提醒每 10 分钟最多一条，别把日志刷满
        private const int MaxCandidateRollouts = 24;      // Legacy 旧路径的目标候选硬上限（统一模式改用预算反推）
        private const int MaxGeneratorBuys = 50;          // 每个生成器（物品）单次推演最多买 50 次
        internal const int RepeatBudgetCap = 256;          // 为了喂够「前置需要 N 件」而放宽的重复购买上限
        private const int MaxGeneratorCandidates = 24;    // Legacy 旧路径的生成器候选硬上限（统一模式改用预算反推）
        private const float ItemLogSeconds = 5f;          // 同一物品的购买日志节流
        // 时间上限：不是「算不出来」的判据，只是防溢出的封顶。
        // 活动里的后置节点常出现 10^14~10^16 秒级的真实等待（成交价随进度指数上涨），
        // 原来 1e12 会把这类「很大但真实」的数值一律判成「无法估算」，故抬到 1e18（≈317 亿年）。
        private const double TimeCap = 1e18;
        // 「这一次购买要等多久才算等不起」的判据。它必须显著高于活动后置节点的真实等待
        // （10^14~10^16 秒），否则推演会在还该继续等的时候提前判死、报「不可估算」。
        private const double RolloutUnreachable = 1e18;
        private const double NegInf = -1e9;          // -inf 哨兵（log10 空间）

        private static readonly string[] SlotNames = { "a", "b", "e", "f" };
        private static readonly string[] EmptyStrings = new string[0];
        private static readonly string[] SlotTargets = { "evo", "idea", "sci", "dino" };

        private sealed class Node
        {
            public object Item;
            public string Id = "";
            public string Name = "";
            public string Category = "";
            public string NodeType = "";
            public int SlotIdx;
            public double CostLog = NegInf;
            public double Mult = 1.15;
            public double UnitIncomeLog = NegInf;
            /// <summary>
            /// 生成器「产出」落在哪个币槽（0..3 = a/b/e/f；-1 = 未知/无产出）。
            ///
            /// 为什么必须单独记：成本槽（SlotIdx）和产出槽是两个不同的东西。
            /// 数据实证：120 个生成器里有 17 个「成本币种 ≠ 产出币种」
            /// （cheese 6/8、rock 4/6、money 3/5 都是跨槽）。
            /// 旧实现把生成器的收入记到成本槽，导致多货币活动完全看不见它提升的是哪个币种。
            /// </summary>
            public int IncomeSlotIdx = -1;
            /// <summary>
            /// 生成器的「成本币种」与「产出币种」不一致 —— 它是货币转换器。
            ///
            /// 数据实证：120 个生成器里 17 个是跨槽，且分布极不均匀：
            ///   cheese 6/8、rock 4/6、money 3/5（这三个活动几乎全靠跨槽生成器产出目标币种）、
            ///   math 1/8、music 1/7、tea 1/9。
            ///
            /// 为什么必须单独标记：<c>PaybackLog = CostLog − UnitIncomeLog</c> 在跨槽时是**伪值**
            /// —— 那是「A 币的成本对数」减「B 币的收入对数」，两种货币不可通约。
            /// 用这个伪值去筛候选，会误杀「唯一能产出目标币种的产能」。
            /// </summary>
            public bool CrossSlotIncome;
            public string IncomeSrc = "none";   // 产量来源（output / base×mult / …），只用于诊断
            public bool Locked;
        /// <summary>游戏自己的分数/声望门（IsSimScoreLocked）：不是靠买前置能解开的。</summary>
        public bool ScoreLocked;
        /// <summary>此刻真的能买：未锁 + 在前置闭包内 + 前置都满足 + 非外部门 + 游戏判定买得起。兜底购买只认这个。</summary>
        public bool Buyable;
        /// <summary>可负担 = 未锁 且 游戏自己判定买得起（Calculator.CanPlayerAffordItem，整枚 Cry 逐槽比较）。
        /// 单槽比较会高估；方法取不到/抛异常时降级为「该槽够钱」。BuyItem 不检查 locked，所以这里必须先挡 locked。</summary>
        public bool Afford;
            public bool InGoal;
            public bool TargetEligible;         // 属于面板目标口径（只有它进清空进度的分母）
            public bool Repeatable;             // 生成器：可反复购买
            public int RepeatLeft;              // 生成器剩余可买次数（快照值，单个推演内最多 RepeatBudgetCap）
            public double SuccMaxNeed;          // 以后置身份被要求拥有的最大件数（其出边 need 的最大值）
        // 条目自带的产量效果：买下它之后，EffIds[i] 这个条目的产量 ×(1+EffProd[i])。
        // 活动里的「升级」节点就是靠这个给生成器加成（例如 capelobo：uncanny ×10）。
        public string[] EffIds = EmptyStrings;
        public double[] EffProd = EmptyDoubles;
            public double PaybackLog = double.PositiveInfinity;  // 回本时间 log10(秒) = costLog - UnitIncomeLog

            // ---- 全树快照 + 前置解锁（闭包）----
            public double Owned;                    // 实时 BigOwned（快照值）
            public bool Reachable;                  // 属于「能靠购买解锁的闭包」：进分母、进推演
            public bool ExtOk = true;                // 所有非 SPECIAL 的外部前置当前都已满足
            public string ExtReason = "";            // 第一个未满足的外部前置 id（诊断用）
            public int[] PreIdx = EmptyInts;        // 购买型前置在 _nodes 里的下标
            public double[] PreNeed = EmptyDoubles; // 对应需要满足的件数
            public int Unmet;                       // 快照时「未满足的购买型前置」条数
        }

        /// <summary>
        /// 推演结果。Seconds == TimeCap 表示「不可估算」，但 Bought / Left 仍然带出「最远推到了第几步、还剩几项」，
        /// 上层据此把「推演不下去」与「只是很慢」区分开，并在两个分支都不可估算时走兜底购买。
        /// </summary>
        internal struct RolloutResult
        {
            public double Seconds;   // 清空全部剩余目标的秒数；TimeCap = 不可估算
            public int Bought;       // 本次推演买下的「目标节点」数（生成器购买不推进度，单独记在 GenBuys）
            public int Left;         // 推演结束时仍未清空的项数
            public int GenBuys;      // 本次推演买下的生成器（物品）次数
            public double Baseline;  // 回本收手的门槛：不买任何生成器、纯等收入买完目标的推演用时（秒）
            public bool Estimable { get { return Seconds < TimeCap; } }
        }

        /// <summary>
        /// 计划视界求解器（路线 A）的工作模式。
        /// </summary>
        internal enum PlanMode
        {
            /// <summary>旧路径：主模拟 / 恐龙 / 超越（无活动截止时间且基线不可估算）——保持现有窗口逻辑，零行为变化。</summary>
            Legacy = 0,
            /// <summary>可清空模式（A）：存在 T 使 P(T) ≤ T，取已验证可行的最小 T*（近似最优，非定理）。</summary>
            Clearable = 1,
            /// <summary>超时限模式（B）：活动剩余 H 内清不完，窗口取 H，候选比较键换成 Bought/Left（多清一项优先）。</summary>
            Deadline = 2,
        }

        /// <summary>
        /// 计划视界求解结果（纯值）。语义见 <see cref="SolvePlanHorizon"/>：
        ///   A 模式：Window = T*、Finish = P(T*)、AllowGen = 是否值得投资；
        ///   B 模式：Window = H、Finish = TimeCap、Bought/Left = 截至时限能清掉多少；
        ///   Legacy：调用方沿用旧窗口逻辑（本结构不参与）。
        /// </summary>
        internal struct PlanHorizon
        {
            public double Window;    // 视界（秒）：A = T*，B = H（Legacy = NaN）
            public double Finish;    // A：P(T*) 的完成秒数；B：TimeCap（不可估算）
            public PlanMode Mode;    // 模式
            public bool Feasible;    // A：找到可行 T；B：H 内不可行
            public bool AllowGen;    // false = 本 tick 采用「不投资」计划（不买纯收益型生成器）
            public int Probes;       // 求解器实际跑了几次 RolloutCore（性能诊断）
            public double Baseline;  // 不投资基线 B（纯目标计划的用时，秒）
            public int Bought;       // A/B：被采纳那次推演推进的目标数
            public int Left;         // A/B：被采纳那次推演结束时的剩余目标数
        }

        /// <summary>
        /// Rollout 需要的全部节点数据（纯值，不含任何游戏对象），这样推演核心可以脱离 Unity 离线自测。
        /// ScratchCost / BestIdx / BestLog 是复用的 scratch（Rollout 之间顺序执行，不重入）。
        /// </summary>
        internal sealed class RolloutModel
        {
            public int Count;
            public double[] CostLog = new double[0];     // 每节点当前花费（log10），Rollout 内部改写第 k 件
            public int[] SlotOf = new int[0];
            /// <summary>
            /// 每节点的「产出槽」——买下它之后钱加到哪里。
            ///
            /// 为什么不等于 SlotOf：成本币种与产出币种可以不同。数据实证 120 个生成器里
            /// 17 个是跨槽（cheese 6/8、rock 4/6、money 3/5），money 更是整条 a→b→e→f 转换链。
            /// 旧实现把产出记到成本槽（<c>income[SlotOf[i]]</c>），于是买一个「花 a 产 b」的
            /// 生成器，推演会把 b 的产能记到 a 头上 —— 转换链在模型里根本走不通。
            /// 长度不足时回退到 SlotOf（非活动场景行为不变）。
            /// </summary>
            public int[] IncomeSlotOf = new int[0];
            public double[] MultLog = new double[0];     // log10(multiplier)
            public double[] UnitIncome = new double[0];  // 每买 1 件增加的每秒收入（log10）
            // 每槽「实测收入增长率」：log10(收入)/秒。挂机时收入本身在涨（活动里 10 分钟能涨两个数量级），
            // 推演若只按当前收入线性累加，会把 ETA 算成几万年，也会让「买物品提速」看起来毫无价值。
            public readonly double[] IncomeGrowth = new double[4];
            // 可等待的时间跨度：活动场景 = 活动剩余时间；非活动 = +inf（用绝对上限兜底）。
            // 用它代替「固定 1e18 秒」判死：活动里 1e14 秒是真实需要，而「超过活动结束」才是真正的来不及。
            public double Horizon = double.PositiveInfinity;
            // 购买型产量效果：买 i 之后，EffTarget[e] 的产量乘 10^EffBoostLog[e]
            public int[] EffStart = new int[0];
            public int[] EffTarget = new int[0];
            public double[] EffBoostLog = new double[0];
            public int[][] SlotNodes = new int[][] { new int[0], new int[0], new int[0], new int[0] };
            public double[] ScratchCost = new double[0];
            public int[] RepeatInit = new int[0];        // 每节点可反复购买次数（生成器 = MaxGeneratorBuys，其余 0）
            public int[] Repeat = new int[0];            // 推演内剩余次数（scratch，每次 Rollout 从 RepeatInit 重置）
            /// <summary>
            /// 跨槽生成器（成本币种 ≠ 产出币种）。长度为 0 = 没有这种节点，相关逻辑全部不参与。
            ///
            /// 推演内部的「回本窗口」门槛用的是 <c>cost[i] − unit[i]</c>，
            /// 对跨槽生成器同样是伪值（A 币成本 − B 币收入），会把它们误筛掉。
            /// 数据实证：cheese 6/8、rock 4/6、money 3/5 的生成器都是跨槽 ——
            /// 被筛掉这些活动的「目标币种」就断了唯一产能。
            /// </summary>
            public bool[] GenExempt = new bool[0];
            // 基准推演（不买生成器）用的 scratch 副本：算「剩余待完成总时长」时不能污染调用方传进来的数组
            public readonly double[] BaseBanks = new double[4];
            public readonly double[] BaseIncome = new double[4];
            public bool[] BaseRemain = new bool[0];
            // 计划视界求解器（SolvePlanHorizon）的 probe scratch：每次 probe 从这里拷一份，顺序执行、不重入。
            // 复用而不是每次 new，是为了让「一次求解 10+ 次 probe」在活动规模下仍然只有微秒级分配。
            public readonly double[] ProbeBanks = new double[4];
            public readonly double[] ProbeIncome = new double[4];
            public bool[] ProbeRemain = new bool[0];

            // ---- 前置解锁模型 ----
            // HasReq=false（没有任何前置）时下面这些字段全部不参与，推演与改动前逐位一致。
            public bool HasReq;
            public int[] SuccStart = new int[0];       // CSR：n+1
            public int[] SuccNode = new int[0];        // 后继节点下标
            public double[] SuccNeed = new double[0];  // 该后继要求本节点拥有的件数
            public int[] UnmetInit = new int[0];       // 每节点初始「未满足的购买型前置」条数
            public double[] HaveInit = new double[0];  // 每条边初始已满足的件数（快照 owned）
            public bool[] ExtOk = new bool[0];         // 每节点外部前置是否已满足
            // scratch（每次 Rollout 从 Init 重置）
            public int[] Unmet = new int[0];
            public double[] Have = new double[0];

            public void EnsureBaselineScratch(int n)
            {
                if (BaseRemain.Length < n) BaseRemain = new bool[n];
            }
            public void EnsureProbeScratch(int n)
            {
                if (ProbeRemain.Length < n) ProbeRemain = new bool[n];
            }
            public readonly int[] BestIdx = new int[4];
            public readonly double[] BestLog = new double[4];

            /// <summary>
            /// 并行候选推演用：给一个 worker 一份独立的 scratch（只共享只读的模型数组）。
            /// 多个 worker 同时推演不同候选时，ScratchCost / Repeat / Unmet / Have / Probe* / BestIdx 等必须互不干扰。
            /// </summary>
            internal RolloutModel CloneScratchForWorker()
            {
                var c = new RolloutModel();
                c.Count = Count;
                c.CostLog = CostLog;
                c.SlotOf = SlotOf;
                c.IncomeSlotOf = IncomeSlotOf;
                c.MultLog = MultLog;
                c.UnitIncome = UnitIncome;
                for (int s = 0; s < 4; s++) c.IncomeGrowth[s] = IncomeGrowth[s];
                c.Horizon = Horizon;
                c.EffStart = EffStart;
                c.EffTarget = EffTarget;
                c.EffBoostLog = EffBoostLog;
                c.SlotNodes = SlotNodes;
                c.RepeatInit = RepeatInit;
                c.GenExempt = GenExempt;
                c.HasReq = HasReq;
                c.SuccStart = SuccStart;
                c.SuccNode = SuccNode;
                c.SuccNeed = SuccNeed;
                c.UnmetInit = UnmetInit;
                c.HaveInit = HaveInit;
                c.ExtOk = ExtOk;
                int n = Count;
                c.ScratchCost = new double[n];
                c.Repeat = new int[n];
                c.Unmet = new int[n];
                c.Have = new double[SuccNode == null ? 0 : SuccNode.Length];
                c.BaseRemain = new bool[n];
                c.ProbeRemain = new bool[n];
                return c;
            }
        }

        private readonly ManualLogSource _log;
        public AutoEventPush(ManualLogSource log) { _log = log; }

        // ---- 由 Plugin 灌入的开关与上下文 ----
        public bool Enabled;
        public bool DryRun;
        /// <summary>自动点击的**配置**速率（次/秒）。只用于诊断显示，不参与收入计算（见 <see cref="ClickRate"/>）。</summary>
        public double ClicksPerSecond;
        /// <summary>
        /// 自动点击的**实际**速率（次/秒）：Plugin 每秒统计一次「成功入账的点击数」，
        /// 点击器停止时为 0。推图模型的点击收入只认这个值。
        ///
        /// ★ 为什么不能用配置速率：活动里一次点击 ≈ 该槽每秒产量的 5%
        ///   （out_GameController.CalTap*Value 内 left += CalculateAddedIncome(1.0)×0.05），
        ///   即点击收入/产量收入 = 0.05 × 每秒点击数 / 适用币种数。
        ///   rock 活动 50 次/秒、3 个币种 → 比值 0.833；自动点击停着时若仍按配置速率加，
        ///   每槽收入就被系统性高估 1.833 倍（真机表现就是「模型比实测高约 1.83 倍」）。
        /// </summary>
        public double ClickRate;
        public string SimType = "";
        public bool AutoBuyUpgradeOn;

        /// <summary>
        /// 点击**实测**入账的币槽（由 Plugin 每次点击后用 bank 前后差值确认）。
        /// 逗号分隔的槽位字母（如 "a,b"），空串 = 未知。
        ///
        /// ★ 为什么不能靠 <c>CalTap*Value</c> 判断：活动场景里游戏仍会为 b/e/f 槽
        ///   返回非零的「理论点击值」（内部按 ChangeEffect 算，不检查该槽是不是活动币），
        ///   但实际点击**并不会**把结果写进那些槽。若采信它，就会给 e 槽凭空加一份
        ///   每秒收入 —— 真机表现（2026-11-15 rock 活动）：`income e(sci)=1.7`（50/秒）
        ///   而 e bank 连续 80 秒完全冻结，模型据此误判 e 系「几分钟就能买完」。
        /// </summary>
        public string TapGainSlots = "";

        // ---- 透出给 status 的读数 ----
        public string State = "";
        public string Plan = "";
        public string Eta = "";
        public int Bought;
        public int Total;
        public string SimLeft = "";
        public bool InSim;
        public double EtaSeconds = double.PositiveInfinity;

        // ---- 快照（每次决策重建）----
        private readonly List<Node> _nodeList = new List<Node>();
        private Node[] _nodes = new Node[0];
        private readonly double[] _banks = new double[4];
        private readonly double[] _income = new double[4];
        private bool[] _remain = new bool[0];
        private bool[] _buyable = new bool[0];   // 此刻真能买的 goal（兜底挑选只认这个）
        private int _goalCount;
        private int _lockedExcluded;   // 闭包外的目标数（被外部前置/等级/商店挡住，不计入分母）
        public int EventPushLocked;    // == _lockedExcluded，透出给 status（JSON 键 eventPushLocked）
        private readonly Dictionary<string, int> _lockedReasons = new Dictionary<string, int>();
        private readonly List<string> _lockedReasonOrder = new List<string>();
        private int _preEdgeCount;     // 购买型前置边数（诊断）
        private int _extBlockedCount;
        /// <summary>
        /// 因「成本含外部货币（付费币）」而被从目标里剔除的节点数。
        /// 数据实证：money 的 darwinium_cube 要 1 个达尔文币（付费货币），
        /// 活动内产不出 → 自动购买会花掉玩家的付费货币，所以整类剔除。
        /// </summary>
        private int _unmetGoalCount;   // 前置还没满足的目标数（诊断）
        private readonly System.Diagnostics.Stopwatch _budgetSw = new System.Diagnostics.Stopwatch();
        private readonly System.Diagnostics.Stopwatch _snapSw = new System.Diagnostics.Stopwatch();
        private double _snapMs;      // 诊断用：快照构建耗时（ms）
        private double _snapEnumMs;  // 诊断用：快照·遍历条目耗时
        private double _snapReqMs;   // 诊断用：快照·前置图/闭包耗时
        private double _snapModelMs; // 诊断用：快照·构建推演模型耗时
        private double _waitMs;      // 诊断用：等分支推演耗时（ms）
        private double _candMs;      // 诊断用：全部候选推演耗时（ms）
        private double _lastStepMs;    // 上一轮 Step 的总耗时（诊断）
        private bool _overBudget;      // 上一轮是否因超预算放弃推演

        /// <summary>
        /// 把模型当前认为的「每槽每秒收入」（log10）拷出来，供 debugIncomeCheck 与实测增速对照。
        /// 只读：调用方拿到副本，改它不会影响推演。
        /// </summary>
        public double[] ModelIncomeLogs()
        {
            var r = new double[4];
            Array.Copy(_income, r, 4);
            return r;
        }
        /// <summary>单次 Rollout 耗时的指数移动平均（毫秒）：用于把候选数自适应压到 120ms 预算内。</summary>
        private double _rolloutMsEma;

        /// <summary>本轮生成器候选上限（由 AdaptiveCandidateCap 每轮算出，替代写死的 MaxGeneratorCandidates）。</summary>
        private int _genCandidateCap = MaxGeneratorCandidates;

        // ---- 前置图（每次快照重建）----
        private readonly Dictionary<string, double> _ownedById = new Dictionary<string, double>();
        private readonly Dictionary<string, int> _nodeIndexById = new Dictionary<string, int>();
        private readonly Dictionary<string, ReqDef[]> _reqCache = new Dictionary<string, ReqDef[]>();
        private readonly List<int> _edgeFrom = new List<int>();
        private readonly List<int> _edgeTo = new List<int>();
        private readonly List<double> _edgeNeed = new List<double>();
        private readonly List<double> _edgeHave = new List<double>();
        private FieldInfo _fReqField;          // ItemInfo.required
        private Type _reqElemType;             // Req
        private FieldInfo _fReqId, _fReqNeed, _fReqType;
        private int[] _preCntTmp, _preCurTmp, _succCurTmp;
        private bool[] _closureReach = new bool[0];
        private int[] _closureQueue = new int[0];
        private bool[] _ownedNowTmp = new bool[0];
        private bool[] _tgtEligTmp = new bool[0];

        private sealed class ReqDef
        {
            public string Id = "";
            public double Need;
            public string Kind = "NORM";   // NONE / NORM / THICK / SPECIAL
        }

        private static readonly ReqDef[] EmptyReqs = new ReqDef[0];
        private object _calc;
        private RolloutModel _model = new RolloutModel();

        // ---- Rollout 复用的 scratch（避免每次推演分配）----
        private readonly double[] _banksScratch = new double[4];
        private readonly double[] _incomeScratch = new double[4];
        private bool[] _remainScratch = new bool[0];

        // ---- 候选缓冲 ----
        private readonly List<int> _candIdx = new List<int>();
        private readonly List<double> _candTime = new List<double>();
        private readonly List<int> _candOrder = new List<int>();
        /// <summary>生成器候选里哪些是开门型（S3 起：开门型排最前、其余按回本升序）。</summary>
        private readonly List<bool> _genCandGate = new List<bool>();
        /// <summary>本 tick 是否走「统一目标 + 候选完整化」口径（决定候选上限与排序）。</summary>
        private bool _unifiedCandidates;

        // ---- 生成器（物品）----
        private int _genCount;                 // 快照里的生成器条数（诊断用）
        private double _genWindowSeconds = double.NaN;  // 本轮回本收手门槛：统一目标下 = T*，旧路径 = 基线/剩余
        // ---- 统一时间目标（路线 A）----
        /// <summary>本轮计划视界求解结果。Mode=Legacy 表示本 tick 走旧路径（主模拟/恐龙/超越/求解退化）。</summary>
        private PlanHorizon _plan;
        /// <summary>本轮视界求解耗时（ms）：从候选预算里扣掉它，避免「计划 + 候选」双花 120ms。</summary>
        private double _planMs;
        /// <summary>热启动：上一 tick 的 T*（NaN = 冷启动）。活动每 0.5 秒决策一次，视界变化慢，热启动是常态。</summary>
        private double _lastPlanWindow = double.NaN;
        /// <summary>计划视界日志节流：模式或视界变化 ≥2% 且距上次 ≥10 秒才打一条，别把日志刷满。</summary>
        private double _planLoggedAt = double.NegativeInfinity;
        private double _planLoggedWindow = double.NaN;
        private PlanMode _planLoggedMode = PlanMode.Legacy;
        /// <summary>视界求解最多占决策预算的比例（与 AdaptiveCandidateCap 的 0.65 候选预算同源：0.25 + 0.65 ≈ 0.9）。</summary>
        private const double PlanBudgetRatio = 0.25;
        /// <summary>视界求解探针数硬上限（1 次基线 + 1 次截止可行性 + ≤12 次二分）。</summary>
        private const int PlanMaxProbesHard = 14;
        private const int PlanMinProbes = 3;
        // ---- 实测收入增长率（log10(收入)/秒）----
        // 挂机时收入不是常数：买生成器、拿强化都会让它持续上涨。推演要按这个复利外推，
        // 否则「先花钱买物品提产量」这件明显更快的事在模型里永远算不出收益。
        // ---- 决策追踪（只读审计用）----

        // ---- ETA 单一出口：单调承诺 + 5 秒发布 ----
        // 需求：时间预测不该「变来变去、时快时慢」。原先 ETA 有四层口径（最优买分支 / 不买分支 /
        // 实测速率 / 下一目标×剩余）各自兜底，每轮可能落在不同层，于是数字在层与层之间阶跃。
        // 现在「选层」只发生在 PickEta() 一处，选出来的值再经 CommitEta() 收敛成「对外承诺」：
        // 承诺用「完成时刻」表达（realtime 秒），一旦立下只允许前移，所以对外剩余秒数只能随真实
        // 时间单调下降；对外字段（Eta / EtaSeconds）每 EtaPublishSeconds 才刷新一次。
        private const float EtaPublishSeconds = 5f;        // 对外 Eta / EtaSeconds 的刷新间隔（秒）
        private const double EtaDeadlineSlack = 0.5;       // 小于 0.5 秒的「更早完成」当作没变化
        private const double EtaUpperBoundFactor = 3.0;    // 实测外推最多可超过推演乐观上界的倍数
        private const double EtaStaleGraceSeconds = 120.0; // 承诺完成时刻过期后的宽限（秒）
        private const float EtaRateWindowSeconds = 1800f;  // 实测速率只看最近 30 分钟的清空记录
        private double _etaDeadline = double.PositiveInfinity;  // 已对外承诺的完成时刻（realtime 秒）
        private float _etaDeadlineAt;                      // 立下承诺的时刻（realtime 秒）
        private int _etaGoalCountAt;                       // 立下承诺时的剩余项数
        private int _etaTotalAt = -1;                      // 立下承诺时的分母（变了说明换了场景/节点集）
        private float _etaPublishAt;                       // 上次对外发布的时刻（realtime 秒）
        private double _etaPublished = double.NaN;         // 上次对外发布的剩余秒数
        private string _etaText = "";                      // 上次对外发布的文案（即 Eta 字段的内容）
        private double _etaNearShown = double.NaN;         // 上次发布时「场上」用的秒数（计划行同源）
        /// <summary>
        /// 「场上 N 项」这一段的完成时刻（realtime 绝对秒）。与总时长同一套单调承诺：
        /// 只接受更早的时刻，抖动出来的更大值原样丢弃。
        /// 之前这一段直接发布每轮重算的裸值，表现为 0→19→2→32→11→17 秒来回跳（真机实测），
        /// 正是用户说的「倒计时变来变去、时快时慢」。
        /// </summary>
        private double _etaNearDeadline = double.PositiveInfinity;
        private string _etaSource = "未估算";               // 本轮 ETA 最终取层的标注（诊断）

        private int _planNextGoal = -1;   // 计划行指向的下一个目标（用于与「场上」用时对齐）
        private bool _trace;
        private readonly List<string> _traceLines = new List<string>();

        private readonly List<float> _clearAt = new List<float>();   // 每清掉一个目标的时刻（realtime）
        private readonly List<double> _growT = new List<double>();
        private readonly List<double[]> _growY = new List<double[]>();
        private readonly double[] _incomeGrowth = new double[4];
        // 点击收益与产量收益的比值（log10）：买物品会同时抬高产量与点击值
        // （活动里点击值 = f(CalculateEnhancementEffect)），而 incomeIncreaseFromPurchase 只覆盖产量，
        // 所以「买一件的真实边际收益」= 产量增量 ×(1 + 点击占比)。这个比值每轮快照重算。
        private readonly double[] _prodIncomeLog = new double[4];
        private readonly double[] _incomeBoostLog = new double[4];
        private readonly double[] _growthSeen = new double[4];      // 最近一次真实观测到的增长率
        private readonly double[] _growthSeenAt = new double[4];    // 观测时刻（用于淡出）
        private const float GrowHoldSeconds = 300f;                 // 观测值最多淡出 5 分钟
        private double _growSampleAt = -1.0;
        private const float GrowSampleSeconds = 2f;     // 采样间隔
        private const float GrowWindowSeconds = 180f;   // 只用最近 3 分钟的数据拟合
        private const double GrowMaxPerSec = 0.02;      // 上限：每秒最多涨 10^0.02（约 4.7%）
        private const int GrowMinSamples = 6;

        private double _simLeftSeconds = double.NaN;    // 活动剩余秒数（非活动场景/取不到时无效）
        private bool _simLeftValid;                     // _simLeftSeconds 是否可信
        private bool _buyCallbackWarned;                // 回调异常但已成交只提示一次，避免刷屏
        private int _decisionTargetCount;      // 本轮决策里的目标候选数
        private int _decisionGenCount;         // 本轮决策里的生成器候选数
        private readonly List<int> _genCandIdx = new List<int>();
        private readonly List<double> _genCandPayback = new List<double>();
        private readonly Dictionary<string, float> _itemLogAt = new Dictionary<string, float>();
        public int ItemBuys;                   // 本次开启以来买下的物品次数（诊断/日志计数）

        private float _decisionTimer;
        private float _buyLogTimer = BuyLogSeconds;
        private float _warnTimer = WarnLogSeconds;
        private double _runSeconds;
        private bool _completeLogged;

        // 上一轮决策（供日志与诊断复用）
        private int _decisionIndex = -1;
        private double _decisionWait = double.PositiveInfinity;
        private double _decisionBest = double.PositiveInfinity;

        private int _decisionWaitBought;
        private int _decisionWaitLeft;
        private int _decisionBestLeft;
        private int _decisionBestBought;  // 本轮最优买分支（超时限模式）清掉的目标数
        private bool _decisionFallback;   // 本轮是否走了「两分支都不可估算」的兜底购买
        private bool _lastBuyWasGenerator;   // 刚结束的这次 Decide 是否成功买下生成器（同一 tick 批量连续买的判据）

        // ==================================================================
        // 主循环（Unity 主线程，由 Plugin.Update 调用）
        // ==================================================================
        public void Tick(float dt)
        {
            string gateReason;
            if (AutomationGate.Blocked(out gateReason)) return;   // 重启/转场期间谁都不许动游戏
            if (!Enabled)
            {
                State = "已关闭";
                return;
            }

            if (_buyLogTimer < BuyLogSeconds) _buyLogTimer += dt;
            if (_warnTimer < WarnLogSeconds) _warnTimer += dt;
            _runSeconds += dt;

            _decisionTimer += dt;
            if (_decisionTimer < DecisionIntervalSeconds) return;
            _decisionTimer = 0f;

            Step();
        }

        // 手动跑一轮决策（runFunction autoEventPush / setFunction 打开时立即生效）
        public void RunOnce()
        {
            _decisionTimer = 0f;
            if (Enabled)
            {
                Step();
                return;
            }

            // 开关关闭时只做一次只读推演（填 Plan/Eta 供调试），绝不购买。
            // InSim 只表示「当前在活动场景」：LteServer 在主模拟下也有倒计时，不能拿来判是不是活动。
            InSim = IsEventSim();
            RefreshSimLeft();
            State = "已关闭";
            if (!BuildSnapshot())
            {
                Plan = "读不到 ItemInfo / Calculator，等待场景就绪";
                ResetEta("", double.PositiveInfinity);
                return;
            }
            Bought = Total - _goalCount;
            if (Total > 0 && _goalCount > 0) Decide(false);
            else { ResetEta("", double.PositiveInfinity); Plan = "当前模拟无可买节点"; }
        }

        private void Step()
        {
            _overBudget = false;
            _budgetSw.Restart();
            try { StepCore(); }
            finally { _budgetSw.Stop(); _lastStepMs = _budgetSw.Elapsed.TotalMilliseconds; }
        }

        /// <summary>
        /// 清空 ETA 的对外承诺并给出「本轮无可用估计」的对外值。
        /// 场景就绪失败 / 无可买节点 / 已清空这几种终态都走这里，
        /// 免得上一场留下的完成时刻被下一场沿用（那会让倒计时凭空跳一大步）。
        /// </summary>
        private void ResetEta(string text, double seconds)
        {
            try
            {
                _etaDeadline = double.PositiveInfinity;
                _etaDeadlineAt = 0f;
                _etaGoalCountAt = 0;
                _etaTotalAt = -1;
                _etaPublishAt = 0f;
                _etaPublished = seconds;
                _etaNearShown = double.NaN;
                _etaNearDeadline = double.PositiveInfinity;
                _etaSource = "未估算";
                _etaText = text ?? "";
                Eta = _etaText;
                EtaSeconds = seconds;
            }
            catch { }
        }

        private void StepCore()
        {
            InSim = IsEventSim();
            RefreshSimLeft();

            bool snapOk = BuildSnapshot();
            if (!snapOk)
            {
                State = "当前模拟无可买节点";
                Plan = "读不到 ItemInfo / Calculator，等待场景就绪";
                ResetEta("", double.PositiveInfinity);
                Bought = 0;
                Total = 0;
                return;
            }

            Bought = Total - _goalCount;
            UpdateIncomeGrowth();

            // 口径：通用（活动优先）——主模拟 / 恐龙 / 超越与活动共用同一套规划器，
            // InSim 只用来给「活动剩余时间」写文案，绝不当出手门禁。
            if (Total <= 0)
            {
                State = "当前模拟无可买节点";
                Plan = "当前模拟没有可买的研究节点";
                ResetEta("", double.PositiveInfinity);
                return;
            }

            if (_goalCount == 0)
            {
                State = "已完成";
                Plan = "全部节点已清空";
                ResetEta(FormatDuration(0), 0);
                if (!_completeLogged)
                {
                    _completeLogged = true;
                    Log("活动推图 → 全部节点已清空（用时 " + FormatDuration(_runSeconds) + "，共 " + Total + " 项）");
                }
                return;
            }

            _completeLogged = false;
            State = "运行中";

            if (AutoBuyUpgradeOn && _warnTimer >= WarnLogSeconds)
            {
                _warnTimer = 0f;
                Log("活动推图 → 建议关闭自动购买·进化技术以免抢购（本插件不改你的设置）");
            }

            // 同一 tick 内批量购买生成器：本次决策买下的是生产器时，立刻重建快照再决策一次；
            // 若下一决策仍然是「买生产器」就接着买（最多 8 个 / 90 ms），不用每买一个都等下一拍 0.5 秒。
            int batchBuys = 0;
            while (true)
            {
                Decide(true);
                if (!_lastBuyWasGenerator) break;
                batchBuys++;
                if (batchBuys >= MaxGeneratorBatchPerTick) break;
                if (_budgetSw.Elapsed.TotalMilliseconds >= GeneratorBatchBudgetMs) break;
                InSim = IsEventSim();
                RefreshSimLeft();
                if (!BuildSnapshot()) break;
                Bought = Total - _goalCount;
                UpdateIncomeGrowth();
                if (Total <= 0 || _goalCount == 0) break;
            }
        }

    }
}
