using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace MyDock
{
    // 一次「检查更新」的结果
    internal class RelInfo
    {
        public bool Ok;
        public string Error = "";
        public string Tag = "";       // v1.3.0
        public string Ver = "";       // 1.3.0
        public string Notes = "";     // Release 说明
        public string Url = "";       // 资产下载地址
        public string UrlApi = "";    // 资产 API 地址（直连被拦时的备选）
        public long Size;
        public string Sha256 = "";
        public bool Newer;
    }

    // 在线更新：查 GitHub Releases → 下载到 xxx.exe.new → SHA256 校验 → 交给批处理改名替换并重启。
    // 之所以不自己直接覆盖 exe：Windows 不允许改写正在运行的可执行文件，但允许改名，
    // 所以必须退出当前进程，由外部脚本完成「旧文件改名 → 新文件顶上 → 启动」。
    internal static class Upd
    {
        public const string Repo = "jphrcjy-hub/MyDock";
        public const string ApiUrl = "https://api.github.com/repos/jphrcjy-hub/MyDock/releases/latest";
        public const string ReleasesPage = "https://github.com/jphrcjy-hub/MyDock/releases";

        public static readonly string Ver = ReadVer();

        private static string ReadVer()
        {
            try
            {
                Version v = typeof(Upd).Assembly.GetName().Version;
                if (v == null) return "0.0.0";
                return v.Major + "." + v.Minor + "." + Math.Max(0, v.Build);
            }
            catch { return "0.0.0"; }
        }

        public static bool HasArg(string[] args, string name)
        {
            foreach (string a in args)
                if (a != null && string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // .NET Framework 4.x 默认只跑 TLS 1.0，GitHub 要求 TLS 1.2 及以上，不显式打开会一直握手失败
        public static void PrepTls()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288; }
            catch { }
            try { ServicePointManager.Expect100Continue = false; }
            catch { }
        }

        // ------------------------------------------------------------ 检查
        public static RelInfo Check(int timeoutMs)
        {
            RelInfo ri = new RelInfo();
            try
            {
                PrepTls();
                string j = Get(ApiUrl, "application/vnd.github+json", timeoutMs);
                ri.Tag = JStr(j, "tag_name");
                if (string.IsNullOrEmpty(ri.Tag)) { ri.Error = "响应里没有 tag_name"; return ri; }
                ri.Ver = ri.Tag.TrimStart('v', 'V');
                ri.Notes = JStr(j, "body");
                ri.Url = AssetUrl(j);
                ri.UrlApi = AssetApiUrl(j);
                ri.Size = ToLong(JLong(j, "size"));
                ri.Sha256 = Digest(j);
                if (string.IsNullOrEmpty(ri.Sha256)) ri.Sha256 = ShaFromNotes(ri.Notes);
                ri.Newer = IsNewer(ri.Ver);
                if (string.IsNullOrEmpty(ri.Url) && string.IsNullOrEmpty(ri.UrlApi))
                    ri.Error = "这个版本没有挂 exe 附件";
                ri.Ok = string.IsNullOrEmpty(ri.Error);
            }
            catch (Exception ex) { ri.Error = Describe(ex); }
            return ri;
        }

        public static bool IsNewer(string ver)
        {
            try
            {
                Version cur = typeof(Upd).Assembly.GetName().Version;
                Version rem = new Version(ver);
                return rem > cur;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------ 下载 / 校验
        // 成功返回 null，失败返回原因
        public static string Download(string url, string dest, Action<int> progress, int connectTimeoutMs)
        {
            try
            {
                PrepTls();
                if (string.IsNullOrEmpty(url)) return "没有下载地址";
                string part = dest + ".part";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = "MyDock/" + Ver;
                req.Timeout = connectTimeoutMs;
                req.ReadWriteTimeout = 30000;
                req.AllowAutoRedirect = true;
                req.KeepAlive = false;
                using (WebResponse resp = req.GetResponse())
                using (Stream s = resp.GetResponseStream())
                {
                    long total = resp.ContentLength;
                    using (FileStream fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        byte[] buf = new byte[16384];
                        long got = 0;
                        int last = -1, n;
                        while ((n = s.Read(buf, 0, buf.Length)) > 0)
                        {
                            fs.Write(buf, 0, n);
                            got += n;
                            if (total > 0)
                            {
                                int p = (int)(got * 100 / total);
                                if (p != last) { last = p; if (progress != null) progress(p); }
                            }
                        }
                    }
                }
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(part, dest);
                return null;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(dest + ".part")) File.Delete(dest + ".part"); } catch { }
                return Describe(ex);
            }
        }

        public static string Sha(string file)
        {
            try
            {
                using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(fs);
                    StringBuilder sb = new StringBuilder(h.Length * 2);
                    foreach (byte b in h) sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }

        // ------------------------------------------------------------ 替换并重启
        // 生成的批处理会等本进程退出 → 旧文件改名 .old → 新文件顶上 → 启动 → 删掉 .old。
        // 任何一步失败都回滚，不会留下「exe 没了」的状态。
        public static string Apply(string exePath, string newPath)
        {
            try
            {
                if (!File.Exists(newPath)) return "新文件不存在";
                string script = Path.Combine(Path.GetTempPath(), "mydock_update.bat");
                string log = exePath + ".update.log";
                string[] lines = new string[]
                {
                    "@echo off",
                    "setlocal",
                    "set \"EXE=" + exePath + "\"",
                    "set \"NEW=" + newPath + "\"",
                    "set \"BAK=" + exePath + ".old\"",
                    ">>\"" + log + "\" echo [%date% %time%] 等待旧进程退出",
                    ":wait",
                    "tasklist /fi \"imagename eq MyDock.exe\" 2>nul | find /i \"MyDock.exe\" >nul",
                    "if not errorlevel 1 (",
                    "  ping -n 2 127.0.0.1 >nul",
                    "  goto wait",
                    ")",
                    ">>\"" + log + "\" echo [%date% %time%] 旧进程已退出，开始替换",
                    "move /y \"%EXE%\" \"%BAK%\" >nul 2>&1",
                    "if errorlevel 1 goto fail",
                    "move /y \"%NEW%\" \"%EXE%\" >nul 2>&1",
                    "if errorlevel 1 goto rollback",
                    ">>\"" + log + "\" echo [%date% %time%] 替换成功，启动新版本",
                    "start \"\" \"%EXE%\"",
                    "ping -n 3 127.0.0.1 >nul",
                    "del \"%BAK%\" >nul 2>&1",
                    "del \"%~f0\" >nul 2>&1",
                    "exit /b 0",
                    ":rollback",
                    ">>\"" + log + "\" echo [%date% %time%] 新文件落位失败，回滚",
                    "move /y \"%BAK%\" \"%EXE%\" >nul 2>&1",
                    ":fail",
                    ">>\"" + log + "\" echo [%date% %time%] 替换失败，新文件留在 \"" + newPath + "\"",
                    "del \"%~f0\" >nul 2>&1",
                    "exit /b 1"
                };
                // 用系统 ANSI 编码写，中文路径在 cmd 里才认得
                File.WriteAllText(script, string.Join("\r\n", lines) + "\r\n", Encoding.Default);
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c call \"" + script + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.WorkingDirectory = Path.GetDirectoryName(exePath);
                Process.Start(psi);
                return null;
            }
            catch (Exception ex) { return Describe(ex); }
        }

        // ------------------------------------------------------------ 命令行入口（便于排查与自动化）
        public static int CliCheck()
        {
            RelInfo ri = Check(15000);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("local=" + Ver);
            sb.AppendLine("ok=" + ri.Ok);
            if (!ri.Ok) sb.AppendLine("error=" + ri.Error);
            sb.AppendLine("remote_tag=" + ri.Tag);
            sb.AppendLine("remote_ver=" + ri.Ver);
            sb.AppendLine("newer=" + ri.Newer);
            sb.AppendLine("size=" + ri.Size);
            sb.AppendLine("sha256=" + ri.Sha256);
            sb.AppendLine("url=" + ri.Url);
            sb.AppendLine("url_api=" + ri.UrlApi);
            string path = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "update_check.txt");
            try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch { }
            Log.Write("update check(cli) " + sb.ToString().Replace("\r\n", " | "));
            return ri.Ok ? 0 : 1;
        }

        // 强制走一次下载 + 校验 + 替换（不比对版本），用于自测与手工修复
        public static int CliApply(string forceUrl)
        {
            RelInfo ri = Check(15000);
            string url = forceUrl;
            string sha = ri.Sha256;
            if (string.IsNullOrEmpty(url))
            {
                if (!ri.Ok) { Log.Write("update apply: 检查失败 " + ri.Error); return 1; }
                url = string.IsNullOrEmpty(ri.Url) ? ri.UrlApi : ri.Url;
            }
            else if (!string.Equals(url, ri.Url, StringComparison.OrdinalIgnoreCase))
            {
                // 自己指定的地址没有可信摘要可比，只做完整性记录，不做强校验
                sha = null;
            }
            string exe = Application.ExecutablePath;
            string newPath = exe + ".new";
            string err = Download(url, newPath, null, 30000);
            if (err != null) { Log.Write("update apply: 下载失败 " + err); return 1; }
            string got = Sha(newPath);
            Log.Write("update apply: 下载完成 " + newPath + " sha=" + got);
            if (!string.IsNullOrEmpty(sha) && !string.Equals(sha, got, StringComparison.OrdinalIgnoreCase))
            {
                Log.Write("update apply: SHA256 不匹配，放弃（期望 " + sha + "）");
                try { File.Delete(newPath); } catch { }
                return 1;
            }
            err = Apply(exe, newPath);
            if (err != null) { Log.Write("update apply: 替换失败 " + err); return 1; }
            Log.Write("update apply: 已交给替换脚本，本进程退出");
            return 0;
        }

        // ------------------------------------------------------------ HTTP / JSON 小工具
        private static string Get(string url, string accept, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "MyDock/" + Ver + " (" + Repo + ")";
            if (accept != null) req.Accept = accept;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.KeepAlive = false;
            req.AllowAutoRedirect = true;
            using (WebResponse resp = req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            using (StreamReader r = new StreamReader(s, Encoding.UTF8))
                return r.ReadToEnd();
        }

        private static string Describe(Exception ex)
        {
            if (ex is WebException)
            {
                WebException we = (WebException)ex;
                if (we.Status == WebExceptionStatus.NameResolutionFailure) return "域名解析失败（网络不通）";
                if (we.Status == WebExceptionStatus.ConnectFailure) return "连接失败（443 被拦或断网）";
                if (we.Status == WebExceptionStatus.Timeout) return "连接超时";
                if (we.Response != null)
                {
                    try
                    {
                        HttpWebResponse hr = we.Response as HttpWebResponse;
                        if (hr != null) return "HTTP " + (int)hr.StatusCode + " " + hr.StatusDescription;
                    }
                    catch { }
                }
                return we.Status.ToString();
            }
            return ex.GetType().Name + " " + ex.Message;
        }

        // 从 JSON 里取字符串值：只处理这种扁平结构，因此没必要引第三方 JSON 库
        private static string JStr(string json, string key)
        {
            if (json == null) return null;
            int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return null;
            return ReadStr(json, i);
        }

        private static long ToLong(string s)
        {
            long n;
            if (long.TryParse(s, out n)) return n;
            return 0;
        }

        private static string JLong(string json, string key)
        {
            if (json == null) return "0";
            int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return "0";
            i = json.IndexOf(':', i);
            if (i < 0) return "0";
            StringBuilder sb = new StringBuilder();
            for (int k = i + 1; k < json.Length; k++)
            {
                char c = json[k];
                if (c >= '0' && c <= '9') sb.Append(c);
                else if (sb.Length > 0) break;
                else if (c == '-' || char.IsWhiteSpace(c)) continue;
                else break;
            }
            return sb.Length == 0 ? "0" : sb.ToString();
        }

        private static string ReadStr(string json, int keyIndex)
        {
            int i = json.IndexOf(':', keyIndex);
            if (i < 0) return null;
            i++;
            while (i < json.Length && (json[i] == ' ' || json[i] == '\t' || json[i] == '\r' || json[i] == '\n')) i++;
            if (i >= json.Length || json[i] != '"') return null;
            i++;
            StringBuilder sb = new StringBuilder();
            while (i < json.Length)
            {
                char c = json[i];
                if (c == '\\' && i + 1 < json.Length)
                {
                    char n = json[i + 1];
                    if (n == 'n') sb.Append('\n');
                    else if (n == 'r') sb.Append('\r');
                    else if (n == 't') sb.Append('\t');
                    else if (n == 'u' && i + 5 < json.Length) { i += 6; continue; }   // 极少见的 \uXXXX 直接跳过
                    else sb.Append(n);
                    i += 2;
                }
                else if (c == '"') break;
                else { sb.Append(c); i++; }
            }
            return sb.ToString();
        }

        private static string AssetUrl(string j)
        {
            string best = null;
            int p = 0;
            while (true)
            {
                int i = j.IndexOf("\"browser_download_url\"", p, StringComparison.Ordinal);
                if (i < 0) break;
                string u = ReadStr(j, i);
                if (u != null && u.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return u;
                if (best == null && u != null) best = u;
                p = i + 20;
            }
            return best;
        }

        private static string AssetApiUrl(string j)
        {
            int u = j.IndexOf("\"browser_download_url\"", StringComparison.Ordinal);
            while (u >= 0)
            {
                string s = ReadStr(j, u);
                if (s != null && s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) break;
                u = j.IndexOf("\"browser_download_url\"", u + 20, StringComparison.Ordinal);
            }
            if (u < 0) return "";
            // 资产对象里 "url": ".../releases/assets/<id>" 一定排在 browser_download_url 之前，
            // 而且中间隔着上传者信息，距离可能上千字符——所以直接回找最近的 /releases/assets/，
            // 不再用固定窗口去猜 "id":（那会抓到 release 自己的 id，校验脚本就下错文件）
            const string mark = "/releases/assets/";
            int k = j.LastIndexOf(mark, u, StringComparison.Ordinal);
            if (k < 0) return "";
            int st = k + mark.Length;
            int en = st;
            while (en < j.Length && j[en] >= '0' && j[en] <= '9') en++;
            if (en == st) return "";
            return "https://api.github.com/repos/" + Repo + "/releases/assets/" + j.Substring(st, en - st);
        }

        // 发布说明里写的 SHA256: xxxx（区分大小写无所谓）
        private static string ShaFromNotes(string notes)
        {
            if (string.IsNullOrEmpty(notes)) return "";
            int i = notes.IndexOf("SHA256", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return "";
            StringBuilder sb = new StringBuilder();
            for (int k = i + 6; k < notes.Length && sb.Length < 64; k++)
            {
                char c = notes[k];
                if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')) sb.Append(c);
                else if (sb.Length > 0) break;
            }
            return sb.Length == 64 ? sb.ToString() : "";
        }

        private static string Digest(string j)
        {
            string d = JStr(j, "digest");
            if (string.IsNullOrEmpty(d)) return "";
            if (d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) d = d.Substring(7);
            return d.Length == 64 ? d : "";
        }
    }
}
