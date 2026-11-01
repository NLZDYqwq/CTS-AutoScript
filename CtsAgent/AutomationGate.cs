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
        private const float RebootGraceSeconds = 15f;   // 触发重启后的保护期

        private static float _lastRebootAt = -999f;

        /// <summary>由 AutoReboot 在真正调用重启前打点。</summary>
        public static void MarkReboot()
        {
            try { _lastRebootAt = Time.realtimeSinceStartup; } catch { _lastRebootAt = 0f; }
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
            try
            {
                // 飞升/转场期间游戏会把 timeScale 置 0，此时购买与续 buff 都属于「抢跑」
                if (Time.timeScale <= 0.0001f) { reason = "游戏暂停中（timeScale=0）"; return true; }
            }
            catch { }
            return false;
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
