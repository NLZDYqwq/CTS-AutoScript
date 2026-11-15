using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

namespace CtsAgent
{
    /// <summary>
    /// 「当前模拟下每个点击目标用哪种货币、叫什么名字」的唯一口径。
    ///
    /// 游戏事实（反编译 Assembly-CSharp.dll 钉死，改动前请重新核对）：
    ///  1) 槽位 ↔ 货币类型由 TapEmptySpace.DoCurrencyHelper 决定，且**不随模拟变化**：
    ///     EVO→a、IDEA→b、SCI→e、DINO→f。
    ///  2) 但「目标 → 该发哪个点击器类型」在活动场景里要换位：游戏 ExecuteTriggerBackgroundTap
    ///     在 EventController.instance 非空时把 ClickerType.Sci 写成 cry.f、ClickerType.Dino 写成
    ///     cry.e（非活动场景才是 Sci→e、Dino→f）。第 3 币种（SCI）的槽位仍是 e，所以活动里
    ///     「点第 3 币」必须发 Dino、「点第 4 币」必须发 Sci —— 见 ClickerNameForTarget。
    ///  3) 槽位 ↔ 货币名随模拟变化（Calculator.UpdateStat）：
    ///     main   a=stat_entropy(熵)  b=stat_idea(想法)
    ///     dino   e=stat_science(突变) f=stat_currency(化石)
    ///     beyond a=stat_stardust(星尘) b=stat_energy(能量) e=stat_dark_matter(暗物质)
    ///     event  a=stat_currency_event b=stat_currency_event_2（游戏只回填前两槽，
    ///            第 3/4 槽 e/f 留给活动自己的自动化，口径与 EventAutomationManager 的
    ///            四组买队列 cost.a / cost.b / cost.e / cost.f 一致）
    ///  4) 活动货币名 = LocalizationManager.GetTranslation(LTEData.currencyOneKey..FourKey)，
    ///     个数 = LTEData.currencyCount（游戏自己在 ItemInfo 里就是这么取名字的）。
    ///     但有些活动这四枚 key 全是空串（游戏 HUD 自己也只显示金额），此时不存在任何
    ///     「真名」可回退，只能由本类自造名字 → 活动币 1..4（见 FallbackEventBySlot）。
    ///
    /// 本类只做只读反射，所有入口都包在 try/catch 里：取不到就回落静态中文名，绝不抛异常。
    /// 仿真类型由 Plugin 每次采样后通过 <see cref="SetSimHint"/> 灌入（这样 debugSim 的
    /// 强制覆盖也能被跟随）；未灌入时自己反射 GameScene.Simulation。
    /// </summary>
    internal static class CurrencyTable
    {
        private const BindingFlags All =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        /// <summary>反射结果最多缓存这么久（毫秒），避免每个 tick 都重建表。</summary>
        private const int RebuildIntervalMs = 500;

        /// <summary>点击目标全集与顺序（界面顺序 / 轮转顺序 / 输出顺序）。</summary>
        private static readonly string[] TargetOrder = { "evo", "idea", "sci", "dino" };

        /// <summary>目标 → 槽位。恒定，见类型注释第 1 条。</summary>
        private static readonly Dictionary<string, string> SlotByTarget = new Dictionary<string, string>
        {
            { "evo", "a" }, { "idea", "b" }, { "sci", "e" }, { "dino", "f" }
        };

        /// <summary>静态中文回落名（翻译表，与旧 BankKeys 口径一致）。</summary>
        private static readonly Dictionary<string, string> FallbackByTarget = new Dictionary<string, string>
        {
            { "evo", "熵" }, { "idea", "想法" }, { "sci", "突变" }, { "dino", "化石" }
        };

