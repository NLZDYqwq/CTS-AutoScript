using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CtsStudio.Core
{
    /// <summary>一条待发送到游戏内代理的命令。</summary>
    public sealed class AgentRequest
    {
        public string Cmd;
        public string Value;
        public readonly TaskCompletionSource<bool> Done =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>代理返回的原始 JSON 行；失败时为 null。</summary>
        public string Response;
        /// <summary>失败原因（连接断开 / 超时 / 代理报错）。</summary>
        public string Error;
    }

    /// <summary>
    /// 游戏内代理的命名管道客户端（宿主侧）。
    ///
    /// 协议（与 CtsAgent 的 AgentServer 对称）：
    ///   请求一行 JSON：{"cmd":"start","value":"..."}
    ///   响应一行 JSON：{"ok":true,"connected":...,"running":...,"rate":...,...}
    ///
    /// 线程模型：
    ///   - 单独一条后台线程负责「连接 → 循环取请求 → 写一行 → 读一行 → 回填」。
    ///     读写同线程，天然串行，不用加锁；管道本身也是请求-响应式的。
    ///   - 调用方（UI / 定时器线程）通过 <see cref="SendAsync"/> 入队，不阻塞界面。
    ///   - 断线后自动重连（退避），游戏没开也不影响桌面程序使用存档功能。
    /// </summary>
    public sealed class AgentClient : IDisposable
    {
        /// <summary>管道名，必须与 CtsAgent.AgentServer.DefaultPipeName 一致。</summary>
        public const string DefaultPipeName = "CtsStudio.Agent";

        /// <summary>单条命令等待响应的上限。代理侧主线程超时是 3 秒，这里留足余量。</summary>
        private const int RequestTimeoutMs = 5000;

        /// <summary>断线后的重连间隔。</summary>
        private const int ReconnectDelayMs = 1200;

        private readonly BlockingCollection<AgentRequest> _queue = new BlockingCollection<AgentRequest>();
        private readonly object _stateLock = new object();

        private Thread _thread;
        private volatile bool _stop;
        private volatile bool _connected;

        /// <summary>连接状态变化（true=已连上游戏内代理）。后台线程触发，订阅方需自行切回 UI 线程。</summary>
        public event Action<bool> ConnectionChanged;

        /// <summary>收到一条代理响应（原始 JSON 文本）。后台线程触发。</summary>
        public event Action<string> ResponseReceived;

        /// <summary>连接被断开（含对方关闭）。后台线程触发。</summary>
        public event Action<string> Disconnected;

        public bool Connected
        {
            get { return _connected; }
        }

        /// <summary>启动后台线程（可重复调用，已启动时忽略）。</summary>
        public void Start()
        {
            if (_thread != null)
            {
                return;
            }
            _stop = false;
            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "CtsStudio.AgentClient"
            };
            _thread.Start();
        }

        /// <summary>
        /// 异步发送一条命令。返回的 Task 在收到响应（或失败）后完成，
        /// 结果为代理返回的 JSON 文本；失败时 Result 为 null 且 Error 有值。
        /// </summary>
        public Task<AgentRequest> SendAsync(string cmd, string value = null)
        {
            var req = new AgentRequest { Cmd = cmd, Value = value };
            if (_stop)
            {
                req.Error = "客户端已停止";
                req.Done.TrySetResult(false);
                return Task.FromResult(req);
            }
            try
            {
                _queue.Add(req);
            }
            catch (Exception e)
            {
                req.Error = e.GetType().Name + ": " + e.Message;
                req.Done.TrySetResult(false);
                return Task.FromResult(req);
            }
            // 把「等待完成」包装成一个返回 AgentRequest 的 Task，便于调用方 await 后读 Response / Error
            return req.Done.Task.ContinueWith(_ => req, TaskScheduler.Default);
        }

        /// <summary>同步发送（供定时器线程用，带超时，绝不无限阻塞）。</summary>
        public AgentRequest Send(string cmd, string value, int timeoutMs = RequestTimeoutMs)
        {
            var req = new AgentRequest { Cmd = cmd, Value = value };
            if (_stop || !_connected)
            {
                req.Error = _stop ? "客户端已停止" : "未连接游戏";
                return req;
            }
            try
            {
                _queue.Add(req);
            }
            catch (Exception e)
            {
                req.Error = e.GetType().Name + ": " + e.Message;
                return req;
            }
            if (!req.Done.Task.Wait(timeoutMs))
            {
                req.Error = "等待代理响应超时";
            }
            return req;
        }

        public void Dispose()
        {
            if (_stop)
            {
                return;
            }
            _stop = true;
            try
            {
                _queue.CompleteAdding();
            }
            catch
            {
                // 忽略
            }
            // 唤醒可能阻塞在取队列上的线程
            try
            {
                _queue.Add(new AgentRequest { Cmd = "__quit__", Error = "客户端停止" });
            }
            catch
            {
                // 已 CompleteAdding，忽略
            }
            try
            {
                var t = _thread;
                if (t != null && t.IsAlive)
                {
                    t.Join(800);
                }
            }
            catch
            {
                // 忽略
            }
            _thread = null;
        }

        // ================= 后台线程 =================

        private void Loop()
        {
            while (!_stop)
            {
                NamedPipeClientStream pipe = null;
                try
                {
                    pipe = new NamedPipeClientStream(".", DefaultPipeName, PipeDirection.InOut, PipeOptions.None);

                    // 连不上（游戏没开）时只等 500ms，然后回去重试，避免线程被长时间占住
                    pipe.Connect(500);
                    if (!pipe.IsConnected)
                    {
                        pipe.Dispose();
                        Thread.Sleep(ReconnectDelayMs);
                        continue;
                    }

                    SetConnected(true);
                    ServeConnection(pipe);
                }
                catch (TimeoutException)
                {
                    // 游戏没运行 / 代理未加载：静默重试
                }
                catch (Exception e)
                {
                    if (!_stop)
                    {
                        Raise(Disconnected, e.GetType().Name + ": " + e.Message);
                    }
                }
                finally
                {
                    SetConnected(false);
                    try
                    {
                        if (pipe != null)
                        {
                            pipe.Dispose();
                        }
                    }
                    catch
                    {
                        // 忽略
                    }
                }

                if (!_stop)
                {
                    Thread.Sleep(ReconnectDelayMs);
                }
            }
        }

        /// <summary>连接已建立：串行处理队列里的请求。</summary>
        private void ServeConnection(NamedPipeClientStream pipe)
        {
            var encoding = new UTF8Encoding(false);
            using (var reader = new StreamReader(pipe, encoding, false, 1024, true))
            using (var writer = new StreamWriter(pipe, encoding, 1024, true))
            {
                writer.AutoFlush = true;

                while (!_stop)
                {
                    AgentRequest req;
                    try
                    {
                        // 阻塞等请求；超时后回去检查 _stop / 连接是否还在
                        if (!_queue.TryTake(out req, 500))
                        {
                            continue;
                        }
                    }
                    catch (Exception)
                    {
                        return;         // CompleteAdding 后取空，正常退出
                    }

                    if (req.Cmd == "__quit__")
                    {
                        return;
                    }

                    try
                    {
                        writer.Write(BuildRequest(req));
                        writer.Write('\n');
                        writer.Flush();
                    }
                    catch (Exception e)
                    {
                        req.Error = "写管道失败: " + e.Message;
                        req.Done.TrySetResult(false);
                        return;
                    }

                    string line;
                    try
                    {
                        line = reader.ReadLine();
                    }
                    catch (Exception e)
                    {
                        req.Error = "读管道失败: " + e.Message;
                        req.Done.TrySetResult(false);
                        return;
                    }

                    if (line == null)
                    {
                        req.Error = "代理关闭了连接";
                        req.Done.TrySetResult(false);
                        return;
                    }

                    req.Response = line;
                    req.Done.TrySetResult(true);
                    Raise(ResponseReceived, line);
                }
            }
        }

        /// <summary>拼一行请求 JSON。value 为空则不写该字段。</summary>
        private static string BuildRequest(AgentRequest req)
        {
            var sb = new StringBuilder(96);
            sb.Append("{\"cmd\":").Append(Quote(req.Cmd ?? ""));
            if (req.Value != null)
            {
                sb.Append(",\"value\":").Append(Quote(req.Value));
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static string Quote(string s)
        {
            if (s == null)
            {
                return "null";
            }
            var sb = new StringBuilder(s.Length + 8);
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private void SetConnected(bool value)
        {
            bool changed;
            lock (_stateLock)
            {
                changed = _connected != value;
                _connected = value;
            }
            if (changed)
            {
                Raise(ConnectionChanged, value);
            }
        }

        /// <summary>触发事件；订阅方抛异常不能拖垮后台线程。</summary>
        private static void Raise<T>(Action<T> handler, T arg)
        {
            if (handler == null)
            {
                return;
            }
            try
            {
                handler(arg);
            }
            catch
            {
                // 忽略订阅方异常
            }
        }
    }

    /// <summary>
    /// 把代理返回的一行 JSON 转成前端要的 agentStatus 对象。
    /// 关键点：代理返回的 <c>connected</c> 含义是「有没有桌面程序连着我」，
    /// 从宿主视角它恒为真；对前端有意义的是「宿主有没有连上游戏」，
    /// 所以这里一律用宿主侧的真实连接状态覆盖它。
    /// </summary>
    public static class AgentStatusMapper
    {
        /// <summary>
        /// 解析代理响应。返回可直接交给前端的 JSON 文本（type=agentStatus）。
        /// 解析失败时返回一个「未连接」的最小状态，保证前端不会卡在旧数据上。
        /// </summary>
        public static string ToFrontendJson(string responseLine, bool hostConnected)
        {
            var obj = new JsonObject();
            obj["type"] = "agentStatus";
            obj["connected"] = hostConnected;

            // 函数注册表的默认值放在解析之前：即便响应行解析失败，前端也一定能拿到这三个键，
            // 不必为「字段时有时无」写判空分支。
            obj["functions"] = new JsonArray();
            obj["nanobotRecharge"] = "auto";
            obj["upgradeInterval"] = 1.0;
            obj["rebootReady"] = false;
            obj["rebootFills"] = 0;
            obj["rebootFillsNeeded"] = 0;
            obj["rebootEntrobits"] = 0;
            obj["rebootIdeabits"] = 0;
            obj["rebootCount"] = 0;
            obj["realityBought"] = 0;
            obj["rebootOrderSource"] = "none";
            obj["autoReboot"] = false;
            obj["rebootAutoBuy"] = true;
            obj["rebootMode"] = "auto";
            obj["rebootTimeMinutes"] = 60;
            obj["rebootTimeLeftSeconds"] = -1;
            obj["rebootFillsTarget"] = 0;
            // 「统计」页要用的两个字段：同样先给默认值，解析失败时前端也不必判空。
            obj["banks"] = "";
            obj["logits"] = 0;
            // 货币口径（名字 / 适用集合 / 个数）：同样先给默认值，插件侧取不到也不会让前端判空。
            obj["currencyNames"] = "";
            obj["currencyApplicable"] = "";
            obj["currencyCount"] = 0;
            // 活动推图（第 8 个函数）：同样先给默认值，旧插件不回传时前端也不必判空。
            obj["eventPush"] = false;
            obj["eventPushState"] = "";
            obj["eventPushPlan"] = "";
            obj["eventPushRemaining"] = "";
            obj["eventPushEta"] = "";
            obj["eventPushBought"] = 0;
            obj["eventPushTotal"] = 0;
            obj["eventPushSimLeft"] = "";
            obj["eventPushInSim"] = false;

            JsonObject src = null;
            if (!string.IsNullOrWhiteSpace(responseLine))
            {
                try
                {
                    src = JsonNode.Parse(responseLine) as JsonObject;
                }
                catch
                {
                    src = null;
                }
            }

            if (src != null)
            {
                Copy(src, obj, "running");
                Copy(src, obj, "rate");
                Copy(src, obj, "respectLimit");
                Copy(src, obj, "tapCount");
                Copy(src, obj, "verifiedTaps");
                Copy(src, obj, "notReadySkips");
                Copy(src, obj, "limitSkips");
                Copy(src, obj, "failCount");
                Copy(src, obj, "lastError");
                Copy(src, obj, "lastRate");
                Copy(src, obj, "bankALog10");
                Copy(src, obj, "bankLog10");
                Copy(src, obj, "banks");
                Copy(src, obj, "logits");
                Copy(src, obj, "tapTargets");
                // ★ 点击目标的多选结果（空 = 全部适用）：前端用它渲染选中态，
                //   漏了就会让「点击货币清单」永远显示全选。
                Copy(src, obj, "tapTargetsSelected");
                // ★ 进度条自动点击开关：前端用它渲染设置页的开关（app.js 里
                //   `if (s.tapProgressBar !== undefined)`）。漏了之后前端只能保持默认值 true，
                //   重启宿主后「关着」的开关会显示成「开着」——与 v1.3.6 的 realityBuyMode
                //   是同一类漏传（插件发了、前端读了、这一层没转发）。
                Copy(src, obj, "tapProgressBar");
                Copy(src, obj, "simType");
                Copy(src, obj, "simSkips");
                Copy(src, obj, "currencyNames");
                Copy(src, obj, "currencyApplicable");
                Copy(src, obj, "currencyCount");
                Copy(src, obj, "version");

                // 自动领奖励（加速 / 机器人 / 离线奖励）
                // ★ 「自动领奖励」总开关的权威值：前端 fnOnFromStatus 在 functions[] 缺席时
                //   回落到它（app.js 注释写明「用总开关的权威值，不要拿子模式反推」）。
                Copy(src, obj, "autoRewardOn");
                Copy(src, obj, "autoBoost");
                Copy(src, obj, "autoNanobot");
                Copy(src, obj, "autoOffline");
                Copy(src, obj, "dryRun");
                Copy(src, obj, "lastAutoAction");
                Copy(src, obj, "boostState");
                Copy(src, obj, "boostMinutesLeft");
                Copy(src, obj, "boostMaxMinutes");
                Copy(src, obj, "freeBoostAvailable");
                Copy(src, obj, "boostFillUp");
                Copy(src, obj, "nanobotCharges");
                Copy(src, obj, "nanobotNeedsRecharge");
                Copy(src, obj, "hasPass");
                Copy(src, obj, "darwinium");

                // 自动购买
                Copy(src, obj, "autoUpgrade");
                Copy(src, obj, "autoGarden");
                Copy(src, obj, "gardenAutoOrder");
                Copy(src, obj, "gardenOrderMode");
                Copy(src, obj, "garden_push");
                Copy(src, obj, "garden_sync_auto");
                Copy(src, obj, "garden_sync_last");
                Copy(src, obj, "garden_sync_added");
                Copy(src, obj, "garden_sync_removed");
                Copy(src, obj, "garden_sync_total");
                Copy(src, obj, "garden_sync_reason");
                Copy(src, obj, "upgradeBought");
                Copy(src, obj, "gardenBought");
                Copy(src, obj, "lastBuyAction");

                // 自动重启（现实引擎）
                Copy(src, obj, "rebootReady");
                Copy(src, obj, "rebootFills");
                Copy(src, obj, "rebootFillsNeeded");
                Copy(src, obj, "rebootEntrobits");
                Copy(src, obj, "rebootIdeabits");
                Copy(src, obj, "rebootCount");
                Copy(src, obj, "realityBought");
                Copy(src, obj, "rebootOrderSource");
                // ★ 购买模式（auto / priority / cost）：插件一直在回传，但这一层漏了透传，
                //   导致前端拿到 undefined → 回落到 "auto" → 每次 status 刷新（宿主每 1 秒一次）
                //   都把用户刚点的按钮改回「推荐优先」。真机表现就是「点哪个都弹提示、按钮不动」。
                Copy(src, obj, "realityBuyMode");
                // 同上：前端用它判断「推荐项买不起、已降价兜底」这句提示，漏了就不显示。
                Copy(src, obj, "realityFallbackToCost");
                Copy(src, obj, "autoReboot");
                Copy(src, obj, "rebootAutoBuy");
                Copy(src, obj, "rebootMode");
                Copy(src, obj, "rebootTimeMinutes");
                Copy(src, obj, "rebootTimeLeftSeconds");
                Copy(src, obj, "rebootFillsTarget");

                // 预测矩阵（自动研究 + 满级自动升级）
                Copy(src, obj, "predict_auto");
                Copy(src, obj, "predict_linked");
                Copy(src, obj, "predict_unit");
                Copy(src, obj, "predict_level");
                Copy(src, obj, "predict_max");
                Copy(src, obj, "predict_promote_ready");
                Copy(src, obj, "predict_progress");
                Copy(src, obj, "predict_upgrades");
                Copy(src, obj, "predict_holders");
                Copy(src, obj, "predict_speed");

                // 活动推图（前瞻启发式规划器）
                Copy(src, obj, "eventPush");
                Copy(src, obj, "eventPushState");
                Copy(src, obj, "eventPushPlan");
                Copy(src, obj, "eventPushRemaining");
                Copy(src, obj, "eventPushEta");
                Copy(src, obj, "eventPushBought");
                Copy(src, obj, "eventPushTotal");
                Copy(src, obj, "eventPushLocked");
                Copy(src, obj, "eventPushSimLeft");
                Copy(src, obj, "eventPushInSim");

                // 函数注册表 + 新增标量：按插件回传原样覆盖（旧插件不回传时保留上面的默认值）
                Copy(src, obj, "functions");
                Copy(src, obj, "nanobotRecharge");
                Copy(src, obj, "upgradeInterval");

                // 数据型命令（gardenList 等）的结果：原样转交前端
                if (src["payload"] != null)
                {
                    obj["type"] = "agentData";
                    obj["payload"] = src["payload"].DeepClone();
                    return obj.ToJsonString();
                }

                // 代理明确报错时，把错误原文带给前端
                if (IsFalse(src["ok"]) && src["error"] != null)
                {
                    obj["lastError"] = src["error"].ToString();
                }
            }

            return obj.ToJsonString();
        }

        /// <summary>构造「未连接」状态。</summary>
        public static string DisconnectedJson(string reason = null)
        {
            var obj = new JsonObject
            {
                ["type"] = "agentStatus",
                ["connected"] = false,
                ["running"] = false,
                // 断开时清空仿真信息，避免前端继续按「上一次仿真」把货币灰掉
                ["simType"] = "",
                // 「统计」页：断开时清空货币/罗吉特，避免显示上一次连接的残留数值
                ["banks"] = "",
                ["logits"] = 0,
                // 断开时货币口径同样清空
                ["currencyNames"] = "",
                ["currencyApplicable"] = "",
                ["currencyCount"] = 0,

                // 自动奖励：断开时全部归零/关闭，前端据此显示「未知」而不是残留旧值
                ["autoBoost"] = "off",
                ["autoNanobot"] = "off",
                ["autoOffline"] = "off",
                ["dryRun"] = true,
                ["lastAutoAction"] = "",
                ["boostState"] = "",
                ["boostMinutesLeft"] = 0,
                ["boostMaxMinutes"] = 0,
                ["freeBoostAvailable"] = false,
                ["boostFillUp"] = false,
                ["nanobotCharges"] = 0,
                ["nanobotNeedsRecharge"] = false,
                ["hasPass"] = false,
                ["darwinium"] = 0,

                // 自动购买
                ["autoUpgrade"] = false,
                ["autoGarden"] = false,
                ["gardenAutoOrder"] = false,
                ["gardenOrderMode"] = "manual",
                ["garden_push"] = false,
                ["garden_sync_auto"] = true,
                ["garden_sync_last"] = "",
                ["garden_sync_added"] = 0,
                ["garden_sync_removed"] = 0,
                ["garden_sync_total"] = 0,
                ["garden_sync_reason"] = "尚未同步",
                ["upgradeBought"] = 0,
                ["gardenBought"] = 0,
                ["lastBuyAction"] = "",

                // 自动重启：断开时归零 / 关闭
                ["rebootReady"] = false,
                ["rebootFills"] = 0,
                ["rebootFillsNeeded"] = 0,
                ["rebootEntrobits"] = 0,
                ["rebootIdeabits"] = 0,
                ["rebootCount"] = 0,
                ["realityBought"] = 0,
                ["rebootOrderSource"] = "none",
                ["autoReboot"] = false,
                ["rebootAutoBuy"] = true,
                ["rebootMode"] = "auto",
                ["rebootTimeMinutes"] = 60,
                ["rebootTimeLeftSeconds"] = -1,
                ["rebootFillsTarget"] = 0,

                // 预测矩阵：断开时归零 / 关闭
                ["predict_auto"] = false,
                ["predict_linked"] = false,
                ["predict_unit"] = "",
                ["predict_level"] = 0,
                ["predict_max"] = 0,
                ["predict_promote_ready"] = false,
                ["predict_progress"] = 0,
                ["predict_upgrades"] = 0,
                ["predict_holders"] = 0,
                ["predict_speed"] = 0,

                // 活动推图：断开时归零 / 关闭
                ["eventPush"] = false,
                ["eventPushState"] = "",
                ["eventPushPlan"] = "",
                ["eventPushRemaining"] = "",
                ["eventPushEta"] = "",
                ["eventPushBought"] = 0,
                ["eventPushTotal"] = 0,
                ["eventPushLocked"] = 0,
                ["eventPushSimLeft"] = "",
                ["eventPushInSim"] = false,

                // 函数注册表（未连接时给空数组，前端按「未知」渲染）+ 新增标量默认值
                ["functions"] = new JsonArray(),
                ["nanobotRecharge"] = "auto",
                ["upgradeInterval"] = 1.0
            };
            if (!string.IsNullOrEmpty(reason))
            {
                obj["lastError"] = reason;
            }
            return obj.ToJsonString();
        }

        private static void Copy(JsonObject src, JsonObject dst, string key)
        {
            var n = src[key];
            if (n == null)
            {
                return;
            }
            try
            {
                dst[key] = JsonNode.Parse(n.ToJsonString());
            }
            catch
            {
                // 忽略单个字段
            }
        }

        private static bool IsFalse(JsonNode n)
        {
            if (n == null)
            {
                return false;
            }
            try
            {
                return !n.GetValue<bool>();
            }
            catch
            {
                return false;
            }
        }
    }
}
