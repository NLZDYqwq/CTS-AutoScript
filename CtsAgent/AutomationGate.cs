using System;
using UnityEngine;

namespace CtsAgent
{
    /// <summary>
    /// 全局自动化闸门：游戏正在重启/转场时，任何模块都不许再对游戏下手。
    /// 真机 bug 的根因就在这里 —— 重启动画没结束时：
    ///   · 自动购买已经买上了，写到半初始化的 Calculator 上；
    ///   · 自动续 buff 无视上限直接把加速续过头。
    /// 判据用两条最可靠的信号：时间被暂停（timeScale=0，飞升动画期如此）、
    /// 以及「我们自己刚触发过重启」之后的一段时间窗。
    /// </summary>
    internal static class AutomationGate
    {
        private const float RebootGraceSeconds = 30f;   // 触发重启后的保护期

        private static float _lastRebootAt = -999f;

        /// <summary>
        /// 当前是否处于 Beyond（超越）模拟。由 Plugin 每帧同步。
        /// 真机对照实验：插件停用时 Beyond 里的罗吉特不会坏；插件启用就会坏，
        /// 所以在定位到具体触发动作之前，Beyond 里先整体停手（二分定位用）。
        /// </summary>
        public static bool SimIsBeyond;

        /// <summary>
        /// 重启代数：每次重启 +1。模块可据此判断「世界已经换了一个」，从而作废自己的缓存。
        /// </summary>
        public static int RebootGeneration { get; private set; }

        /// <summary>
        /// 重启后是否还在等「新宇宙真的开始」。
        /// 固定时间窗覆盖不了「停在开始模拟界面」的那种空窗，所以改为：重启后锁死，
        /// 直到 Plugin 观察到银行存款在变化（说明新宇宙已经跑起来了）才放行。
        /// </summary>
        public static bool AwaitingStart { get; private set; }

        public static void ConfirmStart()
        {
            AwaitingStart = false;
        }

        /// <summary>由 AutoReboot 在真正调用重启前打点。</summary>
        public static void MarkReboot()
        {
            try { _lastRebootAt = Time.realtimeSinceStartup; } catch { _lastRebootAt = 0f; }
            RebootGeneration++;
            AwaitingStart = true;
        }

        public static bool InRebootGrace
        {
            get
            {
                try { return Time.realtimeSinceStartup - _lastRebootAt < RebootGraceSeconds; }
                catch { return false; }
            }
        }

        /// <summary>当前是否必须暂停自动化；reason 供诊断输出。</summary>
        public static bool Blocked(out string reason)
        {
            reason = null;

            if (InRebootGrace) { reason = "重启保护期内"; return true; }
            if (AwaitingStart) { reason = "等待新宇宙开始"; return true; }
            try
            {
                // 飞升/转场期间游戏会把 timeScale 置 0，此时购买与续 buff 都属于「抢跑」
                if (Time.timeScale <= 0.0001f) { reason = "游戏暂停中（timeScale=0）"; return true; }
            }
            catch { }

            // 【模拟尚未开始】真机现象：重启后停在「开始模拟」界面时，自动购买仍在买，
            // 数值（熵比特/想法比特）照样上涨，把新宇宙的数据写坏。
            // 该界面由 StartUniverse 组件承载，它存在就说明本局还没开始，任何自动化都不许动。
            try
            {
                Type su = FindType("StartUniverse");
                if (su != null && FindAnyObject(su) != null)
                {
                    reason = "模拟尚未开始（开始模拟界面）";
                    return true;
                }
            }
            catch { }

            return false;
        }

        /// <summary>找一个已激活的场景对象；优先用新 API，旧版本 Unity 回退到 FindObjectOfType。</summary>
        private static object FindAnyObject(Type type)
        {
            try
            {
                var args = new[] { typeof(Type) };
                System.Reflection.MethodInfo m = typeof(UnityEngine.Object).GetMethod("FindAnyObjectByType", args);
                if (m != null) return m.Invoke(null, new object[] { type });
                m = typeof(UnityEngine.Object).GetMethod("FindObjectOfType", args);
                return m == null ? null : m.Invoke(null, new object[] { type });
            }
            catch { return null; }
        }

        private static Type FindType(string name)
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t = asm.GetType(name, false);
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }

        public static string Describe()
        {
            string reason;
            bool blocked = Blocked(out reason);
            float ago;
            try { ago = Time.realtimeSinceStartup - _lastRebootAt; } catch { ago = -1f; }
            return "闸门=" + (blocked ? "关闭" : "放行") +
                   (blocked ? "（" + reason + "）" : "") +
                   " · 距上次重启 " + (ago < 0 ? "?" : ago.ToString("0.0")) + " 秒";
        }
    }
}




