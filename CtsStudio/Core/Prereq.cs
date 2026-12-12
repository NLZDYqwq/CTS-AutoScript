using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace CtsStudio.Core
{
    /// <summary>一次前置探测的结果（纯数据，不涉及界面）。</summary>
    public sealed class PrereqStatus
    {
        /// <summary>定位到的游戏目录；空串表示没找到。</summary>
        public string GameDir = "";

        /// <summary>BepInEx 是否已装（winhttp.dll 且 BepInEx\core\BepInEx.dll 都在）。</summary>
        public bool BepInEx;

        /// <summary>游戏侧是否已部署插件 dll。</summary>
        public bool Plugin;

        /// <summary>WebView2 运行时是否可用。</summary>
        public bool WebView2;

        /// <summary>游戏侧插件 dll 的版本号；取不到时为空串。</summary>
        public string AgentVersion = "";

        /// <summary>无法自动定位等需要告诉用户的中文说明；正常时为空串。</summary>
        public string Message = "";
    }

    /// <summary>安装/卸载过程中推送的一行进度。</summary>
    public sealed class PrereqProgress
    {
        public string Phase = "";
        public string Text = "";
        /// <summary>info | warn | error</summary>
        public string Level = "info";
        /// <summary>true 表示这一条是整条流水线的终态。</summary>
        public bool Done;
        /// <summary>仅在 Done=true 时有意义。</summary>
        public bool Ok;
    }

    /// <summary>安装/卸载的最终结论。</summary>
    public sealed class PrereqResult
    {
        public bool Ok;
        public string Message = "";
        public string GameDir = "";
    }

    /// <summary>
    /// 前置（BepInEx + CtsAgent.dll）的探测、安装、卸载。
    ///
    /// 这里的全部方法都是**同步阻塞**的（动文件、读注册表、解压），
    /// 调用方必须在 Task.Run 里跑，绝不能在 UI 线程直接调。
    /// 进度通过 Action&lt;PrereqProgress&gt; 逐行回调，日志由本类自己写 HostLog。
    ///
    /// 与 deploy\install.ps1（无界面 / 脚本化安装）是**有意保留的双实现**：
    /// 改 BepInEx 版本 / 插件路径 / 配置路径 / 卸载语义必须两边同步，
    /// 跑 CtsStudio\_test\check-prereq-sync.ps1 可机器检查是否分叉。
    /// </summary>
    public static class Prereq
    {
        /// <summary>《从细胞到奇点》的 Steam appid。</summary>
        public const string AppId = "977400";

        /// <summary>用于确认「这个目录确实是游戏根目录」的 exe。</summary>
        public const string GameExeName = "CellToSingularity.exe";

        /// <summary>游戏目录下的默认安装文件夹名（appmanifest 读不出来时的兜底）。</summary>
        public const string DefaultInstallDir = "Cell to Singularity";

        /// <summary>随宿主发布的 BepInEx 官方包文件名。</summary>
        public const string BepInExZipName = "BepInEx_win_x64_5.4.23.5.zip";

        /// <summary>插件 dll 文件名。</summary>
        public const string AgentDllName = "CtsAgent.dll";

        /// <summary>插件配置（卸载时一并删除）。</summary>
        public const string AgentConfigRel = @"BepInEx\config\local.cts.agent.cfg";

        /// <summary>权限不足时给用户的可执行中文提示。</summary>
        public const string ProtectedDirHint =
            "游戏目录在受保护位置，请右键以管理员身份运行 CTS Auto Script 后重试";

        // ================= 探测 =================

        /// <summary>
        /// 探测当前前置状态。<paramref name="gameDirOverride"/> 为用户手动指定的游戏目录（可空）。
        /// 不抛异常：任何一步失败都退化成「未就绪 + 中文说明」。
        /// </summary>
        public static PrereqStatus Probe(string gameDirOverride)
        {
            var st = new PrereqStatus();

            try
            {
                st.GameDir = ResolveGameDir(gameDirOverride) ?? "";
            }
            catch (Exception ex)
            {
                HostLog.Warn("定位游戏目录失败：" + ex.Message);
                st.GameDir = "";
            }

            if (st.GameDir.Length == 0)
            {
                st.Message = "未找到游戏目录，请手动指定";
            }
            else
            {
                try
                {
                    st.BepInEx = HasBepInEx(st.GameDir);
                    string target = Path.Combine(st.GameDir, "BepInEx", "plugins", AgentDllName);
                    st.Plugin = File.Exists(target);
                    if (st.Plugin)
                    {
                        st.AgentVersion = AgentVersionOf(target);
                    }
                }
                catch (Exception ex)
                {
                    HostLog.Warn("检查游戏目录内容失败：" + ex.Message);
                }
            }

            try
            {
                st.WebView2 = HasWebView2();
            }
            catch (Exception ex)
            {
                HostLog.Warn("检测 WebView2 失败：" + ex.Message);
                st.WebView2 = false;
            }

            return st;
        }

        /// <summary>
        /// 定位游戏根目录：先用手动指定（且校验 exe 存在），再读 Steam 库清单。
        /// 找不到返回 null。
        /// </summary>
        public static string ResolveGameDir(string gameDirOverride)
        {
            if (!string.IsNullOrWhiteSpace(gameDirOverride))
            {
                try
                {
                    string dir = gameDirOverride.Trim().Trim('"');
                    if (File.Exists(Path.Combine(dir, GameExeName)))
                    {
                        return Path.GetFullPath(dir);
                    }
                    HostLog.Warn("手动指定的游戏目录里没有 " + GameExeName + "：" + dir);
                }
                catch (Exception ex)
                {
                    HostLog.Warn("手动指定的游戏目录无效：" + ex.Message);
                }
            }

            foreach (string lib in SteamLibraries())
            {
                try
                {
                    string acf = Path.Combine(lib, "steamapps", "appmanifest_" + AppId + ".acf");
                    if (File.Exists(acf))
                    {
                        string text = SafeReadAllText(acf);
                        var m = Regex.Match(text ?? "", "\"installdir\"\\s+\"([^\"]+)\"");
                        if (m.Success)
                        {
                            string dir = Path.Combine(lib, "steamapps", "common", m.Groups[1].Value);
                            if (File.Exists(Path.Combine(dir, GameExeName)))
                            {
                                return Path.GetFullPath(dir);
                            }
                        }
                    }

                    string guess = Path.Combine(lib, "steamapps", "common", DefaultInstallDir);
                    if (File.Exists(Path.Combine(guess, GameExeName)))
                    {
                        return Path.GetFullPath(guess);
                    }
                }
                catch (Exception ex)
                {
                    HostLog.Detail("读取 Steam 库 " + lib + " 失败：" + ex.Message);
                }
            }

            return null;
        }

        /// <summary>所有 Steam 库根目录（注册表 SteamPath + 常见路径 + libraryfolders.vdf 里的 path）。</summary>
        public static List<string> SteamLibraries()
        {
            var roots = new List<string>();

            foreach (string key in new[]
            {
                @"HKEY_CURRENT_USER\Software\Valve\Steam",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam"
            })
            {
                try
                {
                    string p = Registry.GetValue(key, "SteamPath", null) as string;
                    if (!string.IsNullOrWhiteSpace(p))
                    {
                        AddUnique(roots, p.Replace('/', '\\'));
                    }
                }
                catch (Exception ex)
                {
                    HostLog.Detail("读注册表 " + key + " 失败：" + ex.Message);
                }
            }

            foreach (string d in CommonSteamRoots())
            {
                try
                {
                    if (Directory.Exists(d))
                    {
                        AddUnique(roots, d);
                    }
                }
                catch
                {
                    // 路径非法就跳过
                }
            }

            var libs = new List<string>();
            foreach (string root in roots)
            {
                try
                {
                    if (!Directory.Exists(root))
                    {
                        continue;
                    }
                    AddUnique(libs, root);

                    string vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                    if (File.Exists(vdf))
                    {
                        string text = SafeReadAllText(vdf);
                        if (!string.IsNullOrEmpty(text))
                        {
                            foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
                            {
                                string lib = m.Groups[1].Value.Replace("\\\\", "\\");
                                if (Directory.Exists(lib))
                                {
                                    AddUnique(libs, lib);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    HostLog.Detail("扫描 Steam 库 " + root + " 失败：" + ex.Message);
                }
            }

            return libs;
        }

        private static IEnumerable<string> CommonSteamRoots()
        {
            var list = new List<string>();
            try
            {
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (!string.IsNullOrEmpty(pf86))
                {
                    list.Add(Path.Combine(pf86, "Steam"));
                }
                if (!string.IsNullOrEmpty(pf))
                {
                    list.Add(Path.Combine(pf, "Steam"));
                }
            }
            catch
            {
                // 拿不到系统目录就算了
            }

            foreach (string drive in new[] { "C", "D", "E", "F", "G" })
            {
                list.Add(drive + @":\Steam");
                list.Add(drive + @":\SteamLibrary");
            }
            return list;
        }

        /// <summary>BepInEx 存在判定：根目录 winhttp.dll 且 BepInEx\core\BepInEx.dll 都在。</summary>
        public static bool HasBepInEx(string gameDir)
        {
            if (string.IsNullOrEmpty(gameDir))
            {
                return false;
            }
            try
            {
                return File.Exists(Path.Combine(gameDir, "winhttp.dll"))
                    && File.Exists(Path.Combine(gameDir, "BepInEx", "core", "BepInEx.dll"));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>WebView2 运行时检测：先问 WebView2 自己的 API，再查注册表 pv，最后看安装目录。</summary>
        public static bool HasWebView2()
        {
            try
            {
                string v = Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString();
                if (!string.IsNullOrWhiteSpace(v))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                HostLog.Detail("WebView2 API 探测未通过：" + ex.Message);
            }

            const string guid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
            foreach (string baseKey in new[]
            {
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\EdgeUpdate\Clients",
                @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\EdgeUpdate\Clients"
            })
            {
                try
                {
                    string pv = Registry.GetValue(baseKey + "\\" + guid, "pv", null) as string;
                    if (!string.IsNullOrWhiteSpace(pv))
                    {
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    HostLog.Detail("读 WebView2 注册表失败：" + ex.Message);
                }
            }

            try
            {
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                foreach (string root in new[] { pf86, pf })
                {
                    if (!string.IsNullOrEmpty(root) &&
                        Directory.Exists(Path.Combine(root, "Microsoft", "EdgeWebView", "Application")))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // 忽略
            }

            return false;
        }

        /// <summary>
        /// 本地待部署的 CtsAgent.dll：
        /// 发行包布局（&lt;根&gt;\plugins\CtsAgent.dll）优先，再回落程序目录的 plugins。
        /// </summary>
        public static string LocalAgentDll()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var candidates = new List<string>
            {
                Path.Combine(baseDir, "..", "plugins", AgentDllName),
                Path.Combine(baseDir, "plugins", AgentDllName),
                Path.Combine(baseDir, "..", "..", "plugins", AgentDllName),
                Path.Combine(baseDir, "..", "CtsAgent", "bin", "Release", AgentDllName),
                Path.Combine(baseDir, AgentDllName)
            };

            foreach (string c in candidates)
            {
                try
                {
                    string full = Path.GetFullPath(c);
                    if (File.Exists(full))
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

        /// <summary>随宿主发布的 BepInEx zip 位置（找不到返回 null）。</summary>
        public static string FindBepInExZip()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var candidates = new List<string>
            {
                Path.Combine(baseDir, "third_party", BepInExZipName),
                Path.Combine(baseDir, "..", "third_party", BepInExZipName),
                Path.Combine(baseDir, "..", "..", "third_party", BepInExZipName),
                Path.Combine(baseDir, "..", "deploy", "third_party", BepInExZipName),
                Path.Combine(baseDir, "..", "..", "deploy", "third_party", BepInExZipName)
            };

            foreach (string c in candidates)
            {
                try
                {
                    string full = Path.GetFullPath(c);
                    if (File.Exists(full))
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

        /// <summary>游戏进程是否在跑（安装时会占用 dll）。</summary>
        public static bool IsGameRunning()
        {
            try
            {
                string name = Path.GetFileNameWithoutExtension(GameExeName);
                return Process.GetProcessesByName(name).Length > 0;
            }
            catch
            {
                return false;
            }
        }

        // ================= 安装 =================

        /// <summary>
        /// 一键安装前置。步骤顺序固定：定位游戏目录 → BepInEx → 插件 dll → WebView2 → 汇总。
        /// 全程同步阻塞，请放在 Task.Run 里调用；进度逐行回调，日志同时进 HostLog。
        /// </summary>
        public static PrereqResult Install(string gameDirOverride, Action<PrereqProgress> onProgress)
        {
            var result = new PrereqResult();

            void Step(string phase, string text, string level = "info", bool done = false, bool ok = false)
            {
                if (level == "error")
                {
                    HostLog.Error(phase + "：" + text);
                }
                else if (level == "warn")
                {
                    HostLog.Warn(phase + "：" + text);
                }
                else
                {
                    HostLog.Info(phase + "：" + text);
                }
                try
                {
                    onProgress?.Invoke(new PrereqProgress
                    {
                        Phase = phase,
                        Text = text,
                        Level = level,
                        Done = done,
                        Ok = ok
                    });
                }
                catch (Exception ex)
                {
                    HostLog.Warn("推送安装进度失败：" + ex.Message);
                }
            }

            string gameDir = null;

            try
            {
                // ---- ① 定位游戏目录 ----
                Step("定位游戏目录", "正在从 Steam 库清单查找《从细胞到奇点》…");
                gameDir = ResolveGameDir(gameDirOverride);
                result.GameDir = gameDir ?? "";

                if (gameDir == null)
                {
                    string msg = "未找到游戏目录，请手动指定（在 " + AppSettings.ConfigPath +
                                 " 里把 gameDir 设为游戏根目录后重试，或确认游戏已通过 Steam 安装）";
                    Step("定位游戏目录", msg, "error", true, false);
                    result.Ok = false;
                    result.Message = "未找到游戏目录，请手动指定";
                    return result;
                }
                Step("定位游戏目录", "游戏目录：" + gameDir);

                if (IsGameRunning())
                {
                    Step("定位游戏目录", "游戏正在运行，请先完全退出游戏再安装（否则插件 dll 会被占用）", "error", true, false);
                    result.Ok = false;
                    result.Message = "游戏正在运行，请先完全退出游戏";
                    return result;
                }

                // ---- ② 检查 BepInEx ----
                if (HasBepInEx(gameDir))
                {
                    Step("检查 BepInEx", "已安装 BepInEx（winhttp.dll + BepInEx\\core\\BepInEx.dll 均在），跳过解压");
                }
                else
                {
                    string zip = FindBepInExZip();
                    if (zip == null)
                    {
                        Step("检查 BepInEx", "缺少 " + BepInExZipName + "（应随程序放在 third_party 目录），无法自动安装",
                            "error", true, false);
                        result.Ok = false;
                        result.Message = "缺少 BepInEx 安装包";
                        return result;
                    }

                    Step("检查 BepInEx", "正在释放 " + BepInExZipName + " → " + gameDir);
                    try
                    {
                        ZipFile.ExtractToDirectory(zip, gameDir, true);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        Step("检查 BepInEx", ProtectedDirHint, "error", true, false);
                        result.Ok = false;
                        result.Message = ProtectedDirHint;
                        return result;
                    }
                    catch (Exception ex)
                    {
                        Step("检查 BepInEx", "解压失败：" + ex.Message + "（压缩包可能损坏或磁盘空间不足）", "error", true, false);
                        result.Ok = false;
                        result.Message = "解压 BepInEx 失败：" + ex.Message;
                        return result;
                    }

                    if (!HasBepInEx(gameDir))
                    {
                        Step("检查 BepInEx", "解压后校验失败：winhttp.dll 或 BepInEx\\core\\BepInEx.dll 不存在，请手动检查游戏目录",
                            "error", true, false);
                        result.Ok = false;
                        result.Message = "BepInEx 解压后校验失败";
                        return result;
                    }
                    Step("检查 BepInEx", "BepInEx 安装完成");
                }

                // ---- ③ 比对并复制插件 dll ----
                string src = LocalAgentDll();
                if (src == null)
                {
                    Step("安装插件", "找不到 " + AgentDllName + "（应放在 " +
                        Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "plugins")) +
                        " 或程序目录下的 plugins）", "error", true, false);
                    result.Ok = false;
                    result.Message = "缺少 " + AgentDllName;
                    return result;
                }

                string pluginsDir = Path.Combine(gameDir, "BepInEx", "plugins");
                string target = Path.Combine(pluginsDir, AgentDllName);
                Step("安装插件", "插件源：" + src);

                try
                {
                    Directory.CreateDirectory(pluginsDir);

                    if (File.Exists(target) && SameFile(src, target))
                    {
                        Step("安装插件", "游戏侧已是最新版本，跳过复制 → " + target);
                    }
                    else
                    {
                        if (File.Exists(target))
                        {
                            File.Copy(target, target + ".bak", true);
                            Step("安装插件", "旧版本已备份为 " + AgentDllName + ".bak");
                        }
                        File.Copy(src, target, true);

                        if (!SameFile(src, target))
                        {
                            Step("安装插件", "复制后哈希不一致，请检查磁盘或杀毒软件拦截", "error", true, false);
                            result.Ok = false;
                            result.Message = "插件复制后哈希校验失败";
                            return result;
                        }
                        Step("安装插件", "CtsAgent.dll 已部署（哈希校验通过）→ " + target);
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    Step("安装插件", ProtectedDirHint, "error", true, false);
                    result.Ok = false;
                    result.Message = ProtectedDirHint;
                    return result;
                }
                catch (IOException ex)
                {
                    Step("安装插件", "写入插件失败：" + ex.Message + "（游戏是否仍在运行？）", "error", true, false);
                    result.Ok = false;
                    result.Message = "写入插件失败：" + ex.Message;
                    return result;
                }

                // ---- ④ 检查 WebView2 ----
                if (HasWebView2())
                {
                    Step("检查 WebView2", "WebView2 运行时已安装");
                }
                else
                {
                    Step("检查 WebView2",
                        "未检测到 WebView2 运行时，宿主界面会打不开；请安装 Evergreen Runtime：" +
                        "https://developer.microsoft.com/microsoft-edge/webview2/", "warn");
                }

                // ---- ⑤ 汇总 ----
                Step("完成", "前置已就绪：BepInEx 与 CtsAgent.dll 均已部署到 " + gameDir, "info", true, true);
                result.Ok = true;
                result.Message = "";
                return result;
            }
            catch (UnauthorizedAccessException)
            {
                Step("安装失败", ProtectedDirHint, "error", true, false);
                result.Ok = false;
                result.Message = ProtectedDirHint;
                return result;
            }
            catch (Exception ex)
            {
                Step("安装失败", "安装过程中出现未预期错误：" + ex.Message, "error", true, false);
                HostLog.Error("一键安装前置异常", ex);
                result.Ok = false;
                result.Message = "安装失败：" + ex.Message;
                return result;
            }
        }

        // ================= 卸载 =================

        /// <summary>
        /// 卸载前置。
        /// mode="plugin"：只删插件 dll、.bak 与插件配置；
        /// mode="all"：在此基础上再删 winhttp.dll / doorstop_config.ini / .doorstop_version /
        /// changelog.txt 与整个 BepInEx 目录。
        /// </summary>
        public static PrereqResult Uninstall(string mode, string gameDirOverride, Action<PrereqProgress> onProgress)
        {
            var result = new PrereqResult();
            bool all = string.Equals((mode ?? "").Trim(), "all", StringComparison.OrdinalIgnoreCase);

            void Step(string phase, string text, string level = "info", bool done = false, bool ok = false)
            {
                if (level == "error")
                {
                    HostLog.Error(phase + "：" + text);
                }
                else if (level == "warn")
                {
                    HostLog.Warn(phase + "：" + text);
                }
                else
                {
                    HostLog.Info(phase + "：" + text);
                }
                try
                {
                    onProgress?.Invoke(new PrereqProgress
                    {
                        Phase = phase,
                        Text = text,
                        Level = level,
                        Done = done,
                        Ok = ok
                    });
                }
                catch (Exception ex)
                {
                    HostLog.Warn("推送卸载进度失败：" + ex.Message);
                }
            }

            try
            {
                Step("定位游戏目录", "正在定位游戏目录…");
                string gameDir = ResolveGameDir(gameDirOverride);
                result.GameDir = gameDir ?? "";
                if (gameDir == null)
                {
                    Step("定位游戏目录", "未找到游戏目录，请手动指定", "error", true, false);
                    result.Ok = false;
                    result.Message = "未找到游戏目录，请手动指定";
                    return result;
                }
                Step("定位游戏目录", "游戏目录：" + gameDir);

                if (IsGameRunning())
                {
                    Step("定位游戏目录", "游戏正在运行，请先完全退出游戏再卸载（否则插件 dll 会被占用）", "error", true, false);
                    result.Ok = false;
                    result.Message = "游戏正在运行，请先完全退出游戏";
                    return result;
                }

                // ---- 插件本体 ----
                string pluginsDir = Path.Combine(gameDir, "BepInEx", "plugins");
                DeleteFile(Step, "卸载插件", Path.Combine(pluginsDir, AgentDllName), AgentDllName);
                DeleteFile(Step, "卸载插件", Path.Combine(pluginsDir, AgentDllName + ".bak"), AgentDllName + ".bak");
                DeleteFile(Step, "卸载插件", Path.Combine(gameDir, AgentConfigRel), "插件配置 local.cts.agent.cfg");

                if (!all)
                {
                    Step("完成", "插件已卸载；BepInEx 本体保留（游戏里可能有别的 mod 在用）", "info", true, true);
                    result.Ok = true;
                    return result;
                }

                // ---- 连 BepInEx 一起 ----
                Step("移除 BepInEx", "这会一并停用游戏里所有依赖 BepInEx 的 mod", "warn");
                foreach (string item in new[] { "winhttp.dll", "doorstop_config.ini", ".doorstop_version", "changelog.txt" })
                {
                    DeleteFile(Step, "移除 BepInEx", Path.Combine(gameDir, item), item);
                }

                string bep = Path.Combine(gameDir, "BepInEx");
                try
                {
                    if (Directory.Exists(bep))
                    {
                        Directory.Delete(bep, true);
                        Step("移除 BepInEx", "已删除 BepInEx 目录");
                    }
                    else
                    {
                        Step("移除 BepInEx", "BepInEx 目录本来就不在，跳过");
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    Step("移除 BepInEx", ProtectedDirHint, "error", true, false);
                    result.Ok = false;
                    result.Message = ProtectedDirHint;
                    return result;
                }
                catch (Exception ex)
                {
                    Step("移除 BepInEx", "删除 BepInEx 目录失败：" + ex.Message + "（游戏是否仍在运行？）", "error", true, false);
                    result.Ok = false;
                    result.Message = "删除 BepInEx 目录失败：" + ex.Message;
                    return result;
                }

                Step("完成", "插件与 BepInEx 均已从 " + gameDir + " 移除", "info", true, true);
                result.Ok = true;
                return result;
            }
            catch (UnauthorizedAccessException)
            {
                Step("卸载失败", ProtectedDirHint, "error", true, false);
                result.Ok = false;
                result.Message = ProtectedDirHint;
                return result;
            }
            catch (Exception ex)
            {
                Step("卸载失败", "卸载过程中出现未预期错误：" + ex.Message, "error", true, false);
                HostLog.Error("卸载前置异常", ex);
                result.Ok = false;
                result.Message = "卸载失败：" + ex.Message;
                return result;
            }
        }

        /// <summary>删一个文件：不存在就跳过（info），删掉就记一行，权限不足给出中文指引。</summary>
        private static void DeleteFile(Action<string, string, string, bool, bool> step, string phase, string path, string label)
        {
            try
            {
                if (!File.Exists(path))
                {
                    step(phase, label + " 本来就不在，跳过： " + path, "info", false, false);
                    return;
                }
                File.Delete(path);
                step(phase, "已删除 " + label + " → " + path, "info", false, false);
            }
            catch (UnauthorizedAccessException)
            {
                // 这里不标 done：终态由外层 catch 统一发一条，免得前端收到两个「结束」
                step(phase, ProtectedDirHint + "（当前目标是 " + path + "）", "error", false, false);
                throw;
            }
            catch (Exception ex)
            {
                step(phase, "删除 " + label + " 失败：" + ex.Message, "error", false, false);
                throw;
            }
        }

        // ================= 小工具 =================

        private static void AddUnique(List<string> list, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }
            foreach (string s in list)
            {
                if (string.Equals(s, value, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            list.Add(value);
        }

        private static string SafeReadAllText(string path)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                HostLog.Detail("读取文件失败 " + path + "：" + ex.Message);
                return null;
            }
        }

        private static string AgentVersionOf(string dllPath)
        {
            try
            {
                var an = System.Reflection.AssemblyName.GetAssemblyName(dllPath);
                return an.Version == null ? "" : an.Version.ToString(3);
            }
            catch
            {
                // 非托管或损坏的 dll：版本留空，不影响其它判定
                return "";
            }
        }

        private static bool SameFile(string a, string b)
        {
            try
            {
                return string.Equals(Sha256(a), Sha256(b), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                HostLog.Detail("哈希比对失败：" + ex.Message);
                return false;
            }
        }

        private static string Sha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
            }
        }
    }
}
