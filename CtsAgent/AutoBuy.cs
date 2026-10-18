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

        /// <summary>【白名单】任务3 允许自动购买的分类：进化(UPGRADE) 与 技术(UPGRADE_TECH)。</summary>
        private static readonly HashSet<string> UpgradeWhitelist = new HashSet<string>(StringComparer.Ordinal)
        {
            "UPGRADE",
            "UPGRADE_TECH",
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
                float interval = Mathf.Max(0.2f, UpgradeInterval);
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

                foreach (var item in EnumerateItems())
                {
                    if (item == null) continue;
                    var it = item.GetType();

                    string cat = ReadEnumName(it, item, "category");
                    // ★★ 白名单二次断言：不匹配的分类一律不碰 ★★
                    if (!UpgradeWhitelist.Contains(cat)) continue;

                    if (!IsUnlocked(item)) continue;

                    // 已经买满 / 买不起就跳过
                    if (!Afford(affordM, calc, item, 1)) continue;

                    if (DoBuy(buyM, calc, item, 1))
                    {
                        bought++;
                        UpgradeBought++;
                        if (bought >= MaxBuysPerTick)
                        {
                            LastBuyAction = "升级：本 tick 达上限 " + bought + " 次";
                            return bought;
                        }
                    }
                }

                if (bought > 0)
                {
                    LastBuyAction = "升级：本次购买 " + bought + " 项";
                    _log?.LogInfo("[CTS Agent] 自动升级 → " + LastBuyAction);
                }
            }
            catch (Exception e)
            {
                Warn("自动升级异常: " + e.Message);
            }
            return bought;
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

        /// <summary>是否已解锁（owned &gt; 0 或游戏自身判定为可购买）。</summary>
        private static bool IsUnlocked(object item)
        {
            try
            {
                var t = item.GetType();
                var m = t.GetMethod("IsUnlocked", All);
                if (m != null && m.GetParameters().Length == 0)
                {
                    object r = m.Invoke(item, null);
                    if (r is bool) return (bool)r;
                }
            }
            catch { }
            // 退化为 owned > 0（已拥有即已解锁）
            return ReadOwned(item) > 0;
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