        /// <summary>
        /// 活动货币的**自造名**：游戏不给名（currencyOneKey..FourKey 为空串）时用的兜底。
        /// 序号与槽位序一致（a→1、b→2、e→3、f→4），有真名时仍然用真名。
        /// </summary>
        private static readonly Dictionary<string, string> FallbackEventBySlot = new Dictionary<string, string>
        {
            { "a", "活动币 1" }, { "b", "活动币 2" }, { "e", "活动币 3" }, { "f", "活动币 4" }
        };

        // ==================== 点击器类型（活动场景对调） ====================

        /// <summary>
        /// 点击目标 → 游戏 <c>TapEmptySpace.ClickerType</c> 的名字（Evolution / Idea / Sci / Dino）。
        ///
        /// ★ 为什么不能按目标名发同名 ClickerType（2026-11-15 rock 活动实测 + 反编译钉死）：
        ///   游戏在活动场景（<c>EventController.instance != null</c>）里把 Sci / Dino 两种点击器的
        ///   **入账槽位对调**（out_TapEmptySpace.ExecuteTriggerBackgroundTap）：
        ///       非活动：ClickerType.Sci → cry.e（CalTapSciValue）、ClickerType.Dino → cry.f（CalTapDinoValue）
        ///       活动：  ClickerType.Sci → cry.f（CalTapDinoValue）、ClickerType.Dino → cry.e（CalTapSciValue）
        ///   而「活动第 3 币种」的槽位仍然是 cry.e（不是 f）：
        ///     · out_Calculator.MakeReadableCry 活动分支：cry.e → thirdCurrencyIcon、cry.f → fourthCurrencyIcon
        ///     · out_BankGroupUI.Update 活动分支：dinoUI ← bank.e、sciUI ← bank.f
        ///     · out_EventController.InitData：thirdBankIcon 绑在 bankGrid.dinoUI 上（即第 3 币图标在 dinoUI）
        ///     · out_EventAutomationManager：第 3 币的购买/生成器队列用 cost.e / baseCost.e / output.e
        ///   所以「点第 3 币」必须发 ClickerType.Dino、「点第 4 币」必须发 ClickerType.Sci。
        ///   旧实现按名字发同名类型，导致活动里第 3 币的点击白落到「活动里并不存在的 f 槽」——
        ///   真机表现就是 f 每秒涨 2e4~4e4 而 e 冻结，模型却把第 3 币的收入算在 e 上。
        /// </summary>
        internal static string ClickerNameForTarget(string target)
        {
            string t = NormalizeTarget(target);
            if (t.Length == 0)
            {
                return "";
            }
            switch (t)
            {
                case "evo": return "Evolution";
                case "idea": return "Idea";
            }
            bool swapped = SciDinoClickersSwapped();
            if (t == "sci")
            {
                return swapped ? "Dino" : "Sci";
            }
            return swapped ? "Sci" : "Dino";
        }

        /// <summary>
        /// 当前场景是否触发「Sci / Dino 点击器对调」。
        /// 判定条件与游戏自己的 ExecuteTriggerBackgroundTap 分支完全相同：<c>EventController.instance</c>
        /// 是否非空（活动场景才为真）。反射拿不到时退回仿真类型判断（event）。
        /// 只读，不切场景、不改任何游戏状态。
        /// </summary>
        internal static bool SciDinoClickersSwapped()
        {
            try
            {
                Type t = FindType("EventController");
                if (t != null)
                {
                    object inst = null;
                    var f = t.GetField("instance", All);
                    if (f != null)
                    {
                        inst = f.GetValue(null);
                    }
                    else
                    {
                        var p = t.GetProperty("instance", All);
                        if (p != null)
                        {
                            inst = p.GetValue(null, null);
                        }
                    }
                    if (inst == null)
                    {
                        return false;
                    }
                    // Unity 对象的「已销毁」要按 UnityEngine.Object 的 == 重载判断：引用非空但 == null。
                    // 游戏自己的分支写的是 (bool)EventController.instance，语义与此一致。
                    if (inst is UnityEngine.Object uo)
                    {
                        return uo != null;
                    }
                    return true;
                }
            }
            catch
            {
                // 反射失败：用仿真类型兜底
            }
            return string.Equals(ResolveSim(), "event", StringComparison.Ordinal);
        }

