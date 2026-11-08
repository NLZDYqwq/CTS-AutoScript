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
    internal sealed class AutoEventPush
    {
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        private const int RolloutMaxSteps = 4000;
        // 生成器给推演追加的步数额度上限（= 抬高前的 RolloutMaxSteps，保持生成器侧的历史口径）：
        // 只把「目标步数」放宽到 RolloutMaxSteps，避免预算被生成器购买吃光导致单 tick 卡死。
        private const int GenStepCap = 400;
        // 单次决策的耗时预算（毫秒）：超了就放弃本轮推演走「等」分支，绝不卡住游戏主线程
        private const double DecisionBudgetMs = 120.0;
        /// <summary>总时长为「无法估算」时，生成器回本门槛退回的默认窗口（秒）。</summary>
        private const double DefaultGenWindowSeconds = 600.0;
        private static readonly int[] EmptyInts = new int[0];
        private static readonly double[] EmptyDoubles = new double[0];
        private const float DecisionIntervalSeconds = 0.5f;
        private const float BuyLogSeconds = 5f;
        private const float WarnLogSeconds = 600f;   // 抢购提醒每 10 分钟最多一条，别把日志刷满
        private const int MaxCandidateRollouts = 24;
        private const int MaxBuysPerTick = 1;
        private const int MaxGeneratorBuys = 50;          // 每个生成器（物品）单次推演最多买 50 次
        internal const int RepeatBudgetCap = 256;          // 为了喂够「前置需要 N 件」而放宽的重复购买上限
        private const int MaxGeneratorCandidates = 24;    // 决策时最多评估 24 个生成器（按回本时间升序取）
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
        /// Rollout 需要的全部节点数据（纯值，不含任何游戏对象），这样推演核心可以脱离 Unity 离线自测。
        /// ScratchCost / BestIdx / BestLog 是复用的 scratch（Rollout 之间顺序执行，不重入）。
        /// </summary>
        internal sealed class RolloutModel
        {
            public int Count;
            public double[] CostLog = new double[0];     // 每节点当前花费（log10），Rollout 内部改写第 k 件
            public int[] SlotOf = new int[0];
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
            // 基准推演（不买生成器）用的 scratch 副本：算「剩余待完成总时长」时不能污染调用方传进来的数组
            public readonly double[] BaseBanks = new double[4];
            public readonly double[] BaseIncome = new double[4];
            public bool[] BaseRemain = new bool[0];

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
            public readonly int[] BestIdx = new int[4];
            public readonly double[] BestLog = new double[4];
        }

        private readonly ManualLogSource _log;
        public AutoEventPush(ManualLogSource log) { _log = log; }

        // ---- 由 Plugin 灌入的开关与上下文 ----
        public bool Enabled;
        public bool DryRun;
        public double ClicksPerSecond;
        public string SimType = "";
        public bool AutoBuyUpgradeOn;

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
        private int _extBlockedCount;  // 外部前置未满足的节点数（诊断）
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

        // ---- 生成器（物品）----
        private int _genCount;                 // 快照里的生成器条数（诊断用）
        private double _genWindowSeconds = double.NaN;  // 本轮回本收手门槛：剩余待完成总时长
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
        private bool _decisionFallback;   // 本轮是否走了「两分支都不可估算」的兜底购买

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

            Decide(true);
        }

        // ==================================================================
        // 决策：前瞻启发式
        // ==================================================================
        /// <summary>本轮决策是否已经超过耗时预算（只有 Step/Diagnose 正在计时时才生效）。</summary>
        private bool OverBudget()
        {
            return _budgetSw.IsRunning && _budgetSw.Elapsed.TotalMilliseconds > DecisionBudgetMs;
        }

        private void Decide(bool allowBuy)
        {
            _overBudget = false;   // 上一轮（冷启动快照那轮）留下的标记不能带进本轮，否则会一直判「超预算」而不买
            _decisionIndex = -1;
            _decisionBest = double.PositiveInfinity;
            _decisionWait = double.PositiveInfinity;
            _decisionBestLeft = 0;
            _decisionFallback = false;

            System.Diagnostics.Stopwatch phaseSw = System.Diagnostics.Stopwatch.StartNew();
            RolloutResult wait = RolloutCurrent();
            phaseSw.Stop();
            _waitMs = phaseSw.Elapsed.TotalMilliseconds;
            _decisionWait = wait.Seconds;
            _decisionWaitBought = wait.Bought;
            _decisionWaitLeft = wait.Left;
            // 回本收手门槛：本轮所有候选共用同一个「剩余待完成总时长」
            // = 基准推演（一件生成器都不买、纯等收入买完目标）的用时。
            _genWindowSeconds = wait.Baseline;
            if (double.IsNaN(_genWindowSeconds)) _genWindowSeconds = wait.Seconds;
            // 推演自己都算不出总时长（主模拟里还有等级门、活动里也可能超出 TimeCap）时，
            // 门槛会用 TimeCap，结果任何回本多久的生成器都合格、一路只买生成器不推目标。
            // 这时退回一个有限的默认窗口（10 分钟回本以内才值得先投资）。
            if (double.IsNaN(_genWindowSeconds) || double.IsInfinity(_genWindowSeconds) || _genWindowSeconds >= TimeCap)
                _genWindowSeconds = DefaultGenWindowSeconds;

            // 连「什么都不买」这一支都超预算了，就没有必要再逐个候选推演下去
            if (OverBudget()) _overBudget = true;

            // 候选 = 属于 goal（已锁节点在快照里就被剔除）&& 现在够钱买
            _candIdx.Clear();
            _candTime.Clear();
            int n = _nodes.Length;
            for (int i = 0; i < n; i++)
            {
                Node node = _nodes[i];
                if (node.Locked || !node.InGoal) continue;
                if (!node.Afford) continue;   // 游戏口径（整枚 Cry 逐槽），单槽比较会高估
                _candIdx.Add(i);
            }

            // 候选过多时按「到达时间」保留最早的若干个，保证单 tick 规划耗时可控
            if (_candIdx.Count > MaxCandidateRollouts)
            {
                _candTime.Clear();
                for (int k = 0; k < _candIdx.Count; k++)
                {
                    int i = _candIdx[k];
                    Node node = _nodes[i];
                    _candTime.Add(TimeToReach(_banks[node.SlotIdx], _income[node.SlotIdx], node.CostLog));
                }
                _candOrder.Clear();
                for (int k = 0; k < _candIdx.Count; k++) _candOrder.Add(k);
                _candOrder.Sort((x, y) => _candTime[x].CompareTo(_candTime[y]));
                int[] keep = new int[MaxCandidateRollouts];
                for (int k = 0; k < MaxCandidateRollouts; k++) keep[k] = _candIdx[_candOrder[k]];
                _candIdx.Clear();
                _candIdx.AddRange(keep);
            }

            // 目标候选排在前面，生成器（物品）候选追加在后面：两类的推演结果在同一个循环里比较
            _decisionTargetCount = _candIdx.Count;
            AppendGeneratorCandidates(_genWindowSeconds);

            phaseSw.Restart();
            for (int k = 0; k < _candIdx.Count; k++)
            {
                // 耗时保护：单个 Step 超过 DecisionBudgetMs 就立刻放弃本轮推演，绝不卡住游戏主线程
                if (OverBudget()) { _overBudget = true; break; }
                int i = _candIdx[k];
                RolloutResult r = RolloutAfterBuy(i);
                if (_trace)
                {
                    Node cn = _nodes[i];
                    _traceLines.Add("  候选 " + i + " " + cn.Id + " inGoal=" + (cn.InGoal ? "1" : "0") +
                                    " 预测=" + FormatDuration(r.Seconds) + " 剩=" + r.Left +
                                    " 回本=" + FormatPayback(cn.PaybackLog) + "s");
                }
                if (r.Seconds < _decisionBest)
                {
                    _decisionBest = r.Seconds;
                    _decisionBestLeft = r.Left;
                    _decisionIndex = i;
                }
            }

            phaseSw.Stop();
            _candMs = phaseSw.Elapsed.TotalMilliseconds;

            // ============ ETA：单一出口（选层 + 单调承诺 + 5 秒发布）============
            // 这里以前是「四层口径彼此不同的兜底」：最优买分支 → 不买分支 → 实测速率 →
            // 下一目标×剩余。每轮决策可能落在不同层，于是同一个倒计时一会儿 3 分钟、
            // 一会儿 7 小时，看上去「时快时慢」。现在「选层」只发生在 PickEta() 一处，
            // 结果再交给 CommitEta() 收敛成对外承诺（只许前移、每 5 秒发布一次）。
            double etaSource;
            string etaOrigin;
            bool overHorizon;
            PickEta(out etaSource, out etaOrigin, out overHorizon);

            // 【只对已解锁的目标算用时】未解锁节点的 cost 是 baseCost × CalculateEnhancementMult()，
            // 而 enhanceMult 会随进度膨胀到 1e40 量级，把它们算进去会得出「53 年 / 57.7 年」这种明显错误。
            // 远端节点的价格此刻没有决策意义：它们是逐级解锁、逐级购买的，价格到那时才确定。
            double nearEta; int nearCount, farCount;
            ComputeNearTermEta(out nearEta, out nearCount, out farCount);

            bool nearValid = !double.IsNaN(nearEta) && !double.IsPositiveInfinity(nearEta) && nearEta > 0;

            // 内部每轮都算，对外按 EtaPublishSeconds 的节奏发布；Eta / EtaSeconds 只在这里被改写。
            CommitEta(etaSource, etaOrigin, overHorizon, nearEta, nearValid, nearCount, farCount);

            // 「场上」与计划行必须同源：两者都用上次发布时的值，避免计划写 1 分 8 秒、
            // 卡片却显示 1 分 15 秒（旧实现每次各调一次 SmoothEta 就会这样）。
            double nearShown = _etaNearShown;

            if (_overBudget)
            {
                // 超预算：走「等」分支（不买），诊断里会记一行。宁可不买，也不能让主线程卡住。
                _decisionIndex = -1;
                _decisionBest = double.PositiveInfinity;
                Plan = "本轮推演超预算（>" + DecisionBudgetMs.ToString("0", CultureInfo.InvariantCulture) + " ms）已放弃，先等下一轮";
                return;
            }

            // 平局必须偏向「买」：升级节点不给收入，买它之后银行变少、后续节点到达更晚，
            // 于是「立刻买」与「等」两支推演常常算出**完全相同**的用时 —— 若要求「买」严格更优，
            // 这类够钱的升级就永远买不下去（真机现象：「已够钱，等推演给出更优解」一直挂着不买）。
            // 口径：买分支不劣于等分支（含平局）就买，买下本身就是进度，绝不劣于原地等。
            bool buyNow = _decisionIndex >= 0 && ShouldBuyNow(_decisionBest, _decisionWait);

            // 【已够钱就必须买】推演两支都不可估算时，比较没有意义（一边 1e18 一边 1.3e5 年），
            // 结果是「接下来该买的那个目标明明够钱，却一直等推演给出更优解」——真机里表现为
            // 计划挂着一句「已够钱，等推演给出更优解」，进度却一动不动。
            // 口径：够钱买一个目标 = 必然推进进度，直接买；只有推演能证明「等更优」时才不买。
            // 【够钱的目标无条件买】买一个够钱的目标就是推进进度本身，没有「亏」这回事；
            // 推演的两支在极端量级下经常都不可信（甚至算出「还需 0 秒」却判定不买）。
            // 之前这里带 (!waitEst || !bestEst) 条件，两支都能估算时反而不买，真机表现为
            // 「下一步计划写着买，却一直不动」。
            if (!buyNow)
            {
                int bestAffordable = -1;
                double cheapest = double.PositiveInfinity;
                for (int gi = 0; gi < n; gi++)
                {
                    Node g2 = _nodes[gi];
                    if (!g2.InGoal || g2.Locked || !g2.Afford) continue;
                    if (g2.Unmet > 0 || !g2.ExtOk) continue;
                    if (g2.CostLog < cheapest) { cheapest = g2.CostLog; bestAffordable = gi; }
                }
                if (bestAffordable >= 0)
                {
                    _decisionIndex = bestAffordable;
                    buyNow = true;
                }
            }

            // 【解锁死锁破除】推送里最要命的失败模式：剩下的目标全都「前置未满足」，
            // 而能满足前置的节点（尤其是活动生成器 lte_*_g_*）本身不是目标，
            // 于是 NextGoalByArrival 永远挑不到东西、推演两支都不可估算，最后什么都不买 —— 明明在等前置，
            // 却永远等不到。判据：如果某个「现在买得起」的候选能让至少一个目标的 unmet 归零，就必须买它。
            // 注意：候选推演结束后 _decisionIndex 往往还 >= 0（它记的是「评估过的最佳候选」），
            // 所以这里不能用 _decisionIndex < 0 当代价，否则补丁永远不执行。
            // 【物品要不要买】推演两支都不可估算时，「买物品提升产量是否缩短总时间」没法直接比较，
            // 退化成一个可判定的近似：物品的回本时间 vs 还能等多久（活动剩余时间）。
            // 只有回本比可等待期至少快 10 倍才买 —— 这就是「买它让整体更快」的保守判据；
            // 不是「只要买得起就买」，回本太久的物品依然会被跳过。
            // 物品的买/不买首先交给推演真比较（每个物品候选都会跑一次 RolloutAfterBuy，
            // _decisionBest 就是「买它之后的最短清空用时」）。只有当推演本身退化、
            // 给不出可比结果时，才退回下面这条启发式兜底。
            bool bestComparable = !(double.IsNaN(_decisionBest) || double.IsPositiveInfinity(_decisionBest)
                                    || _decisionBest >= TimeCap);
            if (!buyNow && _candIdx.Count > 0 && !bestComparable)
            {
                double horizon = (_simLeftValid && _simLeftSeconds > 0) ? _simLeftSeconds : double.NaN;
                bool behindSchedule = !wait.Estimable || double.IsNaN(wait.Seconds)
                                      || double.IsInfinity(wait.Seconds) || wait.Seconds > horizon;
                if (!double.IsNaN(horizon) && horizon > 10.0 && behindSchedule)
                {
                    double limitLog = Math.Log10(horizon) - 1.0;   // 至少快 10 倍
                    int pick = -1;
                    double pickPayback = double.PositiveInfinity;
                    for (int k = 0; k < _candIdx.Count; k++)
                    {
                        int gi = _candIdx[k];
                        Node g = _nodes[gi];
                        if (g.InGoal || g.Locked || !g.Afford || !g.Repeatable) continue;
                        if (double.IsNaN(g.PaybackLog) || double.IsInfinity(g.PaybackLog)) continue;
                        if (g.PaybackLog > limitLog) continue;      // 回本不够快，不值得

                        // 只买「还能解开某个目标」的物品。真机踩过的坑：所有目标都卡在前置上时，
                        // 它连续几小时买那些「前置需求早已满足」的物品——钱花了，一个门都没开。
                        // 「开门钥匙」那件（回本慢、被窗口排除）由 PickUnlockerCandidate 负责，不走这里。
                        int unlocks, finishes;
                        UnlockProgress(gi, n, out unlocks, out finishes);
                        if (unlocks <= 0) continue;

                        if (g.PaybackLog < pickPayback) { pickPayback = g.PaybackLog; pick = gi; }
                    }
                    if (pick >= 0)
                    {
                        _decisionIndex = pick;
                        _decisionBest = double.NaN;
                        _decisionFallback = true;
                        buyNow = true;
                    }
                }
            }

            if (!buyNow && _unmetGoalCount > 0)
            {
                int unlocker = PickUnlockerCandidate(n);
                if (unlocker >= 0)
                {
                    _decisionIndex = unlocker;
                    _decisionBest = double.NaN;      // 让它走「兜底/解锁」文案，而不是谎报最优用时
                    _decisionFallback = true;
                    buyNow = true;
                }
            }

            // 两个分支都不可估算（TimeCap）：推演退化，但绝不允许「什么都不买、永远等」的死状态。
            // 退化为「买当前最早到达、且现在够钱」的那个 goal（够钱就意味着买它必然推进进度）。
            if (!buyNow && !wait.Estimable && _decisionBest >= TimeCap)
            {
                int fb = PickFallbackBuyIndex(_banks, _income, _model.SlotOf, _model.CostLog, _buyable, n);
                if (fb >= 0)
                {
                    _decisionIndex = fb;
                    _decisionFallback = true;
                    buyNow = true;
                }
            }

            if (_trace)
            {
                _traceLines.Add("  等分支=" + FormatDuration(_decisionWait) + "（推进 " + _decisionWaitBought +
                                " 步/剩 " + _decisionWaitLeft + " 项）");
                _traceLines.Add("  => 选中=" + (_decisionIndex >= 0 ? _nodes[_decisionIndex].Id : "(不买)") +
                                " 买?=" + (buyNow ? "是" : "否") + " 兜底=" + (_decisionFallback ? "是" : "否"));
            }

            // 【5% 改善阈值】只在「买了确实明显更快」时才买物品。
            // 推演在极端量级下分辨力只有几秒（真机抓过 52:35 / 52:35 / 52:36 三个选项差 1 秒），
            // 拿这种噪声驱动购买会让钱在物品和目标之间反复摇摆。
            // 注意：必须放在「写死 Plan」之前 —— 之前放在其后，导致卡片写着「买物品」，
            // 实际每轮都被这里取消、一个都没买（真机现象：owned 99 一直不动）。
            if (buyNow && _decisionIndex >= 0 && !_nodes[_decisionIndex].InGoal && !_decisionFallback)
            {
                double baseWait = Math.Max(_decisionWait, 1e-9);
                // ★ 只有「两个分支都真的算得出用时」时，比值才有意义。
                //   两分支都撞 TimeCap 时 _decisionBest 与 _decisionWait 都是 1e18，比值恒等于 1.0，
                //   于是「买了没改善」这个判据必然成立、把购买全部取消 —— 真机表现为
                //   明明有回本 29 秒的解锁生成器可买，却永远「等待解锁」、整场活动原地踏步。
                //   算不出用时的时候宁可买（买至少能推进，等着一定不推进）。
                bool bestEstimable = !double.IsNaN(_decisionBest) && !double.IsPositiveInfinity(_decisionBest)
                                     && _decisionBest < TimeCap;
                bool waitEstimable = !double.IsNaN(_decisionWait) && !double.IsPositiveInfinity(_decisionWait)
                                     && _decisionWait < TimeCap;
                if (bestEstimable && waitEstimable && _decisionBest / baseWait > 0.95)
                {
                    buyNow = false;
                    _decisionIndex = -1;
                }
            }

            if (buyNow && _decisionIndex >= 0)
            {
                Node node = _nodes[_decisionIndex];
                if (node.InGoal)
                    Plan = (_decisionFallback ? "买它（兜底·推演不可估算）：" : "买它：") + node.Id + "(" + node.Name + ")";
                else
                    Plan = "买物品（回本 " + FormatPayback(node.PaybackLog) + " 秒）：" + node.Id + "(" + node.Name + ")";
            }
            else
            {
                _decisionIndex = -1;
                int next = NextGoalByArrival();
                _planNextGoal = next;
                if (next >= 0)
                {
                    Node node = _nodes[next];
                    // 与推演同口径（复利）：否则会出现「计划说还需 11 分钟、场上预计 1 分半」这种矛盾
                    double need = TimeToReachGrow(_banks[node.SlotIdx], _income[node.SlotIdx], node.CostLog,
                                                  _incomeGrowth[node.SlotIdx]);
                    string suffix;
                    if (_banks[node.SlotIdx] >= node.CostLog) suffix = "（已够钱，等推演给出更优解）";
                    else if (double.IsInfinity(need) || need >= TimeCap) suffix = "（当前收入无法估算）";
                    else suffix = "（还需 " + FormatDuration(need) + "）";
                    Plan = "攒钱等升级：下一个 " + node.Id + "(" + node.Name + ")" + suffix;
                }
                else if (_unmetGoalCount > 0)
                {
                    // 走到这里说明「当前没有前置已满足、够钱就能买」的目标，
                    // 剩下的都在等前置 —— 说清楚还差多少，别让用户以为功能卡住。
                    Plan = "等待解锁：还有 " + _unmetGoalCount + " 个目标的前置没满足（已买 " + Bought + " / " + Total + "）" +
                           DescribeGateNeed();
                }
                else
                {
                    Plan = "攒钱等升级";
                }
            }

            // 【别砸存钱罐】下一个目标只差一点就能买时，不要把钱花在物品上。
            // 真机现象：每次决策都买一个回本「看起来还行」的物品，把刚攒下的钱清零，
            // 于是「还需 10 分钟」的目标永远差 10 分钟，目标数几小时不动。
            // 判据：目标到达时间 < 物品回本时间 × 2（log 空间比较，避免溢出）。
            if (buyNow && _decisionIndex >= 0 && !_nodes[_decisionIndex].InGoal)
            {
                Node gen = _nodes[_decisionIndex];

                // ① 只要有目标「现在就买得起」，立刻改买目标：买目标能推进清空，
                //    而且目标往往还带解锁/加成，绝不该拿这笔钱去买物品。
                //    （这里必须覆盖 goalNeed==0 的情况 —— TimeToReach 对「已经够钱」返回 0，
                //     老代码用 goalNeed > 0 判断，恰好把最该买的情况漏掉了。）
                int affordableGoal = -1;
                double cheapestGoalCost = double.PositiveInfinity;
                for (int gi = 0; gi < n; gi++)
                {
                    Node g = _nodes[gi];
                    if (!g.InGoal || g.Locked || !g.Afford) continue;
                    if (g.Unmet > 0 || !g.ExtOk) continue;
                    if (g.CostLog < cheapestGoalCost) { cheapestGoalCost = g.CostLog; affordableGoal = gi; }
                }
                if (affordableGoal >= 0)
                {
                    _decisionIndex = affordableGoal;
                    buyNow = true;
                    Plan = "买目标（够钱优先）：" + _nodes[affordableGoal].Id + "(" + _nodes[affordableGoal].Name + ")";
                }
                else
                {
                    // ② 目标还买不起：只有当它在「物品回本 ×2」之内就要买时，才停下攒钱。
                    int nx2 = NextGoalByArrival();
                    if (nx2 >= 0 && !double.IsNaN(gen.PaybackLog) && !double.IsInfinity(gen.PaybackLog))
                    {
                        Node nextGoal = _nodes[nx2];
                        double goalNeed = TimeToReachGrow(_banks[nextGoal.SlotIdx], _income[nextGoal.SlotIdx], nextGoal.CostLog,
                                                          _incomeGrowth[nextGoal.SlotIdx]);
                        if (!double.IsNaN(goalNeed) && !double.IsInfinity(goalNeed)
                            && Math.Log10(Math.Max(goalNeed, 1.0)) < gen.PaybackLog + Math.Log10(2.0))
                        {
                            buyNow = false;
                            _decisionIndex = -1;
                            Plan = "攒钱买目标：下一个 " + nextGoal.Id + "(" + nextGoal.Name + ")" +
                                   "（还需 " + FormatDuration(goalNeed) + "，暂不买物品）";
                        }
                    }
                }
            }

            // 计划行与「场上」必须同源：计划行用单目标到达时间、场上用带优化的整段推演，
            // 两者会给出两个数（真机：1 分 8 秒 vs 1 分 15 秒）。
            // 必须放在 Plan 赋值之后 —— ETA 段在 Plan 之前，放在那里会被新 Plan 覆盖。
            if (nearCount == 1 && nearValid && _planNextGoal >= 0 && Plan != null && Plan.Contains("还需"))
            {
                Node ng = _nodes[_planNextGoal];
                Plan = "攒钱等升级：下一个 " + ng.Id + "(" + ng.Name + ")（还需 " +
                       FormatDuration(nearShown) + "）";
            }

            if (!allowBuy || _decisionIndex < 0) return;

            Node target = _nodes[_decisionIndex];
            bool isGenerator = !target.InGoal;   // 不是待完成目标 → 这一买只是提速的生成器
            if (DryRun)
            {
                if (isGenerator)
                {
                    Log("干跑：本会买物品 " + target.Id + "(" + target.Name + ") · 回本 " + FormatPayback(target.PaybackLog) +
                        " 秒 · 剩 " + _goalCount + " 项目标 · 预计 " + Eta);
                }
                else if (_buyLogTimer >= BuyLogSeconds)
                {
                    _buyLogTimer = 0f;
                    Log("干跑：本会买 " + target.Id + "(" + target.Name + ") · 剩 " + _goalCount + " 项 · 预计 " + Eta);
                }
                return;
            }

            // 每次真正走到购买这一步都记一条（节流 5 秒）：用来区分「没走到这里」和「走到了但没买成」。
            string buyReason;
            bool boughtOk = TryBuy(target, out buyReason);
            if (ItemLogAllowed("try:" + target.Id, _runSeconds))
                Log("活动推图 → 尝试购买 " + target.Id + "(" + target.Name + ") 结果=" +
                    (boughtOk ? "成功" : "失败（" + buyReason + "）") + " · 剩 " + _goalCount + " 项");

            if (boughtOk)
            {
                if (isGenerator)
                {
                    // 物品不推进度：_goalCount / Bought / Total 一个都不动
                    ItemBuys++;
                    if (ItemLogAllowed(target.Id, _runSeconds))
                        Log("活动推图 → 买物品：" + target.Id + "(" + target.Name + ") · 回本 " + FormatPayback(target.PaybackLog) +
                            " 秒 · 剩 " + _goalCount + " 项目标");
                }
                else
                {
                    if (_goalCount > 0) _goalCount--;
                    Bought = Total - _goalCount;
                    // 记录「清掉一个目标」的时刻，供速率外推算预计用时
                    try { _clearAt.Add(Time.realtimeSinceStartup); } catch { }
                    if (_clearAt.Count > 200) _clearAt.RemoveAt(0);
                    if (_buyLogTimer >= BuyLogSeconds)
                    {
                        _buyLogTimer = 0f;
                        Log("活动推图 → 买下 " + target.Id + "(" + target.Name + ") · 剩 " + _goalCount + " 项 · 预计 " + Eta);
                    }
                }
            }
        }

        // 生成器候选（物品）：够钱 && 可重复 && 回本时间短于剩余总时长 && 单次推演还剩次数，
        // 按回本时间升序最多取 MaxGeneratorCandidates 个（控制单 tick 耗时）。
        // 已经是待完成目标的条目在这里跳过：它先按目标买 1 次，买完之后（InGoal=false）才以生成器身份出现。
        private void AppendGeneratorCandidates(double windowSeconds)
        {
            _genCandIdx.Clear();
            _genCandPayback.Clear();
            _decisionGenCount = 0;
            if (_genCount <= 0) return;

            // 回本收手：门槛 =「剩余待完成总时长」的 log10 秒；回本秒数 = 10^(costLog - unitIncLog)
            double windowLog = GenLimitLog(windowSeconds, 0);
            // P1-4：全部目标都被前置锁住时，纯收益型生成器一律不买（买了也推进不了进度，
            // 只会把攒来开门的钱吃掉——真机现象：目标数几十分钟不动、生成器买了 40 多次）。
            bool allLocked = _goalCount > 0 && _unmetGoalCount >= _goalCount;
            for (int i = 0; i < _nodes.Length; i++)
            {
                Node node = _nodes[i];
                if (!node.Repeatable || node.Locked || node.InGoal) continue;
                if (!node.Afford) continue;   // 同上游：买不起/已锁的条目绝不当候选

                // P1-3：生成器分两类。
                //   开门型 —— 它的产量是某个目标（直接或间接）的前置门槛：不受回本窗口约束，
                //             但门槛已满足就不再买它（多买纯浪费）。
                //   纯收益型 —— 仍用回本窗口；全锁时直接不买（P1-4）。
                bool gate = IsGateGenerator(i);
                if (gate)
                {
                    if (GateRemaining(i) <= 0.0) continue;   // 门槛已够，不再买
                }
                else
                {
                    if (allLocked) continue;                  // P1-4：全锁时不买纯收益型
                    if (!(node.PaybackLog < windowLog)) continue;
                }

                _genCandIdx.Add(i);
                _genCandPayback.Add(node.PaybackLog);
            }
            _decisionGenCount = _genCandIdx.Count;
            if (_decisionGenCount <= 0) return;

            int take = _decisionGenCount < MaxGeneratorCandidates ? _decisionGenCount : MaxGeneratorCandidates;
            _candOrder.Clear();
            for (int k = 0; k < _genCandIdx.Count; k++) _candOrder.Add(k);
            if (_candOrder.Count > 1) _candOrder.Sort((x, y) => _genCandPayback[x].CompareTo(_genCandPayback[y]));
            for (int k = 0; k < take; k++) _candIdx.Add(_genCandIdx[_candOrder[k]]);
        }

        /// <summary>
        /// P1-4：全锁时把「还差什么才能开门」写清楚，别只丢一句「等待解锁」，
        /// 否则用户会以为功能卡死。取缺口最大的那一个开门型生成器作为说明对象。
        /// </summary>
        private string DescribeGateNeed()
        {
            try
            {
                int best = -1;
                double bestMissing = 0.0;
                for (int i = 0; i < _nodes.Length; i++)
                {
                    Node nd = _nodes[i];
                    if (!nd.Repeatable) continue;
                    if (!IsGateGenerator(i)) continue;
                    double missing = GateRemaining(i);
                    if (missing > bestMissing) { bestMissing = missing; best = i; }
                }
                if (best < 0) return "";
                Node g = _nodes[best];
                string name = string.IsNullOrEmpty(g.Name) ? g.Id : g.Name;
                return " · 还需再买 " + bestMissing.ToString("0", CultureInfo.InvariantCulture) +
                       " 件「" + name + "」才能开门";
            }
            catch { return ""; }
        }

        /// <summary>
        /// P1-3：该生成器是不是「开门型」——即它在购买型前置边里作为前置出现过。
        /// 开门型的作用是解锁目标，不能用「回本时间」去衡量它值不值。
        /// </summary>
        private bool IsGateGenerator(int idx)
        {
            if (idx < 0) return false;
            for (int e = 0; e < _edgeFrom.Count; e++)
            {
                if (_edgeFrom[e] == idx) return true;
            }
            return false;
        }

        /// <summary>
        /// P1-3：这个开门型生成器「还要再买几件」才够满足它所有后继的要求。
        /// 0（或负数）= 门槛已满足，不该再为开门买它。
        /// </summary>
        private double GateRemaining(int idx)
        {
            double worst = 0.0;
            for (int e = 0; e < _edgeFrom.Count; e++)
            {
                if (_edgeFrom[e] != idx) continue;
                double missing = Math.Ceiling(_edgeNeed[e] + 1.0 - _edgeHave[e]);
                if (missing > worst) worst = missing;
            }
            return worst;
        }

        /// <summary>
        /// 进度条型节点（<c>nodeType = PROGRESS_BAR</c>）的每秒收入。
        ///
        /// 游戏口径（<c>Calculator.AdvanceProgressBarSystem</c>）：进度条按 <c>1/dVar3</c> 每秒推进，
        /// 跑满一圈结算一次 <c>ProgressBarCompletePayment</c>，然后清零重来。
        /// 所以等效每秒收入 = 满条结算 / dVar3 × 加速倍率。
        ///
        /// ★ 三个必须单独算的理由（都有代码依据）：
        ///   1. <c>ItemInfo.incomeRate()</c> 对 PROGRESS_BAR 直接 return Cry.zero，
        ///      常规收入路径完全看不到它们；
        ///   2. <c>ProgressBarCompletePayment</c> 里只有 badgeBonus，**没有** PRODUCTION_RATE，
        ///      而 buff 是通过 <c>time * 4</c> 加速进度条推进来生效的，所以要在这里补乘；
        ///   3. 徽章加成（CalculateBadgeBonus）已经在 Payment 里了，不能重复乘。
        /// </summary>
        private void AddProgressBarIncome(Type itemType, object item)
        {
            try
            {
                object pay = ReadMember(itemType, item, "ProgressBarCompletePayment");
                if (pay == null) return;
                double cycle = ToDouble(ReadMember(itemType, item, "_dVar3"));
                if (double.IsNaN(cycle) || cycle <= 0.0) return;

                double cycleLog = Math.Log10(cycle);
                double boostLog = _boostMult > 1.0 ? Math.Log10(_boostMult) : 0.0;
                for (int s = 0; s < 4; s++)
                {
                    double l = CrySlotLog10(pay, SlotNames[s]);
                    if (l <= NegInf) continue;
                    _income[s] = LogAdd(_income[s], l - cycleLog + boostLog);
                }
            }
            catch
            {
                // 反射口径变了不影响主流程
            }
        }

        /// <summary>回本时间（log10 秒）→ 人读的秒数文本。</summary>
        internal static string FormatPayback(double paybackLog)
        {
            if (double.IsNaN(paybackLog)) return "?";
            if (paybackLog > 12.0) return "∞";
            double sec = Math.Pow(10, paybackLog);
            if (sec >= 1e6) return sec.ToString("0.0e+0", CultureInfo.InvariantCulture);
            if (sec >= 100) return sec.ToString("0", CultureInfo.InvariantCulture);
            if (sec >= 10) return sec.ToString("0.0", CultureInfo.InvariantCulture);
            return sec.ToString("0.00", CultureInfo.InvariantCulture);
        }

        // 同一物品的日志节流：ItemLogSeconds 内最多一条
        private bool ItemLogAllowed(string id, double now)
        {
            float last;
            if (id != null && _itemLogAt.TryGetValue(id, out last) && now - last < ItemLogSeconds) return false;
            if (id != null) _itemLogAt[id] = (float)now;
            return true;
        }

        private int NextGoalByArrival()
        {
            int best = -1;
            double bestTime = double.PositiveInfinity;
            for (int i = 0; i < _nodes.Length; i++)
            {
                Node node = _nodes[i];
                if (!node.InGoal || node.Locked) continue;
                if (node.Unmet > 0 || !node.ExtOk) continue;   // 前置没满足的排不到「下一个」：它现在连买都点不了
                double t = TimeToReach(_banks[node.SlotIdx], _income[node.SlotIdx], node.CostLog);
                if (t < bestTime) { bestTime = t; best = i; }
            }
            return best;
        }

        /// <summary>可负担：交给游戏判定（CanPlayerAffordItem → 整枚 Cry 逐槽比较，单槽比较会高估）。
        /// 方法取不到或抛异常时降级为「该槽够钱」的 log 比较。</summary>
        private bool CanAffordItem(object item, int slotIdx, double costLog)
        {
            bool asked = _mAfford != null && _calc != null;
            bool can = AffordRaw(item, slotIdx, costLog);
            if (asked) _profAffordHits++; else _profAffordFallbacks++;
            return can;
        }

        /// <summary>真正去问游戏（不计数，探针用）：拿不到方法/抛异常就降级成「该槽够钱」。</summary>
        private bool AffordRaw(object item, int slotIdx, double costLog)
        {
            if (_mAfford != null && _calc != null)
            {
                try
                {
                    object ok = _mAfford.Invoke(_calc, new object[] { item, 1 });
                    if (ok is bool can) return can;
                }
                catch { }
            }
            return costLog <= _banks[slotIdx];
        }

        /// <summary>
        /// 在「现在买得起」的候选里挑一个能解锁目标的：买下它 1 件后，若有某个目标的 unmet 归零，
        /// 它就是把死锁打开的那一买。优先挑解锁数最多的；解锁数相同则挑到达最早的。
        /// 只为破解「全都在等前置」的死状态，正常轮次不会走到这里。
        /// </summary>
        // ---- 解锁 BFS 的临时缓冲（每个决策轮会反复调用，复用避免每次分配）----
        private bool[] _unlockSeen = new bool[0];
        private int[] _unlockQNode = new int[0];
        private int[] _unlockQDepth = new int[0];

        /// <summary>解锁链的最大搜索深度：pollen 这类活动常见「生成器→生成器→目标」两跳，留到 6 足够。</summary>
        private const int MaxUnlockDepth = 6;

        /// <summary>
        /// 买这一件能打开多少「待完成目标」：沿「购买型前置边」**向下游传递**统计，
        /// unlocks = 深度内可达的目标数，finishes = 其中一跳就能解锁的条数。
        /// 判定口径与游戏一致（owned > need 才算满足）。
        ///
        /// ★ 为什么必须传递：活动树的链经常不是「生成器 → 目标」，中间还夹着一层生成器。
        ///   真机实例（pollen）：flowers(生成器) → bees(生成器) → naked_seeds(目标)。
        ///   旧实现只看一跳、且要求后继本身是目标，于是 flowers 被判定「解锁不了任何东西」，
        ///   PickUnlockerCandidate 返回 -1，决策退化成「等待解锁」——整场活动几小时原地踏步。
        /// </summary>
        private void UnlockProgress(int idx, int n, out int unlocks, out int finishes)
        {
            unlocks = 0; finishes = 0;
            RolloutModel m = _model;
            if (m.SuccStart == null || m.SuccStart.Length < n + 1 || m.SuccNode == null) return;
            if (idx < 0 || idx >= n) return;

            if (_unlockSeen.Length < n)
            {
                _unlockSeen = new bool[n];
                _unlockQNode = new int[n];
                _unlockQDepth = new int[n];
            }
            for (int i = 0; i < n; i++) _unlockSeen[i] = false;

            int head = 0, tail = 0;
            _unlockSeen[idx] = true;
            _unlockQNode[tail] = idx;
            _unlockQDepth[tail] = 0;
            tail++;

            while (head < tail)
            {
                int u = _unlockQNode[head];
                int d = _unlockQDepth[head];
                head++;
                if (d >= MaxUnlockDepth) continue;

                int from = m.SuccStart[u], to = m.SuccStart[u + 1];
                for (int e = from; e < to && e < m.SuccNode.Length; e++)
                {
                    int t = m.SuccNode[e];
                    if (t < 0 || t >= n || _unlockSeen[t]) continue;
                    _unlockSeen[t] = true;
                    _unlockQNode[tail] = t;
                    _unlockQDepth[tail] = d + 1;
                    tail++;

                    Node nxt = _nodes[t];
                    // 只统计「能推进清空」的目标（已买过的不算）
                    if (nxt.InGoal)
                    {
                        unlocks++;
                        if (d == 0) finishes++;    // 一跳就到目标 = 这一买直接解锁它
                    }
                }
            }
        }

        /// <summary>
        /// 挑一个「买了就能推进目标前置」的节点。**从全部节点里挑，不是从候选里挑**：
        /// 真正卡住解锁的往往是回本很慢的生成器（真机实例：lte_cryptid_g_unfathomable 回本 5000 秒，
        /// 被 600 秒回本窗口排除，于是所有目标永远锁着、脚本 6 小时原地踏步）。
        /// 这类节点不是「用来赚钱的物品」，而是「开门钥匙」，不该受回本窗口约束。
        /// </summary>
        private int PickUnlockerCandidate(int n)
        {
            int best = -1, bestUnlocks = 0, bestFinishes = 0;
            double bestCost = double.PositiveInfinity;
            for (int c = 0; c < n; c++)
            {
                Node cand = _nodes[c];
                if (!cand.Afford || cand.Locked || cand.Owned >= 0.5 && cand.InGoal) continue;
                int unlocks, finishes;
                UnlockProgress(c, n, out unlocks, out finishes);
                if (unlocks <= 0) continue;
                // 优先「能直接解锁目标」的，其次解锁进度多的，最后挑便宜的
                if (finishes > bestFinishes ||
                    (finishes == bestFinishes && unlocks > bestUnlocks) ||
                    (finishes == bestFinishes && unlocks == bestUnlocks && cand.CostLog < bestCost))
                {
                    best = c; bestFinishes = finishes; bestUnlocks = unlocks; bestCost = cand.CostLog;
                }
            }
            return best;
        }

        /// <summary>
        /// 读条目自带的产量效果：effects[i].id 是受益条目，effects[i].production 是倍率，
        /// 游戏里按 <c>受益条目.incomeRate() × (production + 1)</c> 加成。
        /// 活动里「买升级让生成器产量翻倍」就是这条链，不读它就会长期低估买升级。
        /// </summary>
        private void ReadNodeEffects(Type itemType, object item, Node node)
        {
            try
            {
                object arr = ReadMember(itemType, item, "effects");
                Array effects = arr as Array;
                if (effects == null || effects.Length == 0) return;

                var ids = new List<string>();
                var prods = new List<double>();
                for (int i = 0; i < effects.Length; i++)
                {
                    object e = effects.GetValue(i);
                    if (e == null) continue;
                    Type et = e.GetType();
                    string id = ReadMember(et, e, "id") as string;
                    if (string.IsNullOrEmpty(id)) continue;
                    double prod = ToDouble(ReadMember(et, e, "production"));
                    if (double.IsNaN(prod) || prod <= 0) continue;
                    ids.Add(id);
                    prods.Add(prod);
                }
                if (ids.Count == 0) return;
                node.EffIds = ids.ToArray();
                node.EffProd = prods.ToArray();
            }
            catch { }
        }

        private double OwnedOf(object item)
        {
            if (_pOwned == null || item == null) return -1.0;
            try { return ToDouble(_pOwned.GetValue(item, null)); }
            catch { return -1.0; }
        }

        private bool Buy(Node node)
        {
            string reason;
            bool ok = TryBuy(node, out reason);
            if (!ok) LogBuySkip(node, reason);
            return ok;
        }

        /// <summary>同一条目的「未成交」日志最多每 10 秒一条，避免刷屏。</summary>
        private void LogBuySkip(Node node, string reason)
        {
            if (string.IsNullOrEmpty(reason)) return;
            if (!ItemLogAllowed("skip:" + node.Id, _runSeconds + 5.0)) return;
            Log("活动推图 → 未成交 " + node.Id + "(" + node.Name + ")：" + reason);
        }

        private bool TryBuy(Node node, out string reason)
        {
            reason = "未知";
            if (_calc == null || node.Item == null) { reason = "Calculator/条目为空"; return false; }
            double ownedBefore = OwnedOf(node.Item);
            try
            {
                if (_pLocked != null && _pLocked.GetValue(node.Item, null) is bool locked && locked)
                {
                    reason = "游戏仍判定为锁着";
                    return false;
                }
                // 活动场景走 BuyItemBackground：BuyItem 的 UI/音效路径在 EventGame 里会抛
                // TargetInvocationException，游戏自己的 EventAutomationManager 也用 background 路径。
                bool inEvent = IsEventSim();
                MethodInfo buy = inEvent ? _mBuyBg : _mBuy;
                if (_mAfford == null || buy == null)
                {
                    reason = "反射方法缺失（BuyItem=" + (_mBuy != null) + " BuyItemBackground=" + (_mBuyBg != null) +
                             " CanPlayerAffordItem=" + (_mAfford != null) + "）";
                    return false;
                }
                object ok = _mAfford.Invoke(_calc, new object[] { node.Item, 1 });
                if (!(ok is bool canBuy) || !canBuy)
                {
                    reason = "游戏判定买不起（bank a=" + FormatLog(_banks[0]) + " 花费 a=" + FormatLog(node.CostLog) + "）";
                    return false;
                }
                object r = inEvent
                    ? buy.Invoke(_calc, new object[] { node.Item, 1, true })
                    : buy.Invoke(_calc, new object[] { node.Item, 1, true, false, true, true });
                bool done = r is bool bought && bought;
                if (!done) reason = "购买方法返回 false";
                else reason = "";
                return done;
            }
            catch (Exception ex)
            {
                // 反射调用把真正的原因包在 InnerException 里，只打外层永远看不出问题在哪。
                // 购买是「先扣钱/加拥有、后跑回调」，回调（如活动里的 PurchasePointer.OnItemBought）抛异常时
                // 东西其实已经买到手了，必须按拥有数复核，否则会被当成购买失败反复重试。
                Exception inner = (ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException : ex;
                if (ownedBefore >= 0.0 && OwnedOf(node.Item) > ownedBefore + 1e-9)
                {
                    if (!_buyCallbackWarned)
                    {
                        _buyCallbackWarned = true;
                        Log("活动推图 → 购买回调异常但已成交（" + node.Id + "）：" + inner.GetType().Name + " " + inner.Message);
                    }
                    return true;
                }
                reason = inner.GetType().Name + " " + inner.Message;
                Log("活动推图 → 购买失败 " + node.Id + "：" + inner.GetType().Name + " " + inner.Message);
                if (inner != ex && !string.IsNullOrEmpty(inner.StackTrace))
                {
                    string st = inner.StackTrace.Replace("\r", "").Replace("\n", " | ");
                    Log("活动推图 → 购买异常位置：" + (st.Length > 300 ? st.Substring(0, 300) : st));
                }
                return false;
            }
        }

        // ==================================================================
        // 状态快照（每次决策重建）
        // ==================================================================
        private bool BuildSnapshot()
        {
            System.Diagnostics.Stopwatch snapSw = System.Diagnostics.Stopwatch.StartNew();
            try { return BuildSnapshotCore(); }
            finally { snapSw.Stop(); _snapMs = snapSw.Elapsed.TotalMilliseconds; }
        }

        private bool BuildSnapshotCore()
        {
            _snapSw.Restart();
            _profUnitIncMs = 0; _profPayoutMs = 0; _profPayoutCalls = 0; _profPayoutHits = 0;
            _profIncHits = 0; _profIncFallbacks = 0; _profAffordHits = 0; _profAffordFallbacks = 0;
            _nodeList.Clear();
            _goalCount = 0;
            _lockedExcluded = 0;
            Total = 0;
            _ownedById.Clear();
            _calc = null;
            for (int i = 0; i < 4; i++) { _banks[i] = NegInf; _income[i] = NegInf; }

            Type itemType = FindType("ItemInfo");
            if (itemType == null || !BindItemMembers(itemType)) return false;

            IDictionary dict = ReadMember(itemType, null, "items") as IDictionary;
            if (dict == null) return false;

            if (FindType("Calculator") != null)
            {
                _calc = GetSingletonInstance("Calculator");
                if (_calc != null)
                {
                    object bankCry = ReadMember(_calc.GetType(), _calc, "bank");
                    for (int s = 0; s < 4; s++) _banks[s] = CrySlotLog10(bankCry, SlotNames[s]);
                }
            }

            foreach (DictionaryEntry entry in dict)
            {
                string key = entry.Key as string ?? "";
                object item = entry.Value;
                if (item == null || key.Length == 0 || key == "item_error") continue;

                double owned = ReadOwned(itemType, item);
                ItemStatic si = GetItemStatic(itemType, item, dict);
                string category = si.Category;
                string nodeType = si.NodeType;

                // 收入汇总：所有已拥有条目都算（不限目标口径）。
                // 正解是游戏自己的每秒收入 ItemInfo.incomeRate()（活动里 output 恒为 0，旧逻辑只能得到 -inf）；
                // 读不出来才退回 output 老口径。任何反射失败都不得打断快照。
                IncomeReading reading = GetIncomeReading(item, owned);
                if (owned > 0)
                {
                    if (EnsureIncomeRate(itemType, item, reading))
                    {
                        for (int s = 0; s < 4; s++)
                        {
                            double l = reading.RateLog[s];
                            if (l > NegInf) _income[s] = LogAdd(_income[s], l);
                        }
                    }
                    else
                    {
                        object outputFallback = ReadMember(itemType, item, "output");
                        if (outputFallback != null)
                        {
                            for (int s = 0; s < 4; s++)
                            {
                                double l = CrySlotLog10(outputFallback, SlotNames[s]);
                                if (l > NegInf) _income[s] = LogAdd(_income[s], l);
                            }
                        }
                    }
                }

                // ★ 进度条型节点（nodeType=PROGRESS_BAR）的收入不是 incomeRate()，
                //   而是「跑满一圈结算一次」：每秒收入 = 满条结算 / 单圈秒数(dVar3)。
                //   真机口径（pollen 蜜蜂）：dVar3 = 45 秒/圈；主模拟 d_* 从 0.6 秒到 200 秒不等。
                //   这类节点在活动里买了之后 running 仍是 false，必须点一下才开始跑条
                //   （见 autoTap 的进度条自动点击）。
                if (string.Equals(nodeType, "PROGRESS_BAR", StringComparison.Ordinal))
                {
                    AddProgressBarIncome(itemType, item);
                }
                // 目标口径与 EventResearchStore 面板一致：BASE 且 category ∈ {RESEARCH,TROPHY}
                bool targetEligible = si.TargetEligible;

                // 全树快照：已锁节点照样收进 _nodes —— 不然看不到「先买前置再买后置」的收益，
                // 判断只能基于「当前已解锁的那几个」。能不能买由 Locked 在决策与购买处再挡一次；
                // 进不进清空分母由 ResolvePrerequisites 里的闭包决定（不可达的只计入 EventPushLocked）。
                bool locked = ReadLocked(itemType, item);
                // 只有锁着的条目才去问分数门（反射 Invoke 不便宜，377 项也就几毫秒）
                bool scoreLocked = locked && ReadScoreLocked(itemType, item);
                _ownedById[key] = owned;

                object cost = ReadMember(itemType, item, "cost");
                if (cost == null) continue;

                // 币槽映射固定（游戏 EventAutomationManager 归档购买队列就是这么用）：
                // cost.a→1 号币、cost.b→2 号币、cost.e→3 号币、cost.f→4 号币。
                // 取「第一个非零槽」（顺序 a,b,e,f），不是「四槽里 log10 最大的那个」。
                int slotIdx = 0;
                double costLog = NegInf;
                for (int s = 0; s < 4; s++)
                {
                    double l = CrySlotLog10(cost, SlotNames[s]);
                    if (l <= NegInf) continue;
                    costLog = l;
                    slotIdx = s;
                    break;
                }

                // 生成器（物品）口径：cost 落在 a/b/e/f 某一槽 且 类别不是被排除的那几类。
                // 生成器允许与面板节点重叠（活动里的生成器本身就是 RESEARCH 面板节点）：
                // 这种条目先作为目标买 1 次，之后仍然作为生成器反复买。
                bool genCandidate = costLog > NegInf && si.GenAllowed;
                if (!targetEligible && !genCandidate) continue;

                var node = new Node();
                node.Item = item;
                node.Id = key;
                node.Name = si.Name;
                node.Category = category;
                node.NodeType = nodeType;
                node.SlotIdx = slotIdx;
                node.CostLog = costLog;
                node.Locked = locked;
                node.ScoreLocked = scoreLocked;
                // 可负担交给游戏（整枚 Cry 逐槽比较）；locked 必须自己先挡——Calculator.BuyItem 内部不检查 locked。
                node.Afford = !locked && CanAffordItem(item, slotIdx, costLog);
                node.Owned = owned;
                node.TargetEligible = targetEligible;
                node.Mult = si.Mult;
                ReadNodeEffects(itemType, item, node);
                long uiTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                node.UnitIncomeLog = UnitIncomeLogFor(itemType, item, si, reading, slotIdx, owned, out node.IncomeSrc);
                _profUnitIncMs += (System.Diagnostics.Stopwatch.GetTimestamp() - uiTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                // 生成器必须能算出「每买 1 件增加多少收入」，否则没法算回本时间，只当普通目标
                node.Repeatable = genCandidate && node.UnitIncomeLog > NegInf;
                node.RepeatLeft = node.Repeatable ? MaxGeneratorBuys : 0;
                node.PaybackLog = node.UnitIncomeLog > NegInf
                    ? node.CostLog - node.UnitIncomeLog
                    : double.PositiveInfinity;

                _nodeList.Add(node);
                if (node.InGoal) _goalCount++;
            }

            _nodes = _nodeList.ToArray();
            EnsureScratch(_nodes.Length);
            _snapEnumMs = _snapSw.Elapsed.TotalMilliseconds;
            _snapSw.Restart();

            // 前置图 + 闭包：算出每个节点的 Reachable / InGoal / Repeatable，
            // 以及分母 Total（闭包内目标数）与 EventPushLocked（闭包外目标数）。
            ResolvePrerequisites(itemType);
            _snapReqMs = _snapSw.Elapsed.TotalMilliseconds;
            _snapSw.Restart();
            ComputeGateCost();

            _genCount = 0;
            for (int i = 0; i < _nodes.Length; i++) if (_nodes[i].Repeatable) _genCount++;

            // ★ P0-1：把加速 buff 的倍率接进「产量收入」口径。
            //   游戏里 4 倍加速走的是 Constants.PRODUCTION_RATE（进度条按 4 倍时间推进），
            //   而 ItemInfo.incomeRate() 报的是「未加速的每秒速率」——
            //   真机实测：PRODUCTION_RATE 1.1 → 4.4 时，银行增速 1.25e6/s → 6.1e6/s（≈4 倍），
            //   但插件读到的 income 只差 0.29（≈1.95 倍），说明这个倍率没被 incomeRate 带出来。
            //   不补这一下，带 buff 跑推图时 ETA 会系统性估长（最多接近 4 倍），
            //   而且「该攒钱还是该买」的判据也会偏。
            //   只乘产量、不乘点击：实测点击收益不受 buff 影响。
            // ★ 加速 buff 的正确口径（已用真机 A/B 确认）：
            //   · 普通条目：游戏 ItemInfo.incomeRate() 内部已经乘了 Constants.PRODUCTION_RATE
            //     （见 out_ItemInfo.incomeRate：left = owned * PRODUCTION_RATE * ...），
            //     这里**绝不能再乘一次**，否则重复计 —— 实测：开了 P0-1 时 1x→4x income 变化
            //     正好等于 log10(4)=0.602（全部由 P0-1 贡献），关掉后几乎不变，说明游戏侧已含。
            //   · 进度条条目：ProgressBarCompletePayment 里**没有** PRODUCTION_RATE
            //     （只有 badgeBonus），而 AdvanceProgressBarSystem 是按 time*4 推进度条的，
            //     所以它们的等效收入必须单独乘 buff —— 在 AddProgressBarIncome 里处理。
            _boostMult = ReadBoostMultiplier();

            for (int s = 0; s < 4; s++) _prodIncomeLog[s] = _income[s];   // 此刻只有产量收入（已含 buff）
            if (_calc != null)
            {
                for (int s = 0; s < 4; s++)
                {
                    // ★ 只给「当前模拟真正在用的币槽」加点击收入。
                    // 活动场景是个坑：游戏在 EventController 存在时，b/e/f 槽会被保留旧值，
                    // 而 CalTapIdeaValue/CalTapSciValue/CalTapDinoValue 在活动里照样返回非零
                    //（它们内部按 ChangeEffect 算，不判断该槽是不是活动币）。
                    // 以前无条件给四槽都加，导致 b/e/f 三个槽凭空多出一份「每秒 50 次点击」的
                    // 收入，推演据此认为那些币种也在涨 —— 真机表现为「活动里没出现的货币自己涨」。
                    if (!SlotActiveInSim(s)) continue;
                    double tapLog = TapValueLog(s);
                    if (tapLog > NegInf && ClicksPerSecond > 0)
                        _income[s] = LogAdd(_income[s], tapLog + Math.Log10(ClicksPerSecond));
                }
            }
            // 放大系数 = 总收入 / 产量收入（≥1）。买物品抬高强化等级时，点击收益同比上涨，
            // 用这个比值把「点击那半截」补进单位收益，避免长期低估买物品的收益。
            for (int s = 0; s < 4; s++)
            {
                double boost = 0.0;
                if (_prodIncomeLog[s] > NegInf && _income[s] > NegInf)
                {
                    boost = _income[s] - _prodIncomeLog[s];
                    if (boost < 0) boost = 0;              // 收入全来自点击时也不放大
                    if (boost > 6.0) boost = 6.0;          // 上限 1e6 倍，防异常放大
                }
                _incomeBoostLog[s] = boost;
            }

            for (int i = 0; i < _nodes.Length; i++)
            {
                _remain[i] = _nodes[i].InGoal;
                _buyable[i] = _nodes[i].Buyable;
            }
            BuildModel();
            _snapModelMs = _snapSw.Elapsed.TotalMilliseconds;

            return true;
        }

        /// <summary>目标口径：未锁 且 未拥有。已锁节点随时可能解锁，所以每次决策重新算一遍。</summary>
        internal static bool IncludeInGoal(bool locked, double owned)
        {
            return !locked && owned < 0.5;
        }

        // ==================================================================
        // 前置图 + 闭包（每次快照算一次）
        // ==================================================================
        // 口径（与游戏 ItemInfo.locked 一致）：除 ConnectionType.SPECIAL 之外的前置必须全部满足才算解锁，
        // 而「满足」是严格大于（游戏 ItemInfo.locked 里 `BigOwned <= reqNeed` 即锁，所以 need=0 也要求拥有 >=1 件）。
        // 两条路——(1) 现在就已经拥有够数（owned > need）；(2) 前置本身是能买到的节点，
        // 先把它买下来（need<=1，或它是可反复购买的生成器且 need<=MaxGeneratorBuys）。
        // 只有 (2) 那种前置才建「购买型前置边」进推演；其余前置（STAT/STORE/ASCENSION/缺失 id/need 过大）
        // 当前不满足就属于「外部前置」，购买解决不了，节点永久进不了闭包，只计入 EventPushLocked。
        private void ResolvePrerequisites(Type itemType)
        {
            int n = _nodes.Length;
            if (_fReqField == null) _fReqField = itemType.GetField("required", BindingFlags.Public | BindingFlags.Instance);

            _nodeIndexById.Clear();
            for (int i = 0; i < n; i++) _nodeIndexById[_nodes[i].Id] = i;

            _edgeFrom.Clear(); _edgeTo.Clear(); _edgeNeed.Clear(); _edgeHave.Clear();
            for (int i = 0; i < n; i++)
            {
                Node node = _nodes[i];
                node.Unmet = 0;
                node.ExtOk = true;
                node.ExtReason = "";
                ReqDef[] reqs = GetRequirements(node.Item, node.Id);
                for (int r = 0; r < reqs.Length; r++)
                {
                    ReqDef req = reqs[r];
                    if (req.Kind == "SPECIAL") continue;              // SPECIAL 不参与解锁判定
                    // ★ need < 0 表示「无条件满足」（活动里 lte_*_title 这类剧情锚点写成 -1）：
                    //   游戏的 locked 判据是 `owned <= need` 才锁，need=-1 时任何 owned（含 0）都不锁。
                    //   而 OwnedOf 对「不在节点表里的条目」返回 -1 哨兵，于是 -1 > -1 不成立，
                    //   曾把这类节点误判成「外部前置未满足」，导致整条活动链一个都买不了。
                    if (req.Need < 0.0) continue;
                    double have = OwnedOf(req.Id);
                    if (have > req.Need + 1e-9) continue;              // 现在就已经满足（游戏口径：owned > need 才算满足）
                    int pi;
                    bool hasPre = _nodeIndexById.TryGetValue(req.Id, out pi);
                    // 要让它满足，前置得被拥有 need+1 件（游戏判据是 owned > need，need=0 也要 1 件）。
                    // 能不能凑够取决于它能不能反复购买：只有生成器（有产出）能一直买，
                    // 且买的次数要够（need+1 <= RepeatBudgetCap），否则这条边靠购买永远解不开。
                    bool edge = hasPre && req.Need + 1.0 <= RepeatBudgetCap &&
                                (_nodes[pi].Repeatable || req.Need <= 0.0);
                    if (edge)
                    {
                        _edgeFrom.Add(pi);
                        _edgeTo.Add(i);
                        _edgeNeed.Add(req.Need);
                        _edgeHave.Add(have < 0 ? 0 : have);
                        node.Unmet++;
                    }
                    else
                    {
                        // 外部前置（等级/商店/缺失/need 过大）：购买解不开，整条链到这就断了
                        if (node.ExtOk) node.ExtReason = req.Id;
                        node.ExtOk = false;
                    }
                }

                // 游戏自己还锁着，而我们能算出的购买型前置都已满足 → 卡在非购买门（分数/等级/商店）。
                // 这类节点买不动（游戏 locked 拦着），不该算进「能靠购买清空」的分母，否则分母虚高、
                // 推演永远收敛不到 0（主模拟里表现为「预计清空用时=无法估算」）。
                // 分数/声望门（IsSimScoreLocked）与前置无关，直接算外部门，免得推演以为买完前置就能买它。
                if (node.ScoreLocked)
                {
                    if (node.ExtOk) node.ExtReason = "分数/声望门";
                    node.ExtOk = false;
                    continue;
                }
                if (node.Locked && node.Unmet == 0 && node.ExtOk)
                {
                    node.ExtReason = "游戏锁(分数/等级/商店门)";
                    node.ExtOk = false;
                }
            }

            RolloutModel m = _model;
            m.HasReq = _edgeTo.Count > 0;
            m.ExtOk = EnsureBool(m.ExtOk, n);
            m.UnmetInit = EnsureIntArr(m.UnmetInit, n);
            for (int i = 0; i < n; i++)
            {
                m.UnmetInit[i] = _nodes[i].Unmet;
                m.ExtOk[i] = _nodes[i].ExtOk;
                if (!_nodes[i].ExtOk) m.HasReq = true;
            }

            // 后继 CSR（一趟前缀和，Rollout 里按 O(后继数) 传播解锁）
            if (m.SuccStart.Length < n + 1) m.SuccStart = new int[n + 1];
            for (int i = 0; i <= n; i++) m.SuccStart[i] = 0;
            for (int e = 0; e < _edgeFrom.Count; e++) m.SuccStart[_edgeFrom[e] + 1]++;
            for (int i = 0; i < n; i++) m.SuccStart[i + 1] += m.SuccStart[i];
            int ec = _edgeTo.Count;
            if (m.SuccNode.Length < ec) { m.SuccNode = new int[ec]; m.SuccNeed = new double[ec]; }
            m.HaveInit = EnsureDouble(m.HaveInit, ec);
            _succCurTmp = EnsureIntArr(_succCurTmp, n);
            for (int i = 0; i < n; i++) _succCurTmp[i] = m.SuccStart[i];
            for (int e = 0; e < ec; e++)
            {
                int from = _edgeFrom[e];
                int slot = _succCurTmp[from]++;
                m.SuccNode[slot] = _edgeTo[e];
                m.SuccNeed[slot] = _edgeNeed[e];
                m.HaveInit[slot] = _edgeHave[e];
            }

            // 前置当「被要求拥有的件数」→ 它自己要买的次数：need+1 件，下限仍是生成器默认的 50 次
            for (int i = 0; i < n; i++) _nodes[i].SuccMaxNeed = 0.0;
            for (int e = 0; e < ec; e++)
            {
                int from = _edgeFrom[e];
                if (_edgeNeed[e] > _nodes[from].SuccMaxNeed) _nodes[from].SuccMaxNeed = _edgeNeed[e];
            }
            for (int i = 0; i < n; i++)
            {
                Node node = _nodes[i];
                if (!node.Repeatable) { node.RepeatLeft = 0; continue; }
                double want = node.SuccMaxNeed + 1.0;
                int budget = want > RepeatBudgetCap ? RepeatBudgetCap : (int)want;
                node.RepeatLeft = budget > MaxGeneratorBuys ? budget : MaxGeneratorBuys;
            }

            // ---- 闭包不动点（纯函数，见 ComputeClosure）----
            _closureReach = EnsureBool(_closureReach, n);
            _closureQueue = EnsureIntArr(_closureQueue, n);
            _ownedNowTmp = EnsureBool(_ownedNowTmp, n);
            for (int i = 0; i < n; i++) _ownedNowTmp[i] = _nodes[i].Owned >= 0.5;
            ComputeClosure(n, m.SuccStart, m.SuccNode, m.UnmetInit, m.ExtOk, _ownedNowTmp, _closureReach, _closureQueue);

            // ---- 落账：Reachable / InGoal / Repeatable / 分母 / 待解锁 ----
            _tgtEligTmp = EnsureBool(_tgtEligTmp, n);
            for (int i = 0; i < n; i++) _tgtEligTmp[i] = _nodes[i].TargetEligible;
            int total, goals, lockedCnt;
            AccountClosure(n, _closureReach, _tgtEligTmp, _ownedNowTmp, out total, out goals, out lockedCnt);

            int extBlocked = 0, unmetGoals = 0;
            _lockedReasons.Clear();
            _lockedReasonOrder.Clear();
            for (int i = 0; i < n; i++)
            {
                Node node = _nodes[i];
                node.Reachable = _closureReach[i];
                if (!node.Reachable) { node.Repeatable = false; node.RepeatLeft = 0; }
                if (!node.ExtOk) extBlocked++;
                node.InGoal = node.Reachable && node.TargetEligible && node.Owned < 0.5;
                node.Buyable = node.InGoal && !node.Locked && node.Unmet == 0 && node.ExtOk && node.Afford;
                if (node.TargetEligible && !node.Reachable && node.Owned < 0.5) AddLockedReason(node);
                if (node.InGoal && (node.Unmet > 0 || !node.ExtOk)) unmetGoals++;
            }
            Total = total;
            _goalCount = goals;
            _lockedExcluded = lockedCnt;
            EventPushLocked = lockedCnt;
            _preEdgeCount = ec;
            _extBlockedCount = extBlocked;
            _unmetGoalCount = unmetGoals;

            // 每节点的前置数组（诊断用；边很少，只有真有前置的节点才分配）
            _preCntTmp = EnsureIntArr(_preCntTmp, n);
            _preCurTmp = EnsureIntArr(_preCurTmp, n);
            for (int e = 0; e < ec; e++) _preCntTmp[_edgeTo[e]]++;
            for (int i = 0; i < n; i++)
            {
                if (_preCntTmp[i] > 0)
                {
                    _nodes[i].PreIdx = new int[_preCntTmp[i]];
                    _nodes[i].PreNeed = new double[_preCntTmp[i]];
                }
                else if (_nodes[i].PreIdx.Length != 0)
                {
                    _nodes[i].PreIdx = EmptyInts;
                    _nodes[i].PreNeed = EmptyDoubles;
                }
            }
            for (int e = 0; e < ec; e++)
            {
                int to = _edgeTo[e];
                int k = _preCurTmp[to]++;
                _nodes[to].PreIdx[k] = _edgeFrom[e];
                _nodes[to].PreNeed[k] = _edgeNeed[e];
            }
        }

        /// <summary>
        /// 闭包不动点（纯函数，可离线自测）：节点可达 ⟺ 它所有非 SPECIAL 前置「现在已满足」或「前置本身可达」。
        /// 种子 = 现在已拥有 或 (未满足的购买型前置数 == 0 且 外部前置全满足)；沿购买型前置边传播。
        /// owned[i] = 现在已拥有（owned>=0.5）。reach 为输出（长度 >= n），返回可达节点数。
        /// </summary>
        internal static int ComputeClosure(int n, int[] succStart, int[] succNode, int[] unmetInit, bool[] extOk,
                                           bool[] owned, bool[] reach, int[] queue)
        {
            if (n <= 0 || reach == null) return 0;
            int[] w = new int[n];
            if (unmetInit != null) Array.Copy(unmetInit, w, Math.Min(n, unmetInit.Length));
            for (int i = 0; i < n; i++) reach[i] = false;
            int head = 0, tail = 0;
            for (int i = 0; i < n; i++)
            {
                bool ok = extOk == null || i >= extOk.Length || extOk[i];
                bool ow = owned != null && i < owned.Length && owned[i];
                if (ow || (w[i] == 0 && ok)) { reach[i] = true; if (queue != null) queue[tail] = i; tail++; }
            }
            int reached = tail;
            bool canQueue = queue != null;
            if (!canQueue) return reached;   // 没有队列就只做「种子」判定
            while (head < tail)
            {
                int u = queue[head++];
                int end = succStart[u + 1];
                for (int e = succStart[u]; e < end; e++)
                {
                    int k = succNode[e];
                    if (reach[k] || w[k] <= 0) continue;
                    w[k]--;
                    if (w[k] == 0 && (extOk == null || k >= extOk.Length || extOk[k]))
                    {
                        reach[k] = true;
                        queue[tail++] = k;
                        reached++;
                    }
                }
            }
            return reached;
        }

        /// <summary>
        /// 分母口径（纯函数，可离线自测）：Total = 闭包内目标数；goals = 其中还没买的；
        /// locked = 闭包外、还没买的目标数（= EventPushLocked）。
        /// </summary>
        internal static void AccountClosure(int n, bool[] reach, bool[] targetEligible, bool[] owned,
                                            out int total, out int goals, out int locked)
        {
            total = 0; goals = 0; locked = 0;
            for (int i = 0; i < n; i++)
            {
                if (targetEligible == null || i >= targetEligible.Length || !targetEligible[i]) continue;
                bool ow = owned != null && i < owned.Length && owned[i];
                bool r = reach != null && i < reach.Length && reach[i];
                if (r) { total++; if (!ow) goals++; }
                else if (!ow) locked++;
            }
        }

        private void AddLockedReason(Node node)
        {
            string why = node.ExtOk ? "" : node.ExtReason;
            if (why.Length == 0) why = "前置链未解锁（传递）";
            int c;
            if (_lockedReasons.TryGetValue(why, out c)) _lockedReasons[why] = c + 1;
            else { _lockedReasons[why] = 1; _lockedReasonOrder.Add(why); }
        }

        /// <summary>
        /// 【诊断】列出「现在买得起」的节点，以及它们各自能解锁多少目标（UnlockProgress 的原始读数）。
        /// 用来核对 PickUnlockerCandidate 到底为什么挑不出人 —— 是没一个能解锁，还是根本没走到这一步。
        /// </summary>
        private string DescribeUnlockers(int top)
        {
            int n = _nodes.Length;
            var sb = new StringBuilder();
            int shown = 0, afford = 0, withUnlock = 0;
            for (int c = 0; c < n; c++)
            {
                Node cand = _nodes[c];
                if (!cand.Afford || cand.Locked) continue;
                if (cand.Owned >= 0.5 && cand.InGoal) continue;
                afford++;
                int unlocks, finishes;
                UnlockProgress(c, n, out unlocks, out finishes);
                if (unlocks > 0) withUnlock++;
                if (shown >= top) continue;
                if (sb.Length > 0) sb.Append(" · ");
                sb.Append(cand.Id).Append(" u=").Append(unlocks).Append(" f=").Append(finishes)
                  .Append(" rep=").Append(cand.Repeatable ? 1 : 0).Append(" ig=").Append(cand.InGoal ? 1 : 0);
                shown++;
            }
            return "可负担 " + afford + " 个 / 其中能解锁 " + withUnlock + " 个" +
                   (sb.Length == 0 ? "" : " → " + sb.ToString());
        }

        /// <summary>
        /// 「游戏判定已解锁、插件却没把它放进闭包」的目标节点，最多列 top 个。
        /// 正常情况下应该返回「无」——出现内容就说明闭包口径和游戏不一致（典型：前置 need 语义读错），
        /// 会导致明明能买的链头节点被当成买不到，推图在整个活动期间一动不动。
        /// </summary>
        private string DescribeUnlockedOutsideClosure(int top)
        {
            var sb = new StringBuilder();
            int shown = 0, total = 0;
            for (int i = 0; i < _nodes.Length; i++)
            {
                Node nd = _nodes[i];
                if (!nd.TargetEligible || nd.Owned >= 0.5 || nd.Reachable) continue;
                if (nd.Locked) continue;      // 游戏自己锁着的不算（那是真买不到）
                total++;
                if (shown >= top) continue;
                if (sb.Length > 0) sb.Append(" · ");
                sb.Append(nd.Id);
                sb.Append("(").Append(nd.ExtOk ? "可达判定失败" : nd.ExtReason).Append(")");
                shown++;
            }
            if (total == 0) return "无";
            if (total > shown) sb.Append(" · 其余 ").Append(total - shown).Append(" 项");
            return sb.ToString();
        }

        /// <summary>闭包外目标的「卡在哪个前置上」分布（按条数降序取前 top 个）。</summary>
        private string DescribeLockedReasons(int top)
        {
            if (_lockedReasons.Count == 0) return "无（闭包外没有目标）";
            var order = new List<string>(_lockedReasonOrder);
            order.Sort((a, b) => _lockedReasons[b].CompareTo(_lockedReasons[a]));
            var sb = new StringBuilder();
            int taken = order.Count < top ? order.Count : top;
            for (int k = 0; k < taken; k++)
            {
                if (k > 0) sb.Append(" · ");
                sb.Append(order[k]).Append(" 未满足 ").Append(_lockedReasons[order[k]]).Append(" 项");
            }
            if (order.Count > taken) sb.Append(" · 其余 ").Append(order.Count - taken).Append(" 种原因");
            return sb.ToString();
        }

        /// <summary>某个条目 id 当前的拥有数；全表里找不到这个 id 时返回 -1（与游戏 BigOwned 缺失一致）。</summary>
        private double OwnedOf(string id)
        {
            double o;
            return id != null && _ownedById.TryGetValue(id, out o) ? o : -1.0;
        }

        /// <summary>
        /// 读 ItemInfo.required（Req[]：id / need / type）。required 是静态数据，按条目 id 缓存；
        /// 元素类型按真实类型反射，不假设字段顺序或名称大小写。
        /// </summary>
        private ReqDef[] GetRequirements(object item, string id)
        {
            ReqDef[] cached;
            if (id != null && _reqCache.TryGetValue(id, out cached)) return cached;
            ReqDef[] list = EmptyReqs;
            try
            {
                if (_fReqField != null && item != null)
                {
                    Array arr = _fReqField.GetValue(item) as Array;
                    if (arr != null && arr.Length > 0)
                    {
                        Type et = arr.GetType().GetElementType();
                        if (et != null && et != _reqElemType)
                        {
                            _reqElemType = et;
                            _fReqId = et.GetField("id", BindingFlags.Public | BindingFlags.Instance);
                            _fReqNeed = et.GetField("need", BindingFlags.Public | BindingFlags.Instance);
                            _fReqType = et.GetField("type", BindingFlags.Public | BindingFlags.Instance);
                        }
                        list = new ReqDef[arr.Length];
                        int w = 0;
                        for (int i = 0; i < arr.Length; i++)
                        {
                            object el = arr.GetValue(i);
                            if (el == null) continue;
                            var d = new ReqDef();
                            d.Id = _fReqId == null ? "" : (_fReqId.GetValue(el) as string ?? "");
                            if (d.Id.Length == 0) continue;
                            d.Need = _fReqNeed == null ? 0.0 : ToDouble(_fReqNeed.GetValue(el));
                            d.Kind = _fReqType == null ? "NORM" : ((_fReqType.GetValue(el) ?? "NORM").ToString());
                            list[w++] = d;
                        }
                        if (w != list.Length) Array.Resize(ref list, w);
                    }
                }
            }
            catch { list = EmptyReqs; }
            if (id != null) _reqCache[id] = list;
            return list;
        }

        private static int[] EnsureIntArr(int[] buf, int n)
        {
            if (buf == null || buf.Length < n) return new int[n];
            for (int i = 0; i < n; i++) buf[i] = 0;
            return buf;
        }

        private static double[] EnsureDouble(double[] buf, int n)
        {
            if (buf == null || buf.Length < n) return new double[n];
            return buf;
        }

        private static bool[] EnsureBool(bool[] buf, int n)
        {
            if (buf == null || buf.Length < n) return new bool[n];
            return buf;
        }

        /// <summary>
        /// 目标口径（清空进度只算这些）：BASE 节点，且 category ∈ {RESEARCH, RESEARCH_TECH, TROPHY}。
        /// 与游戏内 EventResearchStore 面板一致（实测真实存档：该口径共 1085 项）。
        /// </summary>
        internal static bool IsTargetNode(string nodeType, string category)
        {
            if (nodeType != "BASE") return false;
            return category == "RESEARCH" || category == "RESEARCH_TECH" || category == "TROPHY";
        }

        /// <summary>
        /// 生成器（物品）类别白名单的反面：这些类别要么不是货币产出条目，要么没有可重复购买的语义，
        /// 一律当不了生成器。其余类别（含 RESEARCH/TROPHY 面板节点）都可以。
        /// </summary>
        internal static bool GeneratorCategoryAllowed(string category)
        {
            if (string.IsNullOrEmpty(category)) return false;
            switch (category.ToUpperInvariant())
            {
                case "ASCENSION":
                case "NONE":
                case "STAT":
                case "ACHIEVEMENT":
                case "GAME_STATE":
                case "STORE":
                    return false;
            }
            return true;
        }

        private void EnsureScratch(int n)
        {
            if (_remain.Length < n) _remain = new bool[n];
            if (_buyable.Length < n) _buyable = new bool[n];
            if (_remainScratch.Length < n) _remainScratch = new bool[n];
        }

        // 把 Node[] 投影成纯值模型：推演核心只认这些数组，不碰游戏对象。
        private void BuildModel()
        {
            int n = _nodes.Length;
            RolloutModel m = _model;
            m.Count = n;
            if (m.CostLog.Length < n)
            {
                m.CostLog = new double[n];
                m.MultLog = new double[n];
                m.UnitIncome = new double[n];
                m.SlotOf = new int[n];
                m.ScratchCost = new double[n];
            }
            if (m.RepeatInit.Length < n)
            {
                m.RepeatInit = new int[n];
                m.Repeat = new int[n];
            }
            var bySlot = new List<int>[4];
            for (int s = 0; s < 4; s++) bySlot[s] = new List<int>();
            for (int i = 0; i < n; i++)
            {
                Node node = _nodes[i];
                m.CostLog[i] = node.CostLog;
                m.SlotOf[i] = node.SlotIdx;
                m.MultLog[i] = Math.Log10(node.Mult > 1.0 ? node.Mult : 1.15);
                m.UnitIncome[i] = node.UnitIncomeLog;
                m.RepeatInit[i] = node.Repeatable ? node.RepeatLeft : 0;
            }
            for (int s = 0; s < 4; s++) m.IncomeGrowth[s] = _incomeGrowth[s];
            m.Horizon = (_simLeftValid && _simLeftSeconds > 0) ? _simLeftSeconds : double.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                Node node = _nodes[i];
                // 进推演动作池的只有「闭包内 且（还要买的目标 或 可反复买的生成器）」：
                // 闭包外的节点既不在分母里也不该被真买，留在池里只会拖慢扫描并污染推演。
                if (node.Reachable && (node.InGoal || node.Repeatable)) bySlot[node.SlotIdx].Add(i);
            }
            for (int s = 0; s < 4; s++) m.SlotNodes[s] = bySlot[s].ToArray();

            // 产量效果边：买 i 之后，受益条目所在槽位的收入乘 10^log10(1+production)。
            // 只保留受益条目也在节点集合里的情况（外部条目的产量本来就没进我们的收入模型）。
            if (m.EffStart.Length < n + 1) m.EffStart = new int[n + 1];
            for (int i = 0; i <= n; i++) m.EffStart[i] = 0;
            int effTotal = 0;
            for (int i = 0; i < n; i++)
            {
                Node nd = _nodes[i];
                if (nd.EffIds == null || nd.EffIds.Length == 0) continue;
                for (int k = 0; k < nd.EffIds.Length; k++)
                {
                    int ti;
                    if (!_nodeIndexById.TryGetValue(nd.EffIds[k], out ti)) continue;
                    effTotal++;
                }
                m.EffStart[i + 1] = effTotal;
            }
            if (m.EffTarget.Length < effTotal)
            {
                m.EffTarget = new int[effTotal];
                m.EffBoostLog = new double[effTotal];
            }
            int effCur = 0;
            for (int i = 0; i < n; i++)
            {
                Node nd = _nodes[i];
                if (nd.EffIds == null || nd.EffIds.Length == 0) continue;
                for (int k = 0; k < nd.EffIds.Length; k++)
                {
                    int ti;
                    if (!_nodeIndexById.TryGetValue(nd.EffIds[k], out ti)) continue;
                    m.EffTarget[effCur] = ti;
                    m.EffBoostLog[effCur] = Math.Log10(1.0 + nd.EffProd[k]);
                    effCur++;
                }
            }
        }

        // 单位产量（每买 1 件增加的每秒收入，log10）。src 记录最终用的是哪条来源，供诊断/探针核对。
        // 顺序：owned>0 用 output/owned 反推 → 否则依次试 _baseIncomeRate / baseIncomeRate / readIncomeRate，
        // 每个都乘上 PayoutMultiplier()。任何一个来源读不出来都不再直接放弃，而是继续试下一个。
        private double UnitIncomeLog(Type itemType, object item, int slotIdx, double owned, out string src)
        {
            return UnitIncomeLog(itemType, item, slotIdx, owned, out src, null);
        }

        private double UnitIncomeLog(Type itemType, object item, int slotIdx, double owned, out string src, List<string> steps)
        {
            src = "none";
            object output = ReadMember(itemType, item, "output");
            if (steps != null) steps.Add("output: " + DescribeCry(output));
            if (owned > 0 && output != null)
            {
                double l = SlotLog10Prefer(output, slotIdx);
                if (steps != null) steps.Add("  owned=" + owned.ToString("0.###", CultureInfo.InvariantCulture) + " → output/owned = " + FormatLog(l - Math.Log10(owned)));
                if (l > NegInf) { src = "output/owned"; return l - Math.Log10(owned); }
            }

            double payoutRaw = PayoutMultiplierCached(itemType, item);
            double payoutLog = payoutRaw > 0 ? Math.Log10(payoutRaw) : 0;
            if (steps != null) steps.Add("PayoutMultiplier() = " + RawText(payoutRaw) + " → log = " + FormatLog(payoutLog));

            string[] names = { "_baseIncomeRate", "baseIncomeRate", "readIncomeRate" };
            for (int i = 0; i < names.Length; i++)
            {
                object basis = ReadMember(itemType, item, names[i]);
                if (steps != null) steps.Add(names[i] + ": " + DescribeCry(basis));
                if (basis == null) continue;
                double b = SlotLog10Prefer(basis, slotIdx);
                if (steps != null) steps.Add("  取最佳槽 = " + FormatLog(b));
                if (b <= NegInf) continue;
                src = names[i] + "×payout";
                return b + payoutLog;
            }

            if (steps != null) steps.Add("全部来源读不出 → 单位收入 = -inf（推演里按「买了不涨收入」处理）");
            return NegInf;
        }

        /// <summary>每买 1 件能加的收入（对数）。已拥有时用 output/owned 现算（唯一会随购买变化的量），
        /// 否则用静态缓存里的「基础收入 × payout」，按 cost 所在槽优先取。</summary>
        private static double UnitIncomeDynamic(ItemStatic si, object output, int slotIdx, double owned, out string src)
        {
            if (owned > 0 && output != null)
            {
                double l = SlotLog10Prefer(output, slotIdx);
                if (l > NegInf) { src = "output/owned"; return l - Math.Log10(owned); }
            }
            double b = si.BaseBySlot[slotIdx];
            if (b > NegInf) { src = si.BaseSrc; return b; }
            for (int s = 0; s < 4; s++)
            {
                if (s == slotIdx) continue;
                b = si.BaseBySlot[s];
                if (b > NegInf) { src = si.BaseSrc; return b; }
            }
            src = "none";
            return NegInf;
        }

        // ---- 游戏口径的收入来源：ItemInfo.incomeRate() / incomeIncreaseFromPurchase(1) ----
        // 两者都是「返回 Cry（8 槽）的实例方法」，普通条目上 output 是 JSON 静态声明值、活动里的
        // lte_computer_r_* / TROPHY 条目直接是 0，所以 output 不能当每秒收入用。
        private MethodInfo _mIncomeRate, _mIncomeInc;

        /// <summary>一条条目的游戏口径收入读数（四槽 log10）。按 owned 失效，换场景/超 TTL 整体清空。</summary>
        private sealed class IncomeReading
        {
            public double Owned = double.NaN;
            public bool RateTried, RateOk;
            public bool IncTried, IncOk;
            public string RateFail = "", IncFail = "";
            public readonly double[] RateLog = { NegInf, NegInf, NegInf, NegInf };
            public readonly double[] IncLog = { NegInf, NegInf, NegInf, NegInf };
        }

        private readonly Dictionary<object, IncomeReading> _incomeCache = new Dictionary<object, IncomeReading>();

        /// <summary>取（必要时新建）该条目在 owned 下的读数槽位；owned 变了就作废重读。</summary>
        /// <remarks>缓存的整体失效（换场景 / 超 TTL）由 GetItemStatic 负责，它在快照循环里先于本方法调用。</remarks>
        private IncomeReading GetIncomeReading(object item, double owned)
        {
            IncomeReading r;
            if (_incomeCache.TryGetValue(item, out r) && Math.Abs(r.Owned - owned) <= 1e-9) return r;
            if (r == null) { r = new IncomeReading(); _incomeCache[item] = r; }
            r.Owned = owned;
            r.RateTried = r.RateOk = false; r.RateFail = "";
            r.IncTried = r.IncOk = false; r.IncFail = "";
            for (int s = 0; s < 4; s++) { r.RateLog[s] = NegInf; r.IncLog[s] = NegInf; }
            return r;
        }

        /// <summary>每秒实际收入（已拥有条目用）。只在 owned>0 时调用。</summary>
        private bool EnsureIncomeRate(Type itemType, object item, IncomeReading r)
        {
            if (r == null) return false;
            if (r.RateTried) return r.RateOk;
            r.RateTried = true;
            r.RateOk = TryCallCryMethod(itemType, item, ref _mIncomeRate, "incomeRate", 0, r.RateLog, out r.RateFail);
            return r.RateOk;
        }

        /// <summary>每买 1 件带来的边际每秒收入。</summary>
        private bool EnsureIncomeInc(Type itemType, object item, IncomeReading r)
        {
            if (r == null) return false;
            if (r.IncTried) return r.IncOk;
            r.IncTried = true;
            r.IncOk = TryCallCryMethod(itemType, item, ref _mIncomeInc, "incomeIncreaseFromPurchase", 1, r.IncLog, out r.IncFail);
            return r.IncOk;
        }

        /// <summary>反射调一个「返回 Cry 的实例方法」并取四槽 log10。方法缺失/返回 null/抛异常都返回 false，绝不外抛。</summary>
        private bool TryCallCryMethod(Type itemType, object item, ref MethodInfo cache, string name, int paramCount, double[] dst, out string fail)
        {
            fail = "";
            for (int s = 0; s < 4; s++) dst[s] = NegInf;
            if (item == null) { fail = "item=null"; return false; }
            try
            {
                if (cache == null || cache.DeclaringType != itemType) cache = PickMethod(itemType, name, paramCount);
                if (cache == null) { fail = "方法缺失"; return false; }
                object[] args = paramCount == 0 ? null : new object[] { 1 };
                object cry = cache.Invoke(item, args);
                if (cry == null) { fail = "返回 null"; return false; }
                for (int s = 0; s < 4; s++) dst[s] = CrySlotLog10(cry, SlotNames[s]);
                return true;
            }
            catch (TargetInvocationException ex)
            {
                Exception inner = ex.InnerException ?? ex;
                fail = inner.GetType().Name + " " + inner.Message;
                return false;
            }
            catch (Exception ex) { fail = ex.GetType().Name + " " + ex.Message; return false; }
        }

        /// <summary>每买 1 件带来的每秒收入（log10）：游戏口径 incomeIncreaseFromPurchase(1) 的该条目成本槽。
        /// 读不出来才退回旧口径（UnitIncomeDynamic：output/owned 或 静态基础收入×payout），并计入降级计数。</summary>
        private double UnitIncomeLogFor(Type itemType, object item, ItemStatic si, IncomeReading r, int slotIdx, double owned, out string src)
        {
            if (EnsureIncomeInc(itemType, item, r))
            {
                double l = r.IncLog[slotIdx];
                // 补上「点击收益同步上涨」那一半：活动里点击值随强化等级涨，
                // 而 incomeIncreaseFromPurchase 只算了产量。比值来自本轮快照的实测收入结构。
                double boost = slotIdx >= 0 && slotIdx < 4 ? _incomeBoostLog[slotIdx] : 0.0;
                if (l > NegInf)
                {
                    _profIncHits++;
                    src = boost > 0 ? "incomeIncreaseFromPurchase(1)+点击增量" : "incomeIncreaseFromPurchase(1)";
                    return l + boost;
                }
                // 少数条目收入落在别的槽（成本与收入不同槽）：取任意非零槽，别把生成器判成「买了不涨」
                for (int s = 0; s < 4; s++)
                {
                    l = r.IncLog[s];
                    if (l > NegInf) { _profIncHits++; src = "incomeIncreaseFromPurchase(1)·改槽" + SlotNames[s]; return l; }
                }
            }
            _profIncFallbacks++;
            object output = owned > 0 ? ReadMember(itemType, item, "output") : null;
            double v = UnitIncomeDynamic(si, output, slotIdx, owned, out src);
            src = src == "none" ? "兜底:none" : "兜底:" + src;
            return v;
        }

        private static string RawText(double v)
        {
            if (double.IsNaN(v)) return "NaN（方法不可调用）";
            if (double.IsInfinity(v)) return v > 0 ? "+inf" : "-inf";
            return v.ToString("0.######", CultureInfo.InvariantCulture);
        }

        /// <summary>诊断用：不买分支的预计用时。推演退化（0 / 撞顶）时说清楚，别写「0 秒」误导排查。</summary>
        private string FormatWaitBranch()
        {
            if (double.IsNaN(_decisionWait) || double.IsPositiveInfinity(_decisionWait)) return "无法估算";
            if (_decisionWait <= 0.0 && _goalCount > 0) return "推演退化（0 秒），见预计清空用时";
            return FormatDuration(_decisionWait);
        }

        /// <summary>诊断：多少个节点带产量效果、最大倍率多少（活动里「买升级让生成器翻倍」就靠它）。</summary>
        private string DescribeEffects()
        {
            int nodes = 0, edges = 0;
            double maxBoost = 0;
            for (int i = 0; i < _nodes.Length; i++)
            {
                Node nd = _nodes[i];
                if (nd.EffIds == null || nd.EffIds.Length == 0) continue;
                nodes++;
                for (int k = 0; k < nd.EffIds.Length; k++)
                {
                    if (!_nodeIndexById.ContainsKey(nd.EffIds[k])) continue;
                    edges++;
                    if (nd.EffProd[k] > maxBoost) maxBoost = nd.EffProd[k];
                }
            }
            return nodes + " 个节点 / " + edges + " 条边 / 最大 ×" +
                   (1.0 + maxBoost).ToString("0.#", CultureInfo.InvariantCulture);
        }

        private string DescribeIncomeGrowth()
        {
            var sb = new StringBuilder();
            for (int s = 0; s < 4; s++)
            {
                if (s > 0) sb.Append(" · ");
                double perMin = _incomeGrowth[s] * 60.0;
                sb.Append(SlotNames[s]).Append('=').Append(perMin.ToString("0.###", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private static string DescribeSlotLogs(bool ok, double[] log)
        {
            if (!ok) return "-";
            var sb = new StringBuilder();
            for (int s = 0; s < 4; s++)
            {
                if (s > 0) sb.Append(' ');
                sb.Append(SlotNames[s]).Append('=').Append(FormatLog(log[s]));
            }
            return sb.ToString();
        }

        // Cry 四槽的一次性快照描述（诊断/探针用）
        private static string DescribeCry(object cry)
        {
            if (cry == null) return "null";
            var sb = new StringBuilder(cry.GetType().Name);
            for (int s = 0; s < 4; s++)
            {
                sb.Append(' ').Append(SlotNames[s]).Append('=').Append(FormatLog(CrySlotLog10(cry, SlotNames[s])));
            }
            return sb.ToString();
        }

        private static double SlotLog10Prefer(object cry, int slotIdx)
        {
            double l = CrySlotLog10(cry, SlotNames[slotIdx]);
            if (l > NegInf) return l;
            for (int s = 0; s < 4; s++)
            {
                if (s == slotIdx) continue;
                l = CrySlotLog10(cry, SlotNames[s]);
                if (l > NegInf) return l;
            }
            return NegInf;
        }

        // PayoutMultiplier() 的原始返回值；方法不可调用时返回 NaN（与「返回 0」区分开，否则诊断看不出来）
        private double PayoutMultiplierRaw(Type itemType, object item)
        {
            try
            {
                if (_mPayout == null || _mPayout.DeclaringType != itemType)
                    _mPayout = itemType.GetMethod("PayoutMultiplier", All);
                if (_mPayout == null) return double.NaN;
                long pTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                try { return PayoutMultiplierInvoke(item, _mPayout); }
                finally
                {
                    _profPayoutMs += (System.Diagnostics.Stopwatch.GetTimestamp() - pTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    _profPayoutCalls++;
                }
            }
            catch { return double.NaN; }
        }

        private double PayoutMultiplierInvoke(object item, MethodInfo m)
        {
            try
            {
                // 实测签名：public double PayoutMultiplier(bool showDebug = false)，1 个带默认值的参数。
                ParameterInfo[] ps = m.GetParameters();
                object result;
                if (ps.Length == 0)
                {
                    result = m.Invoke(item, null);
                }
                else if (ps.Length == 1)
                {
                    object arg = ps[0].HasDefaultValue
                        ? ps[0].DefaultValue
                        : (ps[0].ParameterType == typeof(bool) ? (object)false : Activator.CreateInstance(ps[0].ParameterType));
                    result = m.Invoke(item, new object[] { arg });
                }
                else return double.NaN;
                return ToDouble(result);
            }
            catch { return double.NaN; }
        }

        private MethodInfo _mPayout;

        // PayoutMultiplier() 是游戏里一次实打实的计算（实测 ~60 µs/次，全表要 93 ms）。
        // 它只随「全局产量倍数」变化，与买没买这一条无关，所以按条目缓存一个 TTL，
        // 换场景/超时后整体失效。买下之后该条目走 output/owned 分支，不再用这份缓存值。
        private const float PayoutCacheSeconds = 30f;
        private readonly Dictionary<object, double> _payoutCache = new Dictionary<object, double>();
        private float _payoutStamp = -1f;

        private double PayoutMultiplierCached(Type itemType, object item)
        {
            float now;
            try { now = Time.realtimeSinceStartup; } catch { now = 0f; }
            if (_payoutStamp < 0f || now < _payoutStamp || now - _payoutStamp > PayoutCacheSeconds)
            {
                _payoutCache.Clear();
                _incomeCache.Clear();
                _payoutStamp = now;
            }
            double v;
            if (_payoutCache.TryGetValue(item, out v)) { _profPayoutHits++; return v; }
            v = PayoutMultiplierRaw(itemType, item);
            _payoutCache[item] = v;
            return v;
        }

        /// <summary>条目里与「买没买」无关的静态部分：类别/名字/倍数/单位收入基础值。
        /// 全表 3172 条每次决策都重读一遍反射要 ~100 ms，缓存后只读 owned/locked/cost 这类动态字段。</summary>
        private sealed class ItemStatic
        {
            public string Category = "";
            public string NodeType = "";
            public string Name = "";
            public string BaseSrc = "none";
            public double Mult = 1.15;
            public bool TargetEligible;
            public bool GenAllowed;
            public readonly double[] BaseBySlot = { NegInf, NegInf, NegInf, NegInf };
        }

        private readonly Dictionary<object, ItemStatic> _statics = new Dictionary<object, ItemStatic>();
        private IDictionary _staticsOwner;   // 缓存挂在哪个 items 字典上（换场景 = 换字典 = 整体失效）

        private ItemStatic GetItemStatic(Type itemType, object item, IDictionary dict)
        {
            ItemStatic si;
            // 静态缓存与 payout 缓存共用同一个 TTL：全局产量倍数变了，基础收入就得重算。
            float now;
            try { now = Time.realtimeSinceStartup; } catch { now = 0f; }
            if (_payoutStamp < 0f || now < _payoutStamp || now - _payoutStamp > PayoutCacheSeconds)
            {
                _statics.Clear();
                _staticsOwner = dict;
                _payoutCache.Clear();
                _incomeCache.Clear();
                _payoutStamp = now;
            }
            else if (!ReferenceEquals(_staticsOwner, dict)) { _statics.Clear(); _staticsOwner = dict; _incomeCache.Clear(); }
            if (_statics.TryGetValue(item, out si)) return si;

            si = new ItemStatic();
            si.Category = ReadEnumName(itemType, item, "category");
            si.NodeType = ReadEnumName(itemType, item, "nodeType");
            si.Name = ReadDisplayName(itemType, item);
            double mult = ReadNumber(itemType, item, "multiplier");
            si.Mult = mult > 1.0 ? mult : 1.15;
            si.TargetEligible = IsTargetNode(si.NodeType, si.Category);
            si.GenAllowed = GeneratorCategoryAllowed(si.Category);

            // 每买 1 件能加多少收入：基础收入速率 × PayoutMultiplier()，按四个槽位各存一份，
            // 到时候按 cost 落在哪个槽来取（不预先钉死槽位，避免基础收入与价格不同槽时取错）。
            double payoutRaw = PayoutMultiplierCached(itemType, item);
            double payoutLog = payoutRaw > 0 ? Math.Log10(payoutRaw) : 0;
            string[] names = { "_baseIncomeRate", "baseIncomeRate", "readIncomeRate" };
            for (int i = 0; i < names.Length; i++)
            {
                object basis = ReadMember(itemType, item, names[i]);
                if (basis == null) continue;
                bool any = false;
                for (int s = 0; s < 4; s++)
                {
                    double b = CrySlotLog10(basis, SlotNames[s]);
                    if (b <= NegInf) continue;
                    si.BaseBySlot[s] = b + payoutLog;
                    any = true;
                }
                if (any) { si.BaseSrc = names[i] + "×payout"; break; }
            }

            _statics[item] = si;
            return si;
        }

        private int _profPayoutHits;
        private double _profUnitIncMs;   // 诊断用：快照里 UnitIncomeLog 累计耗时
        private double _profPayoutMs;    // 诊断用：其中 PayoutMultiplier() 反射调用累计耗时
        private int _profPayoutCalls;
        private int _profIncHits;         // 诊断用：本轮单位收入走 incomeIncreaseFromPurchase(1) 的条目数
        private int _profIncFallbacks;    // 诊断用：其中退回 output/静态兜底 的条目数
        private int _profAffordHits;      // 诊断用：本轮真去问了游戏「买得起吗」的条目数
        private int _profAffordFallbacks; // 诊断用：其中降级成「该槽够钱」的条目数

        // ==================================================================
        // 数学：全程 log10
        // ==================================================================
        internal static double LogAdd(double x, double y)
        {
            if (double.IsNaN(x) || x <= NegInf) return (double.IsNaN(y) || y <= NegInf) ? NegInf : y;
            if (double.IsNaN(y) || y <= NegInf) return x;
            double hi = x > y ? x : y;
            double lo = x > y ? y : x;
            double d = hi - lo;
            if (d > 17.0) return hi;
            return hi + Math.Log10(1.0 + Math.Pow(10.0, -d));
        }

        internal static double LogSub(double x, double y)
        {
            if (double.IsNaN(x) || x <= NegInf) return NegInf;
            if (double.IsNaN(y) || y <= NegInf) return x;
            if (x <= y) return NegInf;
            double d = x - y;
            if (d > 17.0) return x;
            return x + Math.Log10(1.0 - Math.Pow(10.0, -d));
        }

        /// <summary>
        /// TimeToReach 的对数版（log10 秒）。只用于 Rollout 里「挑最早到达的节点」的内部比较：
        /// 一趟扫描只做便宜浮点运算，最后只对胜者算一次 TimeToReach，避免每步 N 次 Math.Pow。
        /// 单调性与 TimeToReach 一致（t 越大 log10(t) 越大），并同样按 TimeCap 封顶。
        /// </summary>
        internal static double TimeToReachLog(double bankLog, double incomeLog, double costLog)
        {
            if (costLog <= NegInf) return double.NegativeInfinity;
            double delta = costLog - bankLog;
            if (delta <= 0) return double.NegativeInfinity;
            if (double.IsNaN(incomeLog) || incomeLog <= NegInf) return double.PositiveInfinity;
            double tl;
            if (delta > 15.0)
            {
                tl = Math.Min(costLog - incomeLog, 300.0);
            }
            else
            {
                // log10(10^(bankLog-incomeLog) * (10^delta - 1))
                tl = Math.Min(bankLog - incomeLog, 300.0) + delta + Math.Log10(1.0 - Math.Pow(10.0, -delta));
            }
            if (double.IsNaN(tl)) return double.PositiveInfinity;
            const double capLog = 18.0; // TimeCap = 1e18
            return tl > capLog ? capLog : tl;
        }

        /// <summary>
        /// 收入按「每槽增长率」复利时的到达时间（秒）。
        /// bank(t) = B + I*(10^{g t} - 1)/(g*ln10)，解出
        ///   g*t = log10( 1 + (C-B)*g*ln10 / I )
        /// g=0 时退化为线性的 TimeToReach。
        /// </summary>
        internal static double TimeToReachGrow(double bankLog, double incomeLog, double costLog, double growth)
        {
            if (costLog <= NegInf) return 0;
            if (growth <= 0 || double.IsNaN(growth)) return TimeToReach(bankLog, incomeLog, costLog);
            double delta = costLog - bankLog;
            if (delta <= 0) return 0;
            if (double.IsNaN(incomeLog) || incomeLog <= NegInf) return double.PositiveInfinity;

            // 复利项：k = g * ln10 / I，t = log10(1 + (C-B)*k) / g
            double kLog = Math.Log10(growth * Math.Log(10.0)) - incomeLog;   // log10(k)
            double t;
            if (delta > 12.0)
            {
                // C 远大于 B：(C-B)*k ≈ C*k，取对数避免 10^delta 溢出
                double r = costLog + kLog;                                   // log10((C-B)*k)
                t = (r > 300.0 ? 300.0 : r) / growth;
            }
            else
            {
                double cb = Math.Pow(10.0, costLog) - Math.Pow(10.0, bankLog);
                double r = cb * Math.Pow(10.0, kLog);
                if (r <= 0 || double.IsNaN(r)) return TimeToReach(bankLog, incomeLog, costLog);
                t = Math.Log10(1.0 + r) / growth;
            }
            if (double.IsNaN(t) || t < 0) return 0;
            return t > TimeCap ? TimeCap : t;
        }

        // 攒够 costLog 所需秒数
        internal static double TimeToReach(double bankLog, double incomeLog, double costLog)
        {
            if (costLog <= NegInf) return 0;
            double delta = costLog - bankLog;
            if (delta <= 0) return 0;
            if (double.IsNaN(incomeLog) || incomeLog <= NegInf) return double.PositiveInfinity;
            double t;
            if (delta > 15.0)
                t = Math.Pow(10.0, Math.Min(costLog - incomeLog, 300.0));
            else
                t = Math.Pow(10.0, Math.Min(bankLog - incomeLog, 300.0)) * (Math.Pow(10.0, delta) - 1.0);
            if (double.IsNaN(t) || t < 0) return 0;
            if (t > TimeCap) t = TimeCap;
            return t;
        }

        private RolloutResult RolloutCurrent()
        {
            int n = _nodes.Length;
            Array.Copy(_banks, _banksScratch, 4);
            Array.Copy(_income, _incomeScratch, 4);
            Array.Copy(_remain, _remainScratch, n);
            // 传 NaN：让 Rollout 自己先算一次「不买生成器」的基准推演，把它的用时当作回本收手的门槛
            return Rollout(_model, _banksScratch, _incomeScratch, _remainScratch, _goalCount, -1, double.NaN);
        }

        // 候选推演：把「现在买下 cand」这一动作落进去，再推演剩余部分。
        // cand 是目标节点 → 进度 -1、remaining=false；cand 只是生成器 → 进度不变、可买次数 -1。
        private RolloutResult RolloutAfterBuy(int cand)
        {
            int n = _nodes.Length;
            Array.Copy(_banks, _banksScratch, 4);
            Array.Copy(_income, _incomeScratch, 4);
            Array.Copy(_remain, _remainScratch, n);

            Node node = _nodes[cand];
            int s = node.SlotIdx;
            _banksScratch[s] = LogSub(_banksScratch[s], node.CostLog);
            _incomeScratch[s] = LogAdd(_incomeScratch[s], node.UnitIncomeLog);

            int preGen = -1;          // 已作为生成器买过 1 次 → 推演里它的可买次数要少 1
            int left = _goalCount;
            if (node.InGoal)
            {
                _remainScratch[cand] = false;
                left = _goalCount - 1;
                if (left <= 0)
                {
                    RolloutResult done;
                    done.Seconds = 0; done.Bought = 1; done.Left = 0; done.GenBuys = 0; done.Baseline = 0;
                    return done;
                }
            }
            else if (node.Repeatable)
            {
                preGen = cand;
            }
            // 复用本轮决策算好的门槛（_genWindowSeconds）：近似口径，省掉每个候选重算一次基准推演
            return Rollout(_model, _banksScratch, _incomeScratch, _remainScratch, left, preGen, _genWindowSeconds, cand);
        }

        /// <summary>
        /// 回本收手的门槛（log10 秒）：只有「回本时间 &lt; 剩余待完成总时长」才继续买生成器。
        /// 剩余总时长 = 基准推演用时 - 本次推演已用时间（近似的剩余量，随推演推进单调收缩）。
        /// </summary>
        internal static double GenLimitLog(double genWindowSeconds, double elapsed)
        {
            if (double.IsNaN(genWindowSeconds) || double.IsInfinity(genWindowSeconds)) return double.PositiveInfinity;
            double win = genWindowSeconds - elapsed;
            if (win <= 1.0) return double.NegativeInfinity;   // 只剩不到 1 秒，再怎么买也回不了本
            return Math.Log10(win);
        }

        /// <summary>生成器给推演追加的步数预算（没有生成器时返回 0 → 推演与改动前完全一致）。</summary>
        private static int GenStepAllowance(RolloutModel m, int n)
        {
            int[] init = m.RepeatInit;
            if (init == null || init.Length == 0) return 0;
            int len = init.Length < n ? init.Length : n;
            int total = 0;
            for (int i = 0; i < len; i++) total += init[i];
            if (total <= 0) return 0;
            return total < RolloutMaxSteps ? total : RolloutMaxSteps;
        }

        /// <summary>
        /// 在一个槽位里挑「最早到达」的一条（gen=false 挑剩余目标，gen=true 挑值得买的生成器）。
        /// 到达时间对 costLog 严格单调递增（同一槽位内 bank/income 固定），所以不必逐条算对数：
        ///   · 已经够钱的（costLog &lt;= bank）到达时间为 -inf，扫描序第一个就是胜者（与原逐条比较一致）；
        ///   · 否则 costLog 最小的那条最早（并列取下标小的，与原实现一致）。
        /// 只有结果撞上 TimeCap 封顶（&gt;= 12）时才回退到逐条精确比较 —— 也就是「全都不可估算」的极少数场景。
        /// </summary>
        private static int PickEarliest(RolloutModel m, int[] idx, bool[] remaining, int[] repeat, bool gen,
                                        double bankLog, double incomeLog, double genLimitLog,
                                        int[] unmet, bool[] extOk, out double timeLog)
        {
            timeLog = double.PositiveInfinity;
            if (idx == null) return -1;
            double[] cost = m.ScratchCost;
            int affordable = -1;      // 扫描序第一个「已经够钱」的
            int cheapest = -1;
            double cheapestCost = double.PositiveInfinity;
            double[] unit = gen ? m.UnitIncome : null;
            for (int k = 0; k < idx.Length; k++)
            {
                int i = idx[k];
                if (unmet != null && unmet[i] > 0) continue;       // 前置还没满足：现在买不到
                if (extOk != null && !extOk[i]) continue;          // 被外部前置挡住：永远买不到
                if (gen)
                {
                    if (remaining[i]) continue;
                    if (repeat == null || repeat[i] <= 0) continue;
                    // 回本收手：回本秒数 = 10^(costLog - unitIncLog)，全程用 log 形式比较，避免 10^x 溢出
                    if (cost[i] - unit[i] >= genLimitLog) continue;
                }
                else if (!remaining[i]) continue;
                double c = cost[i];
                if (affordable < 0 && c <= bankLog) affordable = i;
                if (c < cheapestCost) { cheapestCost = c; cheapest = i; }
            }

            int win = affordable >= 0 ? affordable : cheapest;
            if (win < 0) return -1;
            if (affordable >= 0) { timeLog = double.NegativeInfinity; return win; }

            timeLog = TimeToReachLog(bankLog, incomeLog, cheapestCost);
            if (timeLog < 12.0) return win;

            // 被封顶：退回逐条精确比较，保证与「每步都算 TimeToReachLog」的老实现完全一致
            int best = -1;
            double bestLog = double.PositiveInfinity;
            for (int k = 0; k < idx.Length; k++)
            {
                int i = idx[k];
                if (unmet != null && unmet[i] > 0) continue;
                if (extOk != null && !extOk[i]) continue;
                if (gen)
                {
                    if (remaining[i]) continue;
                    if (repeat == null || repeat[i] <= 0) continue;
                    if (cost[i] - unit[i] >= genLimitLog) continue;
                }
                else if (!remaining[i]) continue;
                double d = TimeToReachLog(bankLog, incomeLog, cost[i]);
                if (d < bestLog) { bestLog = d; best = i; }
            }
            timeLog = bestLog;
            return best;
        }

        // 重扫某一个槽位的「最早到达」动作（胜者算一次 TimeToReachLog 即可）。
        // 动作池 = 剩余目标 ∪ 值得买的生成器：目标优先（并列时先推进度），生成器必须严格更早到达才顶掉目标。
        private static void ScanSlot(RolloutModel m, int s, double[] banks, double[] income, bool[] remaining, int[] repeat,
                                     double genLimitLog, int[] unmet, bool[] extOk)
        {
            int[] idx = m.SlotNodes[s];
            double bankLog = banks[s];
            double incomeLog = income[s];
            double targetLog, genLog;
            int target = PickEarliest(m, idx, remaining, repeat, false, bankLog, incomeLog, genLimitLog, unmet, extOk, out targetLog);
            int gen = PickEarliest(m, idx, remaining, repeat, true, bankLog, incomeLog, genLimitLog, unmet, extOk, out genLog);
            if (gen >= 0 && genLog < targetLog) { m.BestIdx[s] = gen; m.BestLog[s] = genLog; }
            else { m.BestIdx[s] = target; m.BestLog[s] = targetLog; }
        }

        /// <summary>
        /// 解锁传播（O(后继数)）：买下一个节点 → 它的每个后继 Have +1；Have 够 need 时该后继的 Unmet--，
        /// 归零即「变为可买」。返回值为「新解锁节点所在槽位」的位掩码，供调用方只重扫这几个槽。
        /// 每步只碰这一个节点的后继，绝不整表重扫。
        /// </summary>
        private static int PropagateUnlock(RolloutModel m, int node, int[] unmet, double[] have, bool[] extOk)
        {
            if (node < 0 || unmet == null || have == null) return 0;
            int mask = 0;
            int end = m.SuccStart[node + 1];
            for (int e = m.SuccStart[node]; e < end; e++)
            {
                int k = m.SuccNode[e];
                if (unmet[k] <= 0) continue;             // 已经可买（或已解锁）
                double need = m.SuccNeed[e];
                double h = have[e];
                if (h > need) continue;                  // 已满足（严格大于）
                h += 1.0;                                // 每次购买让该前置的 owned +1
                have[e] = h;
                if (!(h > need)) continue;
                unmet[k]--;
                if (unmet[k] == 0 && (extOk == null || extOk[k])) mask |= 1 << m.SlotOf[k];
            }
            return mask;
        }

        /// <summary>
        /// 「立刻买」是否优于（含等于）「继续等」。平局判买：升级节点不给收入，买它还会让银行变少，
        /// 于是两支推演常算出完全相同的用时；若要求严格更优，这类够钱的升级永远买不下去。
        /// </summary>
        internal static bool ShouldBuyNow(double best, double wait)
        {
            if (double.IsNaN(best) || double.IsPositiveInfinity(best)) return false;
            if (double.IsNaN(wait)) return best < double.PositiveInfinity;
            return best <= wait + 1e-9;
        }

        private static RolloutResult Unreachable(double t, int bought, int left)
        {
            RolloutResult r;
            r.Seconds = TimeCap;
            r.Bought = bought;
            r.Left = left;
            r.GenBuys = 0;
            r.Baseline = 0;
            return r;
        }

        /// <summary>
        /// 兜底挑选：两个推演分支都不可估算时，买「够钱 + 最早到达」的那个 goal。
        /// 到达时间相同时取花费更小的（先推进便宜的），再取下标更小的，结果确定。
        /// inGoal 必须已经排除已锁节点（由 IncludeInGoal 保证）。
        /// </summary>
        internal static int PickFallbackBuyIndex(double[] bankLog, double[] incomeLog, int[] slotOf, double[] costLog, bool[] inGoal, int count)
        {
            if (bankLog == null || incomeLog == null || slotOf == null || costLog == null || inGoal == null) return -1;
            int n = count;
            if (n < 0) return -1;
            if (bankLog.Length < 4 || slotOf.Length < n || costLog.Length < n || inGoal.Length < n) return -1;
            int best = -1;
            double bestTime = double.PositiveInfinity;
            double bestCost = double.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                if (!inGoal[i]) continue;
                int s = slotOf[i];
                if (s < 0 || s > 3) continue;
                if (bankLog[s] < costLog[i]) continue;      // 够钱才买
                double t = TimeToReach(bankLog[s], incomeLog[s], costLog[i]);
                if (double.IsNaN(t) || t >= TimeCap) continue;
                if (t < bestTime || (t == bestTime && costLog[i] < bestCost))
                {
                    bestTime = t;
                    bestCost = costLog[i];
                    best = i;
                }
            }
            return best;
        }

        /// <summary>
        /// 前向推演（不买生成器的简化入口，行为与加入生成器之前完全一致）。
        /// </summary>
        internal static RolloutResult Rollout(RolloutModel m, double[] banks, double[] income, bool[] remaining, int count)
        {
            return Rollout(m, banks, income, remaining, count, -1, double.NaN, -1);
        }

        /// <summary>带「已先买过一次生成器 preBoughtGen」的推演入口。</summary>
        internal static RolloutResult Rollout(RolloutModel m, double[] banks, double[] income, bool[] remaining, int count, int preBoughtGen)
        {
            return Rollout(m, banks, income, remaining, count, preBoughtGen, double.NaN, preBoughtGen);
        }

        /// <summary>
        /// 前向推演：纯计算，不碰游戏状态。banks/income/remaining 就地修改（调用方传副本）。
        /// 返回 RolloutResult：Seconds==TimeCap 表示不可估算，但 Bought/Left/GenBuys 仍然说明「最远推到第几步、
        /// 还剩几项、买了几次生成器」，上层据此区分「推演不下去」与「只是很慢」，并在两支都不可估算时走兜底购买。
        /// genWindowSeconds：回本收手的门槛（剩余待完成总时长）。NaN = 这里自己先跑一次「不买任何生成器」
        /// 的基准推演拿它的用时；&gt;0 = 复用调用方已经算好的值（同一轮决策的候选共用，省掉一次全量推演）。
        /// </summary>
        internal static RolloutResult Rollout(RolloutModel m, double[] banks, double[] income, bool[] remaining, int count, int preBoughtGen, double genWindowSeconds)
        {
            // 只带 preBoughtGen：那一买本身就是生成器购买，前置计数也要跟着 +1
            return Rollout(m, banks, income, remaining, count, preBoughtGen, genWindowSeconds, preBoughtGen);
        }

        /// <summary>
        /// 完整入口：preBoughtNode = 本轮「已经先买下」的节点（目标或生成器都算），
        /// 它的 owned 已经 +1，所以推演开始前先做一次解锁传播（把它的后继的 Unmet 减掉）。
        /// </summary>
        internal static RolloutResult Rollout(RolloutModel m, double[] banks, double[] income, bool[] remaining, int count,
                                             int preBoughtGen, double genWindowSeconds, int preBoughtNode)
        {
            int n = m.Count;
            int genSteps = GenStepAllowance(m, n);
            if (genSteps <= 0)
            {
                // 没有生成器：一步都不多走，结果与改动前逐位一致（回归基线）
                RolloutResult bare = RolloutCore(m, banks, income, remaining, count, preBoughtGen, false, 0, preBoughtNode);
                bare.Baseline = bare.Seconds;
                return bare;
            }

            double window = genWindowSeconds;
            if (double.IsNaN(window))
            {
                // 基准 = 「不买任何生成器、纯等收入买完目标」的用时；用副本跑，不能污染调用方的数组
                m.EnsureBaselineScratch(n);
                Array.Copy(banks, m.BaseBanks, 4);
                Array.Copy(income, m.BaseIncome, 4);
                Array.Copy(remaining, m.BaseRemain, n);
                RolloutResult baseline = RolloutCore(m, m.BaseBanks, m.BaseIncome, m.BaseRemain, count, preBoughtGen, false, 0, preBoughtNode);
                window = baseline.Seconds;
            }

            RolloutResult r = RolloutCore(m, banks, income, remaining, count, preBoughtGen, true, window, preBoughtNode);
            r.Baseline = window;
            return r;
        }

        private static RolloutResult RolloutCore(RolloutModel m, double[] banks, double[] income, bool[] remaining, int count,
                                                 int preBoughtGen, bool allowGen, double genWindowSeconds, int preBoughtNode)
        {
            int n = m.Count;
            int[] repeat = null;
            if (allowGen)
            {
                if (m.Repeat.Length < n) m.Repeat = new int[n];
                repeat = m.Repeat;
                int[] init = m.RepeatInit;
                int len = init == null ? 0 : init.Length;
                for (int i = 0; i < n; i++)
                {
                    int v = i < len ? init[i] : 0;
                    // 单次推演里同一物品的购买次数上限（生成器 50 次；喂前置时按 need+1 放宽到 RepeatBudgetCap）
                    repeat[i] = v > RepeatBudgetCap ? RepeatBudgetCap : (v > 0 ? v : 0);
                }
                if (preBoughtGen >= 0 && preBoughtGen < n && repeat[preBoughtGen] > 0) repeat[preBoughtGen]--;
            }

            // ---- 前置解锁状态（模型里没有任何前置时 unmet 保持 null，整段逻辑不参与）----
            int[] unmet = null;
            double[] have = null;
            bool[] extOk = null;
            int dirtyMask = 0;
            if (m.HasReq && m.SuccStart != null && m.SuccStart.Length >= n + 1 && m.UnmetInit != null && m.UnmetInit.Length >= n)
            {
                if (m.Unmet.Length < n) m.Unmet = new int[n];
                unmet = m.Unmet;
                Array.Copy(m.UnmetInit, unmet, n);
                int ec = m.SuccNode == null ? 0 : m.SuccNode.Length;
                if (m.Have.Length < ec) m.Have = new double[ec];
                have = m.Have;
                for (int e = 0; e < ec; e++) have[e] = m.HaveInit != null && e < m.HaveInit.Length ? m.HaveInit[e] : 0.0;
                extOk = m.ExtOk != null && m.ExtOk.Length >= n ? m.ExtOk : null;
                // 「先买下的那一个」已经让 owned +1：先传播一次，它解锁的后继在本轮起点就该可买
                if (preBoughtNode >= 0 && preBoughtNode < n) PropagateUnlock(m, preBoughtNode, unmet, have, extOk);
            }

            int genAllow = allowGen ? GenStepAllowance(m, n) : 0;
            if (genAllow > GenStepCap) genAllow = GenStepCap;
            int budget = count + genAllow;
            if (budget > RolloutMaxSteps) budget = RolloutMaxSteps;

            double[] cost = m.ScratchCost;
            for (int i = 0; i < n; i++) cost[i] = m.CostLog[i];

            // 每个槽位的「最早到达」动作缓存：一趟扫描按槽位分组，买掉某个动作后只重扫该槽。
            double genLimitLog = allowGen ? GenLimitLog(genWindowSeconds, 0) : double.NegativeInfinity;
            for (int s0 = 0; s0 < 4; s0++) ScanSlot(m, s0, banks, income, remaining, repeat, genLimitLog, unmet, extOk);

            double t = 0;
            int bought = 0;
            int genBuys = 0;
            bool genBlocked = false;
            for (int step = 0; step < budget; step++)
            {
                // 【给目标预留步数】预算 = 目标数 + 物品额度，但每次买物品也吃掉一步却不减少 count。
                // 物品回本很快时贪心会连买几百次，把留给目标的步数吃光，于是「买物品这支」被判成
                // 推演不下去（真机现象：不买分支剩 0 项、最优买分支剩 17 项）——两支不可比，
                // 「买它是否更快」就永远算不出来。这里保证：剩余步数不多于剩余目标数时，停买物品。
                if (allowGen && !genBlocked && (budget - step) <= count)
                {
                    genBlocked = true;
                    genLimitLog = double.NegativeInfinity;      // -inf 门槛让生成器分支全部跳过
                    for (int s0b = 0; s0b < 4; s0b++)
                        ScanSlot(m, s0b, banks, income, remaining, repeat, genLimitLog, unmet, extOk);
                }

                int best = -1;
                double bestLog = double.PositiveInfinity;
                for (int s0 = 0; s0 < 4; s0++)
                {
                    int idx = m.BestIdx[s0];
                    if (idx < 0) continue;
                    if (m.BestLog[s0] < bestLog) { bestLog = m.BestLog[s0]; best = idx; }
                }

                // 注意：bestLog 可能是 -inf（到达时间 0），只有 +inf（无收入）才算推演不下去。
                if (best < 0 || double.IsPositiveInfinity(bestLog)) return Unreachable(t, bought, count);
                int bs = m.SlotOf[best];
                // 到达时间用「实测收入增长率」复利求解：挂机时收入在涨，
                // 只按当前收入线性累加会把 ETA 算成几万年，也会让「先买物品提产量」看不出收益。
                double growth = m.IncomeGrowth != null && m.IncomeGrowth.Length > bs ? m.IncomeGrowth[bs] : 0.0;
                double bestTime = TimeToReachGrow(banks[bs], income[bs], cost[best], growth);
                // 判死口径：活动里按「活动剩余时间」，超过就意味着这局来不及；非活动用绝对上限兜底。
                double limit = (m.Horizon > 0 && !double.IsInfinity(m.Horizon)) ? m.Horizon : RolloutUnreachable;
                if (double.IsInfinity(bestTime) || bestTime >= limit) return Unreachable(t, bought, count);

                t += bestTime;
                if (t >= limit || t >= TimeCap) return Unreachable(t, bought, count);

                int s = bs;
                // 等待期间挣到的钱：按等待「中点」的收入估算（有增长率时中点比起点高）。
                if (bestTime > 0)
                {
                    double incMid = income[s] + (growth > 0 ? growth * bestTime * 0.5 : 0.0);
                    banks[s] = LogAdd(banks[s], incMid + Math.Log10(bestTime));
                }
                banks[s] = LogSub(banks[s], cost[best]);
                // 等待期间收入本身也随增长率先复利上涨，再加上这次购买带来的边际提升
                if (bestTime > 0 && growth > 0) income[s] += growth * bestTime;
                income[s] = LogAdd(income[s], m.UnitIncome[best]);

                // 条目自带的产量效果：买下它会让受益条目所在槽位的收入成倍上涨
                // （活动里「买升级让生成器产量 ×10」就是这条，漏了就会一直低估买升级）。
                if (m.EffStart != null && m.EffStart.Length > best && m.EffTarget != null)
                {
                    int eFrom = m.EffStart[best], eTo = m.EffStart[best + 1];
                    for (int e = eFrom; e < eTo && e < m.EffTarget.Length; e++)
                    {
                        int effNode = m.EffTarget[e];
                        if (effNode < 0 || effNode >= n) continue;
                        income[m.SlotOf[effNode]] += m.EffBoostLog[e];
                    }
                }
                cost[best] += m.MultLog[best];
                if (remaining[best])
                {
                    // 目标节点：买一次即清空（remaining=false），推进进度
                    remaining[best] = false;
                    count--;
                    bought++;
                }
                else if (repeat != null && repeat[best] > 0)
                {
                    // 生成器：只提速，不推进度、不碰 remaining，可买次数 -1
                    repeat[best]--;
                    genBuys++;
                }
                if (count <= 0) break;
                if (allowGen) genLimitLog = GenLimitLog(genWindowSeconds, t);
                // 解锁传播：O(后继数)。买下的节点让后继的 Have +1，够数就 Unmet--，
                // 归零即变为可买 —— 把它所在槽位标脏，下面只重扫那几个槽，绝不整表重扫。
                dirtyMask = unmet == null ? 0 : PropagateUnlock(m, best, unmet, have, extOk);
                ScanSlot(m, s, banks, income, remaining, repeat, genLimitLog, unmet, extOk);
                for (int d = 0; d < 4 && dirtyMask != 0; d++)
                {
                    if (d == s || (dirtyMask & (1 << d)) == 0) continue;
                    ScanSlot(m, d, banks, income, remaining, repeat, genLimitLog, unmet, extOk);
                }
            }

            if (count > 0) return Unreachable(t, bought, count);
            RolloutResult done;
            done.Seconds = t;
            done.Bought = bought;
            done.Left = 0;
            done.GenBuys = genBuys;
            done.Baseline = 0;
            return done;
        }

        // ==================================================================
        // 活动剩余时间
        // ==================================================================
        // 返回是否读到了活动剩余时间
        private bool RefreshSimLeft()
        {
            double seconds = double.NaN;
            try
            {
                object server = GetSingletonInstance("LteServer");
                if (server != null)
                {
                    Type t = server.GetType();
                    MethodInfo m = t.GetMethod("GetTimeLeftInSeconds", All);
                    if (m != null && m.GetParameters().Length == 0)
                    {
                        double v = ToDouble(m.Invoke(server, null));
                        if (v > 0) seconds = v;
                    }
                    if (double.IsNaN(seconds))
                    {
                        MethodInfo mh = t.GetMethod("GetTimeLeftInHours", All);
                        if (mh != null && mh.GetParameters().Length == 0)
                        {
                            double v = ToDouble(mh.Invoke(server, null));
                            if (v > 0) seconds = v * 3600.0;
                        }
                    }
                }
            }
            catch { seconds = double.NaN; }

            if (double.IsNaN(seconds) || seconds <= 0)
            {
                SimLeft = "非活动场景";
                _simLeftValid = false;
                _simLeftSeconds = double.NaN;
                return false;
            }
            // LteServer 的倒计时在非活动场景下也会走，但那不是「本场活动」的剩余时间；
            // 报出来会让人误以为自己在活动里，所以非活动模拟一律不显示。
            if (!IsEventSim())
            {
                SimLeft = "";
                _simLeftValid = false;
                _simLeftSeconds = double.NaN;
                return false;
            }
            SimLeft = FormatDuration(seconds);
            _simLeftSeconds = seconds;
            _simLeftValid = true;
            return true;
        }

        private bool IsEventSim()
        {
            return string.Equals(SimType, "event", StringComparison.OrdinalIgnoreCase);
        }

        // ==================================================================
        // 诊断（只读，不买）
        // ==================================================================
        /// <summary>
        /// 只读审计：跑一轮真实决策，把每个候选的预测用时、等分支、最终选择全部打出来，
        /// 用来核对「是否真的选了用时最短的那个」以及候选集是否漏掉了更好的动作。
        /// </summary>
        /// <summary>
        /// 盘点游戏里所有活动（按条目 id 的 lte_&lt;事件&gt;_ 前缀分组）的结构：
        /// 每个活动有多少生成器/研究节点、成本量级分布、样例 id。
        /// 用来建立「活动长什么样」的总体认识，而不是只看当前这一个。
        /// </summary>
        public List<string> EventInventory()
        {
            var lines = new List<string>();
            Type itemType = FindType("ItemInfo");
            if (itemType == null) { lines.Add("盘点：找不到 ItemInfo"); return lines; }

            object itemsObj = ReadMember(itemType, null, "items");
            System.Collections.IDictionary dict = itemsObj as System.Collections.IDictionary;
            if (dict == null) { lines.Add("盘点：ItemInfo.items 不是字典"); return lines; }

            var groups = new Dictionary<string, List<string>>();
            foreach (object key in dict.Keys)
            {
                string id = key as string;
                if (id == null || !id.StartsWith("lte_")) continue;
                string[] parts = id.Split('_');
                if (parts.Length < 2) continue;
                string evt = parts[0] + "_" + parts[1];
                List<string> list;
                if (!groups.TryGetValue(evt, out list)) { list = new List<string>(); groups[evt] = list; }
                list.Add(id);
            }

            lines.Add("活动盘点：共 " + groups.Count + " 个活动 · 条目 " + dict.Count + " 条");
            var keys = new List<string>(groups.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (string evt in keys)
            {
                List<string> ids = groups[evt];
                int gen = 0, research = 0, trophy = 0, other = 0;
                string sample = "";
                for (int i = 0; i < ids.Count; i++)
                {
                    object item = null;
                    try { item = dict[ids[i]]; } catch { }
                    string cat = "";
                    if (item != null) cat = ReadMember(item.GetType(), item, "category")?.ToString() ?? "";
                    if (cat == "UPGRADE") gen++;
                    else if (cat == "RESEARCH" || cat == "RESEARCH_TECH") research++;
                    else if (cat == "TROPHY") trophy++;
                    else other++;
                    if (i < 3) sample += ids[i] + " ";
                }
                lines.Add("  " + evt + " · 条目 " + ids.Count + " · 生成器 " + gen + " · 研究 " + research +
                          " · 奖励 " + trophy + " · 其它 " + other + " · 样例 " + sample.Trim());
            }
            return lines;
        }

        public List<string> TraceCandidates()
        {
            var lines = new List<string>();
            _budgetSw.Restart();
            InSim = IsEventSim();
            RefreshSimLeft();
            if (!BuildSnapshot()) { lines.Add("决策追踪：快照构建失败"); return lines; }
            UpdateIncomeGrowth();

            _traceLines.Clear();
            _trace = true;
            try { Decide(false); }
            finally { _trace = false; }

            int n = _nodes.Length;
            lines.Add("决策追踪 · 目标 " + _goalCount + " / 分母 " + Total + " · 节点 " + n +
                      " · 候选 " + _candIdx.Count + "（上限 " + MaxCandidateRollouts + " 目标 + 24 生成器）");
            lines.AddRange(_traceLines);
            lines.Add("  计划=" + Plan + " · 预计=" + Eta);
            return lines;
        }

        public List<string> Diagnose()
        {
            var lines = new List<string>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _budgetSw.Restart();   // 诊断里的 Decide(false) 也走同一套 120ms 预算保护

            InSim = IsEventSim();
            RefreshSimLeft();

            lines.Add("活动推图诊断 · 开关=" + (Enabled ? "开" : "关") + " · 干跑=" + (DryRun ? "是" : "否") +
                      " · 点击速率=" + ClicksPerSecond.ToString("0.##", CultureInfo.InvariantCulture) + " 次/秒");
            lines.Add("仿真类型=" + (string.IsNullOrEmpty(SimType) ? "(未知)" : SimType) + " · 是否活动场景=" + (InSim ? "是" : "否"));
            lines.Add("活动剩余=" + (InSim ? SimLeft : "非活动场景（LteServer.GetTimeLeftInSeconds 取不到或为 0）"));

            if (!BuildSnapshot())
            {
                lines.Add("快照构建失败：ItemInfo.items / Calculator 不可读（场景未就绪？）");
                return lines;
            }

            UpdateIncomeGrowth();

            // 进度分母只统计「未锁」节点；被锁的单独报数（解锁后它会进入分母，进度会增长，这是口径上接受的）
            lines.Add("候选节点数=" + Total + " · goal 数=" + _goalCount + " · 已买=" + (Total - _goalCount) +
                      " · 已锁不在目标内 " + _lockedExcluded + " 项");
            lines.Add("闭包口径：分母 " + Total + " 项（能靠购买解锁）· 已买 " + (Total - _goalCount) + " · 待买 " + _goalCount +
                      " · 待解锁 " + EventPushLocked + " 项（被外部前置/等级/商店挡住，不计入分母）");
            lines.Add("前置图：购买型前置边 " + _preEdgeCount + " 条 · 外部前置未满足的节点 " + _extBlockedCount +
                      " 个 · 前置未满足的目标 " + _unmetGoalCount + " 个");
            lines.Add("闭包外原因分布：" + DescribeLockedReasons(6));
            lines.Add("解锁候选探针：" + DescribeUnlockers(6));
            // 「游戏说能买、插件却说不在闭包」的节点：这类是口径不一致的铁证，单独列出来。
            lines.Add("已解锁但未进闭包：" + DescribeUnlockedOutsideClosure(4));
            lines.Add("闭包内但仍被锁（买不到，多为等级/分数门）：" + DescribeLockedInClosure(4));
            lines.Add(DescribeTopGenerators(5));

            var bankSb = new StringBuilder();
            var incomeSb = new StringBuilder();
            for (int s = 0; s < 4; s++)
            {
                if (s > 0) { bankSb.Append(" · "); incomeSb.Append(" · "); }
                bankSb.Append(SlotNames[s]).Append('(').Append(SlotTargets[s]).Append(")=").Append(FormatLog(_banks[s]));
                incomeSb.Append(SlotNames[s]).Append('(').Append(SlotTargets[s]).Append(")=").Append(FormatLog(_income[s]));
            }
            lines.Add("各槽 bank 对数：" + bankSb);
            lines.Add("各槽 income 对数(每秒)：" + incomeSb + " · 加速倍率=×" +
                      _boostMult.ToString("0.##", CultureInfo.InvariantCulture) +
                      "（产量已按此放大，点击不放大）");
            lines.Add("产量效果：" + DescribeEffects() + " · 实测收入增长率(每分)：" + DescribeIncomeGrowth()
                      + " · 采样 " + _growT.Count + " 点/最近 " + GrowWindowSeconds.ToString("0") + " 秒");
            lines.Add("活动推图口径：币槽=a,b,e,f 首个非零 · 收入=incomeRate()/incomeIncreaseFromPurchase(1) · 可买=!locked && CanPlayerAffordItem");
            lines.Add("点击每击产量对数：" + DescribeTapValues());

            int shown = 0;
            for (int i = 0; i < _nodes.Length && shown < 8; i++)
            {
                Node node = _nodes[i];
                if (!node.InGoal) continue;
                shown++;
                int s = node.SlotIdx;
                double need = TimeToReach(_banks[s], _income[s], node.CostLog);
                lines.Add("goal[" + shown + "] type=" + node.Id +
                          " category=" + node.Category +
                          " nodeType=" + node.NodeType +
                          " costLog=" + FormatLog(node.CostLog) +
                          " slot=" + SlotNames[s] +
                          " bank=" + FormatLog(_banks[s]) +
                          " multiplier=" + node.Mult.ToString("0.###", CultureInfo.InvariantCulture) +
                          " locked=" + (node.Locked ? "是" : "否") +
                          " unitIncomeLog=" + FormatLog(node.UnitIncomeLog) +
                          " 收入来源=" + node.IncomeSrc +
                          " 到达=" + FormatDuration(need) +
                          " affordability=" + (node.Afford ? "是" : "否"));
            }
            if (shown == 0) lines.Add("goal 为空（全部节点已清空）");

            Decide(false);
            lines.Add("当前决策=" + (string.IsNullOrEmpty(Plan) ? "(无)" : Plan) +
                      " · 不买分支预计=" + FormatWaitBranch() +
                      (double.IsPositiveInfinity(_decisionBest) || _decisionBest >= TimeCap
                          ? " · 最优买分支不可估算"
                          : " · 最优买分支预计=" + FormatDuration(_decisionBest)));
            lines.Add("推演细节：不买分支推进 " + _decisionWaitBought + " 步/剩 " + _decisionWaitLeft + " 项" +
                      " · 最优买分支剩 " + _decisionBestLeft + " 项" +
                      " · 兜底购买=" + (_decisionFallback ? "是" : "否"));
            lines.Add("本次决策候选=目标 " + _decisionTargetCount + " + 生成器 " + _decisionGenCount +
                      " · 回本门槛=" + FormatPayback(GenLimitLog(_genWindowSeconds, 0)) + "s");
            lines.Add("已买物品次数=" + ItemBuys);
            lines.Add("预计清空用时=" + (string.IsNullOrEmpty(Eta) ? "(无)" : Eta) + " · 预计完成时刻=" + (FormatEta().Length == 0 ? "(无)" : FormatEta()));

            _budgetSw.Stop();
            sw.Stop();
            lines.Add("快照+决策耗时=" + sw.Elapsed.TotalMilliseconds.ToString("0.000", CultureInfo.InvariantCulture) +
                      " ms · 本轮候选推演次数=" + _candIdx.Count +
                      " · 快照=" + _snapMs.ToString("0.0", CultureInfo.InvariantCulture) +
                      "ms(遍历=" + _snapEnumMs.ToString("0.0", CultureInfo.InvariantCulture) +
                      " / 前置闭包=" + _snapReqMs.ToString("0.0", CultureInfo.InvariantCulture) +
                      " / 模型=" + _snapModelMs.ToString("0.0", CultureInfo.InvariantCulture) + ")" +
                      " · UnitIncomeLog=" + _profUnitIncMs.ToString("0.0", CultureInfo.InvariantCulture) +
                      "ms(其中 PayoutMultiplier=" + _profPayoutMs.ToString("0.0", CultureInfo.InvariantCulture) +
                      "ms/" + _profPayoutCalls + " 次 · 缓存命中 " + _profPayoutHits + ")" +
                      " · 收入源=incomeRate(命中 " + _profIncHits + "/降级 " + _profIncFallbacks + ")" +
                      " · 可负担=CanPlayerAffordItem(命中 " + _profAffordHits + "/降级 " + _profAffordFallbacks + ")" +
                      " · 等分支=" + _waitMs.ToString("0.0", CultureInfo.InvariantCulture) +
                      "ms · 候选合计=" + _candMs.ToString("0.0", CultureInfo.InvariantCulture) + "ms");
            lines.Add("耗时预算=" + DecisionBudgetMs.ToString("0", CultureInfo.InvariantCulture) + " ms · 本轮超预算放弃=" +
                      (_overBudget ? "是" : "否") + " · RolloutMaxSteps=" + RolloutMaxSteps +
                      " · 上一轮 Step 耗时=" + _lastStepMs.ToString("0.000", CultureInfo.InvariantCulture) + " ms");
            return lines;
        }

        /// <summary>只读性能探针：逐个字段测「读一遍全表」的耗时排名，定位快照热点。</summary>
        public string[] ProfReads(string value)
        {
            int limit = 0;
            if (!int.TryParse(value, out limit) || limit <= 0) limit = 400;
            var lines = new List<string>();
            Type itemType = FindType("ItemInfo");
            if (itemType == null || !BindItemMembers(itemType)) return new[] { "性能探针：ItemInfo 绑定失败" };
            IDictionary dict = ReadMember(itemType, null, "items") as IDictionary;
            if (dict == null) return new[] { "性能探针：items 字典读不到" };

            var items = new List<KeyValuePair<string, object>>();
            foreach (DictionaryEntry e in dict)
            {
                if (e.Value == null) continue;
                items.Add(new KeyValuePair<string, object>(e.Key as string ?? "", e.Value));
                if (items.Count >= limit) break;
            }

            var sw = new System.Diagnostics.Stopwatch();
            double tCategory = 0, tNodeType = 0, tOwned = 0, tLocked = 0, tCost = 0, tOutput = 0, tName = 0, tCry4 = 0;
            int sink = 0;
            for (int pass = 0; pass < 2; pass++)   // 第一遍预热反射路径，只记第二遍
            {
                tCategory = tNodeType = tOwned = tLocked = tCost = tOutput = tName = tCry4 = 0;
                for (int i = 0; i < items.Count; i++)
                {
                    object it = items[i].Value;
                    sw.Restart(); string cat = ReadEnumName(itemType, it, "category"); sw.Stop(); tCategory += sw.Elapsed.TotalMilliseconds;
                    sw.Restart(); string nt = ReadEnumName(itemType, it, "nodeType"); sw.Stop(); tNodeType += sw.Elapsed.TotalMilliseconds;
                    sw.Restart(); double ow = ReadOwned(itemType, it); sw.Stop(); tOwned += sw.Elapsed.TotalMilliseconds;
                    sw.Restart(); bool lk = ReadLocked(itemType, it); sw.Stop(); tLocked += sw.Elapsed.TotalMilliseconds;
                    sw.Restart(); object cost = ReadMember(itemType, it, "cost"); sw.Stop(); tCost += sw.Elapsed.TotalMilliseconds;
                    sw.Restart(); object outp = ReadMember(itemType, it, "output"); sw.Stop(); tOutput += sw.Elapsed.TotalMilliseconds;
                    sw.Restart(); string nm = ReadDisplayName(itemType, it); sw.Stop(); tName += sw.Elapsed.TotalMilliseconds;
                    sw.Restart(); for (int s = 0; s < 4; s++) sink += (int)CrySlotLog10(cost, SlotNames[s]); sw.Stop(); tCry4 += sw.Elapsed.TotalMilliseconds;
                    sink += cat.Length + nt.Length + (int)ow + (lk ? 1 : 0) + (outp == null ? 0 : 1) + nm.Length;
                }
            }

            double per = items.Count <= 0 ? 0 : 1.0 / items.Count;
            lines.Add("性能探针：样本 " + items.Count + " 条 · 单条总计 " +
                      ((tCategory + tNodeType + tOwned + tLocked + tCost + tOutput + tName + tCry4) * per)
                      .ToString("0.000", CultureInfo.InvariantCulture) + " ms（sink=" + (sink != 0) + "）");
            lines.Add("性能探针：category=" + FmtMs(tCategory, per) + " · nodeType=" + FmtMs(tNodeType, per) +
                      " · owned=" + FmtMs(tOwned, per) + " · locked=" + FmtMs(tLocked, per) +
                      " · cost=" + FmtMs(tCost, per) + " · output=" + FmtMs(tOutput, per) +
                      " · DisplayName=" + FmtMs(tName, per) + " · 4×CrySlot=" + FmtMs(tCry4, per));
            lines.Add("性能探针：按 3172 条外推 = " +
                      ((tCategory + tNodeType + tOwned + tLocked + tCost + tOutput + tName + tCry4) * per * 3172)
                      .ToString("0", CultureInfo.InvariantCulture) + " ms");
            return lines.ToArray();
        }

        private static string FmtMs(double totalMs, double per)
        {
            return (totalMs * per).ToString("0.000", CultureInfo.InvariantCulture) + "ms";
        }

        /// <summary>
        /// 实测推进速率的原始量：样本数、「平均每项耗时」与统计跨度。只读，不改任何状态。
        /// 供 EtaByObservedRate 与 DiagnoseEta 共用，避免两处各写一套窗口统计导致口径对不上。
        /// 窗口优先级：最近 EtaRateWindowSeconds 内的清空记录 → 全部记录 → 只有一条记录时
        /// 退回「已等待这一项多久」。绝不因为「最近半小时没清空」就跳回推演层 ——
        /// 那正是旧实现 ETA 忽然从「12 分钟」变成「7 小时」的原因（后期一项要等几小时）。
        /// </summary>
        private void EtaRateStats(out int used, out double perItem, out double span, out string window)
        {
            used = 0; perItem = double.NaN; span = double.NaN; window = "无";
            if (_clearAt.Count <= 0) return;
            float now;
            try { now = Time.realtimeSinceStartup; } catch { return; }
            if (now <= 0f) return;

            // ① 最近窗口（快节奏阶段，能反映「买了提速物品之后」的当前速度）
            float last = _clearAt[_clearAt.Count - 1];
            float first = _clearAt[_clearAt.Count - 1];
            int cnt = 0;
            for (int i = _clearAt.Count - 1; i >= 0; i--)
            {
                if (now - _clearAt[i] > EtaRateWindowSeconds) break;
                first = _clearAt[i];
                cnt++;
            }
            if (cnt >= 2)
            {
                double sp = last - first;
                if (sp > 1.0) { used = cnt; span = sp; perItem = sp / (cnt - 1); window = "近 30 分"; return; }
            }

            // ② 全部记录（后期一项要等很久，最近窗口里根本没有两个样本）
            if (_clearAt.Count >= 2)
            {
                first = _clearAt[0];
                double sp = last - first;
                if (sp > 1.0)
                {
                    used = _clearAt.Count;
                    span = sp;
                    perItem = sp / (_clearAt.Count - 1);
                    window = "全窗";
                    return;
                }
            }

            // ③ 只有一条记录：用「这一项已经等了多久」当每项耗时（诚实反映当前节奏）
            used = 1;
            span = now - last;
            if (span < 1.0) span = 1.0;
            perItem = span;
            window = "单项等待";
        }

        /// <summary>
        /// 按「实测推进速率」估算剩余用时：平均每项耗时 × 剩余项数。
        /// 没有样本时返回 NaN，由 PickEta 退回推演层。
        /// </summary>
        private double EtaByObservedRate()
        {
            try
            {
                if (_goalCount <= 0) return 0.0;
                int used; double perItem, span; string window;
                EtaRateStats(out used, out perItem, out span, out window);
                if (used <= 0 || double.IsNaN(perItem) || perItem <= 0) return double.NaN;
                double eta = perItem * _goalCount;
                if (double.IsNaN(eta) || eta <= 0) return double.NaN;
                return eta > TimeCap ? TimeCap : eta;
            }
            catch { return double.NaN; }
        }

        /// <summary>推演给出的「乐观上界」：两支推演里较小且可估算的那个；都不可估算时返回 +∞。</summary>
        private double EtaRolloutBound()
        {
            double best = _decisionBest;
            if (double.IsNaN(best)) best = double.PositiveInfinity;
            double wait = _decisionWait;
            if (double.IsNaN(wait)) wait = double.PositiveInfinity;
            double bound = Math.Min(best, wait);
            if (double.IsNaN(bound) || bound <= 0 || double.IsPositiveInfinity(bound) || bound >= TimeCap)
                return double.PositiveInfinity;
            return bound;
        }

        /// <summary>
        /// 【ETA 唯一选层点】决定「本轮模型算出来的剩余用时」以及它来自哪一层。
        /// 改这一处就等于改所有对外用时；这里绝不直接写 Eta / EtaSeconds
        /// （对外值由 CommitEta 统一做单调收敛与节流发布）。
        /// 口径（按优先级）：
        ///   ① 实测推进速率 = 平均每项耗时 × 剩余项数（平滑的主口径）；
        ///   ② 推演结果只当「上界保护」：主口径不得超过推演乐观上界的 EtaUpperBoundFactor 倍，
        ///      绝不直接用推演值驱动显示；
        ///   ③ 没有实测样本时才直接用推演结果（冷启动时它是唯一信息）；
        ///   ④ 都没有才用「下一目标耗时 × 剩余项数」的量级兜底。
        /// </summary>
        private void PickEta(out double seconds, out string source, out bool overHorizon)
        {
            seconds = double.NaN;
            source = "未估算";
            overHorizon = false;
            try
            {
                double bound = EtaRolloutBound();
                double rateEta = EtaByObservedRate();
                bool rateValid = !double.IsNaN(rateEta) && !double.IsPositiveInfinity(rateEta) && rateEta > 0;

                if (rateValid)
                {
                    // ① 主口径：实测速率外推（平滑、随实际推进单调变化）
                    double v = rateEta;
                    // ② 上界保护：只用一个封顶，不做阈值式折半 —— 折半会让显示值在阈值上
                    //    突然砍一半（那种「倒计时忽然变快」同样是抖动）。
                    double cap = double.IsPositiveInfinity(bound) ? TimeCap : bound * EtaUpperBoundFactor;
                    if (cap > TimeCap) cap = TimeCap;
                    if (v > cap) v = cap;
                    if (v > TimeCap) v = TimeCap;
                    seconds = v;
                    source = "实测速率";
                }
                else if (!double.IsPositiveInfinity(bound))
                {
                    // ③ 没有实测样本：推演是唯一信息源（冷启动阶段）
                    seconds = bound;
                    bool fromBest = !double.IsPositiveInfinity(_decisionBest) && !double.IsNaN(_decisionBest)
                                    && Math.Abs(bound - _decisionBest) < bound * 1e-9;
                    source = fromBest ? "推演最优买分支" : "推演不买分支";
                }

                // ④ 兜底：推演也退化 → 下一目标耗时 × 剩余项数（与「下一步计划」同源，量级自洽）
                if (double.IsNaN(seconds) || seconds <= 0)
                {
                    int nx = NextGoalByArrival();
                    if (nx >= 0 && _goalCount > 0)
                    {
                        Node nxNode = _nodes[nx];
                        double one = TimeToReach(_banks[nxNode.SlotIdx], _income[nxNode.SlotIdx], nxNode.CostLog);
                        if (!double.IsNaN(one) && one > 0 && !double.IsInfinity(one))
                        {
                            double est = one * _goalCount;
                            seconds = est > TimeCap ? TimeCap : est;
                            source = "下一目标×剩余";
                        }
                    }
                }

                // overHorizon：模型用时超过活动剩余时间 → 文案要如实说「超出时限」
                overHorizon = _simLeftValid && _simLeftSeconds > 0
                              && !double.IsNaN(seconds) && !double.IsPositiveInfinity(seconds)
                              && seconds > _simLeftSeconds;
            }
            catch
            {
                seconds = double.NaN;
                source = "选层异常";
                overHorizon = false;
            }
        }

        /// <summary>上一次发布的 ETA 是按哪一层算出来的（诊断用，只读）。</summary>
        private string EtaSourceText()
        {
            return string.IsNullOrEmpty(_etaSource) ? "未估算" : _etaSource;
        }

        /// <summary>
        /// 【单调性判据 1】是否有正当理由重新立约（也即允许 ETA 上调的唯一出口）。
        /// 纯函数，可离线自测。四个条件之外一律**不许**上调：
        ///   firstTime    —— 还没立过约（冷启动/上一场已清空）
        ///   sceneChanged —— 换了模拟或节点集（Total 变了），旧承诺属于另一个场景
        ///   goalsGrew    —— 剩余项数变多（解锁了新分支），进度条件本身变了
        ///   expired      —— 已过承诺时刻 + 宽限，原承诺被现实证伪
        /// </summary>
        internal static bool EtaNeedsRecommit(bool firstTime, bool sceneChanged, bool goalsGrew, bool expired)
        {
            return firstTime || sceneChanged || goalsGrew || expired;
        }

        /// <summary>
        /// 【单调性判据 2】承诺完成时刻的下一步取值。
        /// force=false 时只允许**前移**（candidate 比当前早 slack 以上），
        /// 其余情况原样返回 current —— 这就是「倒计时不会变来变去」的机制保证。
        /// 纯函数，可离线自测。
        /// </summary>
        internal static double EtaNextDeadline(double current, double candidate, double slack, bool force)
        {
            if (double.IsNaN(candidate) || double.IsPositiveInfinity(candidate)) return current;
            if (force) return candidate;
            if (double.IsPositiveInfinity(current)) return candidate;
            return candidate < current - slack ? candidate : current;
        }

        /// <summary>
        /// 【ETA 单调承诺 + 节流发布】把本轮选出的用时收敛成「对外承诺的完成时刻」。
        /// 承诺用 realtime 绝对时刻表达，一旦立下只允许前移（更早完成），于是
        /// 对外剩余秒数 = 承诺时刻 − 现在，必然随真实时间单调下降，绝不会因为模型抖动而变大。
        /// 唯一允许重新立承诺的情况（都会写进 _etaSource，诊断里可见）：
        ///   ① 剩余项数变多（解锁了新分支）：进度条件变了，旧承诺失效；
        ///   ② 换了模拟/节点集（Total 变化）：旧承诺属于另一个场景；
        ///   ③ 已过承诺时刻 + 宽限：原承诺被现实证伪，再咬住只会永远停在 0 秒。
        /// 另加节流：内部每轮都算，但 Eta / EtaSeconds 每 EtaPublishSeconds 才刷新一次。
        /// </summary>
        private void CommitEta(double seconds, string source, bool overHorizon,
                               double nearEta, bool nearValid, int nearCount, int farCount)
        {
            try
            {
                float now;
                try { now = Time.realtimeSinceStartup; } catch { now = 0f; }

                bool haveInput = !double.IsNaN(seconds) && !double.IsPositiveInfinity(seconds) && seconds > 0;
                bool noCommit = double.IsPositiveInfinity(_etaDeadline);
                bool firstTime = _etaTotalAt < 0 || noCommit;
                bool goalsGrew = _goalCount > _etaGoalCountAt;                 // ① 剩余项数变多
                bool sceneChanged = _etaTotalAt >= 0 && Total != _etaTotalAt;  // ② 换了模拟/节点集
                bool expired = !noCommit && now > _etaDeadline + EtaStaleGraceSeconds;   // ③ 承诺已过期
                bool force = EtaNeedsRecommit(firstTime, sceneChanged, goalsGrew, expired);

                if (haveInput)
                {
                    double candidate = now + seconds;   // 本轮模型认为的完成时刻
                    _etaDeadline = EtaNextDeadline(_etaDeadline, candidate, EtaDeadlineSlack, force);
                    if (force)
                    {
                        _etaDeadlineAt = now;
                        _etaGoalCountAt = _goalCount;
                        _etaTotalAt = Total;
                        if (goalsGrew && !firstTime && !sceneChanged) _etaSource = "剩余项数增加";
                        else if (expired && !firstTime && !sceneChanged && !goalsGrew) _etaSource = "承诺过期重算";
                        else _etaSource = source;
                        _etaPublished = double.NaN;   // 立了新承诺 → 立刻发布一次
                    }
                    else
                    {
                        _etaSource = source;          // 计数口径永远记「本轮实际取的是哪一层」
                        // 单调性的核心：EtaNextDeadline 在 force=false 时只接受更早的完成时刻，
                        // 抖出来的更大值被原样丢弃（沿用旧承诺），所以对外数字只会往下走。
                    }
                }
                if (overHorizon) _etaSource = (string.IsNullOrEmpty(source) ? "" : source) + "(超时限)";

                // 时钟取不到（now<=0）时不节流：宁可每轮刷新，也不能卡住一个永不更新的旧值。
                bool haveClock = now > 0f;
                double remain = double.PositiveInfinity;
                if (!double.IsPositiveInfinity(_etaDeadline))
                    remain = haveClock ? Math.Max(0.0, _etaDeadline - now) : _etaDeadline;
                if (double.IsNaN(remain)) remain = double.PositiveInfinity;

                // ★ 模型这一轮给不出新估计（haveInput=false），而旧承诺又已经过期：**不要发布「0 秒」**。
                //   真机现象：场上还剩 3 项、全部还剩 49 项没清，界面却显示「全部49项 … 0 秒」，
                //   比「无法估算」更误导（0 秒意味着马上完成）。
                //   此时作废旧承诺，让下一轮按 firstTime 走强制重算；在拿到新估计之前保持上次对外值。
                if (!haveInput && remain <= 0.0 && _goalCount > 0)
                {
                    _etaDeadline = double.PositiveInfinity;
                    return;
                }

                // 节流：没到发布点就保持上次的对外值（计划行用的 _etaNearShown 同理，保证两处同源）。
                bool due = !haveClock || IsNanOrInf(_etaPublished) || now - _etaPublishAt >= EtaPublishSeconds;
                if (!due) return;

                _etaPublishAt = now;
                _etaPublished = remain;

                // 「场上 N 项」同样走单调承诺：只接受更早的完成时刻。
                // 否则这一段会发布每轮重算的裸值，实测出现 0→19→2→32→11→17 秒的来回跳。
                if (nearCount > 0 && nearValid && !double.IsNaN(nearEta) && !double.IsPositiveInfinity(nearEta))
                {
                    double candNear = haveClock ? now + Math.Max(0.0, nearEta) : nearEta;
                    if (force || double.IsPositiveInfinity(_etaNearDeadline)
                        || candNear < _etaNearDeadline - EtaDeadlineSlack)
                    {
                        _etaNearDeadline = candNear;
                    }
                }
                else
                {
                    _etaNearDeadline = double.PositiveInfinity;
                }
                _etaNearShown = double.IsPositiveInfinity(_etaNearDeadline)
                    ? double.NaN
                    : (haveClock ? Math.Max(0.0, _etaNearDeadline - now) : _etaNearDeadline);

                _etaText = BuildEtaText(remain, nearEta, nearValid, nearCount, farCount);
                EtaSeconds = remain;
                Eta = _etaText;
            }
            catch
            {
                // 运行在游戏主线程：任何异常都不许外抛，算不出来就保持上一次的对外值。
            }
        }

        private static bool IsNanOrInf(double v)
        {
            return double.IsNaN(v) || double.IsInfinity(v);
        }

        /// <summary>
        /// 组装对外文案：场上 N 项（玩家马上能感知的下一段）+ 全部 M 项（整体目标）。
        /// 「全部」用的是对外承诺的剩余秒数（单调、每 5 秒刷新），不再是每轮重算的推演值；
        /// farCount 只用来如实说明「其中还有几项没解锁」—— 这些项的价格此刻由
        /// baseCost × enhanceMult 决定，算进承诺会得出「几十年」这种假数。
        /// </summary>
        private string BuildEtaText(double remain, double nearEta, bool nearValid, int nearCount, int farCount)
        {
            try
            {
                string nearPart;
                if (_goalCount <= 0) nearPart = "场上：已清空";
                else if (nearCount > 0 && nearValid)
                {
                    // 优先用单调承诺后的值（_etaNearShown），它只会往下走；裸值只作兜底。
                    double shown = (!double.IsNaN(_etaNearShown) && !double.IsPositiveInfinity(_etaNearShown))
                                   ? _etaNearShown
                                   : ((!double.IsNaN(nearEta) && !double.IsPositiveInfinity(nearEta)) ? nearEta : double.NaN);
                    nearPart = (shown <= 0.5)
                        ? "场上" + nearCount + "项 可立即买"
                        : "场上" + nearCount + "项 " + FormatDuration(shown);
                }
                else nearPart = "场上" + nearCount + "项 无法估算";

                string totalPart;
                if (_goalCount <= 0) totalPart = "全部：已清空";
                else if (farCount > 0)
                {
                    // ★ 有未解锁项时，**不要**把「场上几项」的短时估计冠到「全部 N 项」头上。
                    //   真机现象：界面写着「全部46项（含43项未解锁） 0 秒」——46 项却 0 秒，自相矛盾。
                    //   未解锁节点的价格随进度（enhanceMult）变化，给不出可信总时长，如实说明即可。
                    // P0-2：能估就给出「开门还需多久」——它才是这批未解锁项的主要成本。
                    string gateText = GateCostText();
                    totalPart = "其余" + farCount + "项未解锁" +
                                (gateText.Length > 0 ? "（开门约需 " + gateText + "）" : "（解锁后并入估算）");
                }
                else
                {
                    totalPart = "全部" + _goalCount + "项 " + FormatEtaDuration(remain);
                }

                return nearPart + " · " + totalPart;
            }
            catch
            {
                return "无法估算";
            }
        }

        /// <summary>
        /// 【只读诊断】一次说清 ETA 各层中间量、实测速率、最终取层与对外承诺，
        /// 用来证明数字跳变究竟来自哪一层。不购买、不改任何状态（主线程可安全调用）。
        /// </summary>
        public string DiagnoseEta()
        {
            try
            {
                var sb = new StringBuilder();
                InSim = IsEventSim();
                RefreshSimLeft();

                sb.Append("ETA 诊断 · 剩余目标=").Append(_goalCount).Append(" 项")
                  .Append(" · 分母=").Append(Total)
                  .Append(" · 已买=").Append(Bought)
                  .Append(" · 活动剩余=").Append(_simLeftValid ? FormatDuration(_simLeftSeconds) : "无")
                  .Append('\n');

                // ---- 四层中间量 ----
                sb.Append("  层1 wait.Seconds=").Append(FormatDuration(_decisionWait))
                  .Append("（推进 ").Append(_decisionWaitBought).Append(" 步/剩 ").Append(_decisionWaitLeft).Append(" 项）")
                  .Append('\n');
                sb.Append("  层2 best.Seconds=").Append(FormatDuration(_decisionBest))
                  .Append("（剩 ").Append(_decisionBestLeft).Append(" 项）")
                  .Append('\n');

                int used; double perItem, span; string window;
                EtaRateStats(out used, out perItem, out span, out window);
                double rateEta = EtaByObservedRate();
                sb.Append("  层3 实测速率=").Append(FormatDuration(rateEta))
                  .Append("（样本 ").Append(used).Append(" 项 · 每项 ")
                  .Append(double.IsNaN(perItem) ? "?" : FormatDuration(perItem))
                  .Append(" · 跨度 ").Append(double.IsNaN(span) ? "?" : FormatDuration(span))
                  .Append(" · 窗口 ").Append(window).Append("）")
                  .Append('\n');

                int nx = _nodes.Length > 0 ? NextGoalByArrival() : -1;
                double oneGoal = double.NaN;
                if (nx >= 0 && nx < _nodes.Length)
                {
                    Node nxNode = _nodes[nx];
                    oneGoal = TimeToReach(_banks[nxNode.SlotIdx], _income[nxNode.SlotIdx], nxNode.CostLog);
                }
                sb.Append("  层4 下一目标=").Append(FormatDuration(oneGoal))
                  .Append(" × 剩余 ").Append(_goalCount).Append(" 项 = ")
                  .Append(FormatDuration(oneGoal * _goalCount)).Append('\n');

                // ---- 本轮最终取层 ----
                double sec; string src; bool over;
                if (_nodes.Length > 0) PickEta(out sec, out src, out over);
                else { sec = double.NaN; src = "快照未就绪"; over = false; }
                sb.Append("  本轮选用=").Append(src).Append(" → ").Append(FormatDuration(sec))
                  .Append(" · overHorizon=").Append(over ? "是" : "否").Append('\n');

                // ---- 对外承诺与单调性 ----
                float now = 0f;
                try { now = Time.realtimeSinceStartup; } catch { }
                double committed = double.PositiveInfinity;
                if (!double.IsPositiveInfinity(_etaDeadline) && now > 0f)
                    committed = Math.Max(0.0, _etaDeadline - now);
                sb.Append("  对外承诺=").Append(FormatDuration(committed))
                  .Append(" · 上次发布=").Append(FormatDuration(_etaPublished))
                  .Append(_etaPublishAt > 0f
                      ? ("（" + (now - _etaPublishAt).ToString("0.0", CultureInfo.InvariantCulture) + " 秒前）")
                      : "（尚未发布）")
                  .Append(" · 来源标注=").Append(EtaSourceText())
                  .Append('\n');

                sb.Append("  对外字段：Eta=\"").Append(Eta ?? "").Append("\" · EtaSeconds=")
                  .Append(FormatDuration(EtaSeconds)).Append('\n');
                sb.Append("  承诺基线：立约时剩 ").Append(_etaGoalCountAt).Append(" 项")
                  .Append(" · 分母 ").Append(_etaTotalAt)
                  .Append(" · 已立约 ")
                  .Append(_etaDeadlineAt > 0f
                      ? ((now - _etaDeadlineAt).ToString("0.0", CultureInfo.InvariantCulture) + " 秒")
                      : "—");

                return sb.ToString();
            }
            catch (Exception ex)
            {
                return "ETA 诊断失败：" + ex.Message;
            }
        }

        /// <summary>
        /// 采样当前四槽收入并拟合「每秒涨多少（log10）」。</summary>
        /// 用最小二乘斜率而不是首尾两点：单次购买会让收入阶跃，两点法会被噪声带飞。
        /// </summary>
        private void UpdateIncomeGrowth()
        {
            float now;
            try { now = Time.realtimeSinceStartup; } catch { now = 0f; }
            if (now <= 0f) return;
            if (_growSampleAt > 0f && now - _growSampleAt < GrowSampleSeconds) return;
            _growSampleAt = now;

            var row = new double[4];
            for (int s = 0; s < 4; s++) row[s] = _income[s];
            _growT.Add(now);
            _growY.Add(row);

            // 丢掉窗口外的样本
            while (_growT.Count > 0 && now - _growT[0] > GrowWindowSeconds)
            {
                _growT.RemoveAt(0); _growY.RemoveAt(0);
            }
            if (_growT.Count < GrowMinSamples) return;

            double tMean = 0.0;
            for (int i = 0; i < _growT.Count; i++) tMean += _growT[i];
            tMean /= _growT.Count;
            double varT = 0.0;
            for (int i = 0; i < _growT.Count; i++) { double d = _growT[i] - tMean; varT += d * d; }
            if (varT <= 1e-6) return;

            for (int s = 0; s < 4; s++)
            {
                // 该槽一直读不到收入（-inf）就不外推，保持 0
                bool any = false;
                double yMean = 0.0;
                int cnt = 0;
                for (int i = 0; i < _growY.Count; i++)
                {
                    double v = _growY[i][s];
                    if (double.IsNaN(v) || v <= NegInf) continue;
                    yMean += v; cnt++; any = true;
                }
                if (!any || cnt < GrowMinSamples) { _incomeGrowth[s] = 0.0; continue; }
                yMean /= cnt;

                double cov = 0.0;
                for (int i = 0; i < _growY.Count; i++)
                {
                    double v = _growY[i][s];
                    if (double.IsNaN(v) || v <= NegInf) continue;
                    cov += (_growT[i] - tMean) * (v - yMean);
                }
                double slope = cov / varT;
                if (double.IsNaN(slope) || slope < 0) slope = 0.0;      // 收入下降不当作增长率
                if (slope > GrowMaxPerSec) slope = GrowMaxPerSec;

                // 平滑：单次采样抖动不该让 ETA 在两个数量级之间跳
                double prev = _incomeGrowth[s];
                double smoothed = slope > 0 ? (prev > 0 ? prev * 0.6 + slope * 0.4 : slope) : 0.0;

                // 淡出保底：刚买过物品、现在只是在攒钱时，收入曲线在窗口内是平的，
                // 观测斜率会掉到 0 —— 但那不代表「以后不涨了」。用最近一次真实观测值
                // 按 5 分钟线性淡出，避免 ETA 从「13 小时」瞬间跳回「1.2e+5 年」。
                if (smoothed > 0)
                {
                    _growthSeen[s] = smoothed;
                    _growthSeenAt[s] = now;
                }
                else if (_growthSeen[s] > 0)
                {
                    double age = now - _growthSeenAt[s];
                    if (age < GrowHoldSeconds) smoothed = _growthSeen[s] * (1.0 - age / GrowHoldSeconds);
                    else { _growthSeen[s] = 0.0; }
                }
                _incomeGrowth[s] = smoothed;
            }
        }

        /// <summary>闭包内、现在还被游戏锁着的目标（购买解不开的门：等级/分数/排名）。</summary>
        private string DescribeLockedInClosure(int top)
        {
            var sb = new StringBuilder();
            int shown = 0, total = 0;
            for (int i = 0; i < _nodes.Length; i++)
            {
                Node nd = _nodes[i];
                if (!nd.Reachable || !nd.Locked || !nd.TargetEligible || nd.Owned >= 0.5) continue;
                total++;
                if (shown >= top) continue;
                if (shown > 0) sb.Append('，');
                sb.Append(nd.Id).Append("(前置未满足=").Append(nd.Unmet);
                if (!nd.ExtOk) sb.Append("·外部=").Append(nd.ExtReason);
                sb.Append(')');
                shown++;
            }
            if (total == 0) return "无";
            return "共 " + total + " 项，样例：" + sb;
        }

        // 生成器的概览：总条数 + 回本最短的前 N 个（回本 = 10^(costLog-unitIncLog) 秒）
        private string DescribeTopGenerators(int top)
        {
            if (_genCount <= 0) return "生成器候选=0（本场景没有可反复购买的物品）· 可负担命中 0/0";
            var gens = new List<Node>();
            for (int i = 0; i < _nodes.Length; i++)
            {
                Node nd = _nodes[i];
                if (!nd.Repeatable || nd.Locked) continue;
                gens.Add(nd);
            }
            gens.Sort((x, y) => x.PaybackLog.CompareTo(y.PaybackLog));
            int taken = gens.Count < top ? gens.Count : top;
            var sb = new StringBuilder("生成器候选=" + _genCount + "（按回本排序前 " + taken + "：");
            for (int k = 0; k < taken; k++)
            {
                Node nd = gens[k];
                if (k > 0) sb.Append("，");
                sb.Append(nd.Id).Append(" 回本=").Append(FormatPayback(nd.PaybackLog)).Append("s")
                  .Append(" costLog=").Append(FormatLog(nd.CostLog))
                  .Append(" unitIncLog=").Append(FormatLog(nd.UnitIncomeLog));
            }
            int afford = 0;
            for (int k = 0; k < gens.Count; k++) if (gens[k].Afford) afford++;
            sb.Append('）');
            sb.Append(" · 可负担命中 ").Append(afford).Append('/').Append(gens.Count);
            return sb.ToString();
        }

        // 只读探针：把某个条目「单位产量 unitIncomeLog」的每一步读出来，定位到底是哪一环断了。
        // 直接在 ItemInfo.items 里找（不像 Diagnose 只遍历未锁节点），所以已锁条目也能探。
        public List<string> ProbeNode(string id)
        {
            var lines = new List<string>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            InSim = IsEventSim();

            Type itemType = FindType("ItemInfo");
            if (itemType == null) { lines.Add("ItemInfo 类型未找到（场景未就绪？）"); return lines; }
            if (!BuildSnapshot()) { lines.Add("快照构建失败：ItemInfo.items / Calculator 不可读"); return lines; }

            var dict = ReadMember(itemType, null, "items") as IDictionary;
            if (dict == null) { lines.Add("ItemInfo.items 不可读"); return lines; }

            // 支持一次探多个：debugEventPushNode a,b
            string[] wants = (id ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (wants.Length > 1)
            {
                foreach (string w in wants) lines.AddRange(ProbeNode(w));
                return lines;
            }

            string want = (id ?? "").Trim();
            if (want.Length == 0)
            {
                lines.Add("用法：debugEventPushNode <条目 id>，例如 debugEventPushNode t_man_space");
                lines.Add("items 共 " + dict.Count + " 条 · 未锁目标 " + _goalCount + " 项 · 已锁不在目标内 " + _lockedExcluded + " 项");
                return lines;
            }

            string key = null;
            object item = null;
            if (dict.Contains(want)) { key = want; item = dict[want]; }
            else
            {
                foreach (DictionaryEntry entry in dict)
                {
                    string k = entry.Key as string ?? "";
                    if (k.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0) { key = k; item = entry.Value; break; }
                }
            }
            if (item == null)
            {
                lines.Add("items 里没找到 " + want + "（共 " + dict.Count + " 条）");
                return lines;
            }

            double owned = ReadOwned(itemType, item);
            bool locked = ReadLocked(itemType, item);
            object cost = ReadMember(itemType, item, "cost");
            int s = 0;
            double costLog = NegInf;
            if (cost != null)
            {
                for (int k = 0; k < 4; k++)
                {
                    double l = CrySlotLog10(cost, SlotNames[k]);
                    if (l <= NegInf) continue;
                    costLog = l; s = k; break;   // 与快照同口径：第一个非零槽（a,b,e,f）
                }
            }
            double mult = ReadNumber(itemType, item, "multiplier");

            lines.Add("探针 · 条目=" + key + " · 名称=" + ReadDisplayName(itemType, item) +
                      " · category=" + ReadEnumName(itemType, item, "category") +
                      " · nodeType=" + ReadEnumName(itemType, item, "nodeType"));
            lines.Add("槽位=" + SlotNames[s] + "(" + SlotTargets[s] + ") · cost=" + DescribeCry(cost) +
                      " → costLog=" + FormatLog(costLog));
            lines.Add("bank[" + SlotNames[s] + "]=" + FormatLog(_banks[s]) +
                      " · income[" + SlotNames[s] + "]=" + FormatLog(_income[s]) +
                      " · 够钱=" + (_banks[s] >= costLog ? "是" : "否"));
            lines.Add("owned=" + owned.ToString("0.######", CultureInfo.InvariantCulture) +
                      " · locked=" + (locked ? "是" : "否") +
                      " · multiplier=" + mult.ToString("0.####", CultureInfo.InvariantCulture) +
                      " · 属于目标=" + (IncludeInGoal(locked, owned) ? "是" : "否"));

            var steps = new List<string>();
            IncomeReading reading = GetIncomeReading(item, owned);
            steps.Add("incomeRate(): " + DescribeSlotLogs(EnsureIncomeRate(itemType, item, reading), reading.RateLog) +
                      (reading.RateOk ? "" : "（读失败：" + reading.RateFail + "）"));
            steps.Add("incomeIncreaseFromPurchase(1): " + DescribeSlotLogs(EnsureIncomeInc(itemType, item, reading), reading.IncLog) +
                      (reading.IncOk ? "" : "（读失败：" + reading.IncFail + "）"));
            steps.Add("CanPlayerAffordItem=" + (locked ? "未调用（条目已锁）"
                      : (_mAfford == null ? "方法不可用 → 降级" : (AffordRaw(item, s, costLog) ? "是" : "否"))));
            string src;
            double unit = UnitIncomeLogFor(itemType, item, GetItemStatic(itemType, item, dict), reading, s, owned, out src);
            if (unit <= NegInf) unit = UnitIncomeLog(itemType, item, s, owned, out src, steps);   // 兜底链的完整步骤也打出来
            for (int i = 0; i < steps.Count; i++) lines.Add("  " + steps[i]);
            lines.Add("结论：unitIncomeLog=" + FormatLog(unit) + " · 来源=" + src);

            sw.Stop();
            lines.Add("探针耗时=" + sw.Elapsed.TotalMilliseconds.ToString("0.000", CultureInfo.InvariantCulture) + " ms");
            return lines;
        }

        /// <summary>
        /// 该槽位在**当前模拟**下是不是一个真实在用的币种。
        /// 口径来自 <see cref="CurrencyTable"/>（main a/b、dino e/f、beyond a/b/e、event 前 N 个活动币），
        /// 与「自动点击会点哪些货币」共用同一个真源，避免两处各写一套。
        /// 取不到货币表 / 仿真未知时一律返回 true（不过滤），宁可多算也不要把真实币种漏掉。
        /// </summary>
        /// <summary>
        /// P0-2：汇总「为了解锁剩下的目标，还得先花多少钱买开门前置」。
        ///
        /// 为什么需要：活动里大量目标卡在 `STANDARD/生成器:N` / `PAYOUT/生成器:N` 这类件数门上，
        /// 钱必须先砸进生成器。只按目标自身成本算 ETA 会系统性低估 ——
        /// 真机实测（pollen，无 buff）：模型 1905 秒 vs 实际约 4920 秒，差 2.6 倍，主因就是这块没算。
        ///
        /// 口径：对每个「未解锁且属于目标」的节点，遍历它的购买型前置边，
        /// 缺口件数 = ceil(need + 1 - have)，成本 = 前置当前单价 × 缺口件数（log 空间累加）。
        /// </summary>
        private void ComputeGateCost()
        {
            _gateCostLog = NegInf;
            _gateGoalCount = 0;
            if (_nodes == null || _nodes.Length == 0) return;

            int n = _nodes.Length;
            for (int i = 0; i < n; i++)
            {
                Node nd = _nodes[i];
                if (!nd.TargetEligible || nd.Reachable || nd.Owned >= 0.5) continue;
                if (!nd.Locked) continue;                 // 已解锁的不用开门
                _gateGoalCount++;

                // 直接用边表反查（边数量级 10^2，比建反向索引更省事）
                for (int e = 0; e < _edgeTo.Count; e++)
                {
                    if (_edgeTo[e] != i) continue;
                    int pi = _edgeFrom[e];
                    if (pi < 0 || pi >= n) continue;
                    double need = _edgeNeed[e];
                    double have = _edgeHave[e];
                    double missing = Math.Ceiling(need + 1.0 - have);
                    if (missing < 1.0) missing = 1.0;
                    double per = _nodes[pi].CostLog;
                    if (per <= NegInf) continue;
                    double total = per + Math.Log10(missing);
                    _gateCostLog = LogAdd(_gateCostLog, total);
                }
            }
        }

        /// <summary>开门成本（log10，该活动币槽口径的近似汇总）；NegInf = 没有要开门的目标。</summary>
        private double _gateCostLog = NegInf;
        /// <summary>需要开门的目标数（诊断用）。</summary>
        private int _gateGoalCount;

        /// <summary>
        /// 「开门成本」折算成时间的文案（P0-2）。取不到收入或没有开门目标时返回空串。
        /// 口径：开门总成本 ÷ 当前该活动主币槽的每秒收入。
        /// </summary>
        private string GateCostText()
        {
            try
            {
                if (_gateCostLog <= NegInf || _gateGoalCount <= 0) return "";
                // 取收入最大的那个槽做近似（活动通常只有一个币槽真实在用）
                double bestLog = NegInf;
                for (int s = 0; s < 4; s++)
                {
                    if (!SlotActiveInSim(s)) continue;
                    if (_income[s] > bestLog) bestLog = _income[s];
                }
                if (bestLog <= NegInf) return "";
                double sec = Math.Pow(10.0, _gateCostLog - bestLog);
                // 算出来不可信（溢出 / 超过上限）时宁可不显示，也别甩一个「无法估算」给用户看。
                if (double.IsNaN(sec) || double.IsInfinity(sec) || sec <= 0 || sec >= TimeCap) return "";
                return FormatEtaDuration(sec);
            }
            catch { return ""; }
        }

        /// <summary>当前加速倍率：读游戏的 <c>ADBoostButton.BoostStatus</c>。
        ///   NONE → 1.0（无加成） / BOOST → 2.0 / OVERDRIVE → 4.0
        /// 与 <c>Calculator</c> 里 <c>PRODUCTION_RATE = (1 + BOOST_PRODUCTION) × 飞升加成</c> 同一口径
        /// （BOOST_PRODUCTION: 无 0 / BOOST 1 / OVERDRIVE 3）。
        /// 取不到时返回 1.0（不放大），绝不抛异常。
        /// </summary>
        private static double ReadBoostMultiplier()
        {
            try
            {
                Type t = FindType("ADBoostButton");
                if (t == null) return 1.0;
                PropertyInfo prop = t.GetProperty("BoostStatus",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object v = prop != null ? prop.GetValue(null, null) : null;
                if (v == null) return 1.0;
                string name = v.ToString();
                if (string.Equals(name, "OVERDRIVE", StringComparison.OrdinalIgnoreCase)) return 4.0;
                if (string.Equals(name, "BOOST", StringComparison.OrdinalIgnoreCase)) return 2.0;
                return 1.0;
            }
            catch
            {
                return 1.0;
            }
        }

        /// <summary>本轮快照用的加速倍率（诊断用）。</summary>
        private double _boostMult = 1.0;

        /// <summary>
        /// 【诊断开关】是否在 <c>incomeRate()</c> 之外再乘一次加速倍率。
        /// 游戏的 <c>incomeRate()</c> 内部已经乘了 <c>Constants.PRODUCTION_RATE</c>；
        /// 这里再乘就是重复计。默认关闭，等实测 A/B 确认后再决定去留。
        /// </summary>
        internal static bool BoostMultApply = false;

        private bool SlotActiveInSim(int slotIdx)
        {
            try
            {
                string target = slotIdx >= 0 && slotIdx < SlotTargets.Length ? SlotTargets[slotIdx] : "";
                if (target.Length == 0)
                {
                    return true;
                }
                // 仿真的唯一真源：CurrencyTable 每次按游戏当前状态重建（活动里就是前 N 个活动币）。
                // AppliesFor 对未知/非法仿真返回 true，所以拿不到仿真时不会误挡真实币种。
                return CurrencyTable.AppliesFor(target, SimType);
            }
            catch
            {
                return true;
            }
        }

        private string DescribeTapValues()
        {
            var sb = new StringBuilder();
            for (int s = 0; s < 4; s++)
            {
                if (s > 0) sb.Append(" · ");
                sb.Append(SlotNames[s]).Append("(").Append(SlotTargets[s]).Append(")=").Append(FormatLog(TapValueLog(s)));
            }
            return sb.ToString();
        }

        private static string FormatLog(double log10v)
        {
            if (double.IsNaN(log10v) || log10v <= NegInf) return "-inf";
            if (log10v > 300) return ">1e300";
            return log10v.ToString("0.##", CultureInfo.InvariantCulture);
        }

        // ==================================================================
        // 格式化
        // ==================================================================
        internal static string FormatDuration(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds >= TimeCap) return "无法估算";
            if (seconds < 0) seconds = 0;
            if (seconds < 60) return Math.Round(seconds).ToString("0", CultureInfo.InvariantCulture) + " 秒";

            long total = (long)Math.Round(seconds);
            if (total < 3600)
            {
                long m = total / 60, s = total % 60;
                return s == 0
                    ? m.ToString(CultureInfo.InvariantCulture) + " 分"
                    : m.ToString(CultureInfo.InvariantCulture) + " 分 " + s.ToString(CultureInfo.InvariantCulture) + " 秒";
            }
            if (total < 86400)
            {
                long h = total / 3600, m = (total % 3600) / 60;
                return m == 0
                    ? h.ToString(CultureInfo.InvariantCulture) + " 小时"
                    : h.ToString(CultureInfo.InvariantCulture) + " 小时 " + m.ToString(CultureInfo.InvariantCulture) + " 分";
            }
            long d = total / 86400, hh = (total % 86400) / 3600;
            if (d < 365)
            {
                return hh == 0
                    ? d.ToString(CultureInfo.InvariantCulture) + " 天"
                    : d.ToString(CultureInfo.InvariantCulture) + " 天 " + hh.ToString(CultureInfo.InvariantCulture) + " 小时";
            }
            // 超过一年：改用「年」为主单位（活动后置节点的真实等待常到这个量级），
            // 否则会输出「115740740740 天」这种没有意义的数字。
            double years = seconds / 31557600.0;   // 365.25 天
            if (years < 1e4)
            {
                return years >= 100
                    ? years.ToString("0", CultureInfo.InvariantCulture) + " 年"
                    : years.ToString("0.#", CultureInfo.InvariantCulture) + " 年";
            }
            return years.ToString("0.0e+0", CultureInfo.InvariantCulture) + " 年";
        }

        internal static string FormatClock(DateTime t)
        {
            return t.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 「预计清空用时」的人话表述。活动里时间是有上限的（本场结束），
        /// 所以不能只丢一个「13 万年」出去，而要回答玩家真正关心的两件事：
        /// 能不能在活动结束前清空；如果不能，大致需要多久。
        /// </summary>
        internal string FormatEtaDuration(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds >= TimeCap) return "无法估算";
            double left = _simLeftValid ? _simLeftSeconds : double.NaN;
            if (!double.IsNaN(left) && left > 0)
            {
                if (seconds <= left) return FormatDuration(seconds);

                // 来不及的时候不要报「约需 57.7 年」这种数字：玩家拿它没用，
                // 而且模型在活动后期价格随进度变化时会严重外推失真。
                // 改报真正可用的信息：按当前节奏，活动结束前还能清掉几项。
                int can = EstimateClearableByHorizon(left);
                if (can >= 0)
                    return "超出活动剩余时间（按当前节奏，结束前约能再清 " + can + " 项 / 剩 " + _goalCount + " 项）";
                return "超出活动剩余时间";
            }
            return FormatDuration(seconds);
        }

        /// <summary>
        /// 只统计「已解锁且前置已满足」的目标的推演用时。
        /// 未解锁节点的价格由 baseCost × enhanceMult 决定，而 enhanceMult 随进度膨胀，
        /// 把它们算进 ETA 会得到「几十年」这种明显失真的结果。
        /// </summary>
        private void ComputeNearTermEta(out double seconds, out int nearCount, out int farCount)
        {
            seconds = double.NaN; nearCount = 0; farCount = 0;
            int n = _nodes.Length;
            if (n == 0) return;
            if (_remainScratch.Length < n) _remainScratch = new bool[n];

            int cnt = 0;
            for (int i = 0; i < n; i++)
            {
                Node node = _nodes[i];
                bool near = node.InGoal && !node.Locked && node.Unmet == 0 && node.ExtOk;
                _remainScratch[i] = near;
                if (near) cnt++;
                else if (node.InGoal) farCount++;
            }
            nearCount = cnt;
            if (cnt <= 0) return;

            Array.Copy(_banks, _banksScratch, 4);
            Array.Copy(_income, _incomeScratch, 4);
            RolloutResult r = Rollout(_model, _banksScratch, _incomeScratch, _remainScratch, cnt, -1, double.NaN);
            seconds = r.Seconds;
        }

        /// <summary>
        /// 按当前节奏估算「活动结束前还能清几项」：优先用实测清空速率（最近几次真实完成的间隔），
        /// 没有样本时退回「下一个目标的到达时间」。返回 -1 表示估不出来。
        /// </summary>
        private int EstimateClearableByHorizon(double horizon)
        {
            if (_goalCount <= 0) return 0;
            if (horizon <= 0 || double.IsNaN(horizon)) return -1;

            if (_clearAt.Count >= 2)
            {
                float now;
                try { now = Time.realtimeSinceStartup; } catch { now = 0f; }
                if (now > 0f)
                {
                    float last = _clearAt[_clearAt.Count - 1];
                    float first = _clearAt[_clearAt.Count - 1];
                    int used = 0;
                    for (int i = _clearAt.Count - 1; i >= 0; i--)
                    {
                        if (now - _clearAt[i] > 1800f) break;
                        first = _clearAt[i];
                        used++;
                    }
                    double span = last - first;
                    if (used >= 2 && span > 1.0)
                    {
                        double perItem = span / (used - 1);
                        int n = (int)(horizon / perItem);
                        if (n < 0) n = 0;
                        return n > _goalCount ? _goalCount : n;
                    }
                }
            }

            int nx = NextGoalByArrival();
            if (nx >= 0)
            {
                Node node = _nodes[nx];
                double one = TimeToReachGrow(_banks[node.SlotIdx], _income[node.SlotIdx], node.CostLog,
                                             _incomeGrowth[node.SlotIdx]);
                if (!double.IsNaN(one) && one > 0 && !double.IsInfinity(one))
                {
                    int n = (int)(horizon / one);
                    if (n < 1) n = 1;
                    return n > _goalCount ? _goalCount : n;
                }
            }
            return -1;
        }

        internal string FormatEta()
        {
            // 超过一年就不再给「预计完成时刻」：那是几十万年后，写出来只会误导
            if (double.IsNaN(EtaSeconds) || double.IsInfinity(EtaSeconds) || EtaSeconds >= TimeCap) return "";
            if (EtaSeconds > 31557600.0 * 2) return "";
            DateTime now = DateTime.Now;
            DateTime at = now.AddSeconds(EtaSeconds);
            int dayDiff = (at.Date - now.Date).Days;
            if (dayDiff <= 0) return FormatClock(at);
            if (dayDiff == 1) return "明天 " + FormatClock(at);
            return dayDiff.ToString(CultureInfo.InvariantCulture) + " 天后 " + FormatClock(at);
        }

        public string DetailText()
        {
            string head = "已买 " + Bought + " / " + Total;
            if (string.IsNullOrEmpty(Eta)) return head;
            return head + " · 预计 " + Eta;
        }

        private void Log(string line)
        {
            if (_log != null) _log.LogInfo(line);
        }

        // ==================================================================
        // 反射绑定
        // ==================================================================
        private static Type _itemType;
        private static FieldInfo _fCost, _fOutput, _fBaseIncome, _fMultiplier, _fTitle;
        private static PropertyInfo _pOwned, _pLocked, _pDisplayName;

        // 成员查找缓存：逐节点反射时 GetField/GetProperty 沿继承链上溯是热点（快照里几千次调用，
        // 单次快照能吃掉 280 ms 主线程）。查找结果按「类型全名|成员名」缓存，null 也缓存。
        private static readonly Dictionary<string, FieldInfo> _memFields = new Dictionary<string, FieldInfo>(256);
        private static readonly Dictionary<string, PropertyInfo> _memProps = new Dictionary<string, PropertyInfo>(256);
        private static readonly HashSet<string> _memMissing = new HashSet<string>();
        private static MethodInfo _mAfford, _mBuy, _mBuyBg;

        private bool BindItemMembers(Type itemType)
        {
            if (_itemType == itemType && _mBuy != null) return true;
            _itemType = itemType;
            _fCost = itemType.GetField("cost", All);
            _fOutput = itemType.GetField("output", All);
            _fBaseIncome = itemType.GetField("_baseIncomeRate", All);
            _fMultiplier = itemType.GetField("multiplier", All);
            _fTitle = itemType.GetField("title", All);
            _pOwned = itemType.GetProperty("owned", All);
            _pLocked = itemType.GetProperty("locked", All);
            _pDisplayName = itemType.GetProperty("DisplayName", All);

            Type calcType = FindType("Calculator");
            if (calcType != null)
            {
                // 带默认值参数的方法会有多个重载，GetMethod(name) 会抛 AmbiguousMatchException，必须按参数个数挑。
                _mBuy = PickMethod(calcType, "BuyItem", 6);
                // 活动场景专用：BuyItem 走 UI/音效路径，在 EventGame 里会抛 TargetInvocationException；
                // 游戏自己的 EventAutomationManager 用的就是 BuyItemBackground(item, buy, fireCacheUpdates)。
                _mBuyBg = PickMethod(calcType, "BuyItemBackground", 3);
                _mAfford = PickMethod(calcType, "CanPlayerAffordItem", 2);
            }
            // cost 在部分版本是属性不是字段（ReadMember 先字段后属性），两者之一可读即算绑定成功。
            bool costReadable = _fCost != null || itemType.GetProperty("cost", All) != null;
            return costReadable && _mBuy != null;
        }

        /// <summary>按参数个数精确挑重载：GetMethod(name) 遇到多重重载 + 默认参数会抛 AmbiguousMatchException。</summary>
        private static MethodInfo PickMethod(Type t, string name, int paramCount)
        {
            try
            {
                MethodInfo[] all = t.GetMethods(All);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].Name == name && all[i].GetParameters().Length == paramCount) return all[i];
                }
            }
            catch { }
            return null;
        }

        private static object ReadMember(Type t, object owner, string name)
        {
            if (t == null) return null;
            string key = t.FullName + "|" + name;
            if (_memMissing.Contains(key)) return null;

            FieldInfo f;
            if (!_memFields.TryGetValue(key, out f))
            {
                // 私有成员可能声明在基类上（ItemInfo 的 _baseIncomeRate 就是一例）：单层 GetField 找不到，
                // 必须沿 BaseType 逐级上溯，否则单位收入恒 -inf、推演只能靠点击收入瞎猜。
                for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    try
                    {
                        f = cur.GetField(name, All | BindingFlags.DeclaredOnly);
                        if (f != null) break;
                    }
                    catch { }
                }
                _memFields[key] = f;
            }
            if (f != null)
            {
                try { return f.GetValue(owner); } catch { return null; }
            }

            PropertyInfo p;
            if (!_memProps.TryGetValue(key, out p))
            {
                for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    try
                    {
                        p = cur.GetProperty(name, All | BindingFlags.DeclaredOnly);
                        if (p != null)
                        {
                            if (p.GetIndexParameters().Length != 0) p = null;
                            break;
                        }
                    }
                    catch { }
                }
                _memProps[key] = p;
            }
            if (p != null)
            {
                try { return p.GetValue(owner, null); } catch { return null; }
            }

            _memMissing.Add(key);
            return null;
        }

        private static double ReadNumber(Type t, object owner, string name)
        {
            return ToDouble(ReadMember(t, owner, name));
        }

        private static double ToDouble(object v)
        {
            if (v == null) return 0;
            try
            {
                if (v is double d) return d;
                if (v is float f) return f;
                if (v is long l) return l;
                if (v is int i) return i;
                if (v is bool b) return b ? 1 : 0;
                return Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            catch { }
            try
            {
                Type t = v.GetType();
                object m = ReadMember(t, v, "Mantissa");
                object e = ReadMember(t, v, "Exponent");
                if (m != null && e != null)
                {
                    double mant = Convert.ToDouble(m, CultureInfo.InvariantCulture);
                    double exp = Convert.ToDouble(e, CultureInfo.InvariantCulture);
                    return mant * Math.Pow(10.0, exp);
                }
            }
            catch { }
            return 0;
        }

        private static string ReadEnumName(Type t, object item, string field)
        {
            try
            {
                FieldInfo f = ReadEnumField(t, field);
                if (f == null) return "";
                object v = f.GetValue(item);
                return v == null ? "" : v.ToString();
            }
            catch { return ""; }
        }

        /// <summary>枚举/普通字段的缓存查找（含继承链），供 ReadEnumName 等热点使用。</summary>
        private static FieldInfo ReadEnumField(Type t, string field)
        {
            string key = t.FullName + "|@" + field;
            FieldInfo f;
            if (_memFields.TryGetValue(key, out f)) return f;
            try { f = t.GetField(field, All); } catch { f = null; }
            _memFields[key] = f;
            return f;
        }

        private static double ReadOwned(Type t, object item)
        {
            try
            {
                if (_pOwned != null) return Convert.ToDouble(_pOwned.GetValue(item, null), CultureInfo.InvariantCulture);
                PropertyInfo p = t.GetProperty("owned", All);
                if (p != null) return Convert.ToDouble(p.GetValue(item, null), CultureInfo.InvariantCulture);
                FieldInfo f = t.GetField("owned", All);
                if (f != null) return Convert.ToDouble(f.GetValue(item), CultureInfo.InvariantCulture);
            }
            catch { }
            return 0;
        }

        /// <summary>游戏自己的分数/声望门：IsSimScoreLocked()（主模拟里有 sim score 要求且还没到分数时返回 true）。</summary>
        private static bool ReadScoreLocked(Type t, object item)
        {
            try
            {
                MethodInfo m = t.GetMethod("IsSimScoreLocked", All);
                if (m == null) return false;
                object v = m.Invoke(item, null);
                return v is bool b && b;
            }
            catch { return false; }
        }

        private static bool ReadLocked(Type t, object item)
        {
            try
            {
                PropertyInfo p = _pLocked ?? t.GetProperty("locked", All);
                if (p != null)
                {
                    object v = p.GetValue(item, null);
                    if (v is bool b) return b;
                    return ToDouble(v) > 0.5;
                }
                FieldInfo f = t.GetField("locked", All);
                if (f != null)
                {
                    object v = f.GetValue(item);
                    if (v is bool b) return b;
                    return ToDouble(v) > 0.5;
                }
            }
            catch { }
            return false;
        }

        private static string ReadDisplayName(Type t, object item)
        {
            try
            {
                if (_pDisplayName != null)
                {
                    string s = _pDisplayName.GetValue(item, null) as string;
                    if (!string.IsNullOrEmpty(s)) return s;
                }
                FieldInfo f = _fTitle ?? t.GetField("title", All);
                if (f != null)
                {
                    string s = f.GetValue(item) as string;
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch { }
            return "";
        }

        // Cry 槽位 → log10（a/b 是 BigDouble：Exponent + log10(Mantissa)；c..h 是 double）
        private static double CrySlotLog10(object cry, string slot)
        {
            if (cry == null) return NegInf;
            object part;
            try { part = ReadMember(cry.GetType(), cry, slot); }
            catch { return NegInf; }
            if (part == null) return NegInf;

            if (part is double) { double d = (double)part; return d > 0 ? Math.Log10(d) : NegInf; }
            if (part is float) { float f = (float)part; return f > 0 ? Math.Log10(f) : NegInf; }

            try
            {
                Type t = part.GetType();
                object mantObj = ReadMember(t, part, "Mantissa");
                object expObj = ReadMember(t, part, "Exponent");
                if (mantObj == null || expObj == null) return NegInf;
                double mant = Convert.ToDouble(mantObj, CultureInfo.InvariantCulture);
                double exp = Convert.ToDouble(expObj, CultureInfo.InvariantCulture);
                if (mant <= 0) return NegInf;
                return exp + Math.Log10(mant);
            }
            catch { return NegInf; }
        }

        // 点击每击产量（对数）
        private static readonly MethodInfo[] _tapMethods = new MethodInfo[4];
        private static readonly double[] _tapCache = { double.NaN, double.NaN, double.NaN, double.NaN };
        private static int _tapFrame = -1;

        private static double TapValueLog(int slotIdx)
        {
            int frame;
            try { frame = Time.frameCount; } catch { frame = 0; }
            if (frame != _tapFrame)
            {
                for (int i = 0; i < 4; i++) _tapCache[i] = double.NaN;
                _tapFrame = frame;
            }
            if (!double.IsNaN(_tapCache[slotIdx])) return _tapCache[slotIdx];

            if (_tapMethods[slotIdx] == null)
            {
                Type gc = FindType("GameController");
                string name = slotIdx == 0 ? "CalTapEvolutionValue"
                            : slotIdx == 1 ? "CalTapIdeaValue"
                            : slotIdx == 2 ? "CalTapSciValue"
                            : "CalTapDinoValue";
                _tapMethods[slotIdx] = gc == null ? null : gc.GetMethod(name, All);
            }

            double result = NegInf;
            MethodInfo m = _tapMethods[slotIdx];
            if (m != null)
            {
                try
                {
                    ParameterInfo[] ps = m.GetParameters();
                    object[] args = new object[ps.Length];
                    for (int i = 0; i < ps.Length; i++)
                    {
                        Type pt = ps[i].ParameterType;
                        if (pt == typeof(double)) args[i] = 1.0;
                        else if (pt == typeof(float)) args[i] = 1.0f;
                        else if (pt == typeof(bool)) args[i] = true;
                        else args[i] = pt.IsValueType ? Activator.CreateInstance(pt) : null;
                    }
                    result = ObjectLog10(m.Invoke(null, args));
                }
                catch { result = NegInf; }
            }

            _tapCache[slotIdx] = result;
            return result;
        }

        private static double ObjectLog10(object v)
        {
            if (v == null) return NegInf;
            if (v is double) { double d = (double)v; return d > 0 ? Math.Log10(d) : NegInf; }
            if (v is float) { float f = (float)v; return f > 0 ? Math.Log10(f) : NegInf; }
            try
            {
                Type t = v.GetType();
                object mantObj = ReadMember(t, v, "Mantissa");
                object expObj = ReadMember(t, v, "Exponent");
                if (mantObj != null && expObj != null)
                {
                    double mant = Convert.ToDouble(mantObj, CultureInfo.InvariantCulture);
                    double exp = Convert.ToDouble(expObj, CultureInfo.InvariantCulture);
                    if (mant <= 0) return NegInf;
                    return exp + Math.Log10(mant);
                }
                double d = ToDouble(v);
                return d > 0 ? Math.Log10(d) : NegInf;
            }
            catch { return NegInf; }
        }

        // ==================================================================
        // 类型与单例
        // ==================================================================
        private static readonly Dictionary<string, Type> TypeCache = new Dictionary<string, Type>(StringComparer.Ordinal);

        private static Type FindType(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            Type cached;
            if (TypeCache.TryGetValue(name, out cached)) return cached;

            Type found = null;
            try
            {
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length && found == null; i++)
                {
                    try { found = asms[i].GetType(name, false); }
                    catch { found = null; }
                }
            }
            catch { found = null; }
            // 只缓存命中的结果：缓存 null 会让「解析早于程序集就绪」变成永久失败。
            if (found != null) TypeCache[name] = found;
            return found;
        }

        private static object GetSingletonInstance(string typeName)
        {
            Type t = FindType(typeName);
            while (t != null)
            {
                try
                {
                    PropertyInfo p = t.GetProperty("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                    if (p != null)
                    {
                        object v = p.GetValue(null, null);
                        if (v != null) return v;
                    }
                    FieldInfo f = t.GetField("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                    if (f != null)
                    {
                        object v = f.GetValue(null);
                        if (v != null) return v;
                    }
                }
                catch { }
                t = t.BaseType;
            }
            return null;
        }
    }
}
