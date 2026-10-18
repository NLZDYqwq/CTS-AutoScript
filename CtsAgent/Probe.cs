using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace CtsAgent
{
    /// <summary>
    /// 只读探测：把加速 / 机器人 / 离线奖励 / 通行证 的运行时真实结构写进日志。
    /// **不改变任何游戏状态**，只读字段、只枚举方法，用于确定反射目标。
    /// </summary>
    internal static class Probe
    {
        private const BindingFlags All =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static;

        public static string Run()
        {
            var sb = new StringBuilder();
            sb.AppendLine("========== CTS 探针开始 ==========");

            ProbeType(sb, "ADBoostButton", "Assembly-CSharp");
            ProbeInstance(sb, "ADBoostButton", "instance");
            ProbeBoostStatus(sb);
            ProbeWatchVideo(sb);
            ProbeNanobot(sb);
            ProbeNoAds(sb);
            ProbeOffline(sb);
            ProbeDarwinCost(sb);
            ProbeTimeManager(sb);
            ProbeItems(sb);

            sb.AppendLine("========== CTS 探针结束 ==========");
            return sb.ToString();
        }

        private static void ProbeType(StringBuilder sb, string typeName, string asmName)
        {
            try
            {
                var t = FindType(typeName, asmName);
                if (t == null) { sb.AppendLine($"[{typeName}] 类型未找到"); return; }
                sb.AppendLine($"[类型] {t.FullName} : {t.BaseType?.Name}");
                foreach (var f in t.GetFields(All))
                {
                    if (f.IsPublic || f.IsPrivate)
                        sb.AppendLine($"   字段 {f.FieldType.Name} {f.Name}");
                }
            }
            catch (Exception e) { sb.AppendLine($"[{typeName}] 异常: {e.Message}"); }
        }

        private static void ProbeInstance(StringBuilder sb, string typeName, string staticField)
        {
            try
            {
                var t = FindType(typeName, "Assembly-CSharp");
                if (t == null) return;
                var f = t.GetField(staticField, All);
                var inst = f?.GetValue(null);
                sb.AppendLine($"[实例] {typeName}.{staticField} = {(inst == null ? "null" : inst.GetType().Name)}");
            }
            catch (Exception e) { sb.AppendLine($"[实例] 异常: {e.Message}"); }
        }

        private static void ProbeBoostStatus(StringBuilder sb)
        {
            try
            {
                var t = FindType("ADBoostButton", "Assembly-CSharp");
                if (t == null) return;

                var isBoostedF = t.GetField("isBoosted", All);
                sb.AppendLine($"[加速] isBoosted = {isBoostedF?.GetValue(null)}");

                var freeKeyF = t.GetField("kFreeBoost", All);
                string freeKey = freeKeyF?.GetValue(null) as string;
                sb.AppendLine($"[加速] kFreeBoost 常量 = {freeKey}");
                foreach (var k in new[] { "kfreeboost", "kfreeboostBeyond", "kfreeboostDino", "kfreeboostEventGame" })
                    sb.AppendLine($"[加速] PlayerPrefs.{k} = {PlayerPrefs.GetInt(k, -1)} (0=false,1=true)  HasKey={PlayerPrefs.HasKey(k)}");

                var statusM = t.GetMethod("TryGetBoostStatus", All);
                if (statusM != null)
                {
                    var r = statusM.Invoke(null, null);
                    sb.AppendLine($"[加速] TryGetBoostStatus = {r}");
                }
            }
            catch (Exception e) { sb.AppendLine($"[加速] 异常: {e.Message}"); }
        }

        private static void ProbeWatchVideo(StringBuilder sb)
        {
            try
            {
                var t = FindType("UIWatchVideo", "Assembly-CSharp");
                if (t == null) return;
                var instF = t.GetField("instance", All);
                var inst = instF?.GetValue(null);
                if (inst == null) { sb.AppendLine("[加速] UIWatchVideo.instance = null"); return; }

                sb.AppendLine($"[加速] minutesLeft = {t.GetField("minutesLeft", All)?.GetValue(inst)}");
                sb.AppendLine($"[加速] timeOut = {t.GetField("timeOut", All)?.GetValue(inst)}");
                var maxM = t.GetField("MaxMinutes", All);
                sb.AppendLine($"[加速] MaxMinutes(static) = {maxM?.GetValue(null)}");

                // 各世界的时间键
                foreach (var kf in t.GetFields(All))
                {
                    if (kf.Name.Contains("2XKeys") && kf.FieldType.IsClass)
                    {
                        try
                        {
                            var kv = kf.GetValue(inst);
                            if (kv != null)
                            {
                                var left = kv.GetType().GetField("timeLeft", All)?.GetValue(kv);
                                var world = kv.GetType().GetField("world", All)?.GetValue(kv);
                                sb.AppendLine($"[加速] {kf.Name}: world={world} timeLeft={left}");
                            }
                        }
                        catch { }
                    }
                }
            }
            catch (Exception e) { sb.AppendLine($"[加速] 异常: {e.Message}"); }
        }

        private static void ProbeNanobot(StringBuilder sb)
        {
            try
            {
                var inst = GetSingleton("BoostTimerManager");
                if (inst == null) { sb.AppendLine("[机器人] 单例未找到"); return; }
                var t = inst.GetType();

                sb.AppendLine($"[机器人] remainingCharges = {t.GetField("remainingCharges", All)?.GetValue(inst)}");
                sb.AppendLine($"[机器人] state = {t.GetField("state", All)?.GetValue(inst)}");
                sb.AppendLine($"[机器人] timer(static) = {t.GetField("timer", All)?.GetValue(null)}");
                sb.AppendLine($"[机器人] boostTime = {t.GetField("boostTime", All)?.GetValue(inst)}");
                sb.AppendLine($"[机器人] coolDownTime = {t.GetField("coolDownTime", All)?.GetValue(inst)}");
                sb.AppendLine($"[机器人] TotalCharges(static) = {t.GetField("TotalCharges", All)?.GetValue(null)}");

                var needM = t.GetMethod("DoPlayerNeedRecharge", All);
                sb.AppendLine($"[机器人] DoPlayerNeedRecharge() = {needM?.Invoke(inst, null)}");

                sb.AppendLine($"[机器人] PlayerPrefs.nano_remaining_charges = {PlayerPrefs.GetInt("nano_remaining_charges", -1)}");
                sb.AppendLine($"[机器人] PlayerPrefs.nano_state = {PlayerPrefs.GetInt("nano_state", -1)}");
            }
            catch (Exception e) { sb.AppendLine($"[机器人] 异常: {e.Message}"); }
        }

        private static void ProbeNoAds(StringBuilder sb)
        {
            try
            {
                var inst = GetSingleton("SpecialOfferManager");
                if (inst == null) { sb.AppendLine("[通行证] 单例未找到"); return; }
                var t = inst.GetType();
                sb.AppendLine($"[通行证] noAdsActive = {t.GetField("noAdsActive", All)?.GetValue(inst)}");

                foreach (var f in t.GetFields(All))
                {
                    string n = f.Name.ToLowerInvariant();
                    if (n.Contains("noads") || n.Contains("expire"))
                    {
                        try { sb.AppendLine($"[通行证] 字段 {f.FieldType.Name} {f.Name} = {f.GetValue(inst)}"); }
                        catch { }
                    }
                }

                sb.AppendLine($"[通行证] PlayerPrefs 相关键:");
                foreach (var k in new[] { "NoAdsDate", "noads_expire", "noAdsExpireTime", "InfPassDate", "inf_pass_date", "NoAdsTime" })
                {
                    if (PlayerPrefs.HasKey(k))
                        sb.AppendLine($"        {k} = {PlayerPrefs.GetString(k, "")} / int={PlayerPrefs.GetInt(k, -1)}");
                }
            }
            catch (Exception e) { sb.AppendLine($"[通行证] 异常: {e.Message}"); }
        }

        private static void ProbeOffline(StringBuilder sb)
        {
            try
            {
                var t = FindType("OfflineAutomation", "Assembly-CSharp");
                if (t == null) { sb.AppendLine("[离线] 类型未找到"); return; }
                sb.AppendLine($"[离线] {t.FullName} : {t.BaseType?.FullName}");

                // 场景里是否已有实例（面板是否已弹出）
                var found = Resources.FindObjectsOfTypeAll(t);
                sb.AppendLine($"[离线] 场景中实例数 = {found?.Length ?? 0}");
                foreach (var o in found ?? new UnityEngine.Object[0])
                {
                    var mb = o as MonoBehaviour;
                    if (mb == null) continue;
                    sb.AppendLine($"[离线]   {mb.name} activeInHierarchy={mb.gameObject.activeInHierarchy}");
                    var okBtn = t.GetField("okBtn", All)?.GetValue(mb) as UnityEngine.UI.Button;
                    var closeBtn = t.GetField("closeBtn", All)?.GetValue(mb) as UnityEngine.UI.Button;
                    sb.AppendLine($"[离线]   okBtn={(okBtn == null ? "null" : okBtn.name)} interactable={(okBtn == null ? "?" : okBtn.interactable.ToString())}");
                    sb.AppendLine($"[离线]   closeBtn={(closeBtn == null ? "null" : closeBtn.name)}");
                }
            }
            catch (Exception e) { sb.AppendLine($"[离线] 异常: {e.Message}"); }
        }

        private static void ProbeDarwinCost(StringBuilder sb)
        {
            try
            {
                var itemDefs = FindType("ItemDefs", "Assembly-CSharp");
                if (itemDefs == null) { sb.AppendLine("[达尔文] ItemDefs 未找到"); return; }
                var f = itemDefs.GetField("ITEM_STORE_AD_DOUBLE", All);
                var item = f?.GetValue(null);
                if (item == null) { sb.AppendLine("[达尔文] ITEM_STORE_AD_DOUBLE = null"); return; }
                sb.AppendLine($"[达尔文] ITEM_STORE_AD_DOUBLE 类型 = {item.GetType().Name}");
                var costF = item.GetType().GetField("cost", All);
                var cost = costF?.GetValue(item);
                sb.AppendLine($"[达尔文] cost = {cost}");
                if (cost != null)
                {
                    var cF = cost.GetType().GetField("c", All);
                    var cP = cost.GetType().GetProperty("c", All);
                    sb.AppendLine($"[达尔文] cost.c 字段 = {cF?.GetValue(cost)}  属性 = {cP?.GetValue(cost, null)}");
                }
            }
            catch (Exception e) { sb.AppendLine($"[达尔文] 异常: {e.Message}"); }
        }

        /// <summary>离线 / 待机奖励：TimeManager 上的四条路径（与加速同构）。</summary>
        private static void ProbeTimeManager(StringBuilder sb)
        {
            try
            {
                var inst = GetSingleton("TimeManager");
                if (inst == null) { sb.AppendLine("[离线] TimeManager 单例未找到"); return; }
                var t = inst.GetType();

                sb.AppendLine($"[离线] --- TimeManager 字段 ---");
                foreach (var f in t.GetFields(All))
                {
                    string n = f.Name.ToLowerInvariant();
                    if (n.Contains("offline") || n.Contains("idle") || n.Contains("away") || n.Contains("collect"))
                    {
                        object v = null;
                        try { v = f.IsStatic ? f.GetValue(null) : f.GetValue(inst); } catch { }
                        sb.AppendLine($"[离线]   {f.FieldType.Name} {f.Name} = {v}");
                    }
                }

                sb.AppendLine($"[离线] --- TimeManager 四路径方法是否存在 ---");
                foreach (var m in new[] { "OnPressedCollect", "OnPressedWatchAd", "OnPressedUsePremium", "OnPressedNoAds", "RewardSucess", "TryShowIdlePopup", "ShowIdlePopup", "CloseDecisionPanel", "GiveMoneyBeforAd" })
                {
                    var mi = t.GetMethod(m, All);
                    sb.AppendLine($"[离线]   {m,-22} {(mi == null ? "缺失" : "存在 (private=" + mi.IsPrivate + ")")}");
                }

                // 广告就绪状态
                var adInst = GetSingleton("ADController");
                if (adInst != null)
                {
                    var am = adInst.GetType().GetMethod("IsRewardVideoReady", All);
                    sb.AppendLine($"[广告] IsRewardVideoReady() = {am?.Invoke(adInst, null)}");
                }
                else sb.AppendLine("[广告] ADController 单例未找到");

                // 达尔文余额（bank.c）
                var calc = GetSingleton("Calculator");
                if (calc != null)
                {
                    var bankP = calc.GetType().GetProperty("bank", All);
                    var bank = bankP?.GetValue(calc, null);
                    if (bank != null)
                    {
                        var cF = bank.GetType().GetField("c", All);
                        var cP = bank.GetType().GetProperty("c", All);
                        object c = null;
                        if (cP != null) { try { c = cP.GetValue(bank, null); } catch { } }
                        if (c == null && cF != null) c = cF.GetValue(bank);
                        sb.AppendLine($"[达尔文] bank.c = {c}  (即当前达尔文元素余额)");
                    }
                }
            }
            catch (Exception e) { sb.AppendLine($"[离线] 异常: {e.Message}"); }
        }

        /// <summary>
        /// 枚举道具表，按 category / MetaTag 分类统计。
        /// 目的：确定「进化 / 技术 / 生命 / 文明」各自的白名单边界——
        /// 这次绝不能再像旧版那样全表遍历批量购买（会解锁成就/奖杯/剧情）。
        /// </summary>
        private static void ProbeItems(StringBuilder sb)
        {
            try
            {
                var itemInfoT = FindType("ItemInfo", "Assembly-CSharp");
                if (itemInfoT == null) { sb.AppendLine("[道具] ItemInfo 未找到"); return; }

                var itemsProp = itemInfoT.GetProperty("items", All);
                var dict = itemsProp?.GetValue(null, null) as System.Collections.IDictionary;
                if (dict == null) { sb.AppendLine("[道具] ItemInfo.items 取不到"); return; }

                sb.AppendLine($"[道具] 总条目数 = {dict.Count}");

                var byCategory = new Dictionary<string, int>();
                var byTag = new Dictionary<string, int>();
                int lifeCount = 0, civCount = 0;

                foreach (System.Collections.DictionaryEntry e in dict)
                {
                    var item = e.Value;
                    if (item == null) continue;
                    var t = item.GetType();

                    var catF = t.GetField("category", All);
                    string cat = catF?.GetValue(item)?.ToString() ?? "?";
                    if (!byCategory.ContainsKey(cat)) byCategory[cat] = 0;
                    byCategory[cat]++;

                    var tagsF = t.GetField("tags", All);
                    var tags = tagsF?.GetValue(item) as System.Collections.IEnumerable;
                    bool isLife = false, isCiv = false;
                    if (tags != null)
                    {
                        foreach (var tg in tags)
                        {
                            string s = tg?.ToString() ?? "";
                            if (!byTag.ContainsKey(s)) byTag[s] = 0;
                            byTag[s]++;
                            if (s == "OCEAN_GARDEN" || s == "LAND_GARDEN") isLife = true;
                            if (s == "CIV_GARDEN" || s == "MODERN_GARDEN" || s == "FUTURE_GARDEN") isCiv = true;
                        }
                    }
                    if (isLife) lifeCount++;
                    if (isCiv) civCount++;
                }

                sb.AppendLine("[道具] --- 按 CategoryType 统计（总数 / 已拥有 owned>0）---");
                foreach (var kv in byCategory)
                    sb.AppendLine($"[道具]   {kv.Key} = {kv.Value} / {OwnedCount(kv.Key)}");

                sb.AppendLine("[道具] === 安全基线（用于购买前后对比）===");
                foreach (var c in new[] { "ACHIEVEMENT", "TROPHY", "GOAL", "STORY_EVENT", "ASCENSION", "RESEARCH", "UPGRADE", "UPGRADE_TECH" })
                {
                    int cnt; double sum;
                    OwnedStats(c, out cnt, out sum);
                    sb.AppendLine($"[基線] {c} owned>0={cnt}  owned总和={sum:0}");
                }

                sb.AppendLine($"[道具] --- 生命(Garden) = {lifeCount}   文明(Garden) = {civCount} ---");
                sb.AppendLine("[道具] --- Garden 相关 MetaTag ---");
                foreach (var kv in byTag)
                    if (kv.Key.Contains("GARDEN"))
                        sb.AppendLine($"[道具]   {kv.Key} = {kv.Value}");

                // 实际可买的生命/文明清单（供前端配置页与自动购买验证）
                sb.AppendLine("[Garden] --- 生命清单 ---");
                DumpGardenItems(sb, true);
                sb.AppendLine("[Garden] --- 文明清单 ---");
                DumpGardenItems(sb, false);

                // 抽样：前 5 个 UPGRADE 与 UPGRADE_TECH
                sb.AppendLine("[道具] --- 抽样 UPGRADE / UPGRADE_TECH ---");
                int shown = 0;
                foreach (System.Collections.DictionaryEntry e in dict)
                {
                    if (shown >= 8) break;
                    var item = e.Value; if (item == null) continue;
                    var t = item.GetType();
                    var cat = t.GetField("category", All)?.GetValue(item)?.ToString();
                    if (cat != "UPGRADE" && cat != "UPGRADE_TECH") continue;
                    var owned = t.GetField("owned", All)?.GetValue(item);
                    var type = t.GetField("type", All)?.GetValue(item);
                    sb.AppendLine($"[道具]   {cat} type={type} owned={owned}");
                    shown++;
                }
            }
            catch (Exception e) { sb.AppendLine($"[道具] 异常: {e}"); }
        }

        /// <summary>
        /// 读 item.owned。
        /// 注意：ItemInfo.owned 是 **double 属性**（不是字段）；早期用 GetField 取到 null
        /// 导致所有统计都是 0，会误判成「什么都没买过」。
        /// </summary>
        private static double ReadOwnedValue(object item)
        {
            try
            {
                var t = item.GetType();
                var p = t.GetProperty("owned", All);
                if (p != null)
                {
                    object v = p.GetValue(item, null);
                    return v == null ? 0 : Convert.ToDouble(v);
                }
                var f = t.GetField("owned", All);
                if (f != null)
                {
                    object v = f.GetValue(item);
                    return v == null ? 0 : Convert.ToDouble(v);
                }
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// 统计某分类的 (owned&gt;0 条目数, owned 总和)。
        /// 两个都要看：「数量」反映解锁面，「总和」反映购买是否真的发生
        /// （增量购买不会改变数量，但会改变总和）。
        /// </summary>
        private static void OwnedStats(string category, out int count, out double sum)
        {
            count = 0; sum = 0;
            try
            {
                var itemInfoT = FindType("ItemInfo", "Assembly-CSharp");
                var dict = itemInfoT?.GetProperty("items", All)?.GetValue(null, null) as System.Collections.IDictionary;
                if (dict == null) return;
                foreach (System.Collections.DictionaryEntry e in dict)
                {
                    var item = e.Value; if (item == null) continue;
                    var t = item.GetType();
                    var cat = t.GetField("category", All)?.GetValue(item)?.ToString();
                    if (cat != category) continue;
                    double o = ReadOwnedValue(item);
                    if (o > 0) { count++; sum += o; }
                }
            }
            catch { }
        }

        /// <summary>列出生命（或文明）garden 条目：type / 名称 / 已拥有 / 是否买得起。</summary>
        private static void DumpGardenItems(StringBuilder sb, bool life)
        {
            try
            {
                var itemInfoT = FindType("ItemInfo", "Assembly-CSharp");
                var dict = itemInfoT?.GetProperty("items", All)?.GetValue(null, null) as System.Collections.IDictionary;
                if (dict == null) return;

                int total = 0, unlocked = 0;
                foreach (System.Collections.DictionaryEntry e in dict)
                {
                    var item = e.Value; if (item == null) continue;
                    var t = item.GetType();
                    var tags = t.GetField("tags", All)?.GetValue(item) as System.Collections.IEnumerable;
                    if (tags == null) continue;

                    bool match = false;
                    foreach (var tg in tags)
                    {
                        string s = tg?.ToString() ?? "";
                        if (life && (s == "OCEAN_GARDEN" || s == "LAND_GARDEN")) { match = true; break; }
                        if (!life && (s == "CIV_GARDEN" || s == "MODERN_GARDEN" || s == "FUTURE_GARDEN")) { match = true; break; }
                    }
                    if (!match) continue;

                    total++;
                    double owned = ReadOwnedValue(item);
                    if (owned <= 0) continue;   // 只列已解锁的（玩家真正能买的）
                    unlocked++;
                    string type = t.GetField("type", All)?.GetValue(item) as string;
                    var nameF = t.GetField("displayName", All) ?? t.GetField("name", All);
                    string name = nameF?.GetValue(item)?.ToString() ?? "";
                    sb.AppendLine($"[Garden]   {type}|{name}|owned={owned:0}");
                }
                sb.AppendLine($"[Garden] {(life ? "生命" : "文明")} 总条目={total} 已解锁={unlocked}");
            }
            catch (Exception e) { sb.AppendLine("[Garden] 异常: " + e.Message); }
        }

        /// <summary>统计某分类里 owned &gt; 0 的条目数（用于验证白名单没有放行不该买的类别）。</summary>
        private static int OwnedCount(string category)
        {
            int n = 0;
            try
            {
                var itemInfoT = FindType("ItemInfo", "Assembly-CSharp");
                var dict = itemInfoT?.GetProperty("items", All)?.GetValue(null, null) as System.Collections.IDictionary;
                if (dict == null) return 0;
                foreach (System.Collections.DictionaryEntry e in dict)
                {
                    var item = e.Value; if (item == null) continue;
                    var t = item.GetType();
                    var cat = t.GetField("category", All)?.GetValue(item)?.ToString();
                    if (cat != category) continue;
                    double o = ReadOwnedValue(item);
                    if (o > 0) n++;
                }
            }
            catch { }
            return n;
        }


        /// <summary>
        /// 【测试/前端专用】分页列出生命 / 文明条目，供「自动购买」页做逐项配置。
        /// 返回紧凑格式：type|displayName|owned|group，一行一条，按 page/pageSize 切片。
        /// 单行长度受管道 4096 上限约束，因此必须分页。
        /// </summary>
        public static string GardenList(int page, int pageSize, bool life)
        {
            var sb = new StringBuilder();
            var rows = new List<string>();
            int total = 0;
            try
            {
                var t = FindType("ItemInfo", "Assembly-CSharp");
                var dict = t?.GetProperty("items", All)?.GetValue(null, null) as System.Collections.IDictionary;
                if (dict != null)
                {
                    foreach (System.Collections.DictionaryEntry e in dict)
                    {
                        var item = e.Value;
                        if (item == null) continue;
                        var it = item.GetType();

                        var tags = it.GetField("tags", All)?.GetValue(item) as System.Collections.IEnumerable;
                        if (tags == null) continue;
                        bool match = false;
                        foreach (var tg in tags)
                        {
                            string s = tg?.ToString() ?? "";
                            if (life && (s == "OCEAN_GARDEN" || s == "LAND_GARDEN")) { match = true; break; }
                            if (!life && (s == "CIV_GARDEN" || s == "MODERN_GARDEN" || s == "FUTURE_GARDEN")) { match = true; break; }
                        }
                        if (!match) continue;

                        // 只要游戏「生命 / 文明」页里真正摆出来的那类条目：
                        //   生命 = category UPGRADE（雁形目、鱼类、四足动物…）
                        //   文明 = category UPGRADE_TECH（石器时代、青铜时代…）
                        // 带同一批 MetaTag 的进化/技术树节点（RESEARCH / RESEARCH_TECH，例如 Wings、Mayfly、
                        // Pocket Watch）和奖杯（TROPHY）在游戏那两页里根本不出现，混进来只会是一堆「已拥有 1」。
                        string category = it.GetField("category", All)?.GetValue(item)?.ToString() ?? "";
                        if (life ? category != "UPGRADE" : category != "UPGRADE_TECH") continue;

                        string type = it.GetField("type", All)?.GetValue(item) as string ?? "";
                        if (string.IsNullOrEmpty(type)) continue;

                        // owned == 0 也要列：游戏「文明」页里「新石器时代」这类还没买过（显示 X0）但在售的条目
                        // 属于同一批面板条目，滤掉就会漏项。真的买不到的条目由 AutoBuy 的 IsUnlocked / 买得起判定拦。
                        double owned = ReadOwnedValue(item);
                        if (owned < 0) continue;

                        // 显示名必须读 ItemInfo.DisplayName 属性：它内部走 LocalizationManager.GetTranslation，
                        // 返回游戏当前语言的名字；title 字段只是英文原文（Fish / Flatworm），只能兜底。
                        string name = null;
                        try
                        {
                            var nameProp = it.GetProperty("DisplayName", All);
                            if (nameProp != null) name = nameProp.GetValue(item, null) as string;
                        }
                        catch { }
                        if (string.IsNullOrEmpty(name)) name = it.GetField("DisplayName", All)?.GetValue(item)?.ToString();
                        if (string.IsNullOrEmpty(name)) name = it.GetField("title", All)?.GetValue(item)?.ToString() ?? "";
                        if (string.IsNullOrEmpty(name)) name = type;

                        total++;
                        rows.Add(type + "\t" + name + "\t" + owned.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
                    }
                }
            }
            catch (Exception ex)
            {
                return "ERR\t" + ex.Message;
            }

            if (pageSize <= 0) pageSize = 100;
            if (pageSize > 300) pageSize = 300;
            if (page < 0) page = 0;

            int pages = (total + pageSize - 1) / pageSize;
            if (page >= pages && pages > 0) page = pages - 1;
            int start = page * pageSize;
            int end = Math.Min(start + pageSize, total);

            sb.Append("META\t").Append(total).Append("\t").Append(pages)
              .Append("\t").Append(page).Append("\t").Append(life ? "life" : "civ");
            for (int i = start; i < end; i++) sb.Append("\n").Append(rows[i]);
            return sb.ToString();
        }
        private static Type FindType(string name, string asmName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (!string.IsNullOrEmpty(asmName) && asm.GetName().Name != asmName) continue;
                var t = asm.GetType(name, false);
                if (t != null) return t;
            }
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(name, false);
                if (t != null) return t;
            }
            return null;
        }

        /// <summary>
        /// 取游戏的「单例实例」。
        ///
        /// 游戏有两条并存的方式：
        ///   1) 自己声明 static instance 字段（如 ADBoostButton.instance）
        ///   2) 继承 Singleton&lt;T&gt; 基类，实例实际保存在基类的 **_instance** 字段里，
        ///      `instance` 是基类上的静态属性。
        /// 之前只查派生类型自身的 instance，导致 BoostTimerManager / Calculator 这类
        /// 全部取不到（探针里表现为「单例未找到」）。这里把继承链整条走一遍。
        /// </summary>
        private static object GetSingleton(string typeName)
        {
            var t = FindType(typeName, "Assembly-CSharp");
            if (t == null) return null;

            // 沿继承链向上找（含自身）
            for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                // a) 静态属性 instance
                var p = cur.GetProperty("instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (p != null)
                {
                    try
                    {
                        var v = p.GetValue(null, null);
                        if (v != null) return v;
                    }
                    catch { }
                }

                // b) 静态字段：instance / _instance / _singleton 等
                foreach (var pf in cur.GetFields(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    string n = pf.Name;
                    if (n != "instance" && n != "_instance" && n != "Instance" && n != "_singleton")
                    {
                        continue;
                    }
                    try
                    {
                        var v = pf.GetValue(null);
                        if (v != null) return v;
                    }
                    catch { }
                }
            }

            // c) 兜底：任何指向自身类型（或其基类）的静态成员
            for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                foreach (var pf in cur.GetFields(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (!pf.FieldType.IsAssignableFrom(t) && !t.IsAssignableFrom(pf.FieldType)) continue;
                    try
                    {
                        var v = pf.GetValue(null);
                        if (v != null) return v;
                    }
                    catch { }
                }
            }
            return null;
        }
    }
}