        /// <summary>活动货币键名，下标与 <see cref="EventSlots"/> 一致。</summary>
        private static readonly string[] EventKeys =
            { "currencyOneKey", "currencyTwoKey", "currencyThreeKey", "currencyFourKey" };

        private static readonly string[] EventSlots = { "a", "b", "e", "f" };

        private static bool _built;
        private static int _builtTick;
        private static string _simHint = "";

        // ---- 重建结果（重建后只读）----
        private static string _sim = "";
        private static int _count;
        private static readonly Dictionary<string, string> _slotName = new Dictionary<string, string>();
        private static readonly HashSet<string> _applicable = new HashSet<string>();
        /// <summary>本轮重建里用了自造名（<see cref="FallbackEventBySlot"/>）的槽位。</summary>
        private static readonly HashSet<string> _fallbackSlots = new HashSet<string>();
        private static string _namesCsv = "";
        private static string _applicableCsv = "";

        // ---- 反射缓存 ----
        private static readonly Dictionary<string, Type> TypeCache = new Dictionary<string, Type>();
        private static MethodInfo _translationMethod;
        private static int _translationRetryTick;

        /// <summary>Plugin 每次采样到仿真类型后灌入（可为空串 = 交给本类自己反射）。</summary>
        internal static void SetSimHint(string sim)
        {
            string next = sim ?? "";
            if (next == _simHint)
            {
                return;
            }
            // 仿真切换立即作废缓存：否则换场景后的头几帧还会沿用上一个场景的货币名。
            _simHint = next;
            _built = false;
        }

        /// <summary>日志用的可读描述，如「事件（3 种货币）」。取不到货币数时只给名字。</summary>
        internal static string Describe(string sim)
        {
            string name = SimDisplayName(sim);
            int n = CountForSim(sim);
            return n > 0 ? name + "（" + n + " 种货币）" : name;
        }

        /// <summary>
        /// 目标 → (槽位, 当前模拟下该槽位的货币显示名是否可用)。
        /// 槽位恒定；名字取不到时回落静态中文名。目标非法、或该目标在当前模拟下
        /// 无货币（如恐龙模拟下的 evo/idea）时返回 false。
        /// 名字里不含空格/分号/引号/反斜杠/换行，可直接拼进 banks 串。
        /// </summary>
        internal static bool TryGet(string target, out string slot, out string name)
        {
            slot = "";
            name = "";
            string t = NormalizeTarget(target);
            if (t.Length == 0)
            {
                return false;
            }
            slot = SlotByTarget[t];
            EnsureFresh();
            // 适用集合为空 = 模拟未知/活动数据还没加载：不过滤（与旧 switch 的 default:true 一致）。
            if (_applicable.Count > 0 && !_applicable.Contains(t))
            {
                return false;
            }
            name = ForBanks(ResolveName(t));
            return true;
        }

        /// <summary>当前模拟的货币数量：main=2 / dino=2 / beyond=3 / event=活动数据 / 取不到=0。</summary>
        internal static int CurrentCount()
        {
            EnsureFresh();
            return _count;
        }

        /// <summary>当前模拟适用的目标键，逗号分隔（main=evo,idea / dino=sci,dino / beyond=evo,idea,sci / event=前 N 个）。</summary>
        internal static string ApplicableTargetsCsv()
        {
            EnsureFresh();
            return _applicableCsv;
        }

        /// <summary>
        /// 四个目标键**全都**出现：<c>evo=熵,idea=想法,sci=突变,dino=化石</c>。
        /// 每个键给的是「当前模拟下该目标所在槽位的货币名」，取不到回落静态中文名。
        /// </summary>
        internal static string NamesCsv()
        {
            EnsureFresh();
            return _namesCsv;
        }

