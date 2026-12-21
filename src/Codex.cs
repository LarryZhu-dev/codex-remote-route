using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace RemoteRoute
{
    internal sealed class CodexException : Exception
    {
        public CodexException(string safeMessage) : base(safeMessage) { }
    }

    internal sealed class CoreStatus
    {
        public string Account = "unknown";
        public string Provider;
        public int Trusted = -1;
        public int Registered = -1;
        public bool Entered;
        public bool Local;
    }

    internal sealed class Codex
    {
        const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
        const string Market = "codex-remote-windows";
        const string Id = "android-remote@" + Market;
        const string VersionName = "2.0.0";
        const int BufferTooSmall = 122;
        readonly string home;
        readonly string root;
        static readonly Encoding Utf8 = new UTF8Encoding(false);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int GetPackagesByPackageFamily(string family, ref uint count,
            IntPtr packageNames, ref uint bufferLength, IntPtr buffer);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int GetPackagePathByFullName(string name, ref uint length,
            [Out] StringBuilder buffer);

        public Codex(string home, string marketplaceRoot)
        {
            try
            {
                this.home = NormalPath(home);
                this.root = NormalPath(marketplaceRoot);
            }
            catch (Exception)
            {
                throw new CodexException("无法定位 Codex 或插件目录。");
            }
        }

        static string NormalPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) throw new ArgumentException();
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path.Substring(4);
            string full = Path.GetFullPath(path);
            return full.Length > 3 ? full.TrimEnd('\\', '/') : full;
        }

        static bool Same(string path, string expected)
        {
            return !String.IsNullOrWhiteSpace(path) &&
                   String.Equals(NormalPath(path), expected, StringComparison.OrdinalIgnoreCase);
        }

        // Resolve the registered desktop package for this Windows user on every operation.
        // Store updates can change its installation directory while the panel stays open.
        static string RegisteredExecutable()
        {
            uint count = 0, length = 0;
            if (GetPackagesByPackageFamily(Family, ref count, IntPtr.Zero, ref length, IntPtr.Zero)
                != BufferTooSmall || count == 0 || count > 1024 || length > 1024 * 1024) return null;
            IntPtr names = IntPtr.Zero, buffer = IntPtr.Zero;
            try
            {
                names = Marshal.AllocHGlobal(checked((int)count * IntPtr.Size));
                buffer = Marshal.AllocHGlobal(checked((int)length * 2));
                if (GetPackagesByPackageFamily(Family, ref count, names, ref length, buffer) != 0)
                    return null;
                string newestPath = null;
                Version newest = null;
                for (int i = 0; i < count; i++)
                {
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(names, i * IntPtr.Size));
                    if (String.IsNullOrEmpty(name)) continue;
                    string[] parts = name.Split('_');
                    Version version;
                    if (parts.Length < 2 || !Version.TryParse(parts[1], out version) ||
                        (newest != null && version.CompareTo(newest) <= 0)) continue;
                    uint size = 0;
                    if (GetPackagePathByFullName(name, ref size, null) != BufferTooSmall ||
                        size == 0 || size > 32768) continue;
                    var path = new StringBuilder((int)size);
                    if (GetPackagePathByFullName(name, ref size, path) != 0) continue;
                    string exe = Path.Combine(path.ToString(), "app", "resources", "codex.exe");
                    if (!File.Exists(exe)) continue;
                    newestPath = exe;
                    newest = version;
                }
                return newestPath;
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (names != IntPtr.Zero) Marshal.FreeHGlobal(names);
            }
        }

        public string Exe
        {
            get
            {
                try
                {
                    string exe = RegisteredExecutable();
                    if (!String.IsNullOrEmpty(exe)) return exe;
                }
                catch (Exception) { }
                string paths = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (string entry in paths.Split(';'))
                {
                    try
                    {
                        string folder = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
                        if (folder.Length < 3 || folder[1] != ':' ||
                            (folder[2] != '\\' && folder[2] != '/')) continue;
                        string exe = Path.Combine(NormalPath(folder), "codex.exe");
                        if (File.Exists(exe)) return exe;
                    }
                    catch (Exception) { }
                }
                return null;
            }
        }

        static JavaScriptSerializer Json()
        {
            return new JavaScriptSerializer { MaxJsonLength = 8388608, RecursionLimit = 96 };
        }

        static string Field(IDictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value as string : null;
        }

        static bool True(IDictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) && Object.Equals(value, true);
        }

        static IEnumerable<Dictionary<string, object>> Rows(Dictionary<string, object> doc, string key)
        {
            var values = doc[key] as object[];
            if (values == null) throw new InvalidDataException();
            return values.Cast<Dictionary<string, object>>();
        }

        Process Start(string args)
        {
            string file = Exe;
            if (String.IsNullOrEmpty(file))
                throw new CodexException("找不到 Codex，请先安装 Windows 版 ChatGPT 桌面应用。");
            var options = new ProcessStartInfo
            {
                FileName = file, Arguments = args,
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Directory.Exists(home) ? home : Path.GetDirectoryName(file),
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8
            };
            options.EnvironmentVariables["CODEX_HOME"] = home;
            options.EnvironmentVariables["NO_COLOR"] = "1";
            var p = new Process { StartInfo = options };
            try
            {
                if (p.Start()) return p;
            }
            catch (Exception) { }
            p.Dispose();
            throw new CodexException("未能启动 Codex，请更新桌面应用后重试。");
        }

        static void CloseChild(Process child)
        {
            // Only the private child we created is ever eligible for termination.
            try { child.StandardInput.Close(); } catch (Exception) { }
            try
            {
                if (!child.WaitForExit(900))
                {
                    child.Kill();
                    child.WaitForExit(1500);
                }
            }
            catch (Exception) { }
        }

        static void Wait(Process child, int timeoutMs, CancellationToken cancel)
        {
            var watch = Stopwatch.StartNew();
            while (!child.WaitForExit(150))
            {
                if (cancel.IsCancellationRequested) throw new CodexException("已取消登录。");
                if (watch.ElapsedMilliseconds > timeoutMs)
                    throw new CodexException("等待 Codex 超时，请重试。");
            }
        }

        static async Task<string> ReadStatus(StreamReader reader)
        {
            string line;
            string state = null;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                switch (line.Trim())
                {
                    case "Logged in using ChatGPT": state = "chatgpt"; break;
                    case "Not logged in": state = "out"; break;
                }
            }
            return state;
        }

        public string LoginState()
        {
            return CheckLogin("login status");
        }

        public string KeyringState()
        {
            return CheckLogin("-c \"cli_auth_credentials_store=\\\"keyring\\\"\" login status");
        }

        string CheckLogin(string args)
        {
            // Consume the official CLI's status locally. No account details are surfaced or saved.
            try
            {
                using (var p = Start(args))
                {
                    try
                    {
                        var stdout = p.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                        var stderr = ReadStatus(p.StandardError);
                        p.StandardInput.Close();
                        Wait(p, 9000, CancellationToken.None);
                        if (!Task.WaitAll(new Task[] { stdout, stderr }, 800)) return "unknown";
                        if (p.ExitCode == 0) return stderr.Result == "chatgpt" ? "chatgpt" : "other";
                        return stderr.Result == "out" ? "out" : "unknown";
                    }
                    finally { CloseChild(p); }
                }
            }
            catch (Exception) { return "unknown"; }
        }

        public void Login(CancellationToken token)
        {
            try
            {
                if (token.IsCancellationRequested) throw new CodexException("已取消登录。");
                string status = LoginState();
                if (status == "chatgpt") return;
                if (status != "out")
                    throw new CodexException("请先在桌面应用中确认当前登录方式并使用 ChatGPT 登录。");
                if (token.IsCancellationRequested) throw new CodexException("已取消登录。");
                using (var p = Start("login"))
                {
                    try
                    {
                        // The CLI manages its browser callback. Do not capture the URL or any token.
                        var ignoreOut = p.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                        var ignoreErr = p.StandardError.BaseStream.CopyToAsync(Stream.Null);
                        Wait(p, 360000, token);
                        if (p.ExitCode != 0)
                            throw new CodexException("登录未完成。请在桌面应用中使用手机的 ChatGPT 账号登录。");
                        Task.WaitAll(new[] { ignoreOut, ignoreErr }, 400);
                    }
                    finally { CloseChild(p); }
                }
                if (LoginState() != "chatgpt")
                    throw new CodexException("尚未确认 ChatGPT 登录，请在桌面应用中确认账号后重试。");
            }
            catch (CodexException) { throw; }
            catch (Exception) { throw new CodexException("无法完成登录，请先在桌面应用中登录 ChatGPT。"); }
        }

        Dictionary<string, object> Plugin(string action)
        {
            using (var p = Start("plugin " + action + " --json"))
            {
                try
                {
                    var output = p.StandardOutput.ReadToEndAsync();
                    var errors = p.StandardError.BaseStream.CopyToAsync(Stream.Null);
                    p.StandardInput.Close();
                    Wait(p, 20000, CancellationToken.None);
                    if (p.ExitCode != 0 || !Task.WaitAll(new Task[] { output, errors }, 800))
                        throw new CodexException("Codex 未能完成插件操作，请检查桌面版本与工作区权限。");
                    return (Dictionary<string, object>)Json().DeserializeObject(output.Result);
                }
                finally { CloseChild(p); }
            }
        }

        bool HasMarket()
        {
            var rows = Rows(Plugin("marketplace list"), "marketplaces");
            var market = rows.SingleOrDefault(row => Field(row, "name") == Market);
            if (market == null) return false;
            if (!Same(Field(market, "root"), root))
                throw new CodexException("检测到来自另一目录的同名插件市场。请在 Codex 中先检查其来源。");
            return true;
        }

        Dictionary<string, object> Existing()
        {
            var doc = Plugin("list --marketplace " + Market);
            return Rows(doc, "installed").SingleOrDefault(row => Field(row, "pluginId") == Id);
        }

        static bool Identical(string source, string cached)
        {
            var left = new FileInfo(source);
            var right = new FileInfo(cached);
            if (!left.Exists || !right.Exists || left.Length != right.Length ||
                left.Length > 8 * 1024 * 1024 ||
                (left.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (right.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return File.ReadAllBytes(source).SequenceEqual(File.ReadAllBytes(cached));
        }

        bool Current(Dictionary<string, object> entry)
        {
            if (!True(entry, "installed") || !True(entry, "enabled") ||
                Field(entry, "version") != VersionName) return false;
            string original = Path.Combine(root, "plugins", "android-remote");
            string cached = Path.Combine(home, "plugins", "cache", Market, "android-remote", VersionName);
            foreach (string file in new[] { "plugin.json", @"hooks\hooks.json", @"hooks\Guard.exe" })
                if (!Identical(Path.Combine(original, file), Path.Combine(cached, file))) return false;
            return true;
        }

        public bool Installed()
        {
            try { return Exe != null && HasMarket() && Current(Existing()); }
            catch (CodexException) { throw; }
            catch (Exception) { throw new CodexException("无法检查 Codex 插件，请更新桌面应用后重试。"); }
        }

        public void Install()
        {
            try
            {
                if (!File.Exists(Path.Combine(root, ".agents", "plugins", "marketplace.json")))
                    throw new CodexException("插件文件缺失，请重新打开连接助手。");
                if (!HasMarket())
                {
                    var added = Plugin("marketplace add \"" + root + "\"");
                    if (Field(added, "marketplaceName") != Market || !HasMarket())
                        throw new CodexException("未能确认本地插件来源，请重新打开连接助手。");
                }
                var existing = Existing();
                if (Current(existing)) return;
                if (existing != null && True(existing, "installed") && True(existing, "enabled") &&
                    Field(existing, "version") == VersionName)
                    throw new CodexException("本地插件文件有变化，请先从助手移除该插件后再重新连接。");
                var installed = Plugin("add " + Id);
                if (Field(installed, "pluginId") != Id || !Current(Existing()))
                    throw new CodexException("插件尚未启用，请在 Codex 插件设置中确认。");
            }
            catch (CodexException) { throw; }
            catch (Exception) { throw new CodexException("未能安装插件，请更新桌面应用后重试。"); }
        }

        public void Remove()
        {
            try
            {
                if (!HasMarket()) return;
                var installed = Rows(Plugin("list --marketplace " + Market), "installed").ToArray();
                if (installed.Any(row => Field(row, "pluginId") == Id))
                    Plugin("remove " + Id);
                if (Existing() != null)
                    throw new CodexException("Codex 仍在使用此插件，请关闭正在执行的任务后重试。");
                if (installed.All(row => Field(row, "pluginId") == Id))
                {
                    Plugin("marketplace remove " + Market);
                    if (HasMarket()) throw new CodexException("插件已移除，本地市场仍需在 Codex 设置中移除。");
                }
            }
            catch (CodexException) { throw; }
            catch (Exception) { throw new CodexException("未能移除插件，请在 Codex 插件设置中检查。"); }
        }

        static Dictionary<string, object> Receive(Process p, int id, Stopwatch watch)
        {
            var json = Json();
            while (watch.ElapsedMilliseconds < 9500)
            {
                var next = p.StandardOutput.ReadLineAsync();
                if (!next.Wait(Math.Max(1, 9500 - (int)watch.ElapsedMilliseconds)) || next.Result == null)
                    throw new InvalidDataException();
                var message = json.DeserializeObject(next.Result) as Dictionary<string, object>;
                object key;
                if (message == null || !message.TryGetValue("id", out key)) continue;
                if (message.ContainsKey("method")) throw new InvalidDataException();
                if (Object.Equals(key, id)) return (Dictionary<string, object>)message["result"];
            }
            throw new TimeoutException();
        }

        internal static int CountTrusted(Dictionary<string, object> response, bool includeUntrusted = false)
        {
            var entry = Rows(response, "data").Single();
            if (Rows(entry, "errors").Any()) return -1;
            var accepted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var hook in Rows(entry, "hooks"))
            {
                if (Field(hook, "pluginId") != Id || Field(hook, "source") != "plugin" ||
                    !True(hook, "enabled") || (!includeUntrusted && Field(hook, "trustStatus") != "trusted")) continue;
                string name = Field(hook, "eventName");
                if (name == "userPromptSubmit" || name == "preCompact") accepted.Add(name);
            }
            return accepted.Count;
        }

        internal static bool BothRoutes(Dictionary<string,object> docs,int port)
        {
            if (port < 1024 || port > 65535) return false;
            string expected = "http://127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/v1";
            var touched = new HashSet<string>();
            foreach(var entry in Rows(docs,"data"))
            {
                string id = Field(entry,"id");
                if (id != "openai" && id != "custom") continue;
                var url = Field(entry,"baseUrl");
                if ((url != expected && url != expected+"/") || !touched.Add(id)) return false;
            }
            return touched.Count == 2;
        }

        public CoreStatus InspectCore(int port)
        {
            try
            {
                using (var p = Start("app-server --stdio"))
                {
                    var watch = Stopwatch.StartNew();
                    try
                    {
                        var errors = p.StandardError.BaseStream.CopyToAsync(Stream.Null);
                        var writer = new StreamWriter(p.StandardInput.BaseStream, Utf8) { AutoFlush = true, NewLine = "\n" };
                        writer.WriteLine("{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"codex_remote_route\",\"version\":\"2.0.0\"},\"capabilities\":{\"experimentalApi\":true,\"explicitGatewayOauth\":true}}}");
                        if (!Same(Field(Receive(p, 1, watch), "codexHome"), home)) return new CoreStatus();
                        writer.WriteLine("{\"method\":\"initialized\"}");
                        writer.WriteLine("{\"id\":2,\"method\":\"modelProvider/list\",\"params\":{}}");
                        var docs=Receive(p,2,watch);
                        var status = new CoreStatus { Provider=Field(docs,"defaultProviderId"), Local=BothRoutes(docs,port) };
                        writer.WriteLine("{\"id\":3,\"method\":\"account/read\",\"params\":{\"refreshToken\":false}}");
                        var account = Receive(p,3,watch);
                        object value;
                        if (account.TryGetValue("account",out value))
                            status.Account = value==null ? "out" : Field(value as Dictionary<string,object>,"type") == "chatgpt" ? "chatgpt" : "other";
                        status.Entered = status.Account == "chatgpt" && True(account,"requiresOpenaiAuth");
                        writer.WriteLine("{\"id\":4,\"method\":\"hooks/list\",\"params\":{\"cwds\":[]}}");
                        var hooks=Receive(p,4,watch);
                        status.Registered=CountTrusted(hooks,true);
                        status.Trusted=CountTrusted(hooks);
                        GC.KeepAlive(errors);
                        return status;
                    }
                    finally { CloseChild(p); }
                }
            }
            catch (Exception) { return new CoreStatus(); }
        }

        public int TrustedHooks()
        {
            try
            {
                using (var p = Start("app-server --stdio"))
                {
                    var watch = Stopwatch.StartNew();
                    try
                    {
                        var errors = p.StandardError.BaseStream.CopyToAsync(Stream.Null);
                        var writer = new StreamWriter(p.StandardInput.BaseStream, Utf8) { AutoFlush = true, NewLine = "\n" };
                        writer.WriteLine("{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"codex_remote_route\",\"version\":\"2.0.0\"},\"capabilities\":{\"experimentalApi\":true,\"explicitGatewayOauth\":true}}}");
                        if (!Same(Field(Receive(p, 1, watch), "codexHome"), home)) return -1;
                        writer.WriteLine("{\"method\":\"initialized\"}");
                        writer.WriteLine("{\"id\":2,\"method\":\"hooks/list\",\"params\":{\"cwds\":[]}}");
                        int result = CountTrusted(Receive(p, 2, watch));
                        GC.KeepAlive(errors);
                        return result;
                    }
                    finally { CloseChild(p); }
                }
            }
            catch (Exception) { return -1; }
        }
    }
}
