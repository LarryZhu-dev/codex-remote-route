using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Collections.Generic;

namespace RemoteRoute
{
    internal sealed class SafeError : Exception
    {
        public SafeError(string note) : base(note) { }
    }

    internal sealed class Paths
    {
        public readonly string Home, CC, DirectoryPath, Market, State, Marker, Receipt, Verified, ActiveFile;
        public Paths(string home, string cc)
        {
            Home = Path.GetFullPath(home);
            CC = Path.GetFullPath(cc);
            DirectoryPath = Path.Combine(Home, "android-remote-route");
            Market = Path.Combine(DirectoryPath, "market");
            State = Path.Combine(DirectoryPath, "route.json");
            Marker = Path.Combine(DirectoryPath, "test.json");
            Receipt = Path.Combine(DirectoryPath, "receipt.json");
            Verified = Path.Combine(DirectoryPath, "verified.json");
            ActiveFile = Path.Combine(DirectoryPath, "operation.lock");
        }

        public static Paths Local()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var home = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (String.IsNullOrWhiteSpace(home)) home = Path.Combine(profile, ".codex");
            if (home.StartsWith(@"\\?\",StringComparison.Ordinal)) home = home.Substring(4);
            if (home.Length < 3 || home[1] != ':' || (home[2] != '\\' && home[2] != '/'))
                throw new SafeError("请使用 Windows 本地的 Codex 目录。");
            return new Paths(home, Path.Combine(profile, ".cc-switch"));
        }

        public static string SettingsIssue()
        {
            foreach(string name in new []{"OPENAI_BASE_URL","OPENAI_API_BASE","CODEX_API_KEY","OPENAI_API_KEY",
                "CODEX_ACCESS_TOKEN","CODEX_CONFIG_PROFILE","CODEX_CHATGPT_BASE_URL"})
                if (!String.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                    return "当前环境设置了 " + name + "，请先确认它不会覆盖本机路由。";
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenAI","Codex");
            if (File.Exists(Path.Combine(path,"requirements.toml")) || File.Exists(Path.Combine(path,"managed_config.toml")))
                return "此电脑使用受管策略，请让管理员核对生效的模型地址。";
            return null;
        }
    }

    internal static class Data
    {
        internal static readonly Encoding Utf8 = new UTF8Encoding(false,true);
        internal static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = 8*1024*1024, RecursionLimit = 60 };
        }
        internal static long Now { get { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); } }
        internal static T Read<T>(string path) where T : class
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length > 65536 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new SafeError("本地状态文件无效，请先暂停检查再重新连接。");
            using (var raw = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var input = new StreamReader(raw, Utf8))
            {
                T value = Serializer().Deserialize<T>(input.ReadToEnd());
                if (value == null) throw new SafeError("连接记录不完整，请重新连接。");
                return value;
            }
        }
        internal static void Put(string path, object result)
        {
            Write(path, Utf8.GetBytes(Serializer().Serialize(result)));
        }
        internal static void Write(string path, byte[] bytes)
        {
            string folder = Path.GetDirectoryName(path);
            Directory.CreateDirectory(folder);
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new SafeError("请将助手安装到本机普通目录。");
            string temp = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".tmp");
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes,0,bytes.Length);
                output.Flush(true);
            }
            try
            {
                if (File.Exists(path)) File.Replace(temp,path,null);
                else File.Move(temp,path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    internal sealed class SavedRoute
    {
        public string Target {get;set;}
        public string Generation {get;set;}
        public string Provider {get;set;}
        public string ProviderEdit {get;set;}
        public string Store {get;set;}
        public string LoginChange {get;set;}
        public string Prefix {get;set;}
        public string Suffix {get;set;}
        public bool HadTable {get;set;}
        public int Port {get;set;}
        public long Start {get;set;}
        public bool Pending {get;set;}
    }

    internal sealed class Stamp
    {
        public string Generation {get;set;}
        public long Time {get;set;}
        public long Row {get;set;}
        public string Conversation {get;set;}
    }

    internal sealed class RouteStore
    {
        readonly Paths paths;
        readonly Func<CcState> inspect;
        public RouteStore(Paths paths) : this(paths,delegate { return CCSwitch.Read(paths.CC); }) { }
        internal RouteStore(Paths paths, Func<CcState> inspect)
        {
            this.paths = paths; this.inspect = inspect;
        }
        public SavedRoute Current()
        {
            var r = Data.Read<SavedRoute>(paths.State);
            if (r != null && (String.IsNullOrEmpty(r.Generation) || r.Port < 1024 || r.Port > 65535 ||
                String.IsNullOrEmpty(r.Target) || (r.Provider != "openai" && r.Provider != "custom")))
                throw new SafeError("路由记录不完整，请暂停检查后重新连接。");
            return r;
        }
        static void Require(bool ok, string reason)
        {
            if (!ok) throw new SafeError(reason);
        }
        static void EnsureLive(CcState cc, RoutePlan plan)
        {
            Require(cc.Ready && !String.IsNullOrEmpty(cc.TargetTag), cc.Issue ?? "请先在 CC Switch 开启本地路由。");
            Require(String.IsNullOrEmpty(plan.Issue),plan.Issue);
        }
        internal static string Problem(SavedRoute r, CcState cc, RoutePlan plan)
        {
            if (!cc.Ready) return cc.Issue ?? "未确认本机路由。";
            if (plan == null || !String.IsNullOrEmpty(plan.Issue)) return plan == null ? "无法读取模型设置。" : plan.Issue;
            if (r == null) return "尚未启用模型路由检查。";
            if (r.Pending) return "上次设置没有完成。请重新连接。";
            if (r.Target != cc.TargetTag || r.Port != cc.Port || r.Provider != plan.EffectiveProvider || r.Store != plan.CredentialStore || plan.NeedsChanges)
                return "路由目标或模型地址已变。请确认 CC Switch 当前的第三方供应商，再重新连接。";
            return null;
        }
        FileStream Lock()
        {
            Directory.CreateDirectory(paths.DirectoryPath);
            if ((File.GetAttributes(paths.DirectoryPath) & FileAttributes.ReparsePoint) != 0)
                throw new SafeError("本地设置目录不符合要求。");
            try { return new FileStream(paths.ActiveFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,1,FileOptions.DeleteOnClose); }
            catch (IOException) { throw new SafeError("另一项设置正在处理，请稍后再试。"); }
        }
        public bool Activate(bool replace = false)
        {
            using (Lock())
            {
                string blocker = Paths.SettingsIssue();
                if (blocker != null) throw new SafeError(blocker);
                var cc = inspect();
                if (!cc.Ready) throw new SafeError(cc.Issue ?? "CC Switch 路由尚未就绪。");
                var plan = RouteConfig.Inspect(paths.Home, cc.Port);
                EnsureLive(cc, plan);
                var previous = Current();
                if (previous != null && !replace)
                {
                    if (previous.Pending && !String.IsNullOrEmpty(previous.LoginChange) && plan.CredentialStore=="keyring" &&
                        previous.Target==cc.TargetTag && previous.Port==cc.Port && previous.Provider==plan.Provider && !plan.NeedsChanges)
                        previous.Store="keyring";
                    if (previous.Pending && previous.Target == cc.TargetTag && previous.Port == cc.Port &&
                         previous.Provider == plan.Provider && !plan.NeedsChanges)
                    {
                        previous.Pending = false;
                        Data.Put(paths.State, previous);
                    }
                    string issue = Problem(previous,cc,plan);
                    if (issue == null) return false;
                    if (previous.Pending && previous.Target == cc.TargetTag && previous.Port == cc.Port &&
                        plan.NeedsChanges && previous.Prefix == plan.Prefix && previous.Suffix == plan.Suffix && previous.ProviderEdit == plan.ProviderEdit)
                        File.Delete(paths.State);
                    else throw new SafeError(issue);
                }
                var enabled = new SavedRoute {Target=cc.TargetTag,Provider=plan.EffectiveProvider,
                    ProviderEdit=plan.ProviderEdit,Store=plan.CredentialStore,
                    Port=cc.Port,Generation=Guid.NewGuid().ToString("N"),Start=Data.Now,
                    HadTable=plan.HadTable,Prefix=plan.Prefix,Suffix=plan.Suffix,Pending=true};
                if(replace && previous!=null && previous.Port==cc.Port && previous.Provider==plan.Provider && !plan.NeedsChanges)
                {
                    // Carry forward the reversible delta if only the upstream card changed.
                    enabled.Prefix=previous.Prefix;enabled.Suffix=previous.Suffix;
                    enabled.ProviderEdit=previous.ProviderEdit;enabled.HadTable=previous.HadTable;
                    if(previous.Store==plan.CredentialStore) enabled.LoginChange=previous.LoginChange;
                }
                Data.Put(paths.State, enabled);
                bool applied = false;
                try
                {
                    RouteConfig.Apply(paths.Home,cc.Port,plan);
                    applied = true;
                    var verified = inspect();
                    var after = RouteConfig.Inspect(paths.Home,cc.Port);
                    enabled.Pending = false;
                    var issue = Problem(enabled,verified,after);
                    if (issue != null) throw new SafeError(issue);
                    Data.Put(paths.State, enabled);
                }
                catch
                {
                    if (applied && plan.NeedsChanges)
                        RouteConfig.Undo(paths.Home,cc.Port,plan.Prefix,plan.Suffix,plan.HadTable,plan.ProviderEdit);
                    if(replace && previous!=null) Data.Put(paths.State,previous);
                    else File.Delete(paths.State);
                    throw;
                }
                return true;
            }
        }
        public void PrepareWindowsLogin(Func<string> vaultState, Func<string> currentLogin)
        {
            using (Lock())
            {
                var r = CheckActive();
                if (r.Store == "keyring") return;
                Require(currentLogin() == "out", "Codex 已有登录，保留现有账号。");
                Require(!File.Exists(Path.Combine(paths.Home,"auth.json")), "已存在登录文件，请在桌面应用中确认当前账号。");
                string vault = vaultState();
                Require(vault == "out" || vault == "chatgpt", "无法确认 Windows 中的现有登录，未更改设置。");
                var login = RouteConfig.InspectLogin(paths.Home,r.Port);
                Require(String.IsNullOrEmpty(login.Issue),login.Issue);
                if (!login.NeedsChanges) return;
                r.LoginChange = login.Change;
                r.Pending = true;
                Data.Put(paths.State,r);
                bool changed = false;
                try
                {
                    RouteConfig.ApplyLogin(paths.Home,r.Port,login);
                    changed = true;
                    r.Store = "keyring";
                    r.Pending = false;
                    var problem = Problem(r, inspect(), RouteConfig.Inspect(paths.Home,r.Port));
                    Require(problem == null,problem);
                    Data.Put(paths.State,r);
                }
                catch
                {
                    if (changed)
                        RouteConfig.UndoLogin(paths.Home,r.Port,login.Change);
                    r.LoginChange = null;
                    r.Store = login.CredentialStore;
                    r.Pending = false;
                    Data.Put(paths.State,r);
                    throw;
                }
            }
        }

        public void RestoreUnsignedPreference(Func<string> login)
        {
            using (Lock())
            {
                var state = Current();
                if (state == null || String.IsNullOrEmpty(state.LoginChange)) return;
                if (login() != "out" || File.Exists(Path.Combine(paths.Home,"auth.json"))) return;
                RouteConfig.UndoLogin(paths.Home,state.Port,state.LoginChange);
                state.Store = "file";
                state.LoginChange = null;
                Data.Put(paths.State,state);
            }
        }

        public void CheckForLogin() { CheckActive(); }

        public void Stop(bool undo)
        {
            using (Lock())
            {
                if (undo)
                {
                    var state = Current();
                    if (state != null) RouteConfig.Undo(paths.Home,state.Port,state.Prefix,state.Suffix,state.HadTable,state.ProviderEdit);
                }
                foreach (var path in new[] {paths.State,paths.Marker,paths.Receipt,paths.Verified})
                    if (File.Exists(path)) File.Delete(path);
            }
        }
        SavedRoute CheckActive()
        {
            var r = Current();
            string problem = Paths.SettingsIssue();
            if (problem != null) throw new SafeError(problem);
            Require(r != null, "尚未启用路由。");
            var cc = inspect();
            problem = Problem(r, cc, cc.Ready ? RouteConfig.Inspect(paths.Home, cc.Port) : null);
            if (problem != null) throw new SafeError(problem);
            return r;
        }
        public void CheckSubmission(string session)
        {
            if (!File.Exists(paths.State)) return;
            var r = CheckActive();
            string digest = String.IsNullOrWhiteSpace(session) ? null : CCSwitch.Tag(r.Generation+"codex_"+session);
            Data.Put(paths.Receipt,new Stamp {Generation=r.Generation,Time=Data.Now,Conversation=digest});
        }
        public void Mark()
        {
            var r = CheckActive();
            var cc = inspect();
            Require(cc.Ready && cc.TargetTag == r.Target && cc.Port == r.Port && cc.Logging,
                "如需验证，请在 CC Switch 开启「记录请求用量」。");
            var start = new Stamp {Generation=r.Generation,Row=CCSwitch.Mark(paths.CC),Time=Data.Now};
            Data.Put(paths.Marker,start);
        }
        public Evidence Verify()
        {
            var r = CheckActive();
            var start = Data.Read<Stamp>(paths.Marker);
            Require(start != null && start.Generation==r.Generation && Data.Now-start.Time < 1800000,
                "请重新开始验证。");
            var receipt = Data.Read<Stamp>(paths.Receipt);
            string session = receipt != null && receipt.Generation==start.Generation &&
                receipt.Time >= start.Time ? receipt.Conversation : null;
            var result = CCSwitch.Verify(paths.CC,start.Row,start.Time,r.Target,session,r.Generation);
            if(result.Corroborated)
                Data.Put(paths.Verified,new Stamp {Generation=r.Generation,Time=Data.Now});
            return result;
        }
    }
}
