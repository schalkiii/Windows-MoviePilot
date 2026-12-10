using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;

namespace MoviePilot_V3.Services
{
    /// <summary>
    /// 加速镜像：GitHub 下载 / git 的加速镜像与 Python 包（pip / uv）的软件源镜像。
    /// 三类能力：
    /// 1. 改写地址：把 GitHub 原始地址改写成「镜像前缀 + 原地址」，官方 PyPI 地址改写成所选软件源；
    /// 2. 注入环境变量：给 pip / uv 子进程注入 PIP_INDEX_URL / UV_DEFAULT_INDEX 等；
    /// 3. 测速并选择：对全部候选（含直连 / 官方源）做真实请求，按首字节耗时选出最快可用项。
    /// 配置取值（app.ini）：
    /// github_mirror / pypi_mirror：auto（用测速结果）/ off（直连或官方源）/ 具体镜像 id；
    /// github_mirror_preferred / pypi_mirror_preferred：测速结果（镜像 id，或 direct / official 表示直连更快）。
    /// </summary>
    public static class MirrorService
    {
        // 测速用的探测地址：GitHub raw 上 MoviePilot 的 version.py（仅 24 字节，含固定标识 APP_VERSION），
        // 能真实代表「下载站点资源 / git 代码」这条链路的可用性与速度
        private const string GithubProbeUrl = "https://raw.githubusercontent.com/jxxghp/MoviePilot/main/version.py";
        private const string GithubProbeExpect = "APP_VERSION";
        // PyPI 软件源用单个包的索引页探测（pip 是任何环境都必然存在的包，页面约 70~110KB，只读前 4KB）
        private const string PackageProbePath = "/pip/";
        private const string PackageProbeExpect = "pip-";

        // 单次测速超时（毫秒）：镜像不可用时应尽快放弃，避免界面长时间等待
        private const int ProbeTimeoutMs = 10000;
        // 探测时最多读取的字节数：拿到首包即足够判断可用性与速度，不必下载完整内容
        private const int ProbeReadBytes = 4096;

        /// <summary>GitHub 加速镜像（前缀式：镜像地址 + GitHub 原始地址）。</summary>
        public sealed class GithubMirror
        {
            public readonly string Id;
            public readonly string Name;
            public readonly string Prefix;
            /// 是否支持 git clone / fetch / ls-remote（实测支持才置 true：面板的代码克隆与版本检测会用到）
            public readonly bool SupportsGit;

            public GithubMirror(string id, string name, string prefix, bool supportsGit)
            {
                Id = id;
                Name = name;
                Prefix = prefix;
                SupportsGit = supportsGit;
            }
        }

        /// <summary>Python 包镜像（PEP 503 简单索引地址）。</summary>
        public sealed class PackageMirror
        {
            public readonly string Id;
            public readonly string Name;
            public readonly string IndexUrl;

            public PackageMirror(string id, string name, string indexUrl)
            {
                Id = id;
                Name = name;
                IndexUrl = indexUrl;
            }
        }

        /// <summary>测速结果（含「直连 / 官方源」这一候选，便于判断镜像是否真的更快）。</summary>
        public sealed class ProbeResult
        {
            public string Id;
            public string Name;
            public bool Ok;
            public long Milliseconds;
            public string Message;

            public override string ToString()
            {
                return Name + "：" + (Ok ? Milliseconds + " 毫秒" : "不可用（" + Message + "）");
            }
        }

        /// <summary>git 专用候选（只保留支持 git 的镜像，其余镜像不参与代码克隆 / 版本检测）。</summary>
        private static readonly GithubMirror[] AllGithubMirrors = new GithubMirror[]
        {
            // 三个镜像均已实测支持 raw 下载与 git ls-remote / fetch（2026-12 实测）
            new GithubMirror("gh-proxy", "gh-proxy.com", "https://gh-proxy.com/", true),
            new GithubMirror("ghproxy", "ghproxy.net", "https://ghproxy.net/", true),
            new GithubMirror("geekertao", "ghfile.geekertao.top", "https://ghfile.geekertao.top/", true)
        };

        private static readonly PackageMirror[] AllPackageMirrors = new PackageMirror[]
        {
            new PackageMirror("aliyun", "阿里云", "https://mirrors.aliyun.com/pypi/simple/"),
            new PackageMirror("huawei", "华为云", "https://repo.huaweicloud.com/repository/pypi/simple/"),
            new PackageMirror("tuna", "清华 TUNA", "https://pypi.tuna.tsinghua.edu.cn/simple/"),
            new PackageMirror("tencent", "腾讯云", "https://mirrors.cloud.tencent.com/pypi/simple/")
        };

