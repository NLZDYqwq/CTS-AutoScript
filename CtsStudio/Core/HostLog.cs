using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CtsStudio.Core
{
    /// <summary>
    /// 宿主日志：内存环形缓冲 + 落盘文件。
    ///
    /// 前端「日志」页显示的既有宿主自己的日志，也有代理日志，
    /// 所以这里既是记录器也是「给前端的日志流」的来源。
    /// </summary>
    public static class HostLog
    {
        /// <summary>内存里最多保留多少条（超出丢最旧的）。</summary>
        private const int MaxEntries = 2000;

        private static readonly object Sync = new object();
        private static readonly List<string> Entries = new List<string>();

        /// <summary>最新一条日志的序号，供前端增量拉取时判重。</summary>
        private static long _seq;

        /// <summary>有条新日志时触发（后台线程也会触发，订阅方需切回 UI 线程）。</summary>
        public static event Action<string> EntryAdded;

        public static string LogFilePath
        {
            get { return Path.Combine(AppSettings.LogDir, "ctsstudio.log"); }
        }

        public static void Info(string message)
        {
            Write("INFO", message);
        }

        public static void Warn(string message)
        {
            Write("WARN", message);
        }

        public static void Error(string message, Exception ex = null)
        {
            if (ex != null)
            {
                message = message + " | " + ex.GetType().Name + ": " + ex.Message;
            }
            Write("ERROR", message);
        }

        /// <summary>
        /// 详细日志：只在「详细」档下显示。用于每秒几十条的高频噪音
        /// （代理指令、界面加载过程等），普通档里看不到，免得淹没真正有用的行。
        /// </summary>
        public static void Detail(string message)
        {
            Write("INFO", message, true);
        }

        public static void Detail(string message, Exception ex)
        {
            if (ex != null)
            {
                message = message + " | " + ex.GetType().Name + ": " + ex.Message;
            }
            Write("INFO", message, true);
        }

        /// <param name="detail">true 表示这条属于「详细」档，前端默认过滤掉；缺省为普通日志。</param>
        public static void Write(string level, string message, bool detail = false)
        {
            string time = DateTime.Now.ToString("HH:mm:ss");
            string line = time + " [" + level + "] " + (message ?? "");

            string json = null;
            Action<string> handler = EntryAdded;

            lock (Sync)
            {
                _seq++;
                Entries.Add(line);
                if (Entries.Count > MaxEntries)
                {
                    Entries.RemoveRange(0, Entries.Count - MaxEntries);
                }
                json = "{\"type\":\"log\",\"level\":" + Quote(level ?? "INFO") +
                       ",\"message\":" + Quote(message ?? "") +
                       ",\"time\":" + Quote(time) +
                       ",\"detail\":" + (detail ? "true" : "false") + "}";
            }

            AppendFile(line);

            if (handler != null)
            {
                try
                {
                    handler(json);
                }
                catch
                {
                    // 订阅方异常不影响日志本身
                }
            }
        }

        /// <summary>取全部内存日志（每条形如 "HH:mm:ss [LEVEL] message"）。</summary>
        public static List<string> Snapshot()
        {
            lock (Sync)
            {
                return new List<string>(Entries);
            }
        }

        /// <summary>清空内存日志（文件保留，便于事后排查）。</summary>
        public static void Clear()
        {
            lock (Sync)
            {
                Entries.Clear();
            }
        }

        /// <summary>
        /// 打开日志所在目录。目录不存在就先建出来，
        /// 免得资源管理器弹一个「找不到」的框。
        /// </summary>
        public static void OpenLogFolder()
        {
            try
            {
                Directory.CreateDirectory(AppSettings.LogDir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = AppSettings.LogDir,
                    UseShellExecute = true
                });
            }
            catch (Exception e)
            {
                Error("打开日志目录失败", e);
            }
        }

        private static void AppendFile(string line)
        {
            try
            {
                Directory.CreateDirectory(AppSettings.LogDir);
                // 简单的体积保护：超过 2MB 就滚一次（只留一代）
                var fi = new FileInfo(LogFilePath);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                {
                    string bak = LogFilePath + ".1";
                    try
                    {
                        if (File.Exists(bak))
                        {
                            File.Delete(bak);
                        }
                        File.Move(LogFilePath, bak);
                    }
                    catch
                    {
                        // 滚不动就算了，继续追加
                    }
                }
                File.AppendAllText(LogFilePath, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch
            {
                // 落盘失败不能影响功能：日志只是辅助
            }
        }

        private static string Quote(string s)
        {
            return JsonSerializer.Serialize(s ?? "");
        }
    }
}