        /// <summary>
        /// 该目标当前的货币名是不是**自造名**（游戏没给真名）。只可能是活动场景：
        /// LTEData.currencyOneKey..FourKey 为空串 → 活动币 1..4。目标非法、或该目标在当前
        /// 模拟下不适用（诊断里显示「—」）时返回 false。
        /// </summary>
        internal static bool IsFallback(string target)
        {
            string t = NormalizeTarget(target);
            if (t.Length == 0)
            {
                return false;
            }
            EnsureFresh();
            if (_applicable.Count > 0 && !_applicable.Contains(t))
            {
                return false;
            }
            return _fallbackSlots.Contains(SlotByTarget[t]);
        }

        /// <summary>
        /// 诊断行尾用的回落摘要：<c>2 个(evo,dino)</c> / <c>0 个</c>。
        /// 只读，顺序同 <see cref="TargetOrder"/>。
        /// </summary>
        internal static string DescribeFallback()
        {
            EnsureFresh();
            var parts = new List<string>(TargetOrder.Length);
            for (int i = 0; i < TargetOrder.Length; i++)
            {
                if (IsFallback(TargetOrder[i]))
                {
                    parts.Add(TargetOrder[i]);
                }
            }
            if (parts.Count == 0)
            {
                return "0 个";
            }
            return parts.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " 个(" + string.Join(",", parts.ToArray()) + ")";
        }

        /// <summary>
        /// 目标是否适用于指定模拟。未知/invalid 一律 true（交给调用方不过滤）。
        /// 不读缓存：仿真由参数给定，避免与采样时机耦合。
        /// </summary>
        internal static bool AppliesFor(string target, string sim)
        {
            string s = (sim ?? "").Trim().ToLowerInvariant();
            string t = NormalizeTarget(target);
            if (t.Length == 0)
            {
                return true;
            }
            switch (s)
            {
                case "main":
                    return t == "evo" || t == "idea";
                case "dino":
                    return t == "sci" || t == "dino";
                case "beyond":
                    return t == "evo" || t == "idea" || t == "sci";
                case "event":
                    {
                        int n = EventCount();
                        if (n <= 0)
                        {
                            return true; // 活动数据还没到：不拦
                        }
                        for (int i = 0; i < n && i < TargetOrder.Length; i++)
                        {
                            if (TargetOrder[i] == t)
                            {
                                return true;
                            }
                        }
                        return false;
                    }
                default:
                    return true;
            }
        }
        /// <summary>某个目标在当前模拟下的显示名（拿不到就用静态中文名）；日志用。</summary>
        internal static string DisplayName(string target)
        {
            string t = NormalizeTarget(target);
            if (t.Length == 0)
            {
                return "";
            }
            EnsureFresh();
            return ResolveName(t);
        }

        // ==================== 重建 ====================

        private static void EnsureFresh()
        {
            int now = Environment.TickCount;
            if (_built)
            {
                int delta = unchecked(now - _builtTick);
                // delta < 0：TickCount 回绕，当作已过期。
                if (delta >= 0 && delta < RebuildIntervalMs)
                {
                    return;
                }
            }
            _built = true;
            _builtTick = now;
            try
            {
                Rebuild();
            }
            catch
            {
                // 反射失败：保留上一次的表（首次失败则留空表，各处自然回落）。
            }
        }

