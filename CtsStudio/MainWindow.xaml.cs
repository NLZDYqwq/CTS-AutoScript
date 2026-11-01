using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CtsStudio.Core;
using Microsoft.Web.WebView2.Core;

namespace CtsStudio
{
    /// <summary>
    /// 主窗口：WebView2 承载 Claude 风格界面，窗口本体负责所有原生能力
    /// （读存档、文件对话框、与游戏内代理的命名管道通信）。
    ///
    /// 前端 → 宿主（window.chrome.webview.postMessage，一行 JSON）：
    ///   ready / pickFile / loadSave{path}
    ///   agent{command,value} / pickSaveDir / setSaveDir{value} / openLogFolder / clearLog
    ///
    /// 宿主 → 前端（CoreWebView2.PostWebMessageAsJson）：
    ///   agentStatus / saveLoaded / saveDir / log / error
    /// </summary>
    public partial class MainWindow : Window
    {
        /// <summary>虚拟主机名：把 www 目录映射成一个 https 源，避免 file:// 的各种限制。</summary>
        private const string VirtualHost = "cts.local";

        /// <summary>代理状态轮询间隔（毫秒）。自动点击运行时前端要看到实时数字。</summary>
        private const int StatusPollMs = 1000;

        private readonly AppSettings _settings = AppSettings.Load();
        private readonly AgentClient _agent = new AgentClient();
        private DispatcherTimer _statusTimer;
        private bool _webReady;
        private bool _agentPollInFlight;

        /// <summary>
        /// 命令行启动动作（界面就绪后执行一次）：
        ///   CtsStudio.exe --load &lt;存档路径&gt;
        /// 用途：从资源管理器把 .gd 拖到 exe 上直接打开，以及端到端自动化验证。
        /// </summary>
        private string _startupLoad = "";
        private bool _startupDone;

        public MainWindow()
        {
            InitializeComponent();

            ParseCommandLine();
            ApplySavedGeometry();

            Loaded += OnLoaded;
            Closed += OnClosed;
        }

        /// <summary>
        /// 恢复上次关闭时的窗口尺寸/位置。
        /// 只在「保存过且落在当前虚拟屏幕上」时才应用，否则保留 XAML 的默认值——
        /// 用户换了显示器或改了分辨率后，旧坐标可能在屏幕外，不能盲目照搬。
        /// </summary>
        private void ApplySavedGeometry()
        {
            try
            {
                double w = _settings.WindowWidth;
                double h = _settings.WindowHeight;
                double l = _settings.WindowLeft;
                double t = _settings.WindowTop;

                // 尺寸：必须大于最小尺寸才认，否则用默认
                if (w >= MinWidth && h >= MinHeight)
                {
                    Width = w;
                    Height = h;
                }

                // 位置：矩形必须与「所有屏幕的并集」有交集，否则丢弃（防止窗口跑到不存在的屏幕上）
                if (w > 0 && h > 0 && IsOnAnyScreen(l, t, w, h))
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = l;
                    Top = t;
                }

                if (_settings.WindowMaximized)
                {
                    WindowState = WindowState.Maximized;
                }

                HostLog.Info(string.Format(
                    "窗口几何：{0}x{1} @ ({2},{3}){4}",
                    Width, Height, Left, Top, _settings.WindowMaximized ? " 最大化" : ""));
            }
            catch (Exception ex)
            {
                HostLog.Warn("恢复窗口尺寸失败：" + ex.Message);
            }
        }

