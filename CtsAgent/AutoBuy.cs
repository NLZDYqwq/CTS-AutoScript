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
        /// 【白名单】升级允许自动购买的视图：TREE = 游戏里「进化 / 技术」那棵树。
        /// 实机导出全表（3172 条）后的视图分布：EARTH 1517 · TREE 1001 · ASCENSION 537 ·
        /// GARDEN_LAND 40 · GARDEN_MAN 31 · GARDEN_OCEAN 17 · GARDEN_ATOMIC 16 · GARDEN_MICRO 7 ·
        /// GARDEN_MARS 5 · GARDEN_MOON 1。TREE 里只有 RESEARCH 476 + RESEARCH_TECH 525 两类，
        /// 正好是玩家看到的「进化 / 技术」两栏（外骨骼、突发事件、空间站、Orbital Relay…）。
        /// EARTH 那片是主模拟的 UPGRADE / STAT / 成就 / 商店，含 s_* 星球演化条目，
        /// 那些属于生命 / 文明侧的花园内容，不归这里管。
        /// </summary>
        private static readonly HashSet<string> UpgradeViews = new HashSet<string>(StringComparer.Ordinal)
        {
            "TREE",
        };

        /// <summary>【白名单】任务3 允许自动购买的分类：进化(RESEARCH) 与 技术(RESEARCH_TECH)。</summary>
        private static readonly HashSet<string> UpgradeWhitelist = new HashSet<string>(StringComparer.Ordinal)
        {
            "RESEARCH",
            "RESEARCH_TECH",
        };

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
        /// <summary>逐项配置：type -> 配置。</summary>
        public readonly Dictionary<string, GardenItemCfg> GardenConfig =
            new Dictionary<string, GardenItemCfg>(StringComparer.Ordinal);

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

                int seen = 0, whitelisted = 0, inTree = 0, unlockedCnt = 0, affordable = 0;
                var viewStat = new Dictionary<string, int>(StringComparer.Ordinal);
                var viewSample = new Dictionary<string, string>(StringComparer.Ordinal);
                var readyList = new List<object>();
                var lockedList = new List<object>();

                foreach (var item in EnumerateItems())
                {
                    if (item == null) continue;
                    seen++;
                    var it = item.GetType();

                    string cat = ReadEnumName(it, item, "category");
                    // ★★ 白名单二次断言：不匹配的分类一律不碰 ★★
                    if (!UpgradeWhitelist.Contains(cat)) continue;
                    whitelisted++;

                    // ★★ 只买「进化 / 技术」那棵树里的条目（视图 = TREE）★★
                    // 生命 / 文明住在各自的 GARDEN_* 视图里，归「自动购买生命 / 文明」管；
                    // 分类与视图都对不上时不做任何猜测。
                    // 读不到视图时直接跳过：宁可这次不买，也不能去动别的视图的条目。
                    string view = ReadItemView(item);
                    if (view.Length == 0) view = "?";
                    viewStat[view] = (viewStat.ContainsKey(view) ? viewStat[view] : 0) + 1;
                    if (viewSample.ContainsKey(view))
                    {
                        if (viewSample[view].Length < 90 && viewSample[view].Split('、').Length < 6)
                            viewSample[view] = viewSample[view] + "、" + ReadEnumName(it, item, "type");
                    }
                    else viewSample[view] = ReadEnumName(it, item, "type");
                    if (!UpgradeViews.Contains(view)) continue;

                    inTree++;

                    // 进化 / 技术的研究条目都是一次性的（游戏 Calculator.IsItemForSale：
                    // RESEARCH / RESEARCH_TECH 只在 owned < 1 时在售）。不挡这一层会反复买同一条，
                    // 既白花钱又让本 tick 的名额全被前几条吃掉 —— 面板上就会出现「能买却一直没买」。
                    if (ReadOwned(item) >= 0.5) continue;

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
                    // 一个都没买时把漏斗写一次，便于判断是「分类没命中 / 未解锁 / 买不起」哪一层卡住。
                    var sbv = new StringBuilder();
                    foreach (var kv in viewStat)
                    {
                        if (sbv.Length > 0) sbv.Append(" · ");
                        sbv.Append(kv.Key).Append(' ').Append(kv.Value);
                        string sm;
                        if (viewSample.TryGetValue(kv.Key, out sm) && sm.Length > 0) sbv.Append("（").Append(sm).Append("）");
                    }
                    string diag = string.Format("全表 {0} · 研究类 {1} · 树内 {2} · 买得起 {3}（已解锁 {4} / 未解锁 {5}）· 视图 {6}",
                        seen, whitelisted, inTree, affordable, unlockedCnt, affordable - unlockedCnt, sbv);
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

                // 收集候选并按 order 排序
                var candidates = new List<KeyValuePair<int, object>>();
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

                    GardenItemCfg cfg;
                    if (!GardenConfig.TryGetValue(type, out cfg) || cfg == null || !cfg.Selected) continue;

                    if (!IsUnlocked(item)) continue;

                    // 上限判定
                    double owned = ReadOwned(item);
                    if (cfg.Cap > 0 && owned >= cfg.Cap) continue;

                    candidates.Add(new KeyValuePair<int, object>(cfg.Order, item));
                }

                candidates.Sort((a, b) => a.Key.CompareTo(b.Key));

                foreach (var kv in candidates)
                {
                    object item = kv.Value;
                    var it = item.GetType();
                    string type = it.GetField("type", All)?.GetValue(item) as string;
                    GardenItemCfg cfg = GardenConfig[type];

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
                  .Append(IsUnlocked(item) ? "unlocked" : "locked").Append('\n');
            }
            return sb.ToString();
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