        /// <summary>可供界面选择的 GitHub 镜像（含「直连」候选）。</summary>
        public static GithubMirror[] GithubMirrors { get { return AllGithubMirrors; } }

        /// <summary>可供界面选择的 Python 包镜像（含「官方源」候选）。</summary>
        public static PackageMirror[] PackageMirrors { get { return AllPackageMirrors; } }

        // 配置取值：auto / off / 具体镜像 id；非法值按 auto 处理
        public const string ModeAuto = "auto";
        public const string ModeOff = "off";
        // 测速结果里代表「直连更快」的保留值
        public const string PreferredDirect = "direct";
        public const string PreferredOfficial = "official";

        // ==================== 当前生效的镜像 ====================

        /// <summary>当前生效的 GitHub 镜像；直连（关闭 / 测速显示直连更快 / 未测速）返回 null。</summary>
        public static GithubMirror ActiveGithubMirror()
        {
            AppSettings s = AppSettings.Current;
            string mode = NormalizeMode(s.GithubMirror);
            if (mode == ModeOff)
            {
                return null;
            }
            if (mode == ModeAuto)
            {
                string preferred = (s.GithubMirrorPreferred ?? "").Trim();
                if (preferred.Length == 0 || preferred == PreferredDirect)
                {
                    return null; // 未测速或测速显示直连更快：保持官方直连
                }
                return FindGithubMirror(preferred);
            }
            return FindGithubMirror(mode);
        }

        /// <summary>当前生效的 Python 包镜像；官方源（关闭 / 测速显示官方源更快 / 未测速）返回 null。</summary>
        public static PackageMirror ActivePackageMirror()
        {
            AppSettings s = AppSettings.Current;
            string mode = NormalizeMode(s.PypiMirror);
            if (mode == ModeOff)
            {
                return null;
            }
            if (mode == ModeAuto)
            {
                string preferred = (s.PypiMirrorPreferred ?? "").Trim();
                if (preferred.Length == 0 || preferred == PreferredOfficial || preferred == PreferredDirect)
                {
                    return null; // 未测速或官方源更快：不注入，保持默认官方源
                }
                return FindPackageMirror(preferred);
            }
            return FindPackageMirror(mode);
        }

        /// <summary>日志用的一行说明（当前生效的加速方式）。</summary>
        public static string DescribeActive()
        {
            GithubMirror g = ActiveGithubMirror();
            PackageMirror p = ActivePackageMirror();
            return "加速镜像: GitHub " + (g == null ? "直连" : g.Name) +
                   " / Python 包 " + (p == null ? "官方源" : p.Name);
        }

        private static string NormalizeMode(string mode)
        {
            string m = (mode ?? "").Trim().ToLowerInvariant();
            if (m.Length == 0)
            {
                return ModeAuto;
            }
            return m;
        }

        private static GithubMirror FindGithubMirror(string id)
        {
            foreach (GithubMirror m in AllGithubMirrors)
            {
                if (string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    return m;
                }
            }
            return null; // 配置里是已下线的镜像 id：按直连处理，不影响使用
        }

        private static PackageMirror FindPackageMirror(string id)
        {
            foreach (PackageMirror m in AllPackageMirrors)
            {
                if (string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    return m;
                }
            }
            return null;
        }

        /// <summary>界面显示名（找不到返回"—"）。</summary>
        public static string DescribeGithubMirror(string id)
        {
            GithubMirror m = FindGithubMirror(id);
            if (m != null)
            {
                return m.Name;
            }
            return id == PreferredDirect ? "直连（官方）" : "未测速";
        }

        /// <summary>界面显示名（找不到返回"—"）。</summary>
        public static string DescribePackageMirror(string id)
        {
            PackageMirror m = FindPackageMirror(id);
            if (m != null)
            {
                return m.Name;
            }
            return (id == PreferredOfficial || id == PreferredDirect) ? "官方 PyPI" : "未测速";
        }

        // ==================== 地址改写 ====================

