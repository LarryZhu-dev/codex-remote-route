using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Runtime.InteropServices;

namespace RemoteRoute
{
    internal enum Step { Checking, Switch, Setup, Login, Restart, Trust, Pair, Wait, Done, Retry, Change, Account, Busy, Message }
    internal sealed class Page
    {
        public readonly Step Kind;
        public readonly string Title, Body, Action, Foot;
        public readonly int Index;
        public readonly bool Accent;
        public Page(Step kind, int index, string title, string body, string action, string foot="", bool accent=false)
        {
            Kind=kind; Index=index; Title=title; Body=body; Action=action; Foot=foot; Accent=accent;
        }
    }

    internal static class Windows
    {
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr hwnd,int command);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
        public static bool BringUp(Process process)
        {
            var hwnd=process.MainWindowHandle;
            if (hwnd==IntPtr.Zero) return false;
            ShowWindowAsync(hwnd,IsIconic(hwnd)?9:5);
            return SetForegroundWindow(hwnd);
        }
        public static void OpenSwitch()
        {
            var path=CCSwitch.FindExe();
            if(String.IsNullOrEmpty(path)) throw new SafeError("请先打开 CC Switch，再回到这里。");
            foreach (var p in Process.GetProcessesByName("cc-switch"))
            {
                using (p)
                {
                    try { if (String.Equals(p.MainModule.FileName,path,StringComparison.OrdinalIgnoreCase) && BringUp(p)) return; }
                    catch { }
                }
            }
            Process.Start(new ProcessStartInfo { FileName=path, UseShellExecute=false, WorkingDirectory=Path.GetDirectoryName(path), CreateNoWindow=true });
        }
        public static void Settings(bool devices)
        {
            try { Process.Start(new ProcessStartInfo(devices ? "codex://settings/connections/computer" :
                  "codex://settings"){UseShellExecute=true}); }
            catch { throw new SafeError(devices ? "请打开桌面「设置 → 连接 → 控制此电脑」。" :
                "请在桌面应用的设置里选择 Hooks。"); }
        }
        public static bool Predates(long stamp, string cli)
        {
            if(stamp<=0 || String.IsNullOrEmpty(cli)) return false;
            string app=Path.GetDirectoryName(Path.GetDirectoryName(cli));
            if(String.IsNullOrEmpty(app)) return false;
            foreach(var p in Process.GetProcessesByName("ChatGPT"))
            {
                using(p)
                {
                    try
                    {
                        if(String.Equals(p.MainModule.FileName,Path.Combine(app,"ChatGPT.exe"),StringComparison.OrdinalIgnoreCase)
                           && new DateTimeOffset(p.StartTime).ToUnixTimeMilliseconds()<stamp) return true;
                    }
                    catch { }
                }
            }
            return false;
        }
    }

    internal sealed class Flow
    {
        internal readonly Paths Files;
        internal readonly Codex Client;
        internal readonly RouteStore Store;
        public Flow(Paths files)
        {
            Files=files;
            Client=new Codex(files.Home,files.Market);
            Store=new RouteStore(files);
        }
        public static string Notice(Exception error)
        {
            if(error is RouteException || error is SafeError || error is CodexException || error is TestException)
                return error.Message;
            if(error is OperationCanceledException) return "已取消本次操作。";
            if(error is UnauthorizedAccessException) return "请确认当前 Windows 用户能访问 Codex 目录。";
            if(error is IOException) return "配置文件正在使用，请稍后重新检查。";
            return "暂时无法核实状态。请确认桌面应用和 CC Switch 已就绪。";
        }

        static bool HasAuthFile(string home)
        {
            try { File.GetAttributes(Path.Combine(home,"auth.json")); return true; }
            catch(FileNotFoundException) {return false;}
            catch(DirectoryNotFoundException) {return false;}
            catch {return true;}
        }
        internal static Page SwitchPage(CcState cc)
        {
            if(!cc.Installed) return new Page(Step.Retry,0,"先打开 CC Switch",
                "请在电脑上启动 CC Switch，添加你要用的第三方供应商。","重新检查");
            if(!cc.Attached && !cc.Pending && cc.Port>0)
                return new Page(Step.Switch,0,"开启第三方路由",
                    "在 CC Switch 选 Codex，打开「路由」，点「开始路由」并选择第三方供应商。",
                    "打开 CC Switch","不必切回官方卡。设置好后，助手会自动检查。");
            return new Page(Step.Switch,0,"检查 CC Switch",cc.Issue ?? "请确认已选中第三方路由。",
                "打开 CC Switch","设置完成后，助手会自动检查。");
        }
        internal static Page LoginPage()
        {
            return new Page(Step.Login,1,"登录手机上的账号",
                "点下方按钮，助手会安装插件并配置本机路由。请在官方页面登录安卓端使用的 ChatGPT 账号。",
                "登录并连接","本次登录由 Codex 使用 Windows 凭据存储单独保存。");
        }
        internal static Page TrustPage()
        {
            return new Page(Step.Trust,2,"允许检查模型路由",
                "在 Codex 设置中选择「Hooks」，审核并信任「手机连接助手」的两项检查。",
                "打开 Codex 设置","授权后回到这里，助手会自动确认。");
        }
        internal static Page PairPage()
        {
            return new Page(Step.Pair,2,"用安卓手机扫码",
                "在配对页点「设置」或「添加」。用手机扫码，在 ChatGPT 中确认同一账号和工作区。",
                "打开配对页","已配对？点右上角的「更多」验证一次消息。");
        }
        internal static Page Choose(CcState cc,RoutePlan plan,SavedRoute saved,string login,bool authFile,bool installed)
        {
            if(!cc.Ready) return SwitchPage(cc);
            if(plan==null || !String.IsNullOrEmpty(plan.Issue)) return new Page(Step.Switch,0,"确认本地模型入口",
                plan==null?"请检查本机代理。":plan.Issue,"打开 CC Switch");
            if(login=="other" || login=="unknown" || (login=="out" && authFile))
                return new Page(Step.Account,1,"请确认当前账号",
                    "电脑已有登录配置，助手会保留它。请在桌面应用里确认当前账号，再回来检查。","打开账号设置");
            if(saved!=null && (saved.Target!=cc.TargetTag || saved.Port!=cc.Port || saved.Provider!=plan.EffectiveProvider ||
                         (!saved.Pending && (plan.NeedsChanges || saved.Store!=plan.CredentialStore))))
                return login=="out" ? new Page(Step.Change,1,"路由已变，重新登录",
                    "助手将核对当前第三方路由，再通过官方页面登录手机上的账号。","登录并连接",
                    "使用 Windows 独立存储，不复制 CC Switch 凭据。") : new Page(Step.Change,0,"当前路由已变化",
                    "请确认 CC Switch 选中的是你要用的第三方供应商，再更新本机模型路由。",
                    "使用当前路由","保留现有登录。");
            if(login=="out") return LoginPage();
            if(login!="chatgpt") return new Page(Step.Retry,1,"暂时无法核对账号","请重新检查官方登录状态。","重新检查");
            if(!installed || saved==null || plan.NeedsChanges || saved.Pending)
                return new Page(Step.Setup,1,"继续使用现有登录",
                    "助手会自动安装插件并检查模型地址。第三方路由保持开启，无需重新登录。",
                    "一键连接","沿用已有的 Codex 登录存储。");
            string error=RouteStore.Problem(saved,cc,plan);
            return error==null ? null : new Page(Step.Retry,0,"请重新检查路由",error,"重新检查");
        }

        internal static Page Connected(CoreStatus core,SavedRoute route,bool restart,Stamp verified)
        {
            if(!core.Local || core.Provider!=route.Provider)
                return new Page(Step.Retry,0,"还不能确认模型去向","请保持 CC Switch 运行，再检查一次。确认前请先别从手机发任务。","重新检查");
            if(!core.Entered) return new Page(Step.Account,1,"桌面还没识别到账号",
                "请重开桌面应用，确认它显示的是手机上的 ChatGPT 账号。","打开账号设置");
            if(restart)
                return new Page(Step.Restart,1,"请重开一次桌面应用",
                    "先保存工作，从系统托盘完全退出 ChatGPT 或 Codex，再重新打开。连接助手可以保持运行。",
                    "我已重新打开","助手不会中断正在运行的任务。");
            if(core.Registered!=2)
                return new Page(Step.Trust,2,"请启用插件检查","请打开 Codex 的「设置 → Hooks」，确认手机连接助手的两项检查已启用。","打开 Codex 设置");
            if(core.Trusted!=2) return TrustPage();
            if(verified!=null && verified.Generation==route.Generation)
                return new Page(Step.Done,3,"已核对模型路由",
                    "已确认一次提交经过选中的第三方代理。请保持电脑唤醒，在安卓 ChatGPT 的 Remote 中选择这台电脑。",
                    "再次验证","上次核对 "+DateTimeOffset.FromUnixTimeMilliseconds(verified.Time).LocalDateTime.ToString("MM-dd HH:mm"),true);
            return PairPage();
        }

        public Page Read()
        {
            if(String.IsNullOrEmpty(Client.Exe))
                return new Page(Step.Retry,0,"未找到桌面应用","请先安装或打开 Windows 版 Codex，再回来检查。","重新检查");
            var cc=CCSwitch.Read(Files.CC);
            if(!cc.Ready) return SwitchPage(cc);
            string env=Paths.SettingsIssue();
            if(env!=null) return new Page(Step.Retry,0,"请核对电脑设置",env,"重新检查");
            var plan=RouteConfig.Inspect(Files.Home,cc.Port);
            var saved=Store.Current();
            string login=Client.LoginState();
            Page step=Choose(cc,plan,saved,login,HasAuthFile(Files.Home),Package.Intact(Files) && Client.Installed());
            if(step!=null) return step;
            return Connected(Client.InspectCore(cc.Port),saved,Windows.Predates(saved.Start,Client.Exe),Data.Read<Stamp>(Files.Verified));
        }

        internal void Connect(bool allowLogin,bool replace,CancellationToken token,Action<string> progress)
        {
            token.ThrowIfCancellationRequested();
            var cc=CCSwitch.Read(Files.CC);
            if(!cc.Ready) throw new SafeError(cc.Issue ?? "请先开启本地路由。");
            var plan=RouteConfig.Inspect(Files.Home,cc.Port);
            if(!String.IsNullOrEmpty(plan.Issue)) throw new SafeError(plan.Issue);
            string restriction=Paths.SettingsIssue();
            if(restriction!=null) throw new SafeError(restriction);
            string account=Client.LoginState();
            if(account!="chatgpt" && account!="out") throw new SafeError("请在桌面应用里确认账号后再试。");
            if(account=="out" && (!allowLogin || HasAuthFile(Files.Home)))
                throw new SafeError("请确认官方登录状态，再继续连接。");
            progress("正在准备本地插件…");
            Package.Stage(Files);
            bool installed=Client.Installed();
            if(!installed) Client.Install();
            token.ThrowIfCancellationRequested();
            var after=CCSwitch.Read(Files.CC);
            if(!after.Ready || after.TargetTag!=cc.TargetTag || after.Port!=cc.Port)
                throw new SafeError("路由刚刚发生变化。请核对后再试。");
            progress("正在核对两个模型入口…");
            bool newState=Store.Activate(replace);
            try
            {
                var current=Store.Current();
                if(current==null || current.Target!=cc.TargetTag || current.Port!=cc.Port)
                    throw new SafeError("路由已变化，请重新检查。");
                if(account=="out")
                {
                    token.ThrowIfCancellationRequested();
                    progress("正在设置独立登录…");
                    Store.PrepareWindowsLogin(Client.KeyringState, Client.LoginState);
                    Store.CheckForLogin();
                    if(HasAuthFile(Files.Home)) throw new SafeError("检测到新的账号文件，请在桌面应用中确认登录。");
                    string auth=Client.LoginState();
                    if(auth=="out")
                    {
                        progress("请在打开的官方登录页完成验证，然后回到这里。");
                        token.ThrowIfCancellationRequested();
                        Client.Login(token);
                    }
                    else if(auth!="chatgpt") throw new SafeError("请先确认已有的账号身份。");
                }
                if(Client.LoginState()!="chatgpt") throw new SafeError("桌面应用还没有识别到官方登录。");
                progress("正在确认桌面账号和模型地址…");
                Store.CheckForLogin();
                CoreStatus core=Client.InspectCore(cc.Port);
                if(!core.Local || core.Provider!=current.Provider)
                    throw new SafeError("电脑没有使用预期的本机代理，尚未打开手机配对。");
                if(!core.Entered) throw new SafeError("Codex 还没有识别到 ChatGPT 登录。请重开桌面应用后再试。");
                if(!installed || account=="out")
                {
                    current=Store.Current();
                    if(current!=null) { current.Start=Data.Now; Data.Put(Files.State,current); }
                }
            }
            catch
            {
                if(account=="out" && Client.LoginState()=="out" && !HasAuthFile(Files.Home))
                {
                    Store.RestoreUnsignedPreference(Client.LoginState);
                    if(newState && !replace) Store.Stop(true);
                }
                throw;
            }
        }

        public bool ReadyForPair()
        {
            Store.CheckForLogin();
            var r=Store.Current();
            var core=Client.InspectCore(r.Port);
            return core.Local && core.Provider==r.Provider && core.Entered && core.Trusted==2 &&
                !Windows.Predates(r.Start,Client.Exe) && Package.Intact(Files) && Client.Installed();
        }
        public void Undo(bool remove)
        {
            if (File.Exists(Files.State))
            {
                Store.RestoreUnsignedPreference(Client.LoginState);
                Store.Stop(true);
            }
            if(remove)
            {
                Client.Remove();
                Package.Clean(Files);
            }
        }
        public string Detail()
        {
            var c=CCSwitch.Read(Files.CC);
            var plan=c.Port>0 ? RouteConfig.Inspect(Files.Home,c.Port) : null;
            string login=Client.LoginState();
            var r=Store.Current();
            var status=r!=null && c.Ready ? Client.InspectCore(c.Port) : new CoreStatus();
            bool installed=Package.Intact(Files) && Client.Installed();
            return String.Join("\n",new [] {
                "登录　"+(login=="chatgpt" ? "已登录 ChatGPT" : login=="out"?"未登录":"需核对"),
                "凭据　"+(plan!=null && plan.CredentialStore=="keyring" ? "Windows 独立存储":"沿用 Codex 设置"),
                "路由　"+(c.Ready ? "第三方 · 127.0.0.1:"+c.Port : "未就绪"),
                "入口　"+(status.Local?"两条入口均已核实":"尚未由 Codex 确认"),
                "插件　"+(installed ? "已安装" : "未就绪"),
                "检查　"+(r==null ? "未启用" : status.Trusted==2 ? "两项已授权" : "待确认授权"),
                "记录　"+(c.Logging ? "可核对代理请求" : "未启用用量记录"),
                "版本　2.0.0  ·  Windows x64"
            });
        }
    }
}
