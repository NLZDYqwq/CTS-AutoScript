using System;
using System.Globalization;
using System.Reflection;

namespace CtsAgent
{
    /// <summary>
    /// 插件内共用的反射工具。
    ///
    /// 背景：AutoBuy 与 AutoReboot 原先各留一份 private 实现（AutoReboot.Util.cs 的注释
    /// 直接承认「AutoBuy 的助手是 private，这里各留一份」）。两份实现一旦分叉，
    /// 反射读值就会在运行时静默失败（拿到 null → 判定为未解锁/未拥有），编译期发现不了。
    /// 这里收敛成唯一实现；两个类保留同名 private 转发，调用点不动。
    /// </summary>
    internal static class Reflect
    {
        private const BindingFlags All =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static;

        /// <summary>按类型全名在已加载程序集里查找 Type（找不到返回 null）。</summary>
        internal static Type TypeOf(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(name, false);
                if (t != null) return t;
            }
            return null;
        }

        /// <summary>读成员（字段优先、其次属性）；读不到或异常返回 null。</summary>
        internal static object ReadMember(Type t, object owner, string name)
        {
            try
            {
                var f = t.GetField(name, All);
                if (f != null) return f.GetValue(f.IsStatic ? null : owner);
                var p = t.GetProperty(name, All);
                if (p != null) return p.GetValue(owner, null);
            }
            catch { }
            return null;
        }

        /// <summary>读数值成员（字段或属性都试）；读不到返回 0。</summary>
        internal static double ReadNumber(Type t, object owner, string name)
        {
            try
            {
                object v = ReadMember(t, owner, name);
                if (v == null) return 0;
                return Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            catch { return 0; }
        }

        /// <summary>读字符串字段（找不到或异常返回空串）。</summary>
        internal static string ReadStringField(Type t, object item, string field)
        {
            try
            {
                var f = t.GetField(field, All);
                return f?.GetValue(item) as string ?? "";
            }
            catch { return ""; }
        }

        /// <summary>读枚举字段名（找不到或异常返回空串）。</summary>
        internal static string ReadEnumName(Type t, object item, string field)
        {
            try
            {
                var f = t.GetField(field, All);
                return f?.GetValue(item)?.ToString() ?? "";
            }
            catch { return ""; }
        }
    }
}