        private static void Rebuild()
        {
            string sim = ResolveSim();
            _sim = sim;
            _slotName.Clear();
            _applicable.Clear();
            _fallbackSlots.Clear();

            int count;
            switch (sim)
            {
                case "main":
                    _slotName["a"] = "熵";
                    _slotName["b"] = "想法";
                    _applicable.Add("evo");
                    _applicable.Add("idea");
                    count = 2;
                    break;
                case "dino":
                    _slotName["e"] = "突变";
                    _slotName["f"] = "化石";
                    _applicable.Add("sci");
                    _applicable.Add("dino");
                    count = 2;
                    break;
                case "beyond":
                    _slotName["a"] = "星尘";
                    _slotName["b"] = "能量";
                    _slotName["e"] = "暗物质";
                    _applicable.Add("evo");
                    _applicable.Add("idea");
                    _applicable.Add("sci");
                    count = 3;
                    break;
                case "event":
                    count = FillEventNames();
                    for (int i = 0; i < count && i < TargetOrder.Length; i++)
                    {
                        _applicable.Add(TargetOrder[i]);
                    }
                    break;
                default:
                    // 未知 / invalid：名字全走静态回落，适用集合留空（= 不过滤）。
                    count = 0;
                    break;
            }
            _count = count;

            var parts = new List<string>(TargetOrder.Length);
            for (int i = 0; i < TargetOrder.Length; i++)
            {
                if (_applicable.Contains(TargetOrder[i]))
                {
                    parts.Add(TargetOrder[i]);
                }
            }
            _applicableCsv = string.Join(",", parts.ToArray());
            _namesCsv = BuildNamesCsv();
        }

        /// <summary>读活动数据填活动货币名，返回夹在 1..4 的货币数；活动数据取不到返回 0。</summary>
        private static int FillEventNames()
        {
            object data = ReadLoadedData();
            if (data == null)
            {
                return 0;
            }
            int n = ReadInt(data, "currencyCount");
            if (n < 1) n = 1;
            if (n > 4) n = 4;
            for (int i = 0; i < n; i++)
            {
                string key = ReadText(data, EventKeys[i]);
                string name = Translate(key);
                if (name.Length == 0)
                {
                    // 游戏没给名：自造名，并记下槽位供诊断标注「回落」。
                    name = FallbackEventBySlot[EventSlots[i]];
                    _fallbackSlots.Add(EventSlots[i]);
                }
                _slotName[EventSlots[i]] = name;
            }
            return n;
        }

        private static string BuildNamesCsv()
        {
            var sb = new StringBuilder(64);
            for (int i = 0; i < TargetOrder.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }
                sb.Append(TargetOrder[i]).Append('=').Append(CleanName(ResolveName(TargetOrder[i])));
            }
            return sb.ToString();
        }

        /// <summary>当前模拟下该目标的货币名；查不到用静态中文名（永不返回 null）。</summary>
        private static string ResolveName(string target)
        {
            string raw;
            if (!_slotName.TryGetValue(SlotByTarget[target], out raw) || string.IsNullOrEmpty(raw))
            {
                raw = FallbackByTarget[target];
            }
            return CleanName(raw);
        }

