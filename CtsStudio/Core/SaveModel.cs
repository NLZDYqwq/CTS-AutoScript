using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace CtsStudio.Core
{
    /* ============================================================================
       CTS Studio — 存档语义层
       ----------------------------------------------------------------------------
       把 NRBF 解析出来的裸对象图（NrbfReader）翻译成「业务语义」：
         · SaveFile 的 14 个字段 → 分类计数 / 道具表 / 计时器表 / 自定义变量表 / 货币
         · 两份存档 → 分类统计与逐条目差异

       所有输出结构必须与前端 www/app.js 的消费契约严格一致（详见各 To*Json 注释）。

       设计约束（来自原插件踩过的坑）：
         · ItemSaveData 的数值 = owned(double) × 10^ownedExponent(long)，
           两者必须同时看，只看 owned 会把所有大数值道具误判成 0。
         · GameTimer.startTime 是 DateTime.ToBinary()：高 2 位是 DateTimeKind，
           低 62 位才是 ticks。前端直接把 startTime 当纯 ticks 用，所以这里必须先剥掉高位。
         · 货币余额只能从 customVars 的**精确键名**取，绝不能用前缀模糊匹配
           （bank_lte_xxx 与 a_entropy_xxx 都是升级标记，不是余额）。
       ========================================================================== */

    /// <summary>一条道具（ItemSaveData）。字段名与前端 app.js:713-721 渲染所用的列一一对应。</summary>
    public sealed class ItemEntry
    {
        public string group { get; set; }
        public string id { get; set; }
        /// <summary>真实数值的展示形式（owned × 10^exponent），可为普通数字或 "4.81e2" 形式。</summary>
        public string owned { get; set; }
        public long ownedExponent { get; set; }
        public double progress { get; set; }
        public int automationLevel { get; set; }
        public double dVar1 { get; set; }
    }

    /// <summary>一个计时器（GameTimer）。startTime 已剥离 DateTimeKind 高位，是纯 ticks。</summary>
    public sealed class TimerEntry
    {
        public string id { get; set; }
        public long startTime { get; set; }
        public long duration { get; set; }
    }

    /// <summary>一条自定义变量（customVars 里全部是字符串）。</summary>
    public sealed class CustomEntry
    {
        public string key { get; set; }
        public string value { get; set; }
    }

    /// <summary>一份已解析的存档。对应前端 saveLoaded 消息里的 data 字段。</summary>
    public sealed class SaveInfo
    {
        public string path { get; set; }
        public long size { get; set; }
        /// <summary>本地时间 yyyy-MM-dd HH:mm:ss（前端直接显示，不做二次格式化）。</summary>
        public string mtime { get; set; }
        public string sha1 { get; set; }

        /// <summary>12 个分类的条目数，键名与 app.js:394-407 COUNT_LABELS 对齐。</summary>
        public Dictionary<string, int> counts { get; set; }

        /// <summary>货币余额（全部为字符串，保留存档里的原始精度）。前端只用 bank.evo。</summary>
        public Dictionary<string, string> bank { get; set; }

        public List<ItemEntry> items { get; set; }
        public List<TimerEntry> timers { get; set; }
        public List<CustomEntry> custom { get; set; }

        // —— 解析诊断（不进 JSON，供日志用）——
        public string parseError { get; set; }
        public int objectCount { get; set; }
        public int metadataCount { get; set; }
        /// <summary>本次解析耗时（毫秒），用于日志与性能观察。</summary>
        public long elapsedMs { get; set; }
    }

    public static class SaveModel
    {
        /// <summary>分类顺序（与 app.js mock.js:162-166 CATEGORY_ORDER 完全一致）。</summary>
        public static readonly string[] CategoryOrder = new[]
        {
            "metaVars", "customVars", "mainItems", "dinoItems", "beyondItems",
            "eventItems", "timers", "stateVars", "mainRanks", "dinoRanks",
            "beyondRanks", "eventRanks"
        };

        /// <summary>道具数组包含的分组（stateVars 也在内，因为道具页下拉里有它）。</summary>
        private static readonly string[] ItemGroups = new[]
        {
            "metaVars", "mainItems", "dinoItems", "beyondItems", "beyondPrestigeItems",
            "eventItems", "stateVars"
        };

        /// <summary>逐个精确取出的货币键 → 展示名。绝不使用前缀匹配。</summary>
        private static readonly KeyValuePair<string, string>[] BankKeys = new[]
        {
            new KeyValuePair<string, string>("bank",                 "evo"),
            new KeyValuePair<string, string>("bank_b",               "idea"),
            new KeyValuePair<string, string>("bank_c",               "bankC"),
            new KeyValuePair<string, string>("bank_d",               "bankD"),
            new KeyValuePair<string, string>("bank_e",               "bankE"),
            new KeyValuePair<string, string>("bank_f",               "bankF"),
            new KeyValuePair<string, string>("bank_g",               "bankG"),
            new KeyValuePair<string, string>("bank_h",               "bankH"),
            new KeyValuePair<string, string>("bank_lte_a",           "eventA"),
            new KeyValuePair<string, string>("bank_lte_b",           "eventB"),
            new KeyValuePair<string, string>("bank_lte_e",           "eventE"),
            new KeyValuePair<string, string>("bank_lte_f",           "eventF"),
            new KeyValuePair<string, string>("beyond_bank_stardust", "stardust"),
            new KeyValuePair<string, string>("beyond_bank_energy",   "energy"),
            new KeyValuePair<string, string>("beyond_bank_dark",     "dark"),
            new KeyValuePair<string, string>("beyond_bank_sent",     "sent"),
            new KeyValuePair<string, string>("prestige",             "prestige"),
            new KeyValuePair<string, string>("prestigeCurGame",      "prestigeCurGame"),
            new KeyValuePair<string, string>("statTotal",            "statTotal"),
            new KeyValuePair<string, string>("statTotalIdeas",       "statTotalIdeas"),
        };

        private static readonly JsonSerializerOptions JsonOpt = new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        /* ------------------------------------------------------------- 载入 */

        /// <summary>解析一份存档文件。解析失败时 SaveInfo.parseError 非空（不抛异常）。</summary>
        public static SaveInfo Load(string path)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var info = LoadCore(path);
            info.elapsedMs = sw.ElapsedMilliseconds;
            return info;
        }

        private static SaveInfo LoadCore(string path)
        {
            var info = new SaveInfo
            {
                path = path,
                counts = new Dictionary<string, int>(),
                bank = null,
                items = new List<ItemEntry>(),
                timers = new List<TimerEntry>(),
                custom = new List<CustomEntry>()
            };

            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception ex)
            {
                info.parseError = "读取文件失败：" + ex.Message;
                return info;
            }

            var fi = new FileInfo(path);
            info.size = bytes.Length;
            info.mtime = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            info.sha1 = Sha1Hex(bytes);

            NrbfReader r;
            try
            {
                r = NrbfReader.FromBytes(bytes);
                r.Run();
            }
            catch (Exception ex)
            {
                info.parseError = "NRBF 解析异常：" + ex.Message;
                return info;
            }

            if (!string.IsNullOrEmpty(r.ParseError))
            {
                info.parseError = r.ParseError;
                return info;
            }

            info.objectCount = r.Objects.Count;
            info.metadataCount = r.TypeMetadataCount;

            var save = r.AsObject(r.Resolve(new NrbfRef(r.RootId)));
            if (save == null)
            {
                info.parseError = "根对象不是 SaveFile（rootId=" + r.RootId + "）";
                return info;
            }

            // —— 分类计数（12 项，缺的补 0，前端整行渲染依赖键存在）——
            foreach (var cat in CategoryOrder) info.counts[cat] = 0;

            // 五个 ItemSaveData 字典 + stateVars（int 字典）
            var itemCounts = new Dictionary<string, int>();
            foreach (var grp in ItemGroups)
            {
                var pairs = r.KvpPairs(NrbfReader.Field(save, grp));
                itemCounts[grp] = pairs.Count;
                foreach (var kv in pairs) info.items.Add(BuildItem(r, grp, kv.Key, kv.Value));
            }

            info.counts["metaVars"] = GetCount(itemCounts, "metaVars");
            info.counts["mainItems"] = GetCount(itemCounts, "mainItems");
            info.counts["dinoItems"] = GetCount(itemCounts, "dinoItems");
            info.counts["beyondItems"] = GetCount(itemCounts, "beyondItems");
            info.counts["eventItems"] = GetCount(itemCounts, "eventItems");
            info.counts["stateVars"] = GetCount(itemCounts, "stateVars");

            // 自定义变量（全部是字符串）
            var customs = r.KvpPairs(NrbfReader.Field(save, "customVars"));
            info.counts["customVars"] = customs.Count;
            var customMap = new Dictionary<string, string>();
            foreach (var kv in customs)
            {
                string val = kv.Value == null ? "" : kv.Value.ToString();
                info.custom.Add(new CustomEntry { key = kv.Key, value = val });
                customMap[kv.Key] = val;
            }

            // 计时器
            var timerPairs = r.KvpPairs(NrbfReader.Field(save, "timers"));
            info.counts["timers"] = timerPairs.Count;
            foreach (var kv in timerPairs)
            {
                var t = r.AsObject(kv.Value);
                if (t == null) continue;
                long raw = NrbfReader.ToLong(NrbfReader.Field(t, "startTime"));
                info.timers.Add(new TimerEntry
                {
                    id = kv.Key,
                    // DateTime.ToBinary() → 剥掉高 2 位 DateTimeKind，只留 62 位 ticks
                    startTime = raw & 0x3FFFFFFFFFFFFFFFL,
                    duration = NrbfReader.ToLong(NrbfReader.Field(t, "duration"))
                });
            }

            // 等级（存的是数组，计数即数组长度）
            info.counts["mainRanks"] = CountArray(r, NrbfReader.Field(save, "mainRanks"));
            info.counts["dinoRanks"] = CountArray(r, NrbfReader.Field(save, "dinoRanks"));
            info.counts["beyondRanks"] = CountArray(r, NrbfReader.Field(save, "beyondRanks"));
            info.counts["eventRanks"] = CountArray(r, NrbfReader.Field(save, "eventRanks"));

            // 货币：只按精确键名取
            var bank = new Dictionary<string, string>();
            foreach (var bkv in BankKeys)
            {
                string v;
                if (customMap.TryGetValue(bkv.Key, out v) && v != null && v.Length > 0)
                    bank[bkv.Value] = v;
            }
            info.bank = bank.Count > 0 ? bank : null;

            return info;
        }

        private static int GetCount(Dictionary<string, int> m, string k)
        {
            int v;
            return m.TryGetValue(k, out v) ? v : 0;
        }

        /// <summary>
        /// 统计等级数组的长度。
        /// 游戏里 mainRanks 等字段是 List&lt;RankSaveData&gt;，线格式上是**普通对象**
        /// （字段 _items/_size/_version），不是 BinaryArray —— 早前按裸数组处理会全判成 0。
        /// 优先读 _size（List.Count 的真值），兜底数 _items 数组长度。
        /// </summary>
        private static int CountArray(NrbfReader r, object fieldValue)
        {
            var resolved = r.Resolve(fieldValue);
            if (resolved == null) return 0;

            var arr = resolved as NrbfArray;
            if (arr != null) return arr.Items.Count;

            var list = resolved as List<object>;
            if (list != null) return list.Count;

            var o = resolved as NrbfObject;
            if (o != null)
            {
                int size = (int)NrbfReader.ToLong(NrbfReader.Field(o, "_size"));
                if (size > 0) return size;

                var inner = r.Resolve(NrbfReader.Field(o, "_items"));
                var innerArr = inner as NrbfArray;
                if (innerArr != null) return innerArr.Items.Count;
                var innerList = inner as List<object>;
                if (innerList != null) return innerList.Count;
            }
            return 0;
        }

        /// <summary>把一条 ItemSaveData / 状态变量 转成前端要的条目。</summary>
        private static ItemEntry BuildItem(NrbfReader r, string group, string id, object rawValue)
        {
            var entry = new ItemEntry { group = group, id = id, owned = "0" };

            // stateVars 是 int 字典，直接当数值用
            if (!(rawValue is NrbfObject) && !(rawValue is NrbfRef))
            {
                double n = NrbfReader.ToDouble(rawValue);
                if (n != 0) entry.owned = FormatNumber(n);
                return entry;
            }

            var isd = r.AsObject(rawValue);
            if (isd == null)
            {
                double n = NrbfReader.ToDouble(rawValue);
                if (n != 0) entry.owned = FormatNumber(n);
                return entry;
            }

            double owned = NrbfReader.ToDouble(NrbfReader.Field(isd, "owned"));
            long exp = NrbfReader.ToLong(NrbfReader.Field(isd, "ownedExponent"));
            entry.ownedExponent = exp;
            entry.owned = FormatOwned(owned, exp);
            entry.progress = NrbfReader.ToDouble(NrbfReader.Field(isd, "progress"));
            entry.automationLevel = (int)NrbfReader.ToLong(NrbfReader.Field(isd, "automationLevel"));
            entry.dVar1 = NrbfReader.ToDouble(NrbfReader.Field(isd, "dVar1"));
            return entry;
        }

        /// <summary>
        /// ItemSaveData 的真实数值 = owned × 10^ownedExponent。
        /// 指数小的时候展开成直观数字（4.81e2 → 481），否则保留科学计数写法。
        /// </summary>
        private static string FormatOwned(double owned, long exp)
        {
            if (owned == 0 && exp == 0) return "0";
            if (owned == 0) return "0e" + exp.ToString(CultureInfo.InvariantCulture);

            if (exp == 0) return FormatNumber(owned);

            // 展开范围：指数为正且结果不超过 1e15 时给直观写法
            if (exp > 0 && exp <= 15)
            {
                double v = owned * Math.Pow(10, exp);
                if (!double.IsInfinity(v) && Math.Abs(v) < 1e15) return FormatNumber(v);
            }
            return owned.ToString("0.##########", CultureInfo.InvariantCulture)
                 + "e" + exp.ToString(CultureInfo.InvariantCulture);
        }

        private static string FormatNumber(double v)
        {
            if (v == 0) return "0";
            if (double.IsNaN(v) || double.IsInfinity(v)) return v.ToString(CultureInfo.InvariantCulture);
            if (Math.Abs(v) < 1e15 && Math.Abs(v - Math.Round(v)) < 1e-9)
                return Math.Round(v).ToString("0", CultureInfo.InvariantCulture);
            return v.ToString("0.############", CultureInfo.InvariantCulture);
        }

        private static string Sha1Hex(byte[] bytes)
        {
            using (var sha = SHA1.Create())
            {
                byte[] h = sha.ComputeHash(bytes);
                var sb = new System.Text.StringBuilder(h.Length * 2);
                foreach (byte b in h) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        /* ------------------------------------------------------------- JSON */

        /// <summary>saveLoaded 消息里的 data 部分。</summary>
        public static string ToSaveJson(SaveInfo s)
        {
            var payload = new
            {
                size = s.size,
                mtime = s.mtime,
                sha1 = s.sha1,
                counts = s.counts,
                bank = s.bank,
                items = s.items,
                timers = s.timers,
                custom = s.custom
            };
            return JsonSerializer.Serialize(payload, JsonOpt);
        }

        /// <summary>保存目录候选（默认游戏的 LocalLow 存档目录）。</summary>
        public static string DefaultSaveDir()
        {
            // 注意：LocalLow 与 Local 是同级目录，不是 Local 的子目录。
            // SpecialFolder.LocalApplicationData 返回 ...\AppData\Local，
            // 直接拼 "Low" 会得到不存在的 ...\AppData\Local\Low。
            // 用 UserProfile 拼出真正的 ...\AppData\LocalLow。
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(profile))
            {
                string localLow = Path.Combine(profile, "AppData", "LocalLow");
                if (Directory.Exists(localLow))
                {
                    return Path.Combine(localLow, "Computer Lunch", "Cell to Singularity");
                }
            }

            // 兜底：少数环境下 UserProfile 取不到，仍按 Local 拼一次（目录不存在时上层会回落）
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(appData, "Low", "Computer Lunch", "Cell to Singularity");
        }

        /// <summary>在默认目录里按修改时间倒序列出候选存档文件。</summary>
        public static List<string> ListSaveFiles(string dir)
        {
            var outList = new List<string>();
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return outList;

            var files = new List<FileInfo>();
            try
            {
                foreach (var f in new DirectoryInfo(dir).GetFiles("savedGames*.gd"))
                    files.Add(f);
                foreach (var f in new DirectoryInfo(dir).GetFiles("*.gd"))
                    if (!f.Name.StartsWith("savedGames", StringComparison.OrdinalIgnoreCase)) files.Add(f);
            }
            catch { return outList; }

            files.Sort(delegate (FileInfo x, FileInfo y) { return y.LastWriteTime.CompareTo(x.LastWriteTime); });
            foreach (var f in files) outList.Add(f.FullName);
            return outList;
        }
    }
}
