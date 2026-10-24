using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BepInEx.Logging;

namespace CtsAgent
{
    /// <summary>
    /// 插件日志桥：把本插件的 BepInEx 日志顺手存一份到环形缓冲，
    /// 由宿主每秒用 agentLog 命令拉走，显示在「日志」页的普通 / 详细两档里。
    ///
    /// 只收本插件自己的日志源（构造时传入的 ManualLogSource），
    /// 游戏本体与其它插件的日志一概不碰——那些量大且与用户无关。
    /// </summary>
    public sealed class PluginLog : ILogListener
    {
        /// <summary>缓冲上限：够宿主断线几分钟后补看，又不至于吃内存。</summary>
        private const int Capacity = 800;

        /// <summary>单次最多回传多少条，避免一条响应过长。</summary>
        private const int MaxPerDrain = 200;

        /// <summary>插件日志统一前缀，桥接时剥掉，前端已经是「日志页」语境。</summary>
        private const string Prefix = "[CTS Agent] ";

        /// <summary>
        /// 命中这些片段的算「详细」日志：诊断输出、同步明细、测试命令回显。
        /// 普通档只留结果与错误，否则每次购买都被几十行漏斗统计淹没。
        /// </summary>
        private static readonly string[] DetailMarkers =
        {
            "诊断",
            "未出手：",
            "排序前 6 项",
            "逐项配置已同步：",
            "逐项配置已更新（",
            "【测试】",
            "仿真采样已覆盖",
            "进化列表：",
            "等游戏提示",      // 建议模式的周期性心跳，不是结果
            "暂时买不起",      // 现实升级的周期性心跳
        };

        private struct Entry
        {
            public string Time;
            public string Level;
            public string Message;
            public bool Detail;
        }

        private readonly object _sync = new object();
        private readonly Queue<Entry> _queue = new Queue<Entry>();
        private readonly ManualLogSource _source;

        public PluginLog(ManualLogSource source)
        {
            _source = source;
        }

        public void LogEvent(object sender, LogEventArgs eventArgs)
        {
            if (eventArgs == null || _source == null)
            {
                return;
            }
            // 只认本插件的源；sender 在某些 BepInEx 版本里是包装对象，故两个都看
            if (!ReferenceEquals(eventArgs.Source, _source) && !ReferenceEquals(sender, _source))
            {
                return;
            }

            string text = eventArgs.Data == null ? "" : eventArgs.Data.ToString();
            if (string.IsNullOrEmpty(text))
            {
                return;
            }
            if (text.StartsWith(Prefix, StringComparison.Ordinal))
            {
                text = text.Substring(Prefix.Length);
            }

            var entry = new Entry
            {
                Time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Level = LevelName(eventArgs.Level),
                Message = text,
                Detail = IsDetail(text)
            };

            lock (_sync)
            {
                _queue.Enqueue(entry);
                while (_queue.Count > Capacity)
                {
                    _queue.Dequeue();
                }
            }
        }

        /// <summary>取走自上次拉取以来的新日志，拼成一行 JSON 数组（无新日志返回空串）。</summary>
        public string Drain()
        {
            List<Entry> batch;
            lock (_sync)
            {
                if (_queue.Count == 0)
                {
                    return "";
                }
                int take = Math.Min(_queue.Count, MaxPerDrain);
                batch = new List<Entry>(take);
                for (int i = 0; i < take; i++)
                {
                    batch.Add(_queue.Dequeue());
                }
            }

            var sb = new StringBuilder(batch.Count * 96);
            sb.Append('[');
            for (int i = 0; i < batch.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }
                sb.Append("{\"t\":").Append(MiniJson.Quote(batch[i].Time));
                sb.Append(",\"l\":").Append(MiniJson.Quote(batch[i].Level));
                sb.Append(",\"d\":").Append(batch[i].Detail ? "true" : "false");
                sb.Append(",\"m\":").Append(MiniJson.Quote(batch[i].Message));
                sb.Append('}');
            }
            sb.Append(']');
            return sb.ToString();
        }

        /// <summary>丢弃积压（宿主长时间未连接时，重新连上不必补播陈年日志）。</summary>
        public void Clear()
        {
            lock (_sync)
            {
                _queue.Clear();
            }
        }

        private static string LevelName(LogLevel level)
        {
            if (level == LogLevel.Error || level == LogLevel.Fatal)
            {
                return "ERROR";
            }
            if (level == LogLevel.Warning)
            {
                return "WARN";
            }
            return "INFO";
        }

        private static bool IsDetail(string text)
        {
            for (int i = 0; i < DetailMarkers.Length; i++)
            {
                if (text.IndexOf(DetailMarkers[i], StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        public void Dispose()
        {
        }
    }
}
