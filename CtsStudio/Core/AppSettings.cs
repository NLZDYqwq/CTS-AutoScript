using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CtsStudio.Core
{
    /// <summary>
    /// 宿主侧持久化设置（与前端 localStorage 里那份互相独立）。
    /// 前端的 settings 只影响界面，宿主这份决定「没带路径时去哪里找存档」。
    /// 存放位置：%AppData%\CtsStudio\settings.json
    /// </summary>
    public sealed class AppSettings
    {
        /// <summary>存档目录。空串表示尚未设置，回落到游戏默认目录。</summary>
        public string SaveDir { get; set; } = "";

        /// <summary>最近一次加载的存档路径（供下次启动自动载入）。</summary>
        public string LastSavePath { get; set; } = "";

        /// <summary>主题偏好（light/dark/system），由前端告知，宿主只负责记住窗口底色。</summary>
        public string Theme { get; set; } = "system";

        /// <summary>
        /// 手动指定的游戏根目录。空串表示交给 Steam 库清单自动定位；
        /// 自动定位失败时用户可在 settings.json 里直接填这个字段。
        /// </summary>
        public string GameDir { get; set; } = "";

        /// <summary>
        /// 检查更新用的 GitHub 仓库，形如 "owner/repo"。
        /// 空串 = 未配置，前端点「检查更新」时不会发任何请求。
        /// </summary>
        public string UpdateRepo { get; set; } = "";

        // ---- 窗口几何：记住用户拖拽/缩放后的尺寸，下次原样打开 ----
        // 说明：这些都是「设备无关单位」（WPF 的 DIP），与 DPI 无关，可直接赋给 Window。
        // 值为 0 或非法时回落到 XAML 里的默认尺寸，因此不需要额外的「是否已保存」标记。

        /// <summary>上次关闭时的窗口宽度（DIP）。</summary>
        public double WindowWidth { get; set; }

        /// <summary>上次关闭时的窗口高度（DIP）。</summary>
        public double WindowHeight { get; set; }

        /// <summary>上次关闭时的窗口左上角 X（DIP，屏幕坐标）。</summary>
        public double WindowLeft { get; set; }

        /// <summary>上次关闭时的窗口左上角 Y（DIP，屏幕坐标）。</summary>
        public double WindowTop { get; set; }

        /// <summary>上次关闭时是否最大化。</summary>
        public bool WindowMaximized { get; set; }

        private static string _configDir;

        /// <summary>
        /// 数据目录（设置/日志/WebView2 用户数据都在这下面）。
        ///
        /// 默认 %AppData%\CtsStudio，但**必须容错**：某些安全软件会按「程序所在目录」
        /// 给进程加写限制，导致从特定路径启动的程序写不了 %AppData%（表现为
        /// UnauthorizedAccessException: Access to the path ... is denied）。
        /// 一旦默认位置不可写，就依次回落到 %LocalAppData% 与程序自身目录——
        /// 宁可数据换个地方存，也不能让整个程序起不来。
        /// </summary>
        public static string ConfigDir
        {
            get
            {
                if (_configDir == null)
                {
                    _configDir = ResolveConfigDir();
                }
                return _configDir;
            }
        }

        /// <summary>是否用上了回落目录（用于启动时提示用户）。</summary>
        public static bool UsingFallbackConfigDir
        {
            get
            {
                string def = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CtsStudio");
                return !string.Equals(ConfigDir, def, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static string ResolveConfigDir()
        {
            var candidates = new List<string>();

            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(roaming))
            {
                candidates.Add(Path.Combine(roaming, "CtsStudio"));
            }

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(local))
            {
                candidates.Add(Path.Combine(local, "CtsStudio"));
            }

            try
            {
                candidates.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".CtsStudioData"));
            }
            catch
            {
                // BaseDirectory 拿不到就跳过
            }

            foreach (string c in candidates)
            {
                if (IsWritableDir(c))
                {
                    return c;
                }
            }

            // 全都不可写：返回默认值，让各调用方自己兜异常
            return candidates.Count > 0 ? candidates[0] : Path.Combine(Path.GetTempPath(), "CtsStudio");
        }

        /// <summary>建得出来、写得进去，才算可用。</summary>
        private static bool IsWritableDir(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".write-probe");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static string ConfigPath
        {
            get { return Path.Combine(ConfigDir, "settings.json"); }
        }

        public static string LogDir
        {
            get { return Path.Combine(ConfigDir, "logs"); }
        }

        /// <summary>
        /// 读取设置。文件不存在或损坏时返回默认实例，绝不抛异常——
        /// 设置丢失不该让程序起不来。
        /// </summary>
        public static AppSettings Load()
        {
            try
            {
                string path = ConfigPath;
                if (!File.Exists(path))
                {
                    return new AppSettings();
                }
                string text = File.ReadAllText(path, Encoding.UTF8);
                var node = JsonNode.Parse(text) as JsonObject;
                if (node == null)
                {
                    return new AppSettings();
                }
                var s = new AppSettings();
                s.SaveDir = Str(node, "saveDir");
                s.LastSavePath = Str(node, "lastSavePath");
                s.Theme = Str(node, "theme", "system");
                s.GameDir = Str(node, "gameDir");
                s.UpdateRepo = Str(node, "updateRepo");
                s.WindowWidth = Num(node, "windowWidth");
                s.WindowHeight = Num(node, "windowHeight");
                s.WindowLeft = Num(node, "windowLeft");
                s.WindowTop = Num(node, "windowTop");
                s.WindowMaximized = Bool(node, "windowMaximized");
                return s;
            }
            catch
            {
                return new AppSettings();
            }
        }

        /// <summary>写回设置。写失败只写日志，不打断界面。</summary>
        public void Save()
        {
            try
            {
                Directory.CreateDirectory(ConfigDir);
                var node = new JsonObject
                {
                    ["saveDir"] = SaveDir ?? "",
                    ["lastSavePath"] = LastSavePath ?? "",
                    ["theme"] = Theme ?? "system",
                    ["gameDir"] = GameDir ?? "",
                    ["updateRepo"] = UpdateRepo ?? "",
                    ["windowWidth"] = WindowWidth,
                    ["windowHeight"] = WindowHeight,
                    ["windowLeft"] = WindowLeft,
                    ["windowTop"] = WindowTop,
                    ["windowMaximized"] = WindowMaximized
                };
                string json = node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(ConfigPath, json, new UTF8Encoding(false));
            }
            catch
            {
                // 忽略：设置写不进去不影响本次会话
            }
        }

        private static string Str(JsonObject o, string key, string fallback = "")
        {
            var n = o[key];
            if (n == null)
            {
                return fallback;
            }
            try
            {
                return n.GetValue<string>() ?? fallback;
            }
            catch
            {
                return fallback;
            }
        }

        /// <summary>读数字；缺失或非法返回 0（调用方按「未保存」处理）。</summary>
        private static double Num(JsonObject o, string key)
        {
            var n = o[key];
            if (n == null)
            {
                return 0;
            }
            try
            {
                return n.GetValue<double>();
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>读布尔；缺失或非法返回 false。</summary>
        private static bool Bool(JsonObject o, string key)
        {
            var n = o[key];
            if (n == null)
            {
                return false;
            }
            try
            {
                return n.GetValue<bool>();
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 当前应当使用的存档目录：
        /// 用户设置的优先；无效（不存在）则回落到游戏默认目录；都无效再回落到默认目录字面量。
        /// </summary>
        public string EffectiveSaveDir()
        {
            if (!string.IsNullOrWhiteSpace(SaveDir) && Directory.Exists(SaveDir))
            {
                return SaveDir;
            }
            string def = SaveModel.DefaultSaveDir();
            if (Directory.Exists(def))
            {
                return def;
            }
            return string.IsNullOrWhiteSpace(SaveDir) ? def : SaveDir;
        }
    }
}