        /// <summary>矩形是否与任一屏幕的「工作区」相交（含边界容差）。</summary>
        private bool IsOnAnyScreen(double left, double top, double width, double height)
        {
            try
            {
                // 至少要有 100x100 的可见区域落在某块屏幕里，才算「能看见」
                const double MinVisible = 100;
                foreach (var screen in System.Windows.Forms.Screen.AllScreens)
                {
                    var b = screen.WorkingArea;
                    // 屏幕坐标是物理像素，窗口坐标是 DIP：用 DPI 换算
                    double scale = GetDpiScale();
                    double sl = b.Left / scale;
                    double st = b.Top / scale;
                    double sr = b.Right / scale;
                    double sb = b.Bottom / scale;

                    double ix = Math.Min(left + width, sr) - Math.Max(left, sl);
                    double iy = Math.Min(top + height, sb) - Math.Max(top, st);
                    if (ix >= MinVisible && iy >= MinVisible)
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // 拿不到屏幕信息就放行，宁可位置不准也不要窗口消失
                return true;
            }
            return false;
        }

        /// <summary>当前窗口的 DPI 缩放比（1.0 = 96 DPI）。</summary>
        private double GetDpiScale()
        {
            try
            {
                var source = PresentationSource.FromVisual(this);
                if (source != null && source.CompositionTarget != null)
                {
                    return source.CompositionTarget.TransformToDevice.M11;
                }
            }
            catch
            {
                // 忽略
            }
            return 1.0;
        }

        /// <summary>关闭前记录窗口几何。最大化时记「还原后的矩形」，否则记最大化再打开就回不去了。</summary>
        private void SaveGeometry()
        {
            try
            {
                _settings.WindowMaximized = WindowState == WindowState.Maximized;

                // RestoreBounds 在最大化/最小化时给出「还原后」的矩形，正好是我们想要的
                Rect r = WindowState == WindowState.Normal
                    ? new Rect(Left, Top, Width, Height)
                    : RestoreBounds;

                if (r.Width >= MinWidth && r.Height >= MinHeight)
                {
                    _settings.WindowWidth = r.Width;
                    _settings.WindowHeight = r.Height;
                    _settings.WindowLeft = r.X;
                    _settings.WindowTop = r.Y;
                }
            }
            catch (Exception ex)
            {
                HostLog.Warn("记录窗口尺寸失败：" + ex.Message);
            }
        }

        /// <summary>解析命令行：--load &lt;path&gt;，其它参数忽略。</summary>
        private void ParseCommandLine()
        {
            try
            {
                var args = Environment.GetCommandLineArgs();
                for (int i = 1; i < args.Length; i++)
                {
                    string a = args[i];
                    if (string.Equals(a, "--load", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        _startupLoad = args[++i];
                    }
                    else if (i == 1 && !a.StartsWith("-") && File.Exists(a))
                    {
                        // 支持「把存档文件拖到 exe 上」：裸路径当 --load 处理
                        _startupLoad = a;
                    }
                }

                if (!string.IsNullOrEmpty(_startupLoad))
                {
                    HostLog.Info("命令行指定载入：" + _startupLoad);
                }
            }
            catch (Exception ex)
            {
                HostLog.Warn("解析命令行失败：" + ex.Message);
            }
        }

        // ================= 启动 / 关闭 =================

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            HostLog.Info("CTS AutoScript 宿主启动，版本 " + Version);
            HostLog.Info("存档目录：" + _settings.EffectiveSaveDir());

            // 前端日志流：宿主日志直接转发给界面
            HostLog.EntryAdded += OnHostLogEntry;

            await InitWebViewAsync();
            StartAgent();
        }

        private void OnClosed(object sender, EventArgs e)
        {
            HostLog.EntryAdded -= OnHostLogEntry;

            if (_statusTimer != null)
            {
                _statusTimer.Stop();
                _statusTimer = null;
            }

            // 先记几何，再 Dispose（Dispose 之后窗口尺寸可能已不可读）
            SaveGeometry();

            // 关闭软件前先让游戏侧把自动化全部停掉：否则宿主走了、游戏里的自动购买/推图还在跑，
            // 既会继续花钱，也可能在退出游戏时把游戏卡住。给一点时间让插件刷配置。
            try
            {
                if (_agent.Connected)
                {
                    SendAgent("stopAllFunctions", null);
                    HostLog.Info("已请求游戏内插件关闭全部自动化功能");
                    for (int i = 0; i < 30; i++)      // 最多等 ~600ms
                    {
                        System.Threading.Thread.Sleep(20);
                        if (!_agent.Connected) break;
                    }
                }
            }
            catch (Exception ex)
            {
                HostLog.Warn("关闭前通知插件失败（忽略）：" + ex.Message);
            }

            _agent.Dispose();
            _settings.Save();
            HostLog.Info("CTS AutoScript 宿主退出");
        }

        private static string Version
        {
            get
            {
                try
                {
                    var v = Assembly.GetExecutingAssembly().GetName().Version;
                    return v == null ? "1.0.0" : v.ToString(3);
                }
                catch
                {
                    return "1.0.0";
                }
            }
        }

        /// <summary>定位 www 静态资源目录（与 exe 同级；调试时可能在上层）。</summary>
        private static string FindWwwDir()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var candidates = new List<string>
            {
                Path.Combine(baseDir, "www"),
                Path.Combine(baseDir, "..", "www"),
                Path.Combine(baseDir, "..", "..", "www"),
                Path.Combine(baseDir, "..", "..", "..", "www")
            };
            foreach (var c in candidates)
            {
                try
                {
                    string full = Path.GetFullPath(c);
                    if (File.Exists(Path.Combine(full, "index.html")))
                    {
                        return full;
                    }
                }
                catch
                {
                    // 路径非法，试下一个
                }
            }
            return null;
        }

        private async Task InitWebViewAsync()
        {
            try
            {
                // 用户数据放到 AppData，别往程序目录里塞缓存。
                // WebView2 内核启动失败最常见的原因是「用户数据目录不可写」，
                // 所以这里必须能换地方重试，否则整个界面就没了。
                CoreWebView2Environment env = null;
                Exception firstError = null;

                foreach (string udf in UdfCandidates())
                {
                    try
                    {
                        Directory.CreateDirectory(udf);
                        env = await CoreWebView2Environment.CreateAsync(null, udf);
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (firstError == null) { firstError = ex; }
                        HostLog.Warn("WebView2 用户数据目录不可用，换下一个：" + udf + " — " + ex.Message);
                    }
                }

                if (env == null)
                {
                    throw firstError ?? new InvalidOperationException("没有可用的 WebView2 用户数据目录");
                }

                await Web.EnsureCoreWebView2Async(env);

                var core = Web.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.IsStatusBarEnabled = false;

                // 关掉右键菜单还不够：F5 刷新之类的快捷键在单页应用里没意义，留着即可
                core.WebMessageReceived += OnWebMessageReceived;
                core.ProcessFailed += (s, args) =>
                {
                    HostLog.Error("WebView2 进程异常: " + args.ProcessFailedKind);
                };

                string wwwDir = FindWwwDir();
                if (wwwDir == null)
                {
                    ShowFallback(
                        "程序目录下找不到 www 界面资源（index.html）。",
                        "请确认发布包解压完整（www 目录应与 CtsStudio.exe 在同一层）。");
                    HostLog.Error("找不到 www 目录，界面无法加载");
                    return;
                }

                core.SetVirtualHostNameToFolderMapping(
                    VirtualHost, wwwDir, CoreWebView2HostResourceAccessKind.Allow);

                _webReady = true;
                core.Navigate("https://" + VirtualHost + "/index.html");
                HostLog.Detail("界面已加载：" + wwwDir);
            }
            catch (Exception ex)
            {
                HostLog.Error("初始化 WebView2 失败", ex);

                string hint;
                if (ex is UnauthorizedAccessException ||
                    (ex.Message != null && ex.Message.IndexOf("denied", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    // 典型场景：安全软件按「程序所在目录」给进程加了写限制，
                    // 导致任何用户数据目录都建不出来。
                    hint = "程序没有写入权限。如果你装了安全软件（如火绒、360 等），" +
                           "请把本程序所在目录加入信任区，或把整个程序移动到其他目录后再试。";
                }
                else if (ex.Message != null && ex.Message.IndexOf("WebView2", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    hint = "请安装 Microsoft Edge WebView2 Runtime 后重新打开本程序：\n" +
                           "https://developer.microsoft.com/microsoft-edge/webview2/";
                }
                else
                {
                    hint = "若持续出现，请把日志 %AppData%\\CtsStudio\\logs\\ctsstudio.log 附到 issue 里。";
                }

                ShowFallback(ex.Message, hint);
            }
        }

        /// <summary>
        /// WebView2 用户数据目录的候选列表：先常规位置，再退到临时目录。
        /// 某些安全软件会按「程序所在目录」给进程加写限制，常规位置可能整片不可写。
        /// </summary>
        private static IEnumerable<string> UdfCandidates()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();

            void Add(string p)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(p) && seen.Add(Path.GetFullPath(p)))
                    {
                        list.Add(Path.GetFullPath(p));
                    }
                }
                catch
                {
                    // 路径非法就跳过
                }
            }

