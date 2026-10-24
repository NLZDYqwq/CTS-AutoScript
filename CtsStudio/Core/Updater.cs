using System;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace CtsStudio.Core
{
    /// <summary>一次检查更新的结论（对应前端 updateResult）。</summary>
    public sealed class UpdateResult
    {
        /// <summary>unconfigured | latest | available | error</summary>
        public string State = "unconfigured";
        public string Current = "";
        public string Latest = "";
        public string Url = "";
        public string Message = "";
    }

    /// <summary>
    /// 按 GitHub Releases 检查更新。
    ///
    /// 只做「查」不做「装」：给出最新版本号与页面地址，由用户自己点开下载。
    /// 未配置 repo 时一次请求都不发；网络失败只回报 error，绝不抛异常给界面。
    /// </summary>
    public static class Updater
    {
        /// <summary>请求超时（GitHub API 被墙时不能把界面拖住）。</summary>
        private const int TimeoutMs = 10000;

        /// <summary>当前宿主版本（与 csproj 的 &lt;Version&gt; 一致，取程序集版本）。</summary>
        public static string CurrentVersion()
        {
            try
            {
                var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                return v == null ? "0.0.0" : v.ToString(3);
            }
            catch
            {
                return "0.0.0";
            }
        }

        /// <summary>
        /// 检查更新。<paramref name="repo"/> 形如 "owner/repo"，空串表示未配置（不发请求）。
        /// 全程可能阻塞十几秒，调用方必须在 Task.Run 里跑。
        /// </summary>
        public static async Task<UpdateResult> CheckAsync(string repo)
        {
            var r = new UpdateResult { Current = CurrentVersion() };

            string ownerRepo = (repo ?? "").Trim().Trim('/');
            if (ownerRepo.Length == 0)
            {
                r.State = "unconfigured";
                r.Message = "未配置更新仓库（在设置里填 owner/repo 后启用检查更新）";
                return r;
            }

            if (!IsValidRepo(ownerRepo))
            {
                r.State = "error";
                r.Message = "更新仓库格式不正确，应为 owner/repo，当前为：" + ownerRepo;
                return r;
            }

            try
            {
                using (var http = new HttpClient())
                {
                    http.Timeout = TimeSpan.FromMilliseconds(TimeoutMs);
                    // GitHub API 强制要求 User-Agent，缺了直接 403
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("CtsStudio/" + CurrentVersion());
                    http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

                    string url = "https://api.github.com/repos/" + ownerRepo + "/releases/latest";
                    HostLog.Info("检查更新：GET " + url);

                    string body;
                    using (var resp = await http.GetAsync(url).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            r.State = "error";
                            r.Message = "检查更新失败：GitHub 返回 HTTP " + (int)resp.StatusCode +
                                        (string.IsNullOrEmpty(resp.ReasonPhrase) ? "" : " " + resp.ReasonPhrase);
                            HostLog.Warn(r.Message);
                            return r;
                        }
                        body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }

                    JsonNode node;
                    try
                    {
                        node = JsonNode.Parse(body);
                    }
                    catch (Exception ex)
                    {
                        r.State = "error";
                        r.Message = "检查更新失败：返回内容不是合法 JSON（" + ex.Message + "）";
                        HostLog.Warn(r.Message);
                        return r;
                    }

                    var obj = node as JsonObject;
                    if (obj == null)
                    {
                        r.State = "error";
                        r.Message = "检查更新失败：GitHub 未返回 release 对象（仓库可能还没有 Release）";
                        HostLog.Warn(r.Message);
                        return r;
                    }

                    string tag = Str(obj, "tag_name");
                    r.Url = Str(obj, "html_url");
                    r.Latest = NormalizeVersion(tag);

                    if (r.Latest.Length == 0)
                    {
                        r.State = "error";
                        r.Message = "检查更新失败：无法从 tag \"" + tag + "\" 解析版本号";
                        HostLog.Warn(r.Message);
                        return r;
                    }

                    Version cur;
                    Version lat;
                    if (!TryParseVersion(r.Current, out cur) || !TryParseVersion(r.Latest, out lat))
                    {
                        // 解析不出来就不判定「有新版本」，避免把用户骗去下旧包
                        r.State = "error";
                        r.Message = "检查更新失败：版本号无法比较（当前 " + r.Current + "，最新 " + r.Latest + "）";
                        HostLog.Warn(r.Message);
                        return r;
                    }

                    if (lat > cur)
                    {
                        r.State = "available";
                        r.Message = "发现新版本 " + r.Latest + "（当前 " + r.Current + "）";
                    }
                    else
                    {
                        r.State = "latest";
                        r.Message = "已是最新版本（" + r.Current + "）";
                        r.Latest = r.Current;
                    }
                    HostLog.Info(r.Message);
                    return r;
                }
            }
            catch (TaskCanceledException)
            {
                r.State = "error";
                r.Message = "检查更新超时（" + (TimeoutMs / 1000) + " 秒），请检查网络后重试";
                HostLog.Warn(r.Message);
                return r;
            }
            catch (HttpRequestException ex)
            {
                r.State = "error";
                r.Message = "检查更新失败：无法连接 GitHub（" + ex.Message + "）";
                HostLog.Warn(r.Message);
                return r;
            }
            catch (Exception ex)
            {
                r.State = "error";
                r.Message = "检查更新失败：" + ex.Message;
                HostLog.Error("检查更新异常", ex);
                return r;
            }
        }

        /// <summary>owner/repo 的粗校验：一段、斜杠、一段，不含空白。</summary>
        private static bool IsValidRepo(string s)
        {
            if (string.IsNullOrWhiteSpace(s))
            {
                return false;
            }
            int slash = s.IndexOf('/');
            if (slash <= 0 || slash != s.LastIndexOf('/') || slash == s.Length - 1)
            {
                return false;
            }
            foreach (char c in s)
            {
                if (char.IsWhiteSpace(c))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>"v1.3.0" / "1.3.0-beta.1" → "1.3.0"；无法归一化返回空串。</summary>
        private static string NormalizeVersion(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                return "";
            }
            string s = tag.Trim();
            if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V'))
            {
                s = s.Substring(1);
            }
            int cut = s.IndexOfAny(new[] { '-', '+' });
            if (cut >= 0)
            {
                s = s.Substring(0, cut);
            }
            Version v;
            return TryParseVersion(s, out v) ? v.ToString(3) : "";
        }

        /// <summary>尽力解析版本号：允许 1 / 1.2 / 1.2.3 三种写法，失败返回 false。</summary>
        private static bool TryParseVersion(string s, out Version v)
        {
            v = null;
            if (string.IsNullOrWhiteSpace(s))
            {
                return false;
            }
            string t = s.Trim();
            if (t.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                t = t.Substring(1);
            }
            if (Version.TryParse(t, out v))
            {
                return true;
            }
            // "1.3" 这种两段式补一个 .0，与 "1.3.0" 等价
            if (t.IndexOf('.') > 0 && t.Split('.').Length == 2 && Version.TryParse(t + ".0", out v))
            {
                return true;
            }
            return false;
        }

        private static string Str(JsonObject o, string key)
        {
            var n = o[key];
            if (n == null)
            {
                return "";
            }
            try
            {
                return n.GetValue<string>() ?? "";
            }
            catch
            {
                return "";
            }
        }
    }
}
