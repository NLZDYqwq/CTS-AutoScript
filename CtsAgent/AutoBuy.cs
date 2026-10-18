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
    /// <summary>
    /// 自动购买（进化 / 技术 升级 + 生命 / 文明）。
    ///
    /// ── 安全红线（继承自旧插件事故教训，不得放宽）──
    /// 旧版 CtsAuto v0.5 遍历 ItemInfo._items 全表调 BuyItem，把
    /// ACHIEVEMENT / TROPHY / GOAL / STORY_EVENT / RESEARCH 一起买了，
    /// 导致成就与奖励被批量解锁。
    /// 因此这里采用 **白名单**：只有明确列出的 CategoryType 才允许进入 BuyItem，
    /// 且每次调用前做二次断言。任何新增类别都必须先证明其语义安全。
    /// </summary>
    internal sealed class AutoBuy
    {
        private const BindingFlags All =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static;

        /// <summary>
        /// 升级面板的成员规则 —— 与游戏 GameController.PreloadResearchStore() 完全一致。
        /// 面板（进化 / 技术 两栏）收录的是：
        ///   RESEARCH      且 origin == MainSimulation
        ///   RESEARCH_TECH 且 origin == MainSimulation
        ///   TROPHY        （按花费币种分栏；进化栏里的「第一个想法」就是 TROPHY）
        ///   GLITCH        （origin == MainSimulation，排除 SingularityGlitchIDs / glitch_amino_acid / glitch_sci_rev）
        /// 并且 owned > 0 的条目面板自己会隐藏，这里同样跳过；
        /// GameController.FutureHumansIgnoreList 里的条目也不进面板。
        ///
        /// 之前按「视图 == TREE」判断是错的：k_future_space / item_brain_50 这些面板条目视图是 EARTH，
        /// 于是它们永远买不到，面板上就一直是「没反应」。STORE / ACHIEVEMENT / GOAL / STORY_EVENT 仍然永不进入。
        /// </summary>
        private static readonly HashSet<string> PanelCategories = new HashSet<string>(StringComparer.Ordinal)
        {
            "RESEARCH",
            "RESEARCH_TECH",
            "TROPHY",
            "GLITCH",
        };

        private static readonly HashSet<string> EmptySet = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>生命 / 文明 的 MetaTag 白名单。</summary>
        private static readonly HashSet<string> LifeTags = new HashSet<string>(StringComparer.Ordinal)
        {
            "OCEAN_GARDEN", "LAND_GARDEN",
        };
        private static readonly HashSet<string> CivTags = new HashSet<string>(StringComparer.Ordinal)
        {
            "CIV_GARDEN", "MODERN_GARDEN", "FUTURE_GARDEN",
        };

        private readonly ManualLogSource _log;

        // ---- 配置 ----
        public bool UpgradeEnabled;
        public bool GardenEnabled;
        /// <summary>全局购买数量：1 / 10 / 100，0 表示买最大。逐项配置里 0 表示跟随此值。</summary>
        public int GardenDefaultAmount = 0;
        /// <summary>生命 / 文明花园的自动购买间隔（秒）。</summary>
        public float GardenInterval = 1f;
        /// <summary>
        /// 升级（进化 / 技术）的扫描间隔（秒）。
        /// 升级侧没有「数量」语义：每次扫描每项只买 1 级，所以只需要一个间隔。
        /// </summary>
        public float UpgradeInterval = 1f;
        /// <summary>
        /// 购买顺序：manual = 按用户填的「次序」；cost = 按成本从低到高；
        /// efficiency = 按性价比（产量增量 ÷ 花费）从高到低。
        /// 非 manual 时忽略逐项配置的「次序」，未配置过的条目也按「已选、跟随全局数量、无上限」参与购买。
        /// </summary>
        public string GardenOrderMode = "manual";
        /// <summary>旧开关：true 等价于 GardenOrderMode == "cost"，保留以兼容老配置与老前端。</summary>
        public bool GardenAutoOrder;
        /// <summary>逐项配置：type -> 配置。</summary>
        public readonly Dictionary<string, GardenItemCfg> GardenConfig =
            new Dictionary<string, GardenItemCfg>(StringComparer.Ordinal);
        /// <summary>自动排序模式下，没有逐项配置的条目用这份默认值。</summary>
        private static readonly GardenItemCfg DefaultGardenCfg =
            new GardenItemCfg { Selected = true, Amount = 0, Cap = 0, Order = 0 };

        // ---- 运行时统计 ----
        public long UpgradeBought;
        public long GardenBought;
        public string LastBuyAction = "";

        private float _upgradeTimer;
        private float _gardenTimer;
        /// <summary>上一轮升级扫描的诊断摘要，同内容不重复写日志。</summary>
        private string _upgradeDiag = "";
        /// <summary>最近一轮买到的条目 type 摘要，用来在日志里证明买的是哪一类东西。</summary>
        private string _upgradeSample = "";
        /// <summary>自动排序模式下的候选顺序摘要，同内容不重复写日志。</summary>
        private string _gardenOrderDiag = "";
        /// <summary>日志节流：按真实时间每 5 秒才写一次「本轮买了多少」。</summary>
        private float _upgradeLogAt;
        private int _upgradeReport;

        /// <summary>单 tick 最多购买次数，避免主线程长时间卡住。</summary>
        private const int MaxBuysPerTick = 50;

        public AutoBuy(ManualLogSource log)
        {
            _log = log;
        }

        public bool AnyEnabled { get { return UpgradeEnabled || GardenEnabled; } }

        /// <summary>归一化后的购买顺序：GardenOrderMode 优先，老开关 true 时视为 "cost"。</summary>
        public string OrderMode
        {
            get
            {
                string m = GardenOrderMode;
                if (m == "cost" || m == "efficiency") return m;
                return GardenAutoOrder ? "cost" : "manual";
            }
        }

        // ================= 配置对象 =================

        internal sealed class GardenItemCfg
        {
            /// <summary>购买数量：1 / 10 / 100 / 0(=max)。</summary>
            public int Amount;
            /// <summary>购买上限（owned 达到此值后不再买）；0 表示无上限。</summary>
            public int Cap;
            public bool Selected = true;
            /// <summary>次序，越小越先买。</summary>
            public int Order;
        }

        // ================= 主入口 =================

        public void Tick(float dt)
        {
            if (UpgradeEnabled)
            {
                _upgradeTimer += dt;
                // 下限 0.5 秒：每轮会把「所有买得起的」都买一遍，0.2 秒一轮会瞬间烧干银行并把日志刷爆。
                float interval = Mathf.Max(0.5f, UpgradeInterval);
                if (_upgradeTimer >= interval)
                {
                    _upgradeTimer = 0f;
                    BuyUpgradesOnce();
                }
            }
            if (GardenEnabled)
            {
                _gardenTimer += dt;
                float interval = Mathf.Max(0.2f, GardenInterval);
                if (_gardenTimer >= interval)
                {
                    _gardenTimer = 0f;
                    BuyGardenOnce();
                }
            }
        }

        // ================= 任务3：进化 / 技术 =================

        /// <summary>
        /// 扫描全表，只买白名单分类里「买得起」的升级，每项一次买 1 级。
        /// 返回本次实际购买次数。
        /// </summary>
        public int BuyUpgradesOnce()
        {
            int bought = 0;
            try
            {
                var calc = GetSingleton("Calculator");
                if (calc == null) return 0;
                var calcType = calc.GetType();
                var buyM = calcType.GetMethod("BuyItem", All);
                var affordM = calcType.GetMethod("CanPlayerAffordItem", All);
                if (buyM == null || affordM == null) { Warn("Calculator.BuyItem / CanPlayerAffordItem 未找到"); return 0; }

                int seen = 0, whitelisted = 0, inPanel = 0, ownedSkipped = 0, unlockedCnt = 0, affordable = 0;
                var panelSample = new StringBuilder();
                var readyList = new List<object>();
                var lockedList = new List<object>();

                foreach (var item in EnumerateItems())
                {
                    if (item == null) continue;
                    seen++;
                    var it = item.GetType();

                    string type = ReadEnumName(it, item, "type");
                    if (type == "item_error" || type == "item_raw_text") continue;

                    string cat = ReadEnumName(it, item, "category");
                    // ★★ 白名单二次断言：不在面板分类里的一律不碰 ★★
                    // STORE / ACHIEVEMENT / GOAL / STORY_EVENT 永不进入（旧版事故红线）。
                    if (!PanelCategories.Contains(cat)) continue;
                    whitelisted++;

                    // 面板成员判定：与游戏 PreloadResearchStore() 同一套规则
                    if (!IsInResearchPanel(cat, type, item)) continue;

                    inPanel++;
                    if (panelSample.Length < 200)
                        panelSample.Append(panelSample.Length > 0 ? "、" : "").Append(type);

                    // 进化 / 技术的研究条目都是一次性的（游戏 Calculator.IsItemForSale：
                    // RESEARCH / RESEARCH_TECH 只在 owned < 1 时在售）。不挡这一层会反复买同一条，
                    // 既白花钱又让本 tick 的名额全被前几条吃掉 —— 面板上就会出现「能买却一直没买」。
                    if (ReadOwned(item) >= 0.5) { ownedSkipped++; continue; }

                    // 买不起就跳过
                    if (!Afford(affordM, calc, item, 1)) continue;
                    affordable++;

                    // 未解锁的也要收进候选：面板里那个「未解锁」按钮点下去就是购买本身
                    // （Calculator.BuyItem 只看买不买得起，不看 locked），
                    // 跳过它们等于面板上一堆条目永远不动。
                    if (IsUnlocked(item)) { unlockedCnt++; readyList.Add(item); }
                    else lockedList.Add(item);
                }

                // 先买已解锁的，再买未解锁的：避免解锁件把本 tick 的名额吃光。
                foreach (var item in readyList)
                {
                    if (TryBuyUpgradeOne(item, buyM, calc)) bought++;
                    if (bought >= MaxBuysPerTick) break;
                }
                if (bought < MaxBuysPerTick)
                {
                    foreach (var item in lockedList)
                    {
                        if (TryBuyUpgradeOne(item, buyM, calc)) bought++;
                        if (bought >= MaxBuysPerTick) break;
                    }
                }

                if (bought > 0)
                {
                    LastBuyAction = "升级：本次购买 " + bought + " 项";
                    _upgradeDiag = "";
                    _upgradeReport += bought;
                    float now = Time.realtimeSinceStartup;
                    if (now - _upgradeLogAt >= 5f)
                    {
                        _upgradeLogAt = now;
                        _log?.LogInfo("[CTS Agent] 自动升级 → 近 5 秒购买 " + _upgradeReport + " 次升级 · 例：" + _upgradeSample);
                        _upgradeReport = 0;
                        _upgradeSample = "";
                    }
                }
                else
                {
                    // 一个都没买时把漏斗写一次，便于判断是「分类没命中 / 面板规则没命中 / 已拥有 / 买不起」哪一层卡住。
                    string diag = string.Format("全表 {0} · 面板分类 {1} · 面板内 {2} · 已拥有 {3} · 买得起 {4}（已解锁 {5} / 未解锁 {6}）· 面板样例 {7}",
                        seen, whitelisted, inPanel, ownedSkipped, affordable, unlockedCnt, affordable - unlockedCnt, panelSample);
                    if (diag != _upgradeDiag)
                    {
                        _upgradeDiag = diag;
                        _log?.LogInfo("[CTS Agent] 自动升级未出手：" + diag);
                    }
                }
            }
            catch (Exception e)
            {
                Warn("自动升级异常: " + e.Message);
            }
            return bought;
        }

        /// <summary>
        /// 【测试专用】逐条打印为什么买/不买：分类、origin、owned、locked、需求门槛、购买上限、
        /// 价格两个币种与银行余额、CanPlayerAffordItem 结果、是否在面板规则内。
        /// 用法（桌面程序命令）：debugItem，value = 逗号分隔的 type。
        /// </summary>
        public static string Diagnose(string csv)
        {
            var sb = new StringBuilder();
            try
            {
                var calc = GetSingleton("Calculator");
                var calcType = calc?.GetType();
                var affordM = calcType?.GetMethod("CanPlayerAffordItem", All);
                string bank = ReadCry(calc, calcType, "bank") + " / " + ReadCry(calc, calcType, "_bank");
                var itemType = TypeOf("ItemInfo");
                var findM = itemType?.GetMethod("FindItem", All);
                foreach (var raw in (csv ?? "").Split(','))
                {
                    string type = raw.Trim();
                    if (type.Length == 0) continue;
                    object item = findM?.Invoke(null, new object[] { type });
                    if (item == null) { sb.Append(type).Append(" = 未找到\n"); continue; }
                    var t = item.GetType();
                    string cat = ReadEnumName(t, item, "category");
                    bool afford = affordM != null && calc != null && Afford(affordM, calc, item, 1);
                    string cap = "?";
                    try
                    {
                        var capM = t.GetMethod("GetPurchaseCap", All);
                        if (capM != null) cap = capM.Invoke(item, null)?.ToString();
                    }
                    catch { }
                    string scoreLocked = "?";
                    try
                    {
                        var sl = t.GetMethod("IsSimScoreLocked", All);
                        if (sl != null) scoreLocked = sl.Invoke(item, null)?.ToString();
                    }
                    catch { }
                    sb.Append(type)
                      .Append(" | 分类 ").Append(cat)
                      .Append(" | origin ").Append(ReadOrigin(item))
                      .Append(" | owned ").Append(ReadOwned(item).ToString("0.###"))
                      .Append(" | locked ").Append(IsUnlocked(item) ? "no" : "yes")
                      .Append(" | 面板 ").Append(IsInResearchPanel(cat, type, item) ? "是" : "否")
                      .Append(" | FutureIgnore ").Append(FutureIgnore().Contains(type) ? "是" : "否")
                      .Append(" | cap ").Append(cap)
                      .Append(" | dVar3 ").Append(ReadDouble(t, item, "dVar3").ToString("0.###"))
                      .Append(" dVar4 ").Append(ReadDouble(t, item, "dVar4").ToString("0.###"))
                      .Append(" | simScoreLocked ").Append(scoreLocked)
                      .Append(" | cost ").Append(ReadCry(item, t, "cost"))
                      .Append(" | bank ").Append(bank)
                      .Append(" | afford ").Append(afford ? "是" : "否")
                      .Append("\n");
                }
            }
            catch (Exception e) { sb.Append("诊断异常: ").Append(e.Message).Append("\n"); }
            return sb.ToString();
        }

        private static double ReadDouble(Type t, object obj, string name)
        {
            try
            {
                var f = t.GetField(name, All);
                if (f != null) { object v = f.GetValue(obj); if (v is double) return (double)v; if (v is float) return (float)v; }
            }
            catch { }
            return 0;
        }

        /// <summary>把 Cry（双币种价格）读成 "熵/想法" 文本；读不到返回 "?"。</summary>
        private static string ReadCry(object owner, Type ownerType, string member)
        {
            try
            {
                if (ownerType == null || owner == null) return "?";
                object cry = null;
                var f = ownerType.GetField(member, All);
                if (f != null) cry = f.GetValue(owner);
                else
                {
                    var p = ownerType.GetProperty(member, All);
                    if (p != null) cry = p.GetValue(owner, null);
                }
                if (cry == null) return "?";
                var ct = cry.GetType();
                return ReadCryPart(ct, cry, "a") + "/" + ReadCryPart(ct, cry, "b");
            }
            catch { return "?"; }
        }

        private static string ReadCryPart(Type ct, object cry, string name)
        {
            try
            {
                var f = ct.GetField(name, All);
                object v = f != null ? f.GetValue(cry) : null;
                return v == null ? "?" : v.ToString();
            }
            catch { return "?"; }
        }

        /// <summary>买一个升级条目并记账；成功返回 true。</summary>
        private bool TryBuyUpgradeOne(object item, MethodInfo buyM, object calc)
        {
            if (!DoBuy(buyM, calc, item, 1)) return false;
            UpgradeBought++;
            if (_upgradeSample.Length < 220)
            {
                var it = item.GetType();
                string tn = ReadEnumName(it, item, "type");
                string tt = ReadStringField(it, item, "title");
                _upgradeSample += (_upgradeSample.Length > 0 ? "、" : "")
                    + (tn.Length > 0 ? tn : "?")
                    + (tt.Length > 0 ? "(" + tt + ")" : "") + (IsUnlocked(item) ? "" : "[锁]");
            }
            return true;
        }

        // ================= 任务4：生命 / 文明 =================

        public int BuyGardenOnce()
        {
            int bought = 0;
            try
            {
                var calc = GetSingleton("Calculator");
                if (calc == null) return 0;
                var calcType = calc.GetType();
                var buyM = calcType.GetMethod("BuyItem", All);
                var affordM = calcType.GetMethod("CanPlayerAffordItem", All);
                if (buyM == null || affordM == null) return 0;

                // 收集候选：手动模式按用户填的「次序」，自动排序按成本或性价比
                string orderMode = OrderMode;
                var candidates = new List<KeyValuePair<double, object>>();
                foreach (var item in EnumerateItems())
                {
                    if (item == null) continue;
                    var it = item.GetType();
                    string type = it.GetField("type", All)?.GetValue(item) as string;
                    if (string.IsNullOrEmpty(type)) continue;

                    bool isLife = HasAnyTag(item, LifeTags);
                    bool isCiv = HasAnyTag(item, CivTags);
                    if (!isLife && !isCiv) continue;

                    // 判定完全依赖 MetaTag（生命 = OCEAN/LAND，文明 = CIV/MODERN/FUTURE）。
                    //
                    // 走过的弯路（记录以免重蹈）：
                    //  - 按 ItemInfo.origin 过滤当前模拟 → 文明整类变 0 项（文明条目的 origin 不是 MainSimulation）
                    //  - 按 type 前缀排除 tech_/t_/k_ → 文明整类变 0 项（tech_culture 等**正是**文明 Garden 条目）
                    // 结论：Garden 分类只能靠 MetaTag 判断，具体买哪些交给用户在设置页勾选。

                    // 分类闸门必须与「生命 / 文明」列表口径一致：生命 = UPGRADE，文明 = UPGRADE_TECH。
                    // 带同一批 MetaTag 的进化 / 技术树节点（Wings、Mayfly、Pocket Watch）不在这里买。
                    string category = ReadEnumName(it, item, "category");
                    if (!((isLife && category == "UPGRADE") || (isCiv && category == "UPGRADE_TECH"))) continue;

                    GardenItemCfg cfg = ResolveGardenCfg(type);
                    if (cfg == null || !cfg.Selected) continue;

                    if (!IsUnlocked(item)) continue;

                    // 上限判定
                    double owned = ReadOwned(item);
                    if (cfg.Cap > 0 && owned >= cfg.Cap) continue;

                    double key = cfg.Order;
                    if (orderMode == "cost") key = GardenSortKey(item);
                    else if (orderMode == "efficiency") key = EfficiencySortKey(item);
                    candidates.Add(new KeyValuePair<double, object>(key, item));
                }

                candidates.Sort((a, b) => a.Key.CompareTo(b.Key));

                if (orderMode != "manual" && candidates.Count > 0)
                {
                    // 自动排序要能被验证：把排在最前的几项连同排序键写出来（同内容只写一次）。
                    var sb = new StringBuilder();
                    for (int i = 0; i < candidates.Count && i < 6; i++)
                    {
                        var ci = candidates[i].Value;
                        sb.Append(ReadStringField(ci.GetType(), ci, "type"))
                          .Append('(').Append(candidates[i].Key.ToString("0.0", CultureInfo.InvariantCulture)).Append(") ");
                    }
                    string line = (orderMode == "efficiency" ? "性价比排序" : "成本排序")
                        + "前 " + Math.Min(6, candidates.Count) + " 项：" + sb.ToString().TrimEnd();
                    if (line != _gardenOrderDiag)
                    {
                        _gardenOrderDiag = line;
                        _log?.LogInfo("[CTS Agent] " + line);
                    }
                }

                foreach (var kv in candidates)
                {
                    object item = kv.Value;
                    var it = item.GetType();
                    string type = it.GetField("type", All)?.GetValue(item) as string;
                    GardenItemCfg cfg = ResolveGardenCfg(type);
                    if (cfg == null) continue;

                    // 数量语义：-1=买最大，0=跟随全局 GardenDefaultAmount（全局为 0 时同样按最大），>0=固定数量
                    int want;
                    if (cfg.Amount > 0) want = cfg.Amount;
                    else if (cfg.Amount == -1) want = MaxBuyAmount(item);
                    else want = GardenDefaultAmount > 0 ? GardenDefaultAmount : MaxBuyAmount(item);
                    if (want <= 0) continue;

                    // 受上限约束
                    if (cfg.Cap > 0)
                    {
                        double owned = ReadOwned(item);
                        int room = (int)Math.Floor(cfg.Cap - owned);
                        if (room <= 0) continue;
                        if (want > room) want = room;
                    }

                    // 买不起就降级试 1 个
                    if (!Afford(affordM, calc, item, want))
                    {
                        want = 1;
                        if (!Afford(affordM, calc, item, 1)) continue;
                    }

                    if (DoBuy(buyM, calc, item, want))
                    {
                        bought++;
                        GardenBought++;
                        if (bought >= MaxBuysPerTick) break;
                    }
                }

                if (bought > 0)
                {
                    LastBuyAction = "生命/文明：本次购买 " + bought + " 项";
                    _log?.LogInfo("[CTS Agent] 自动购买 → " + LastBuyAction);
                }
            }
            catch (Exception e)
            {
                Warn("自动购买异常: " + e.Message);
            }
            return bought;
        }

        // ---- 自动排序：成本口径 ----

        /// <summary>取逐项配置；自动排序模式下没配置过的条目回落到默认（已选、跟随全局数量、无上限）。</summary>
        private GardenItemCfg ResolveGardenCfg(string type)
        {
            GardenItemCfg cfg;
            if (GardenConfig.TryGetValue(type, out cfg) && cfg != null) return cfg;
            return OrderMode != "manual" ? DefaultGardenCfg : null;
        }

        private static MethodInfo _automationSort;
        private static bool _automationSortTried;

        /// <summary>
        /// 排序键 = 价格的数量级（指数*100 + 尾数），价格低的排前面。
        /// 不直接用游戏的 AutomationManager.GetAutomationSort：它给熵与想法两个币种加了固定偏移
        /// （想法键恒小于熵键），同一个列表里混着生命（熵）与文明（想法）时会把文明全部排在生命之前，
        /// 与「按成本从低到高」相悖。这里只比价格本身，两个币种按数量级自然交错。
        /// </summary>
        private static double GardenSortKey(object item)
        {
            double own = CostSortKey(item);
            if (own > 0) return own;
            var m = AutomationSortMethod();
            if (m != null)
            {
                try { return Convert.ToDouble(m.Invoke(null, new object[] { item }), CultureInfo.InvariantCulture); }
                catch { }
            }
            return 0;
        }

        private static MethodInfo AutomationSortMethod()
        {
            if (_automationSortTried) return _automationSort;
            _automationSortTried = true;
            try
            {
                var mgr = TypeOf("AutomationManager");
                var itemT = TypeOf("ItemInfo");
                if (mgr != null && itemT != null)
                    _automationSort = mgr.GetMethod("GetAutomationSort", All, null, new[] { itemT }, null);
            }
            catch { }
            return _automationSort;
        }

        /// <summary>兜底：直接读 item.cost 的两个币种（a = 熵，b = 想法），按指数与尾数合成价格键。</summary>
        private static double CostSortKey(object item)
        {
            try
            {
                var it = item.GetType();
                object cry = ReadMember(it, item, "cost");
                if (cry == null) return 0;
                var ct = cry.GetType();
                double idea = CrySortPart(ct, cry, "b");
                double entropy = CrySortPart(ct, cry, "a");
                if (idea > 0) return idea;
                if (entropy > 0) return entropy;
            }
            catch { }
            return 0;
        }

        private static double CrySortPart(Type ct, object cry, string name)
        {
            object bd = ReadMember(ct, cry, name);
            if (bd == null) return 0;
            var bt = bd.GetType();
            return ReadNumber(bt, bd, "Exponent") * 100 + ReadNumber(bt, bd, "Mantissa");
        }

        /// <summary>
        /// 性价比排序键：花费 − 产量增量（换算到同一个「数量级」刻度），升序即性价比从高到低。
        /// 产量增量 = 该条目当前每秒收入 ×（更高效倍数 − 1）：
        ///  - 「更高效倍数」就是游戏面板上写的 x1.25（ItemInfo.multiplier）
        ///  - 每秒收入取 ItemInfo._baseIncomeRate 里与价格同币种的那一侧
        /// 收入与价格都是指数数值，用 exp*100+mant 取对数刻度；倍数增量用 100*log10(倍数−1) 并入同一刻度。
        /// </summary>
        private static double EfficiencySortKey(object item)
        {
            double cost = CostSortKey(item);
            double gain = GainSortKey(item);
            if (cost <= 0 || gain <= 0) return double.MaxValue;   // 读不到就排到最后，不干扰有数据的条目
            return cost - gain;
        }

        private static double GainSortKey(object item)
        {
            var it = item.GetType();
            double mult = ReadNumber(it, item, "multiplier");
            if (mult <= 1.0000001) return 0;
            double bonus = 100.0 * Math.Log10(mult - 1.0);
            double income = IncomeSortKey(item);
            // 收入读不到（未拥有 / 该条目本身不产出）时只按相对增益比较，相当于假设收入为 1。
            return income > 0 ? income + bonus : bonus;
        }

        /// <summary>读 ItemInfo._baseIncomeRate 里与价格同币种的一侧（熵 = a / 想法 = b）。</summary>
        private static double IncomeSortKey(object item)
        {
            try
            {
                object income = ReadMember(item.GetType(), item, "_baseIncomeRate");
                if (income == null) return 0;
                var ct = income.GetType();
                return CrySortPart(ct, income, CostSide(item));
            }
            catch { return 0; }
        }

        /// <summary>价格用的是哪个币种：想法价格在 Cry.b，熵价格在 Cry.a。</summary>
        private static string CostSide(object item)
        {
            try
            {
                object cry = ReadMember(item.GetType(), item, "cost");
                if (cry == null) return "a";
                var ct = cry.GetType();
                return CrySortPart(ct, cry, "b") > 0 ? "b" : "a";
            }
            catch { return "a"; }
        }

        private static object ReadMember(Type t, object owner, string name)
        {
            try
            {
                var f = t.GetField(name, All);
                if (f != null) return f.GetValue(owner);
                var p = t.GetProperty(name, All);
                if (p != null) return p.GetValue(owner, null);
            }
            catch { }
            return null;
        }

        /// <summary>读数值成员（字段或属性都试）。BigDouble 的 Exponent / Mantissa 是属性，ReadDouble 读不到。</summary>
        private static double ReadNumber(Type t, object owner, string name)
        {
            try
            {
                object v = ReadMember(t, owner, name);
                if (v == null) return 0;
                return Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            catch { return 0; }
        }

        // ================= 数据访问 =================

        /// <summary>诊断：导出全表条目（type / title / 分类 / 视图 / 标签 / owned / locked），供人工核对面板归属。</summary>
        public static string DumpAllItems()
        {
            var sb = new StringBuilder();
            var t = TypeOf("ItemInfo");
            if (t == null) return "ItemInfo 未找到";
            var all = new List<object>(EnumerateItems());
            sb.Append("共 ").Append(all.Count).Append(" 条\n");
            foreach (var item in all)
            {
                string tags = "";
                try
                {
                    var f = t.GetField("tags", All);
                    var list = f?.GetValue(item) as IEnumerable;
                    if (list != null)
                    {
                        var parts = new List<string>();
                        foreach (var tag in list) parts.Add(tag?.ToString() ?? "");
                        tags = string.Join(",", parts.ToArray());
                    }
                }
                catch { }
                sb.Append(ReadEnumName(t, item, "type")).Append(" | ")
                  .Append(ReadStringField(t, item, "title")).Append(" | ")
                  .Append(ReadEnumName(t, item, "category")).Append(" | ")
                  .Append(ReadItemView(item)).Append(" | ")
                  .Append(tags).Append(" | ")
                  .Append(ReadOwned(item).ToString("0")).Append(" | ")
                  .Append(IsUnlocked(item) ? "unlocked" : "locked").Append(" | ")
                  .Append(ReadCostText(item)).Append(" | ")
                  .Append(ReadEffectsText(item)).Append(" | x")
                  .Append(ReadNumber(t, item, "multiplier").ToString("0.####", CultureInfo.InvariantCulture)).Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>诊断用：Cry 成员的文本（熵 / 想法 两个币种的数量级），只用于人工核对。</summary>
        private static string ReadCostText(object item)
        {
            try
            {
                object cry = ReadMember(item.GetType(), item, "_baseIncomeRate");
                if (cry != null)
                {
                    var bt = cry.GetType();
                    double ia = CrySortPart(bt, cry, "a");
                    double ib = CrySortPart(bt, cry, "b");
                    if (ia > 0 || ib > 0)
                        return "收入 " + ia.ToString("0.0", CultureInfo.InvariantCulture) + "/" + ib.ToString("0.0", CultureInfo.InvariantCulture);
                }
            }
            catch { }
            try
            {
                object cry = ReadMember(item.GetType(), item, "cost");
                if (cry == null) return "";
                var ct = cry.GetType();
                double a = CrySortPart(ct, cry, "a");
                double b = CrySortPart(ct, cry, "b");
                var sb = new StringBuilder();
                if (a > 0) sb.Append("熵 ").Append(a.ToString("0.0", CultureInfo.InvariantCulture));
                if (b > 0) sb.Append(sb.Length > 0 ? " " : "").Append("想法 ").Append(b.ToString("0.0", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
            catch { return ""; }
        }

        /// <summary>诊断用：effects 数组的 type:production 串（游戏面板「熵 生产 x1.25 更高效」即此处）。</summary>
        private static string ReadEffectsText(object item)
        {
            try
            {
                var arr = ReadMember(item.GetType(), item, "effects") as Array;
                if (arr == null || arr.Length == 0) return "";
                var parts = new List<string>();
                foreach (var eff in arr)
                {
                    if (eff == null) continue;
                    var et = eff.GetType();
                    string type = ReadEnumName(et, eff, "type");
                    string id = ReadStringField(et, eff, "id");
                    double prod = ReadNumber(et, eff, "production");
                    parts.Add(type + (id.Length > 0 ? "/" + id : "") + ":" + prod.ToString("0.###", CultureInfo.InvariantCulture));
                }
                return string.Join(",", parts.ToArray());
            }
            catch { return ""; }
        }

        private static IEnumerable<object> EnumerateItems()
        {
            IEnumerable<object> result = null;
            try
            {
                var t = TypeOf("ItemInfo");
                var p = t?.GetProperty("items", All);
                var dict = p?.GetValue(null, null) as IDictionary;
                if (dict != null)
                {
                    var list = new List<object>(dict.Count);
                    foreach (DictionaryEntry e in dict) list.Add(e.Value);
                    result = list;
                }
            }
            catch { }
            return result ?? new List<object>();
        }

        private static string ReadStringField(Type t, object item, string field)
        {
            try
            {
                var f = t.GetField(field, All);
                return f?.GetValue(item) as string ?? "";
            }
            catch { return ""; }
        }

        private static string ReadEnumName(Type t, object item, string field)
        {
            try
            {
                var f = t.GetField(field, All);
                return f?.GetValue(item)?.ToString() ?? "";
            }
            catch { return ""; }
        }

        /// <summary>
        /// 读 item.owned。
        /// ⚠ ItemInfo.owned 是 **double 属性**，不是字段。用 GetField 会永远拿到 null，
        /// 导致「已拥有」判定全部为 false —— 那样自动购买会把已买的东西当没买的重买一遍。
        /// </summary>
        private static double ReadOwned(object item)
        {
            try
            {
                var t = item.GetType();
                var p = t.GetProperty("owned", All);
                if (p != null)
                {
                    object v = p.GetValue(item, null);
                    return v == null ? 0 : Convert.ToDouble(v, CultureInfo.InvariantCulture);
                }
                var f = t.GetField("owned", All);
                if (f != null)
                {
                    object v = f.GetValue(item);
                    return v == null ? 0 : Convert.ToDouble(v, CultureInfo.InvariantCulture);
                }
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// 是否可以购买。
        ///
        /// ⚠ 走过的弯路（记录以免重蹈）：这里原来先找 IsUnlocked() 方法、找不到就退化成
        /// 「owned &gt; 0 即已解锁」。游戏里根本没有 IsUnlocked()，解锁状态是
        /// ItemInfo.locked 这个 **属性**。结果是：生命/文明条目（早就 owned&gt;0）照买不误，
        /// 而进化/技术条目在没买过之前 owned 恒为 0 → 永远被当成「未解锁」跳过，
        /// 自动升级一个都买不到。改成读 locked 属性取反。
        /// </summary>
        private static bool IsUnlocked(object item)
        {
            try
            {
                var t = item.GetType();
                var p = t.GetProperty("locked", All);
                if (p != null && p.PropertyType == typeof(bool))
                {
                    object v = p.GetValue(item, null);
                    if (v is bool) return !(bool)v || ReadOwned(item) > 0;
                }
                var f = t.GetField("locked", All);
                if (f != null && f.FieldType == typeof(bool))
                {
                    object v = f.GetValue(item);
                    if (v is bool) return !(bool)v || ReadOwned(item) > 0;
                }
                var m = t.GetMethod("IsUnlocked", All);
                if (m != null && m.GetParameters().Length == 0)
                {
                    object r = m.Invoke(item, null);
                    if (r is bool) return (bool)r;
                }
            }
            catch { }
            // 最后退化：owned > 0（已拥有即已解锁）
            return ReadOwned(item) > 0;
        }

        /// <summary>
        /// 是否是游戏「进化 / 技术」面板里的条目 —— 逐条对照 GameController.PreloadResearchStore()：
        /// RESEARCH / RESEARCH_TECH / TROPHY / GLITCH，前两者与 GLITCH 还要求 origin == MainSimulation。
        /// </summary>
        private static bool IsInResearchPanel(string cat, string type, object item)
        {
            if (FutureIgnore().Contains(type)) return false;
            switch (cat)
            {
                case "RESEARCH":
                case "RESEARCH_TECH":
                    return ReadOrigin(item) == "MainSimulation";
                case "TROPHY":
                    return true;
                case "GLITCH":
                    if (type == "glitch_amino_acid" || type == "glitch_sci_rev") return false;
                    if (GlitchIds().Contains(type)) return false;
                    return ReadOrigin(item) == "MainSimulation";
                default:
                    return false;
            }
        }

        /// <summary>读条目 origin（模拟归属）；读不到返回空串 = 判定不了，调用方按「不是面板条目」处理。</summary>
        private static string ReadOrigin(object item)
        {
            try { return ReadEnumName(item.GetType(), item, "origin"); }
            catch { return ""; }
        }

        private static HashSet<string> _futureIgnore;
        private static bool _futureIgnoreTried;

        /// <summary>游戏 GameController.FutureHumansIgnoreList：这些条目不属于当前面板。</summary>
        private static HashSet<string> FutureIgnore()
        {
            if (_futureIgnoreTried) return _futureIgnore ?? EmptySet;
            _futureIgnoreTried = true;
            _futureIgnore = ReadStaticStringSet("GameController", "FutureHumansIgnoreList");
            return _futureIgnore ?? EmptySet;
        }

        private static HashSet<string> _glitchIds;
        private static bool _glitchIdsTried;

        /// <summary>游戏 ItemDefs.SingularityGlitchIDs：奇异点故障条目，不在面板里。</summary>
        private static HashSet<string> GlitchIds()
        {
            if (_glitchIdsTried) return _glitchIds ?? EmptySet;
            _glitchIdsTried = true;
            _glitchIds = ReadStaticStringSet("ItemDefs", "SingularityGlitchIDs");
            return _glitchIds ?? EmptySet;
        }

        /// <summary>读静态字符串集合（字段或属性都认）；读不到返回 null。</summary>
        private static HashSet<string> ReadStaticStringSet(string typeName, string member)
        {
            try
            {
                var t = TypeOf(typeName);
                if (t == null) return null;
                object v = null;
                var fld = t.GetField(member, All);
                if (fld != null) v = fld.GetValue(null);
                else
                {
                    var prop = t.GetProperty(member, All);
                    if (prop != null) v = prop.GetValue(null, null);
                }
                var seq = v as IEnumerable;
                if (seq == null) return null;
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var x in seq) { if (x != null) set.Add(x.ToString()); }
                return set;
            }
            catch { return null; }
        }

        /// <summary>
        /// 读条目所属视图（ItemDefs.GetItemView(item) → GameViewID）。
        /// TREE = 进化 / 技术那棵树；GARDEN_OCEAN / GARDEN_LAND / GARDEN_CIV 等 = 生命 / 文明花园。
        /// 读不到返回空串。
        /// </summary>
        private static string ReadItemView(object item)
        {
            try
            {
                var defs = TypeOf("ItemDefs");
                var m = defs?.GetMethod("GetItemView", All);
                if (m == null || m.GetParameters().Length != 1) return "";
                object r = m.Invoke(null, new object[] { item });
                return r?.ToString() ?? "";
            }
            catch { return ""; }
        }

        private static bool HasAnyTag(object item, HashSet<string> wanted)
        {
            try
            {
                var f = item.GetType().GetField("tags", All);
                var tags = f?.GetValue(item) as IEnumerable;
                if (tags == null) return false;
                foreach (var tg in tags)
                {
                    if (tg != null && wanted.Contains(tg.ToString())) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool Afford(MethodInfo affordM, object calc, object item, int n)
        {
            try
            {
                object r = affordM.Invoke(calc, new object[] { item, n });
                return r is bool && (bool)r;
            }
            catch { return false; }
        }

        private static bool DoBuy(MethodInfo buyM, object calc, object item, int n)
        {
            try
            {
                // 参数：item, buy, increment, cutTo, sound, fireOnItemBought
                // sound=true 与真人点击一致（保留点击反馈）
                object r = buyM.Invoke(calc, new object[] { item, n, true, false, true, true });
                return r is bool && (bool)r;
            }
            catch { return false; }
        }

        /// <summary>用游戏自身的 MaxPlayerCanBuy() 求最大可买数。</summary>
        private static int MaxBuyAmount(object item)
        {
            try
            {
                var m = item.GetType().GetMethod("MaxPlayerCanBuy", All);
                if (m != null && m.GetParameters().Length == 0)
                {
                    object r = m.Invoke(item, null);
                    if (r != null) return Mathf.Max(1, Convert.ToInt32(r));
                }
            }
            catch { }
            return 1;
        }

        // ================= 反射工具 =================

        private void Warn(string msg)
        {
            _log?.LogWarning("[CTS Agent] " + msg);
        }

        private static Type TypeOf(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(name, false);
                if (t != null) return t;
            }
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
                    var p = cur.GetProperty("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (p != null) { try { var v = p.GetValue(null, null); if (v != null) return v; } catch { } }
                    var f = cur.GetField("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                            ?? cur.GetField("_instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (f != null) { try { var v = f.GetValue(null); if (v != null) return v; } catch { } }
                }
            }
            catch { }
            return null;
        }
    }
}