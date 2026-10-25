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

        private const int RolloutMaxSteps = 400;
        private const float DecisionIntervalSeconds = 0.5f;
        private const float BuyLogSeconds = 5f;
        private const float WarnLogSeconds = 60f;
        private const int MaxCandidateRollouts = 24;
        private const int MaxBuysPerTick = 1;
        private const int MaxGeneratorBuys = 50;          // 每个生成器（物品）单次推演最多买 50 次
        private const int MaxGeneratorCandidates = 24;    // 决策时最多评估 24 个生成器（按回本时间升序取）
        private const float ItemLogSeconds = 5f;          // 同一物品的购买日志节流
        private const double TimeCap = 1e12;
        private const double RolloutUnreachable = 1e11;
        private const double NegInf = -1e9;          // -inf 哨兵（log10 空间）

        private static readonly string[] SlotNames = { "a", "b", "e", "f" };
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
            public bool InGoal;
            public bool TargetEligible;         // 属于面板目标口径（只有它进清空进度的分母）
            public bool Repeatable;             // 生成器：可反复购买
            public int RepeatLeft;              // 生成器剩余可买次数（快照值，单个推演内最多 MaxGeneratorBuys）
            public double PaybackLog = double.PositiveInfinity;  // 回本时间 log10(秒) = costLog - UnitIncomeLog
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
            public int[][] SlotNodes = new int[][] { new int[0], new int[0], new int[0], new int[0] };
            public double[] ScratchCost = new double[0];
            public int[] RepeatInit = new int[0];        // 每节点可反复购买次数（生成器 = MaxGeneratorBuys，其余 0）
            public int[] Repeat = new int[0];            // 推演内剩余次数（scratch，每次 Rollout 从 RepeatInit 重置）
            // 基准推演（不买生成器）用的 scratch 副本：算「剩余待完成总时长」时不能污染调用方传进来的数组
            public readonly double[] BaseBanks = new double[4];
            public readonly double[] BaseIncome = new double[4];
            public bool[] BaseRemain = new bool[0];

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
        private int _goalCount;
        private int _lockedExcluded;   // 因「已锁」被排除在目标之外的节点数（进度分母会随解锁增长）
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
                Eta = "";
                EtaSeconds = double.PositiveInfinity;
                return;
            }
            Bought = Total - _goalCount;
            if (Total > 0 && _goalCount > 0) Decide(false);
            else { Eta = ""; EtaSeconds = double.PositiveInfinity; Plan = "当前模拟无可买节点"; }
        }

        private void Step()
        {
            InSim = IsEventSim();
            RefreshSimLeft();

            if (!BuildSnapshot())
            {
                State = "当前模拟无可买节点";
                Plan = "读不到 ItemInfo / Calculator，等待场景就绪";
                Eta = "";
                EtaSeconds = double.PositiveInfinity;
                Bought = 0;
                Total = 0;
                return;
            }

            Bought = Total - _goalCount;

            // 口径：通用（活动优先）——主模拟 / 恐龙 / 超越与活动共用同一套规划器，
            // InSim 只用来给「活动剩余时间」写文案，绝不当出手门禁。
            if (Total <= 0)
            {
                State = "当前模拟无可买节点";
                Plan = "当前模拟没有可买的研究节点";
                Eta = "";
                EtaSeconds = double.PositiveInfinity;
                return;
            }

            if (_goalCount == 0)
            {
                State = "已完成";
                Plan = "全部节点已清空";
                EtaSeconds = 0;
                Eta = FormatDuration(0);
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
        private void Decide(bool allowBuy)
        {
            _decisionIndex = -1;
            _decisionBest = double.PositiveInfinity;
            _decisionWait = double.PositiveInfinity;
            _decisionBestLeft = 0;
            _decisionFallback = false;

            RolloutResult wait = RolloutCurrent();
            _decisionWait = wait.Seconds;
            _decisionWaitBought = wait.Bought;
            _decisionWaitLeft = wait.Left;
            // 回本收手门槛：本轮所有候选共用同一个「剩余待完成总时长」
            // = 基准推演（一件生成器都不买、纯等收入买完目标）的用时。
            _genWindowSeconds = wait.Baseline;
            if (double.IsNaN(_genWindowSeconds)) _genWindowSeconds = wait.Seconds;

            // 候选 = 属于 goal（已锁节点在快照里就被剔除）&& 现在够钱买
            _candIdx.Clear();
            _candTime.Clear();
            int n = _nodes.Length;
            for (int i = 0; i < n; i++)
            {
                Node node = _nodes[i];
                if (node.Locked || !node.InGoal) continue;
                if (_banks[node.SlotIdx] < node.CostLog) continue;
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

            for (int k = 0; k < _candIdx.Count; k++)
            {
                int i = _candIdx[k];
                RolloutResult r = RolloutAfterBuy(i);
                if (r.Seconds < _decisionBest)
                {
                    _decisionBest = r.Seconds;
                    _decisionBestLeft = r.Left;
                    _decisionIndex = i;
                }
            }

            // 规格口径：「预计清空用时」= 当前状态的 Rollout（不买分支）的秒数
            EtaSeconds = _decisionWait;
            Eta = FormatDuration(_decisionWait);

            // 平局必须偏向「买」：升级节点不给收入，买它之后银行变少、后续节点到达更晚，
            // 于是「立刻买」与「等」两支推演常常算出**完全相同**的用时 —— 若要求「买」严格更优，
            // 这类够钱的升级就永远买不下去（真机现象：「已够钱，等推演给出更优解」一直挂着不买）。
            // 口径：买分支不劣于等分支（含平局）就买，买下本身就是进度，绝不劣于原地等。
            bool buyNow = _decisionIndex >= 0 && ShouldBuyNow(_decisionBest, _decisionWait);

            // 两个分支都不可估算（TimeCap）：推演退化，但绝不允许「什么都不买、永远等」的死状态。
            // 退化为「买当前最早到达、且现在够钱」的那个 goal（够钱就意味着买它必然推进进度）。
            if (!buyNow && !wait.Estimable && _decisionBest >= TimeCap)
            {
                int fb = PickFallbackBuyIndex(_banks, _income, _model.SlotOf, _model.CostLog, _remain, n);
                if (fb >= 0)
                {
                    _decisionIndex = fb;
                    _decisionFallback = true;
                    buyNow = true;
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
                if (next >= 0)
                {
                    Node node = _nodes[next];
                    double need = TimeToReach(_banks[node.SlotIdx], _income[node.SlotIdx], node.CostLog);
                    string suffix;
                    if (_banks[node.SlotIdx] >= node.CostLog) suffix = "（已够钱，等推演给出更优解）";
                    else if (double.IsInfinity(need) || need >= TimeCap) suffix = "（当前收入无法估算）";
                    else suffix = "（还需 " + FormatDuration(need) + "）";
                    Plan = "攒钱等升级：下一个 " + node.Id + "(" + node.Name + ")" + suffix;
                }
                else
                {
                    Plan = "攒钱等升级";
                }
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

            if (Buy(target))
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
            for (int i = 0; i < _nodes.Length; i++)
            {
                Node node = _nodes[i];
                if (!node.Repeatable || node.Locked || node.InGoal) continue;
                if (!(node.PaybackLog < windowLog)) continue;
                if (_banks[node.SlotIdx] < node.CostLog) continue;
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
                double t = TimeToReach(_banks[node.SlotIdx], _income[node.SlotIdx], node.CostLog);
                if (t < bestTime) { bestTime = t; best = i; }
            }
            return best;
        }

        private bool Buy(Node node)
        {
            if (_calc == null || node.Item == null) return false;
            try
            {
                if (_pLocked != null && _pLocked.GetValue(node.Item, null) is bool locked && locked) return false;
                if (_mAfford == null || _mBuy == null) return false;
                object ok = _mAfford.Invoke(_calc, new object[] { node.Item, 1 });
                if (!(ok is bool canBuy) || !canBuy) return false;
                object r = _mBuy.Invoke(_calc, new object[] { node.Item, 1, true, false, true, true });
                return r is bool bought && bought;
            }
            catch (Exception ex)
            {
                Log("活动推图 → 购买失败 " + node.Id + "：" + ex.GetType().Name + " " + ex.Message);
                return false;
            }
        }

        // ==================================================================
        // 状态快照（每次决策重建）
        // ==================================================================
        private bool BuildSnapshot()
        {
            _nodeList.Clear();
            _goalCount = 0;
            _lockedExcluded = 0;
            Total = 0;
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

                string category = ReadEnumName(itemType, item, "category");
                string nodeType = ReadEnumName(itemType, item, "nodeType");
                double owned = ReadOwned(itemType, item);

                // 收入汇总：所有已拥有条目都算（不限目标口径）
                if (owned > 0)
                {
                    object output = ReadMember(itemType, item, "output");
                    if (output != null)
                    {
                        for (int s = 0; s < 4; s++)
                        {
                            double l = CrySlotLog10(output, SlotNames[s]);
                            if (l > NegInf) _income[s] = LogAdd(_income[s], l);
                        }
                    }
                }

                // 目标口径与 EventResearchStore 面板一致：BASE 且 category ∈ {RESEARCH,TROPHY}
                bool targetEligible = IsTargetNode(nodeType, category);

                // 已锁节点永远买不到。若把它们留在目标域里，Rollout 的 remaining 就永远清不空：
                // 推演会在 TimeCap 上返回、_decisionWait 与所有 RolloutAfterBuy 都变成 TimeCap、
                // _decisionBest < _decisionWait*0.999 恒为 false —— 于是「买」永远选不中。
                // 做法：在读取任何开销之前就整条剔除（不进 _nodes、不进目标、不进推演），
                // 只统计一个计数供诊断；顺带省掉每个已锁节点的一串反射。
                bool locked = ReadLocked(itemType, item);
                if (locked)
                {
                    if (owned < 0.5 && targetEligible) _lockedExcluded++;
                    continue;
                }

                object cost = ReadMember(itemType, item, "cost");
                if (cost == null) continue;

                int slotIdx = 0;
                double costLog = NegInf;
                for (int s = 0; s < 4; s++)
                {
                    double l = CrySlotLog10(cost, SlotNames[s]);
                    if (l > costLog) { costLog = l; slotIdx = s; }
                }

                // 生成器（物品）口径：cost 落在 a/b/e/f 某一槽 且 类别不是被排除的那几类。
                // 生成器允许与面板节点重叠（活动里的生成器本身就是 RESEARCH 面板节点）：
                // 这种条目先作为目标买 1 次，之后仍然作为生成器反复买。
                bool genCandidate = costLog > NegInf && GeneratorCategoryAllowed(category);
                if (!targetEligible && !genCandidate) continue;

                var node = new Node();
                node.Item = item;
                node.Id = key;
                node.Name = ReadDisplayName(itemType, item);
                node.Category = category;
                node.NodeType = nodeType;
                node.SlotIdx = slotIdx;
                node.CostLog = costLog;
                node.Locked = locked;
                node.TargetEligible = targetEligible;
                node.InGoal = targetEligible && IncludeInGoal(locked, owned);
                double mult = ReadNumber(itemType, item, "multiplier");
                node.Mult = mult > 1.0 ? mult : 1.15;
                node.UnitIncomeLog = UnitIncomeLog(itemType, item, slotIdx, owned, out node.IncomeSrc);
                // 生成器必须能算出「每买 1 件增加多少收入」，否则没法算回本时间，只当普通目标
                node.Repeatable = genCandidate && node.UnitIncomeLog > NegInf;
                node.RepeatLeft = node.Repeatable ? MaxGeneratorBuys : 0;
                node.PaybackLog = node.UnitIncomeLog > NegInf
                    ? node.CostLog - node.UnitIncomeLog
                    : double.PositiveInfinity;

                _nodeList.Add(node);
                if (node.InGoal) _goalCount++;
            }

            // Total = 当前「未锁」的候选目标节点总数（清空进度的分母），Bought = Total - _goalCount。
            // 生成器（物品）只提速、不增进度，所以绝不能计入分母。
            // 进度会随解锁而增长，这是口径上可接受的（Diagnose 里单独打印被锁排除的项数）。
            int total = 0;
            _genCount = 0;
            for (int i = 0; i < _nodeList.Count; i++)
            {
                Node nd = _nodeList[i];
                if (nd.TargetEligible) total++;
                if (nd.Repeatable) _genCount++;
            }
            Total = total;
            _nodes = _nodeList.ToArray();
            EnsureScratch(_nodes.Length);

            if (_calc != null)
            {
                for (int s = 0; s < 4; s++)
                {
                    double tapLog = TapValueLog(s);
                    if (tapLog > NegInf && ClicksPerSecond > 0)
                        _income[s] = LogAdd(_income[s], tapLog + Math.Log10(ClicksPerSecond));
                }
            }

            for (int i = 0; i < _nodes.Length; i++) _remain[i] = _nodes[i].InGoal;
            BuildModel();

            return true;
        }

        /// <summary>目标口径：未锁 且 未拥有。已锁节点随时可能解锁，所以每次决策重新算一遍。</summary>
        internal static bool IncludeInGoal(bool locked, double owned)
        {
            return !locked && owned < 0.5;
        }

        /// <summary>目标口径（清空进度只算这些）：BASE 节点，且 category ∈ {RESEARCH, TROPHY}。</summary>
        internal static bool IsTargetNode(string nodeType, string category)
        {
            if (nodeType != "BASE") return false;
            return category == "RESEARCH" || category == "TROPHY";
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
                m.RepeatInit[i] = node.Repeatable ? MaxGeneratorBuys : 0;
                bySlot[node.SlotIdx].Add(i);
            }
            for (int s = 0; s < 4; s++) m.SlotNodes[s] = bySlot[s].ToArray();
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

            double payoutRaw = PayoutMultiplierRaw(itemType, item);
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

        private static string RawText(double v)
        {
            if (double.IsNaN(v)) return "NaN（方法不可调用）";
            if (double.IsInfinity(v)) return v > 0 ? "+inf" : "-inf";
            return v.ToString("0.######", CultureInfo.InvariantCulture);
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
                // 实测签名：public double PayoutMultiplier(bool showDebug = false)，1 个带默认值的参数。
                ParameterInfo[] ps = _mPayout.GetParameters();
                object result;
                if (ps.Length == 0)
                {
                    result = _mPayout.Invoke(item, null);
                }
                else if (ps.Length == 1)
                {
                    object arg = ps[0].HasDefaultValue
                        ? ps[0].DefaultValue
                        : (ps[0].ParameterType == typeof(bool) ? (object)false : Activator.CreateInstance(ps[0].ParameterType));
                    result = _mPayout.Invoke(item, new object[] { arg });
                }
                else return double.NaN;
                return ToDouble(result);
            }
            catch { return double.NaN; }
        }

        private MethodInfo _mPayout;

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
            const double capLog = 12.0; // TimeCap = 1e12
            return tl > capLog ? capLog : tl;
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
            return Rollout(_model, _banksScratch, _incomeScratch, _remainScratch, left, preGen, _genWindowSeconds);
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
                                        double bankLog, double incomeLog, double genLimitLog, out double timeLog)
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
        private static void ScanSlot(RolloutModel m, int s, double[] banks, double[] income, bool[] remaining, int[] repeat, double genLimitLog)
        {
            int[] idx = m.SlotNodes[s];
            double bankLog = banks[s];
            double incomeLog = income[s];
            double targetLog, genLog;
            int target = PickEarliest(m, idx, remaining, repeat, false, bankLog, incomeLog, genLimitLog, out targetLog);
            int gen = PickEarliest(m, idx, remaining, repeat, true, bankLog, incomeLog, genLimitLog, out genLog);
            if (gen >= 0 && genLog < targetLog) { m.BestIdx[s] = gen; m.BestLog[s] = genLog; }
            else { m.BestIdx[s] = target; m.BestLog[s] = targetLog; }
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
            return Rollout(m, banks, income, remaining, count, -1, double.NaN);
        }

        /// <summary>带「已先买过一次生成器 preBoughtGen」的推演入口。</summary>
        internal static RolloutResult Rollout(RolloutModel m, double[] banks, double[] income, bool[] remaining, int count, int preBoughtGen)
        {
            return Rollout(m, banks, income, remaining, count, preBoughtGen, double.NaN);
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
            int n = m.Count;
            int genSteps = GenStepAllowance(m, n);
            if (genSteps <= 0)
            {
                // 没有生成器：一步都不多走，结果与改动前逐位一致（回归基线）
                RolloutResult bare = RolloutCore(m, banks, income, remaining, count, preBoughtGen, false, 0);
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
                RolloutResult baseline = RolloutCore(m, m.BaseBanks, m.BaseIncome, m.BaseRemain, count, preBoughtGen, false, 0);
                window = baseline.Seconds;
            }

            RolloutResult r = RolloutCore(m, banks, income, remaining, count, preBoughtGen, true, window);
            r.Baseline = window;
            return r;
        }

        private static RolloutResult RolloutCore(RolloutModel m, double[] banks, double[] income, bool[] remaining, int count,
                                                 int preBoughtGen, bool allowGen, double genWindowSeconds)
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
                    // 单次推演里同一物品最多买 MaxGeneratorBuys 次（不管调用方给了多少）
                    repeat[i] = v > MaxGeneratorBuys ? MaxGeneratorBuys : (v > 0 ? v : 0);
                }
                if (preBoughtGen >= 0 && preBoughtGen < n && repeat[preBoughtGen] > 0) repeat[preBoughtGen]--;
            }

            int budget = count + (allowGen ? GenStepAllowance(m, n) : 0);
            if (budget > RolloutMaxSteps) budget = RolloutMaxSteps;

            double[] cost = m.ScratchCost;
            for (int i = 0; i < n; i++) cost[i] = m.CostLog[i];

            // 每个槽位的「最早到达」动作缓存：一趟扫描按槽位分组，买掉某个动作后只重扫该槽。
            double genLimitLog = allowGen ? GenLimitLog(genWindowSeconds, 0) : double.NegativeInfinity;
            for (int s0 = 0; s0 < 4; s0++) ScanSlot(m, s0, banks, income, remaining, repeat, genLimitLog);

            double t = 0;
            int bought = 0;
            int genBuys = 0;
            for (int step = 0; step < budget; step++)
            {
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
                double bestTime = TimeToReach(banks[bs], income[bs], cost[best]);
                if (double.IsInfinity(bestTime) || bestTime >= RolloutUnreachable) return Unreachable(t, bought, count);

                t += bestTime;
                if (t >= TimeCap) return Unreachable(t, bought, count);

                int s = m.SlotOf[best];
                if (bestTime > 0)
                    banks[s] = LogAdd(banks[s], income[s] + Math.Log10(bestTime));
                banks[s] = LogSub(banks[s], cost[best]);
                income[s] = LogAdd(income[s], m.UnitIncome[best]);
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
                ScanSlot(m, s, banks, income, remaining, repeat, genLimitLog);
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
                return false;
            }
            // LteServer 的倒计时在非活动场景下也会走，但那不是「本场活动」的剩余时间；
            // 报出来会让人误以为自己在活动里，所以非活动模拟一律不显示。
            if (!IsEventSim())
            {
                SimLeft = "";
                return false;
            }
            SimLeft = FormatDuration(seconds);
            return true;
        }

        private bool IsEventSim()
        {
            return string.Equals(SimType, "event", StringComparison.OrdinalIgnoreCase);
        }

        // ==================================================================
        // 诊断（只读，不买）
        // ==================================================================
        public List<string> Diagnose()
        {
            var lines = new List<string>();
            var sw = System.Diagnostics.Stopwatch.StartNew();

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

            // 进度分母只统计「未锁」节点；被锁的单独报数（解锁后它会进入分母，进度会增长，这是口径上接受的）
            lines.Add("候选节点数=" + Total + " · goal 数=" + _goalCount + " · 已买=" + (Total - _goalCount) +
                      " · 已锁不在目标内 " + _lockedExcluded + " 项");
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
            lines.Add("各槽 income 对数(每秒)：" + incomeSb);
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
                          " 到达=" + FormatDuration(need));
            }
            if (shown == 0) lines.Add("goal 为空（全部节点已清空）");

            Decide(false);
            lines.Add("当前决策=" + (string.IsNullOrEmpty(Plan) ? "(无)" : Plan) +
                      " · 不买分支预计=" + FormatDuration(_decisionWait) +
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

            sw.Stop();
            lines.Add("快照+决策耗时=" + sw.Elapsed.TotalMilliseconds.ToString("0.000", CultureInfo.InvariantCulture) +
                      " ms · 本轮候选推演次数=" + _candIdx.Count);
            return lines;
        }

        // 生成器的概览：总条数 + 回本最短的前 N 个（回本 = 10^(costLog-unitIncLog) 秒）
        private string DescribeTopGenerators(int top)
        {
            if (_genCount <= 0) return "生成器候选=0（本场景没有可反复购买的物品）";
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
            sb.Append('）');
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
                    if (l > costLog) { costLog = l; s = k; }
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
            string src;
            double unit = UnitIncomeLog(itemType, item, s, owned, out src, steps);
            for (int i = 0; i < steps.Count; i++) lines.Add("  " + steps[i]);
            lines.Add("结论：unitIncomeLog=" + FormatLog(unit) + " · 来源=" + src);

            sw.Stop();
            lines.Add("探针耗时=" + sw.Elapsed.TotalMilliseconds.ToString("0.000", CultureInfo.InvariantCulture) + " ms");
            return lines;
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
            return hh == 0
                ? d.ToString(CultureInfo.InvariantCulture) + " 天"
                : d.ToString(CultureInfo.InvariantCulture) + " 天 " + hh.ToString(CultureInfo.InvariantCulture) + " 小时";
        }

        internal static string FormatClock(DateTime t)
        {
            return t.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        internal string FormatEta()
        {
            if (double.IsNaN(EtaSeconds) || double.IsInfinity(EtaSeconds) || EtaSeconds >= TimeCap) return "";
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
        private static MethodInfo _mAfford, _mBuy;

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
            // 私有成员可能声明在基类上（ItemInfo 的 _baseIncomeRate 就是一例）：单层 GetField 找不到，
            // 必须沿 BaseType 逐级上溯，否则单位收入恒 -inf、推演只能靠点击收入瞎猜。
            for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                try
                {
                    FieldInfo f = cur.GetField(name, All | BindingFlags.DeclaredOnly);
                    if (f != null) return f.GetValue(owner);
                    PropertyInfo p = cur.GetProperty(name, All | BindingFlags.DeclaredOnly);
                    if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(owner, null);
                }
                catch { }
            }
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
                FieldInfo f = t.GetField(field, All);
                if (f == null) return "";
                object v = f.GetValue(item);
                return v == null ? "" : v.ToString();
            }
            catch { return ""; }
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