        /// <summary>
        /// 把 GitHub 下载地址按当前镜像改写（下载用）；不改写时返回 null，调用方按原地址直连。
        /// 只改写 GitHub 的文件下载域名（github.com / raw.githubusercontent.com / codeload 等）：
        /// api.github.com 等接口地址镜像不支持，保持直连。
        /// </summary>
        public static string RewriteGithubUrl(string url)
        {
            GithubMirror mirror = ActiveGithubMirror();
            if (mirror == null || string.IsNullOrEmpty(url))
            {
                return null;
            }
            if (!IsMirrorableGithubUrl(url))
            {
                return null;
            }
            if (url.IndexOf(mirror.Prefix, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return null; // 已经是镜像地址，避免二次拼接
            }
            return mirror.Prefix + url;
        }

        /// <summary>
        /// 把 GitHub 仓库地址按当前镜像改写（git clone / fetch / ls-remote 用）；不改写时返回 null。
        /// 只有明确支持 git 的镜像才参与改写，避免克隆大仓库时先失败再回退浪费几分钟。
        /// </summary>
        public static string RewriteGitUrl(string url)
        {
            GithubMirror mirror = ActiveGithubMirror();
            if (mirror == null || !mirror.SupportsGit || string.IsNullOrEmpty(url))
            {
                return null;
            }
            if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            {
                return null; // 只处理官方仓库地址（补丁源等自建地址保持原样）
            }
            if (url.IndexOf(mirror.Prefix, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return null;
            }
            return mirror.Prefix + url;
        }

        /// <summary>是否为镜像可加速的 GitHub 文件地址（仓库 / raw / 归档 / release 下载）。</summary>
        private static bool IsMirrorableGithubUrl(string url)
        {
            return url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) ||
                   url.StartsWith("https://raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase) ||
                   url.StartsWith("https://codeload.github.com/", StringComparison.OrdinalIgnoreCase) ||
                   url.StartsWith("https://gist.githubusercontent.com/", StringComparison.OrdinalIgnoreCase) ||
                   url.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase);
        }

        // ==================== pip / uv 环境变量 ====================

        /// <summary>
        /// 按当前生效的 Python 包镜像给子进程注入软件源环境变量（pip 与 uv 同时生效）：
        /// PIP_INDEX_URL（pip）、UV_DEFAULT_INDEX（uv 现行变量）、UV_INDEX_URL（旧版 uv 兼容，新版会忽略告警）。
        /// 未启用镜像时不注入，保持官方源。
        /// </summary>
        public static void ApplyPackageMirrorEnv(IDictionary<string, string> env)
        {
            if (env == null)
            {
                return;
            }
            PackageMirror mirror = ActivePackageMirror();
            if (mirror == null)
            {
                return;
            }
            env["PIP_INDEX_URL"] = mirror.IndexUrl;
            env["UV_DEFAULT_INDEX"] = mirror.IndexUrl;
            env["UV_INDEX_URL"] = mirror.IndexUrl;
            // https 源不需要 trusted-host，但用户若在配置里改填 http 源（自建源）时该设置可避免 pip 拒绝
            Uri uri;
            if (Uri.TryCreate(mirror.IndexUrl, UriKind.Absolute, out uri))
            {
                env["PIP_TRUSTED_HOST"] = uri.Host;
            }
        }

        // ==================== 测速并选择 ====================

        /// <summary>
        /// 测试全部 GitHub 加速候选（含直连），返回按耗时升序排列的结果；不可用的排在最后。
        /// 探测地址为 MoviePilot 官方 raw 文件，与面板实际下载路径一致。
        /// </summary>
        public static List<ProbeResult> TestGithubMirrors(Action<string> log)
        {
            List<ProbeResult> results = new List<ProbeResult>();
            results.Add(Probe("direct", "直连（官方）", GithubProbeUrl, GithubProbeExpect, log));
            foreach (GithubMirror m in AllGithubMirrors)
            {
                results.Add(Probe(m.Id, m.Name, m.Prefix + GithubProbeUrl, GithubProbeExpect, log));
            }
            return SortBySpeed(results);
        }

        /// <summary>测试全部 Python 包候选（含官方源），返回按耗时升序排列的结果。</summary>
        public static List<ProbeResult> TestPackageMirrors(Action<string> log)
        {
            List<ProbeResult> results = new List<ProbeResult>();
            results.Add(Probe(PreferredOfficial, "官方 PyPI", "https://pypi.org/simple" + PackageProbePath, PackageProbeExpect, log));
            foreach (PackageMirror m in AllPackageMirrors)
            {
                results.Add(Probe(m.Id, m.Name, m.IndexUrl.TrimEnd('/') + PackageProbePath, PackageProbeExpect, log));
            }
            return SortBySpeed(results);
        }

        /// <summary>取最快可用项的 id；全部不可用返回空串。</summary>
        public static string PickBest(List<ProbeResult> results)
        {
            if (results == null)
            {
                return "";
            }
            string best = "";
            long bestMs = long.MaxValue;
            foreach (ProbeResult r in results)
            {
                if (r != null && r.Ok && r.Milliseconds < bestMs)
                {
                    bestMs = r.Milliseconds;
                    best = r.Id;
                }
            }
            return best;
        }

        /// <summary>可用项在前按耗时升序、不可用项在后（保持原有相对顺序）。</summary>
        private static List<ProbeResult> SortBySpeed(List<ProbeResult> results)
        {
            List<ProbeResult> sorted = new List<ProbeResult>(results);
            sorted.Sort(delegate(ProbeResult a, ProbeResult b)
            {
                if (a.Ok != b.Ok)
                {
                    return a.Ok ? -1 : 1;
                }
                if (a.Ok && a.Milliseconds != b.Milliseconds)
                {
                    return a.Milliseconds.CompareTo(b.Milliseconds);
                }
                return 0; // 保持原始顺序（List.Sort 不稳定，故仅比较必要字段）
            });
            return sorted;
        }

        /// <summary>
        /// 单次探测：发 GET 请求，记录「发出请求到收到响应头」的耗时（首字节耗时，最能反映访问速度），
        /// 再读少量内容校验确实是目标文件（防止镜像返回错误页 / 登录页而误判可用）。
        /// 复用面板统一的代理设置（系统代理 / 手动 http / 关闭），与后续真实下载走同一链路。
        /// </summary>
        private static ProbeResult Probe(string id, string name, string url, string expectContains, Action<string> log)
        {
            ProbeResult result = new ProbeResult { Id = id, Name = name, Ok = false, Milliseconds = -1 };
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "GET";
                request.AllowAutoRedirect = true;
                request.Timeout = ProbeTimeoutMs;
                request.ReadWriteTimeout = ProbeTimeoutMs;
                request.UserAgent = AppConfig.APP_NAME + "/" + AppConfig.APP_VERSION;
                request.Accept = "*/*";
                string proxyUrl = EnvironmentSetup.BuildProxyUrl(url);
                request.Proxy = proxyUrl == null ? null : new WebProxy(proxyUrl);
                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                {
                    long firstByteMs = sw.ElapsedMilliseconds;
                    int status = (int)response.StatusCode;
                    string head;
                    using (Stream stream = response.GetResponseStream())
                    {
                        byte[] buffer = new byte[ProbeReadBytes];
                        int read = stream == null ? 0 : stream.Read(buffer, 0, buffer.Length);
                        head = read > 0 ? Encoding.UTF8.GetString(buffer, 0, read) : "";
                    }
                    result.Milliseconds = firstByteMs;
                    if (status != 200)
                    {
                        result.Message = "HTTP " + status;
                    }
                    else if (head.Length == 0)
                    {
                        result.Message = "响应为空";
                    }
                    else if (!string.IsNullOrEmpty(expectContains) &&
                             head.IndexOf(expectContains, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        // 镜像返回了错误页 / 拦截页：内容不对，视为不可用
                        result.Message = "内容校验失败（可能被镜像拦截）";
                    }
                    else
                    {
                        result.Ok = true;
                    }
                }
            }
            catch (Exception ex)
            {
                result.Milliseconds = -1;
                result.Message = DescribeProbeError(ex);
            }
            finally
            {
                sw.Stop();
            }
            if (log != null)
            {
                log.Info("镜像测速 " + name + ": " + (result.Ok ? result.Milliseconds + " 毫秒" : "不可用（" + result.Message + "）"));
            }
            return result;
        }

        /// <summary>把探测异常转成简短可读的原因（超时 / 域名解析失败等）。</summary>
        private static string DescribeProbeError(Exception ex)
        {
            WebException wex = ex as WebException;
            if (wex != null)
            {
                if (wex.Status == WebExceptionStatus.Timeout || wex.Status == WebExceptionStatus.RequestCanceled)
                {
                    return "超时";
                }
                if (wex.Status == WebExceptionStatus.NameResolutionFailure)
                {
                    return "域名解析失败";
                }
                HttpWebResponse resp = wex.Response as HttpWebResponse;
                if (resp != null)
                {
                    int status = (int)resp.StatusCode;
                    resp.Dispose();
                    return "HTTP " + status;
                }
            }
            string msg = ex.Message ?? "";
            return msg.Length > 60 ? msg.Substring(0, 60) : msg;
        }
    }
}