        /// <summary>去掉会破坏 "名=值,名=值" 与 "名称 量级" 两种格式的字符（替换成空格后折叠）。</summary>
        private static string CleanName(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return "";
            }
            var sb = new StringBuilder(raw.Length);
            bool lastSpace = false;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == ',' || c == '=' || c == ';' || c == '"' || c == '\\' ||
                    c == '\r' || c == '\n' || c == '\t')
                {
                    c = ' ';
                }
                if (c == ' ')
                {
                    if (lastSpace || sb.Length == 0)
                    {
                        continue;
                    }
                    lastSpace = true;
                }
                else
                {
                    lastSpace = false;
                }
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        /// <summary>banks 串里名字不许带空格（前端按最后一个空格拆名字与量级），故整段去掉。</summary>
        private static string ForBanks(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return "";
            }
            if (name.IndexOf(' ') < 0)
            {
                return name;
            }
            var sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                if (name[i] != ' ')
                {
                    sb.Append(name[i]);
                }
            }
            return sb.ToString();
        }

        private static string NormalizeTarget(string target)
        {
            string t = (target ?? "").Trim().ToLowerInvariant();
            return SlotByTarget.ContainsKey(t) ? t : "";
        }

        private static string SimDisplayName(string sim)
        {
            switch ((sim ?? "").Trim().ToLowerInvariant())
            {
                case "main": return "主进化";
                case "dino": return "恐龙";
                case "beyond": return "超越";
                case "event": return "事件";
                default: return "未知";
            }
        }

        private static int CountForSim(string sim)
        {
            switch ((sim ?? "").Trim().ToLowerInvariant())
            {
                case "main": return 2;
                case "dino": return 2;
                case "beyond": return 3;
                case "event": return EventCount();
                default: return 0;
            }
        }

        private static int EventCount()
        {
            object data = ReadLoadedData();
            if (data == null)
            {
                return 0;
            }
            int n = ReadInt(data, "currencyCount");
            if (n < 1) return 1;
            if (n > 4) return 4;
            return n;
        }

        // ==================== 反射 ====================

        private static string ResolveSim()
        {
            if (!string.IsNullOrEmpty(_simHint))
            {
                return _simHint.Trim().ToLowerInvariant();
            }
            return ReadSimFromGame();
        }

        /// <summary>GameScene.Simulation：Invalid=0/Main=1/Dinosaurs=2/Beyond=3/Event=4。</summary>
        private static string ReadSimFromGame()
        {
            try
            {
                Type t = FindType("GameScene");
                if (t == null)
                {
                    return "";
                }
                object v = null;
                var p = t.GetProperty("Simulation", All);
                if (p != null)
                {
                    v = p.GetValue(null, null);
                }
                else
                {
                    var f = t.GetField("<Simulation>k__BackingField", All);
                    if (f != null)
                    {
                        v = f.GetValue(null);
                    }
                }
                if (v == null)
                {
                    return "";
                }
                switch (Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture))
                {
                    case 1: return "main";
                    case 2: return "dino";
                    case 3: return "beyond";
                    case 4: return "event";
                    case 0: return "invalid";
                    default: return "";
                }
            }
            catch
            {
                return "";
            }
        }

        /// <summary>Singleton&lt;LteServer&gt;.instance.loadedData（LTEData）；非活动场景为 null。</summary>
        private static object ReadLoadedData()
        {
            try
            {
                object server = LteServerInstance();
                if (server == null)
                {
                    return null;
                }
                return ReadMember(server.GetType(), server, "loadedData");
            }
            catch
            {
                return null;
            }
        }

        private static object LteServerInstance()
        {
            // 每次都读 Singleton<LteServer>.instance（而不是缓存引用）：换活动场景时游戏会换掉这个实例，
            // 缓存住旧实例会让货币名永远停在上一场活动。FindType 已有缓存，单次开销很小。
            return GetSingletonInstance("LteServer");
        }

        /// <summary>LocalizationManager.GetTranslation(key)：取不到/为空/与 key 相同都算失败，返回空串。</summary>
        private static string Translate(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return "";
            }
            try
            {
                MethodInfo m = TranslationMethod();
                if (m == null)
                {
                    return "";
                }
                ParameterInfo[] ps = m.GetParameters();
                var args = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    if (i == 0)
                    {
                        args[i] = key;
                    }
                    else if (ps[i].HasDefaultValue)
                    {
                        args[i] = ps[i].DefaultValue;
                    }
                    else
                    {
                        args[i] = ps[i].ParameterType.IsValueType
                            ? Activator.CreateInstance(ps[i].ParameterType) : null;
                    }
                }
                string text = m.Invoke(null, args) as string;
                if (string.IsNullOrEmpty(text) || string.Equals(text, key, StringComparison.Ordinal))
                {
                    return "";
                }
                return text;
            }
            catch
            {
                return "";
            }
        }

        /// <summary>维护者诊断用：把本地化 key 翻成当前语言文本（空串 = 未命中）。</summary>
        internal static string TranslateKeyForDiagnostics(string key) { return Translate(key); }

        /// <summary>翻译方法最多每隔这么久重找一次（I2.Loc 可能比插件晚加载，不能一次失败就永久放弃）。</summary>
        private const int TranslationRetryMs = 5000;

        private static MethodInfo TranslationMethod()
        {
            if (_translationMethod != null)
            {
                return _translationMethod;
            }
            int now = Environment.TickCount;
            if (_translationRetryTick != 0 && unchecked(now - _translationRetryTick) < TranslationRetryMs)
            {
                return null; // 还不到重试时间：本轮直接回落静态名
            }
            _translationRetryTick = now;
            try
            {
                Type t = FindType("I2.Loc.LocalizationManager");
                if (t == null)
                {
                    // 负缓存会让「后加载」的程序集永远找不到，先清掉再按短名试一次。
                    TypeCache.Remove("I2.Loc.LocalizationManager");
                    t = FindType("LocalizationManager");
                }
                if (t == null)
                {
                    return null;
                }
                foreach (var m in t.GetMethods(All))
                {
                    if (m.Name != "GetTranslation" || m.ReturnType != typeof(string))
                    {
                        continue;
                    }
                    var ps = m.GetParameters();
                    if (ps.Length == 0 || ps[0].ParameterType != typeof(string))
                    {
                        continue;
                    }
                    // 取参数最多的那个（带全部可选参数的正式重载）。
                    if (_translationMethod == null ||
                        ps.Length > _translationMethod.GetParameters().Length)
                    {
                        _translationMethod = m;
                    }
                }
            }
            catch
            {
                _translationMethod = null;
            }
            if (_translationMethod == null)
            {
                TypeCache.Remove("LocalizationManager");
            }
            return _translationMethod;
        }

        private static Type FindType(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }
            Type cached;
            if (TypeCache.TryGetValue(name, out cached))
            {
                return cached;
            }
            Type found = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    found = asm.GetType(name, false);
                }
                catch
                {
                    // 个别程序集反射会抛异常，忽略
                }
                if (found != null)
                {
                    break;
                }
            }
            // 兜底：按短名扫一遍（I2.Loc.LocalizationManager 这类带命名空间的类型）
            if (found == null && name.IndexOf('.') < 0)
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        foreach (var t in asm.GetTypes())
                        {
                            if (t.Name == name)
                            {
                                found = t;
                                break;
                            }
                        }
                    }
                    catch
                    {
                        // 忽略
                    }
                    if (found != null)
                    {
                        break;
                    }
                }
            }
            TypeCache[name] = found;
            return found;
        }

        /// <summary>沿继承链查找单例的 instance 静态成员（Singleton&lt;T&gt; 把它放在基类上）。</summary>
        private static object GetSingletonInstance(string typeName)
        {
            try
            {
                Type t = FindType(typeName);
                if (t == null)
                {
                    return null;
                }
                Type cur = t;
                while (cur != null && cur != typeof(object))
                {
                    try
                    {
                        var p = cur.GetProperty("instance", All | BindingFlags.DeclaredOnly);
                        if (p != null)
                        {
                            return p.GetValue(null, null);
                        }
                        var f = cur.GetField("instance", All | BindingFlags.DeclaredOnly);
                        if (f != null)
                        {
                            return f.GetValue(null);
                        }
                    }
                    catch
                    {
                        // 忽略并继续向上
                    }
                    cur = cur.BaseType;
                }
            }
            catch
            {
                return null;
            }
            return null;
        }

        private static object ReadMember(Type t, object owner, string name)
        {
            try
            {
                var f = t.GetField(name, All);
                if (f != null)
                {
                    return f.GetValue(owner);
                }
                var p = t.GetProperty(name, All);
                if (p != null)
                {
                    return p.GetValue(owner, null);
                }
            }
            catch
            {
                // 忽略
            }
            return null;
        }

        private static int ReadInt(object owner, string name)
        {
            try
            {
                object v = ReadMember(owner.GetType(), owner, name);
                if (v == null)
                {
                    return 0;
                }
                return Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                return 0;
            }
        }

        private static string ReadText(object owner, string name)
        {
            try
            {
                object v = ReadMember(owner.GetType(), owner, name);
                return v as string ?? "";
            }
            catch
            {
                return "";
            }
        }
    }
}