            Add(Path.Combine(AppSettings.ConfigDir, "WebView2"));
            Add(Path.Combine(Path.GetTempPath(), "CtsStudio", "WebView2"));
            Add(Path.Combine(Path.GetTempPath(), "CtsStudioWebView2-" + Guid.NewGuid().ToString("N").Substring(0, 8)));

            return list;
        }

        /// <summary>
        /// 兜底提示：如实显示失败原因，并按原因给对应的下一步建议。
        /// 以前这里无论什么原因都写「请安装 WebView2」，把「目录不可写」
        /// 之类的真实问题掩盖掉了。
        /// </summary>
        private void ShowFallback(string detail, string hint = null)
        {
            FallbackHint.Text = string.IsNullOrWhiteSpace(hint)
                ? @"若持续出现，请把日志 %AppData%\CtsStudio\logs\ctsstudio.log 附到 issue 里。"
                : hint;
            FallbackText.Text = detail ?? "";
            FallbackPanel.Visibility = Visibility.Visible;
            Web.Visibility = Visibility.Collapsed;
        }

        // ================= 代理（命名管道）=================

        private void StartAgent()
        {
            _agent.ConnectionChanged += OnAgentConnectionChanged;
            _agent.Disconnected += OnAgentDisconnected;
            _agent.Start();

            _statusTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(StatusPollMs)
            };
            _statusTimer.Tick += OnStatusTick;
            _statusTimer.Start();

            HostLog.Info("正在等待游戏内代理（管道 " + AgentClient.DefaultPipeName + "）…");
        }

        private void OnAgentConnectionChanged(bool connected)
        {
            // 注意：本回调由 AgentClient 的后台线程触发，而那条线程正是负责「取队列→写管道→读响应」的线程。
            // 在这里同步 Send 会自己等自己（队列没人消费），必须切到 UI 线程后异步发。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (connected)
                {
                    HostLog.Info("已连上游戏内代理");
                    SendAgent("refreshStatus");
                }
                else
                {
                    HostLog.Warn("与游戏内代理的连接已断开");
                    PostJson(AgentStatusMapper.DisconnectedJson("未连接游戏"));
                }
            }));
        }

        private void OnAgentDisconnected(string reason)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                HostLog.Warn("代理连接断开：" + reason);
                PostJson(AgentStatusMapper.DisconnectedJson(reason));
            }));
        }

        private void OnStatusTick(object sender, EventArgs e)
        {
            if (!_agent.Connected || _agentPollInFlight)
            {
                return;
            }
            _agentPollInFlight = true;
            Task.Run(() =>
            {
                var r = _agent.Send("status", null, 2000);

                // 顺带把插件侧新增的日志拉回来（插件只保留未拉取的部分，拉过即清）
                string logs = null;
                try
                {
                    var lr = _agent.Send("agentLog", null, 2000);
                    if (lr != null && lr.Error == null)
                    {
                        logs = lr.Response;
                    }
                }
                catch
                {
                    // 日志拉取失败不影响状态刷新
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _agentPollInFlight = false;
                    PushAgentStatus(r);
                    ForwardAgentLog(logs);
                }));
            });
        }

        /// <summary>
        /// 把插件拉回来的日志转成宿主日志行。
        /// 插件回的是 {"ok":true,"connected":true,"payload":"[{\"t\":..,\"l\":..,\"d\":..,\"m\":..}]"}，
        /// payload 里是 JSON 数组；d=true 的进「详细」档。
        /// </summary>
        private void ForwardAgentLog(string responseLine)
        {
            if (string.IsNullOrEmpty(responseLine))
            {
                return;
            }
            try
            {
                var root = JsonNode.Parse(responseLine) as JsonObject;
                var payloadNode = root == null ? null : root["payload"];
                if (payloadNode == null)
                {
                    return;
                }
                string payload = payloadNode.GetValue<string>();
                if (string.IsNullOrEmpty(payload) || payload == "[]")
                {
                    return;
                }
                var arr = JsonNode.Parse(payload) as JsonArray;
                if (arr == null)
                {
                    return;
                }
                foreach (var item in arr)
                {
                    var obj = item as JsonObject;
                    if (obj == null)
                    {
                        continue;
                    }
                    string message = obj["m"] == null ? "" : obj["m"].GetValue<string>();
                    string level = obj["l"] == null ? "INFO" : obj["l"].GetValue<string>();
                    bool detail = obj["d"] != null && obj["d"].GetValue<bool>();
                    HostLog.Write(level, message, detail);
                }
            }
            catch (Exception ex)
            {
                HostLog.Detail("插件日志解析失败：" + ex.Message);
            }
        }

        /// <summary>把一条代理响应转成前端 agentStatus 并推送。</summary>
        private void PushAgentStatus(AgentRequest req)
        {
            if (req == null)
            {
                return;
            }
            if (req.Error != null)
            {
                // 命令本身失败（超时/断线），仍然推一份状态，但带上错误
                var obj = JsonNode.Parse(AgentStatusMapper.DisconnectedJson(req.Error)) as JsonObject;
                if (obj != null)
                {
                    obj["connected"] = _agent.Connected;
                    PostJson(obj.ToJsonString());
                }
                return;
            }
            // 顺手记下插件自报的目录，供「停用插件」开关定位标记文件
            try
            {
                if (req.Response != null)
                {
                    var node = JsonNode.Parse(req.Response) as JsonObject;
                    var dirNode = node?["pluginDir"];
                    string dir = dirNode == null ? null : dirNode.ToString();
                    if (!string.IsNullOrWhiteSpace(dir) && dir != _lastPluginDir)
                    {
                        _lastPluginDir = dir;
                        PushPluginState();
                    }
                }
            }
            catch { }

            PostJson(AgentStatusMapper.ToFrontendJson(req.Response, _agent.Connected));
        }

        /// <summary>发送命令给代理，并把结果回报给前端（不阻塞 UI）。</summary>
        private void SendAgent(string cmd, string value = null)
        {
            if (!_agent.Connected)
            {
                HostLog.Warn("游戏未连接，指令未发送：" + cmd);
                PostJson(AgentStatusMapper.DisconnectedJson("未连接游戏，请先启动游戏"));
                return;
            }

            Task.Run(() =>
            {
                var req = _agent.Send(cmd, value, 6000);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (req.Error != null)
                    {
                        HostLog.Warn("指令 " + cmd + " 失败：" + req.Error);
                    }
                    PushAgentStatus(req);
                }));
            });
        }

        // ================= 前端消息分发 =================

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string raw = null;
            try
            {
                raw = e.WebMessageAsJson;
            }
            catch
            {
                try
                {
                    raw = e.TryGetWebMessageAsString();
                }
                catch
                {
                    raw = null;
                }
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            JsonObject msg;
            try
            {
                var node = JsonNode.Parse(raw);
                msg = node as JsonObject;
                // 前端可能把整条 JSON 当成字符串发过来（双重编码），这里兜一层
                if (msg == null && node != null)
                {
                    string s = node.GetValue<string>();
                    msg = JsonNode.Parse(s) as JsonObject;
                }
            }
            catch (Exception ex)
            {
                HostLog.Warn("无法解析前端消息：" + ex.Message + " | 原文 " + Truncate(raw));
                return;
            }

            if (msg == null)
            {
                HostLog.Warn("前端消息不是 JSON 对象：" + Truncate(raw));
                return;
            }

            Dispatch(msg);
        }

        private void Dispatch(JsonObject msg)
        {
            string type = Str(msg, "type");
            switch (type)
            {
                case "ready":
                    HostLog.Detail("前端界面已就绪");
                    PushSaveDir();
                    // 契约：ready 处理完之后发一次 appInfo
                    PushAppInfo();
                    // 契约：启动后发一次 prereqStatus（探测在后台线程，不阻塞界面）
                    RefreshPrereqStatus();
                    PushPluginState();
                    // 通知前端当前连接状态
                    if (_agent.Connected)
                    {
                        SendAgent("refreshStatus");
                    }
                    else
                    {
                        // 未连接时不当作错误：前端只需知道「暂不可用」，不要报红
                        PostJson(AgentStatusMapper.DisconnectedJson(null));
                        HostLog.Info("游戏内代理尚未连接（存档浏览功能不受影响）");
                    }
                    RunStartupAction();
                    break;

                case "pickFile":
                    PickAndLoadSave();
                    break;

                case "loadSave":
                    LoadSave(Str(msg, "path"), true);
                    break;

                case "agent":
                    {
                        string command = Str(msg, "command");
                        if (string.IsNullOrEmpty(command))
                        {
                            PostError("代理指令缺少 command 字段");
                            break;
                        }
                        var valueNode = msg["value"];
                        string value = valueNode == null ? null : ValueText(valueNode);
                        HostLog.Detail("代理指令：" + command + (value == null ? "" : " = " + value));
                        SendAgent(command, value);
                    }
                    break;

                case "setGameDir":
                    {
                        string dir = Str(msg, "value");
                        if (string.IsNullOrWhiteSpace(dir)) { PostError("游戏目录不能为空"); break; }
                        dir = dir.Trim().TrimEnd('\\');
                        _settings.GameDir = dir;
                        _settings.Save();
                        _lastGameDir = dir;
                        _lastPluginDir = null;      // 让 PluginDir 重新按新目录推导
                        HostLog.Info("游戏目录已设为：" + dir);
                        PushPluginState();
                    }
                    break;

                case "setPluginEnabled":
                    {
                        string flag = Str(msg, "value");
                        bool enable = !(flag == "false" || flag == "0");
                        SetPluginEnabled(enable);
                    }
                    break;

                case "pickSaveDir":
                    PickSaveDir();
                    break;

                case "setSaveDir":
                    {
                        string dir = Str(msg, "value");
                        if (string.IsNullOrWhiteSpace(dir))
                        {
                            PostError("存档目录不能为空");
                            break;
                        }
                        if (!Directory.Exists(dir))
                        {
                            HostLog.Warn("目录不存在，仍记录下来：" + dir);
                        }
                        _settings.SaveDir = dir.Trim();
                        _settings.Save();
                        HostLog.Info("存档目录已设为：" + _settings.SaveDir);
                        PushSaveDir();
                    }
                    break;

                case "openLogFolder":
                    HostLog.OpenLogFolder();
                    break;

                case "probeResult":
                    HandleProbeResult(msg);
                    break;

                case "probeRequest":
                    // 外部脚本想主动刷新坐标：让前端立刻重采一份
                    PostJson("{\"type\":\"probeRequest\",\"reason\":\"host\"}");
                    break;

                case "clearLog":
                    HostLog.Clear();
                    HostLog.Info("日志已清空（内存缓冲）");
                    break;

                case "installPrereq":
                    StartInstallPrereq();
                    break;

                case "uninstallPrereq":
                    StartUninstallPrereq(Str(msg, "mode"));
                    break;

                case "checkPrereq":
                    RefreshPrereqStatus();
                    break;

                case "checkUpdate":
                    StartCheckUpdate();
                    break;

                case "setUpdateRepo":
                    SetUpdateRepo(Str(msg, "repo"));
                    break;

                default:
                    HostLog.Warn("收到未知类型的前端消息：" + type);
                    break;
            }
        }

        // ================= 前置 / 更新（安装与联网都在后台线程） =================

        /// <summary>安装/卸载是否正在跑（防重入：前端按钮手快连点两下不能起两条流水线）。</summary>
        private volatile bool _prereqBusy;

        /// <summary>契约：{"type":"appInfo",...}，ready 处理完之后发一次。</summary>
        private void PushAppInfo()
        {
            var obj = new JsonObject
            {
                ["type"] = "appInfo",
                ["name"] = "CTS AutoScript",
                ["version"] = Version,
                ["subtitle"] = "Cell to Singularity 自动化工具箱"
            };
            PostJson(obj.ToJsonString());
        }

        /// <summary>
        /// 后台探测前置并回一条 prereqStatus。
        /// 探测要读注册表、扫 Steam 库、算哈希（其实只读文件头），不能在 UI 线程做。
        /// </summary>
        private void RefreshPrereqStatus()
        {
            string overrideDir = _settings.GameDir;
            Task.Run(() =>
            {
                PrereqStatus st;
                try
                {
                    st = Prereq.Probe(overrideDir);
                }
                catch (Exception ex)
                {
                    HostLog.Error("探测前置失败", ex);
                    st = new PrereqStatus { Message = "探测前置失败：" + ex.Message };
                }
                HostLog.Info("前置探测：游戏目录=" + (st.GameDir ?? "") +
                    "，BepInEx=" + (st.BepInEx ? "已装" : "未装") +
                    "，插件=" + (st.Plugin ? "已装" : "未装") +
                    "，WebView2=" + (st.WebView2 ? "可用" : "缺失") +
                    (string.IsNullOrEmpty(st.Message) ? "" : "，" + st.Message));
                var json = PrereqStatusJson(st);
                // 探测到游戏目录后才能定位插件路径，这里补推一次（必须回 UI 线程再发）
                Dispatcher.BeginInvoke(new Action(() => { PostJson(json); PushPluginState(); }));
            });
        }

        /// <summary>游戏插件目录（BepInEx/plugins）。探测到游戏目录后自动更新，供「停用插件」开关使用。</summary>
        private string PluginDir
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_lastPluginDir)) return _lastPluginDir;   // 插件自报，最可靠
                string game = null;
                try { game = _settings.GameDir; } catch { }
                if (string.IsNullOrWhiteSpace(game)) game = _lastGameDir;
                if (string.IsNullOrWhiteSpace(game)) return null;
                return Path.Combine(game, "BepInEx", "plugins");
            }
        }

        private string _lastGameDir;
        private string _lastPluginDir;   // 插件自报的目录（最可靠：直接来自运行中的插件）

        /// <summary>把探测结果拼成契约要求的 prereqStatus JSON。</summary>
        private string PrereqStatusJson(PrereqStatus st)
        {
            if (st != null && !string.IsNullOrWhiteSpace(st.GameDir))
            {
                _lastGameDir = st.GameDir;
                // 把探测到的游戏目录持久化：「游戏内插件」开关要靠它定位插件路径，
                // 只放在内存里的话，下次启动（或探测失败时）按钮又是灰的。
                try
                {
                    if (string.IsNullOrWhiteSpace(_settings.GameDir))
                    {
                        _settings.GameDir = st.GameDir;
                        _settings.Save();
                        HostLog.Info("已记住游戏目录：" + st.GameDir);
                    }
                }
                catch { }
            }
            var obj = new JsonObject
            {
                ["type"] = "prereqStatus",
                ["gameDir"] = st == null ? "" : (st.GameDir ?? ""),
                ["bepinex"] = st != null && st.BepInEx,
                ["plugin"] = st != null && st.Plugin,
                ["webview2"] = st != null && st.WebView2,
                ["agentVersion"] = st == null ? "" : (st.AgentVersion ?? ""),
                ["message"] = st == null ? "未找到游戏目录，请手动指定" : (st.Message ?? "")
            };
            return obj.ToJsonString();
        }

        /// <summary>
        /// 停用/启用游戏内插件：通过在插件目录写/删 CtsAgent.disabled 标记实现。
        /// 关键点是它不依赖游戏能启动——插件坏了打不开游戏时，宿主照样能把这个文件删掉或写上。
        /// </summary>
        private void SetPluginEnabled(bool enable)
        {
            string dir = PluginDir;
            if (string.IsNullOrWhiteSpace(dir))
            {
                PostError("尚未探测到游戏目录，无法定位插件路径；请先在设置里完成前置检测");
                return;
            }
            string marker = Path.Combine(dir, "CtsAgent.disabled");
            try
            {
                if (enable)
                {
                    if (File.Exists(marker)) File.Delete(marker);
                    HostLog.Info("游戏内插件已启用（删除停用标记）" + (Directory.Exists(dir) ? "" : "（注意：插件目录当前不存在）"));
                }
                else
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(marker, "CTS AutoScript 停用标记：删除此文件即可恢复插件加载。\n");
                    HostLog.Warn("游戏内插件已停用（写入标记：" + marker + "），下次启动游戏即不加载插件");
                }
            }
            catch (Exception ex)
            {
                PostError("切换插件开关失败：" + ex.Message);
                HostLog.Error("切换插件开关失败", ex);
                return;
            }
            PushPluginState();
        }

        private void PushPluginState()
        {
            string dir = PluginDir;
            bool disabled = false;
            try { disabled = !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "CtsAgent.disabled")); } catch { }
            var obj = new JsonObject
            {
                ["type"] = "pluginState",
                ["pluginDir"] = dir ?? "",
                ["disabled"] = disabled,
                ["exists"] = !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)
            };
            PostJson(obj.ToJsonString());
        }

        /// <summary>契约：installPrereq —— 立即返回，进度靠 prereqProgress 推。</summary>
        private void StartInstallPrereq()
        {
            if (_prereqBusy)
            {
                HostLog.Warn("安装/卸载正在进行中，忽略重复的一键安装请求");
                return;
            }
            _prereqBusy = true;
            string overrideDir = _settings.GameDir;

            // 立即给前端一个「已开始」的进度，避免点击后界面毫无反应
            PostPrereqProgress(new PrereqProgress
            {
                Phase = "开始安装",
                Text = "正在准备安装前置…",
                Level = "info"
            });

            Task.Run(() =>
            {
                try
                {
                    var res = Prereq.Install(overrideDir, PostPrereqProgressFromWorker);
                    if (res.Ok)
                    {
                        HostLog.Info("一键安装前置完成：" + res.GameDir);
                    }
                    else
                    {
                        HostLog.Error("一键安装前置未完成：" + res.Message);
                    }
                }
                catch (Exception ex)
                {
                    HostLog.Error("一键安装前置异常", ex);
                    PostPrereqProgressFromWorker(new PrereqProgress
                    {
                        Phase = "安装失败",
                        Text = "安装过程中出现未预期错误：" + ex.Message,
                        Level = "error",
                        Done = true,
                        Ok = false
                    });
                }
                finally
                {
                    _prereqBusy = false;
                    // 结束后必须重探一次并回 prereqStatus，前端靠它刷新状态灯
                    RefreshPrereqStatus();
                }
            });
        }

        /// <summary>契约：uninstallPrereq —— mode="plugin" 只卸插件，mode="all" 连 BepInEx 一起卸。</summary>
        private void StartUninstallPrereq(string mode)
        {
            string m = (mode ?? "").Trim();
            if (m.Length == 0)
            {
                m = "plugin";
            }
            if (!string.Equals(m, "plugin", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(m, "all", StringComparison.OrdinalIgnoreCase))
            {
                HostLog.Warn("未知的卸载模式：" + m + "（按 plugin 处理）");
                m = "plugin";
            }
            string mode2 = m;

            if (_prereqBusy)
            {
                HostLog.Warn("安装/卸载正在进行中，忽略重复的卸载请求");
                return;
            }
            _prereqBusy = true;
            string overrideDir = _settings.GameDir;

            PostPrereqProgress(new PrereqProgress
            {
                Phase = "开始卸载",
                Text = string.Equals(mode2, "all", StringComparison.OrdinalIgnoreCase)
                    ? "正在卸载插件与 BepInEx…"
                    : "正在卸载插件…",
                Level = "info"
            });

            Task.Run(() =>
            {
                try
                {
                    var res = Prereq.Uninstall(mode2, overrideDir, PostPrereqProgressFromWorker);
                    if (res.Ok)
                    {
                        HostLog.Info("卸载前置完成：" + res.GameDir);
                    }
                    else
                    {
                        HostLog.Error("卸载前置未完成：" + res.Message);
                    }
                }
                catch (Exception ex)
                {
                    HostLog.Error("卸载前置异常", ex);
                    PostPrereqProgressFromWorker(new PrereqProgress
                    {
                        Phase = "卸载失败",
                        Text = "卸载过程中出现未预期错误：" + ex.Message,
                        Level = "error",
                        Done = true,
                        Ok = false
                    });
                }
                finally
                {
                    _prereqBusy = false;
                    RefreshPrereqStatus();
                }
            });
        }

        /// <summary>后台线程推一行进度（内部切 UI 线程）。</summary>
        private void PostPrereqProgressFromWorker(PrereqProgress p)
        {
            if (p == null)
            {
                return;
            }
            string json = PrereqProgressJson(p);
            Dispatcher.BeginInvoke(new Action(() => PostJson(json)));
        }

        /// <summary>UI 线程推一行进度（已开始时用）。</summary>
        private void PostPrereqProgress(PrereqProgress p)
        {
            PostJson(PrereqProgressJson(p));
        }

        private static string PrereqProgressJson(PrereqProgress p)
        {
            var obj = new JsonObject
            {
                ["type"] = "prereqProgress",
                ["phase"] = p.Phase ?? "",
                ["text"] = p.Text ?? "",
                ["level"] = string.IsNullOrEmpty(p.Level) ? "info" : p.Level,
                ["done"] = p.Done,
                ["ok"] = p.Ok
            };
            return obj.ToJsonString();
        }

        /// <summary>契约：checkUpdate —— 异步检查，回 updateResult。</summary>
        private void StartCheckUpdate()
        {
            string repo = _settings.UpdateRepo ?? "";
            Task.Run(async () =>
            {
                UpdateResult res;
                try
                {
                    res = await Updater.CheckAsync(repo);
                }
                catch (Exception ex)
                {
                    HostLog.Error("检查更新异常", ex);
                    res = new UpdateResult
                    {
                        State = "error",
                        Current = Updater.CurrentVersion(),
                        Message = "检查更新失败：" + ex.Message
                    };
                }
                string json = UpdateResultJson(res);
                // async lambda 里 DispatcherOperation 是可 await 的，显式丢弃以免 CS4014
                _ = Dispatcher.BeginInvoke(new Action(() => PostJson(json)));
            });
        }

        /// <summary>
        /// 契约：setUpdateRepo —— 存进 AppSettings，然后回一条按**新配置**计算的 updateResult。
        /// 清空 → unconfigured（不发请求）；填了 → 立刻按新仓库查一次。
        /// </summary>
        private void SetUpdateRepo(string repo)
        {
            string value = (repo ?? "").Trim();
            _settings.UpdateRepo = value;
            _settings.Save();
            HostLog.Info(value.Length == 0
                ? "已清空更新仓库配置，检查更新不再联网"
                : "更新仓库已设为：" + value);

            if (value.Length == 0)
            {
                PostJson(UpdateResultJson(new UpdateResult
                {
                    State = "unconfigured",
                    Current = Updater.CurrentVersion(),
                    Message = "未配置更新仓库（在设置里填 owner/repo 后启用检查更新）"
                }));
                return;
            }

            StartCheckUpdate();
        }

        private static string UpdateResultJson(UpdateResult r)
        {
            var obj = new JsonObject
            {
                ["type"] = "updateResult",
                ["state"] = string.IsNullOrEmpty(r.State) ? "error" : r.State,
                ["current"] = r.Current ?? "",
                ["latest"] = r.Latest ?? "",
                ["url"] = r.Url ?? "",
                ["message"] = r.Message ?? ""
            };
            return obj.ToJsonString();
        }

        // ================= 存档：选择 / 载入 =================

        private void PickAndLoadSave()
        {
            try
            {
                string dir = _settings.EffectiveSaveDir();
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择存档文件",
                    Filter = "存档文件 (*.gd)|*.gd|所有文件 (*.*)|*.*",
                    CheckFileExists = true,
                    Multiselect = false
                };

                if (Directory.Exists(dir))
                {
                    dlg.InitialDirectory = dir;
                    // 优先定位到主存档
                    string main = Path.Combine(dir, "savedGames.gd");
                    if (File.Exists(main))
                    {
                        dlg.FileName = "savedGames.gd";
                    }
                }
                else
                {
                    HostLog.Warn("存档目录不存在，对话框将打开默认位置：" + dir);
                }

                bool? ok = dlg.ShowDialog(this);
                if (ok != true)
                {
                    HostLog.Info("用户取消了存档选择");
                    return;
                }

                LoadSave(dlg.FileName, true);
            }
            catch (Exception ex)
            {
                HostLog.Error("打开文件对话框失败", ex);
                PostError("打开文件对话框失败：" + ex.Message);
            }
        }

        /// <summary>读取并解析存档，然后把结果推给前端。</summary>
        private void LoadSave(string path, bool remember)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                PostError("未指定存档路径");
                return;
            }

            Task.Run(() =>
            {
                SaveInfo info;
                try
                {
                    info = SaveModel.Load(path);
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        HostLog.Error("读取存档失败：" + path, ex);
                        PostError("读取存档失败：" + ex.Message);
                    }));
                    return;
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!string.IsNullOrEmpty(info.parseError))
                    {
                        HostLog.Error("解析存档失败：" + path + " | " + info.parseError);
                        PostError("解析存档失败：" + info.parseError);
                        return;
                    }

                    if (remember)
                    {
                        _settings.LastSavePath = path;
                        _settings.Save();
                    }

                    string json = SaveModel.ToSaveJson(info);
                    var wrapper = new JsonObject
                    {
                        ["type"] = "saveLoaded",
                        ["path"] = path,
                        ["data"] = JsonNode.Parse(json)
                    };

                    HostLog.Info(string.Format(
                        "已载入存档：{0}（{1} 条目 / {2} 计时器 / {3} 对象 / {4} ms）",
                        Path.GetFileName(path), info.items.Count, info.timers.Count,
                        info.objectCount, info.elapsedMs));

                    PostJson(wrapper.ToJsonString());
                }));
            });
        }

        /// <summary>界面就绪后执行一次命令行动作（只执行一次）。</summary>
        private void RunStartupAction()
        {
            if (_startupDone)
            {
                return;
            }
            _startupDone = true;

            try
            {
                if (!string.IsNullOrEmpty(_startupLoad) && File.Exists(_startupLoad))
                {
                    LoadSave(_startupLoad, false);
                }
            }
            catch (Exception ex)
            {
                HostLog.Error("执行命令行动作失败", ex);
            }
        }

        private void PickSaveDir()
        {
            try
            {
                // WinForms 的目录选择框比 WPF 原生的更好用（WPF 没有内置目录选择器）
                using (var dlg = new System.Windows.Forms.FolderBrowserDialog())
                {
                    dlg.Description = "选择《从细胞到奇点》存档目录";
                    dlg.ShowNewFolderButton = false;
                    dlg.UseDescriptionForTitle = true;

                    string cur = _settings.EffectiveSaveDir();
                    if (Directory.Exists(cur))
                    {
                        dlg.SelectedPath = cur;
                    }

                    var result = dlg.ShowDialog();
                    if (result != System.Windows.Forms.DialogResult.OK ||
                        string.IsNullOrWhiteSpace(dlg.SelectedPath))
                    {
                        HostLog.Info("用户取消了目录选择");
                        return;
                    }

                    _settings.SaveDir = dlg.SelectedPath;
                    _settings.Save();
                    HostLog.Info("存档目录已设为：" + _settings.SaveDir);
                    PushSaveDir();
                }
            }
            catch (Exception ex)
            {
                HostLog.Error("打开目录选择框失败", ex);
                PostError("打开目录选择框失败：" + ex.Message);
            }
        }

        // ================= 自检探针：元素坐标 → 屏幕物理像素 =================

        /// <summary>
        /// 探针结果落盘路径。外部测试脚本（PowerShell / Python）只读这一个文件，
        /// 按 key 查「屏幕物理像素」矩形，再点其中心——因此窗口被拖动、缩放、
        /// 换 DPI 都不会让测试点错位置。
        /// </summary>
        public static string ProbeFilePath
        {
            get { return Path.Combine(AppSettings.ConfigDir, "ui-probe.json"); }
        }

        /// <summary>
        /// 把前端上报的「视口内 CSS 像素矩形」换算成「屏幕物理像素矩形」并写文件。
        ///
        /// 换算链条（每一环都必须正确，否则点击会偏）：
        ///   CSS 像素 --(窗口客户区在屏幕上的位置 + WebView2 在窗口内的偏移)--> DIP
        ///   DIP --(DPI 缩放)--> 屏幕物理像素
        /// 其中「WebView2 在窗口内的偏移」用 Web.PointToScreen 直接取，最可靠。
        /// </summary>
        private void HandleProbeResult(JsonObject msg)
        {
            try
            {
                var elements = msg["elements"] as JsonArray;
                if (elements == null)
                {
                    HostLog.Warn("探针消息缺少 elements 数组");
                    return;
                }

                double scale = GetDpiScale();

                // WebView2 内容区左上角在「屏幕物理像素」中的位置。
                // Web 是撑满窗口的唯一子元素，PointToScreen(0,0) 即内容原点（DIP），再乘 DPI。
                Point originDip = Web.PointToScreen(new Point(0, 0));
                double originX = originDip.X;   // PointToScreen 已返回物理像素
                double originY = originDip.Y;

                // 视口尺寸，用于反查「CSS 像素 / DIP」比例（一般相等，但缩放过就会不同）
                var viewport = msg["viewport"] as JsonObject;
                double cssW = viewport == null ? 0 : NumOf(viewport, "width");
                double dipW = Web.ActualWidth;
                double cssToDip = (cssW > 0 && dipW > 0) ? (dipW / cssW) : 1.0;

                var list = new JsonArray();
                foreach (var node in elements)
                {
                    var el = node as JsonObject;
                    if (el == null) continue;

                    var rect = el["rect"] as JsonObject;
                    if (rect == null) continue;

                    double cx = NumOf(rect, "x");
                    double cy = NumOf(rect, "y");
                    double cw = NumOf(rect, "w");
                    double ch = NumOf(rect, "h");

                    // CSS 像素 → DIP（相对内容区）→ 屏幕物理像素
                    // 注意：PointToScreen 给出的已是物理像素，所以 DIP 偏移还要再乘 DPI 缩放。
                    double dipX = cx * cssToDip;
                    double dipY = cy * cssToDip;
                    double dipW2 = cw * cssToDip;
                    double dipH2 = ch * cssToDip;

                    double sx = originX + dipX * scale;
                    double sy = originY + dipY * scale;
                    double sw = dipW2 * scale;
                    double sh = dipH2 * scale;

                    // 中心点：测试脚本默认点这里
                    double centerX = sx + sw / 2.0;
                    double centerY = sy + sh / 2.0;

                    var item = new JsonObject
                    {
                        ["key"] = Str(el, "key"),
                        ["tag"] = Str(el, "tag"),
                        ["text"] = Str(el, "text"),
                        ["disabled"] = BoolOf(el, "disabled"),
                        // 选中/激活态（bool 或 input 的 value 字符串），测试据此断言状态而不读内部变量
                        // 注意：不能直接塞 el["checked"]，JsonNode 已有父节点会抛 "The node already has a parent"
                        ["checked"] = CloneNode(el["checked"]),
                        // 是否被滚动裁掉：为真时测试脚本必须先滚动再点击，否则会点空
                        ["offscreen"] = BoolOf(el, "offscreen"),
                        // 屏幕物理像素：x/y 为左上角，cx/cy 为中心点
                        ["x"] = Math.Round(sx, 1),
                        ["y"] = Math.Round(sy, 1),
                        ["w"] = Math.Round(sw, 1),
                        ["h"] = Math.Round(sh, 1),
                        ["cx"] = Math.Round(centerX, 1),
                        ["cy"] = Math.Round(centerY, 1)
                    };
                    list.Add(item);
                }

                var doc = new JsonObject
                {
                    ["generatedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["reason"] = Str(msg, "reason"),
                    ["view"] = Str(msg, "view"),
                    // 窗口与内容区几何，脚本可据此做兜底校验
                    ["window"] = new JsonObject
                    {
                        ["title"] = Title,
                        ["left"] = Math.Round(Left, 1),
                        ["top"] = Math.Round(Top, 1),
                        ["width"] = Math.Round(ActualWidth, 1),
                        ["height"] = Math.Round(ActualHeight, 1),
                        ["state"] = WindowState.ToString()
                    },
                    ["contentOrigin"] = new JsonObject
                    {
                        ["x"] = Math.Round(originX, 1),
                        ["y"] = Math.Round(originY, 1),
                        ["w"] = Math.Round(Web.ActualWidth, 1),
                        ["h"] = Math.Round(Web.ActualHeight, 1)
                    },
                    ["dpiScale"] = Math.Round(scale, 4),
                    ["elements"] = list
                };

                Directory.CreateDirectory(AppSettings.ConfigDir);
                File.WriteAllText(
                    ProbeFilePath,
                    doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                    new System.Text.UTF8Encoding(false));

                // 渲染相关元信息：只在「详细日志」档显示
                HostLog.Detail("UI 探针已更新：" + list.Count + " 个元素（" + Str(msg, "reason") + "）");
            }
            catch (Exception ex)
            {
                HostLog.Warn("处理探针结果失败：" + ex.Message);
            }
        }

        private static double NumOf(JsonObject o, string key)
        {
            var n = o[key];
            if (n == null) return 0;
            try { return n.GetValue<double>(); } catch { return 0; }
        }

        private static bool BoolOf(JsonObject o, string key)
        {
            var n = o[key];
            if (n == null) return false;
            try { return n.GetValue<bool>(); } catch { return false; }
        }

        /// <summary>
        /// 复制一个 JsonNode 的值。
        /// 直接复用节点会抛 "The node already has a parent"（JsonNode 只能挂一个父节点），
        /// 所以跨对象搬运前必须克隆。
        /// </summary>
        private static JsonNode CloneNode(JsonNode n)
        {
            if (n == null) return null;
            try { return JsonNode.Parse(n.ToJsonString()); }
            catch { return null; }
        }

        // ================= 向前端发消息 =================

        private void PushSaveDir()
        {
            var obj = new JsonObject
            {
                ["type"] = "saveDir",
                ["value"] = _settings.EffectiveSaveDir()
            };
            PostJson(obj.ToJsonString());
        }

        private void PostError(string message)
        {
            var obj = new JsonObject
            {
                ["type"] = "error",
                ["message"] = message ?? "未知错误"
            };
            PostJson(obj.ToJsonString());
        }

        /// <summary>把一段 JSON 文本发给前端。UI 线程调用。</summary>
        private void PostJson(string json)
        {
            if (!_webReady || Web.CoreWebView2 == null)
            {
                return;
            }
            try
            {
                Web.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch (Exception ex)
            {
                HostLog.Warn("向前端发送消息失败：" + ex.Message);
            }
        }

        /// <summary>宿主日志 → 前端日志页。</summary>
        private void OnHostLogEntry(string json)
        {
            if (Dispatcher.CheckAccess())
            {
                PostJson(json);
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(() => PostJson(json)));
            }
        }

        // ================= 小工具 =================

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
                // 不是字符串（例如数字），退化成原始 JSON 文本
                return n.ToJsonString().Trim('"');
            }
        }

        /// <summary>把 JSON 值转成代理能理解的字符串形式（数字/布尔按字面量）。</summary>
        private static string ValueText(JsonNode n)
        {
            if (n == null)
            {
                return null;
            }
            try
            {
                var v = n.GetValue<object>();
                if (v is bool b)
                {
                    return b ? "true" : "false";
                }
                if (v is string s)
                {
                    return s;
                }
                if (v is System.Text.Json.JsonElement je)
                {
                    switch (je.ValueKind)
                    {
                        case System.Text.Json.JsonValueKind.True: return "true";
                        case System.Text.Json.JsonValueKind.False: return "false";
                        case System.Text.Json.JsonValueKind.Number: return je.GetRawText();
                        default: return je.ToString();
                    }
                }
                return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                return n.ToJsonString();
            }
        }

        private static string Truncate(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return "";
            }
            return s.Length <= 200 ? s : s.Substring(0, 200) + "…";
        }
    }
}
