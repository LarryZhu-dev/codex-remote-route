using System;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shape=System.Windows.Shapes.Path;

namespace RemoteRoute
{
    internal sealed class Panel
    {
        readonly Flow flow;
        internal readonly Window Window;
        readonly TextBlock heading,body,hint,caption;
        readonly Button main,more;
        readonly DispatcherTimer watch;
        public Page Current { get; private set; }
        public bool Busy { get; private set; }
        CancellationTokenSource cancel;
        bool closeRequested;
        bool started;
        bool follow;
        long lastPoll;
        long operation;
        public Panel(Flow flow)
        {
            this.flow=flow;
            using(var stream=new MemoryStream(Package.Resource("panel"))) Window=(Window)XamlReader.Load(stream);
            var area=SystemParameters.WorkArea;
            Window.Width=Math.Min(Window.Width,Math.Max(320,area.Width-12));
            Window.Height=Math.Min(Window.Height,Math.Max(400,area.Height-16));
            var icon=new BitmapImage();
            icon.BeginInit(); icon.CacheOption=BitmapCacheOption.OnLoad;
            using(var bytes=new MemoryStream(Package.Resource("mark"))){icon.StreamSource=bytes;icon.EndInit();icon.Freeze();}
            Window.Icon=icon;
            Find<Image>("Brand").Source=icon;
            heading=Find<TextBlock>("Heading");body=Find<TextBlock>("Body");hint=Find<TextBlock>("Hint");caption=Find<TextBlock>("Caption");
            main=Find<Button>("Primary"); more=Find<Button>("More");
            main.Click+=delegate {Primary();};
            more.Click+=delegate {
                more.ContextMenu.PlacementTarget=more;
                more.ContextMenu.Placement=PlacementMode.Bottom;
                more.ContextMenu.IsOpen=true;
            };
            foreach (var item in more.ContextMenu.Items.OfType<MenuItem>())
            {
                string action=item.Tag as string;
                item.Click+=delegate {Run(action,false);};
            }
            watch=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(2400)};
            watch.Tick+=delegate {Poll(false);};
            Window.Loaded+=delegate {
                if(started)return;
                started=true;watch.Start();Run("refresh",false);
            };
            Window.Activated+=delegate{if(started) Poll(true);};
            Window.Closing+=delegate(object sender,System.ComponentModel.CancelEventArgs e) {
                if(Busy)
                {
                    e.Cancel=true;closeRequested=true;
                    if(cancel!=null)cancel.Cancel();
                }
                else watch.Stop();
            };
            Render(new Page(Step.Checking,0,"正在检查电脑","正在确认本机的模型路由。","正在检查…"));
        }
        T Find<T>(string name) where T:class {return (T)Window.FindName(name);}
        static Brush ColorOf(string hex){var brush=(SolidColorBrush)new BrushConverter().ConvertFromString(hex);brush.Freeze();return brush;}
        internal void Render(Page page)
        {
            Current=page;
            heading.Text=page.Title;body.Text=page.Body;caption.Text=page.Action;hint.Text=page.Foot;
            bool wait=page.Kind==Step.Busy || page.Kind==Step.Checking;
            main.IsEnabled=!wait || page.Action=="取消";
            more.IsEnabled=!wait;
            AutomationProperties.SetName(main,page.Action);
            Find<Shape>("Arrow").Visibility=wait?Visibility.Collapsed:Visibility.Visible;
            Find<Shape>("LinkGlyph").Visibility=page.Accent?Visibility.Collapsed:Visibility.Visible;
            Find<Shape>("AcceptGlyph").Visibility=page.Accent?Visibility.Visible:Visibility.Collapsed;
            for(int i=0;i<3;i++)
            {
                var box=Find<Border>("Dot"+i);var number=Find<TextBlock>("Num"+i);var name=Find<TextBlock>("Stage"+i);
                bool active=page.Index==i,passed=page.Index>i;
                box.Background=ColorOf(active?"#0D7260":passed?"#D9F4EA":"#EAF0F0");
                number.Text=passed?"✓":(i+1).ToString();
                number.Foreground=ColorOf(active?"#FFFFFF":passed?"#075F4F":"#5D7076");
                name.Foreground=ColorOf(active?"#0F6158":passed?"#256A5A":"#687C83");
            }
        }
        void Primary()
        {
            if(Busy)
            {
                if(cancel!=null && caption.Text=="取消"){cancel.Cancel();main.IsEnabled=false;caption.Text="正在停止…";}
                return;
            }
            switch(Current.Kind)
            {
                case Step.Switch:Run("switch",false);break;
                case Step.Change:Run("change",false);break;
                case Step.Login:Run("login",false);break;
                case Step.Setup:Run("setup",false);break;
                case Step.Trust:case Step.Account:Run("settings",false);break;
                case Step.Pair:Run("pair",false);break;
                case Step.Done:Run("verify",false);break;
                case Step.Wait:Run("evidence",false);break;
                default:Run("refresh",false);break;
            }
        }
        void Poll(bool resumed)
        {
            if(Busy || !follow || closeRequested || more.ContextMenu.IsOpen || Current==null) return;
            long delay=Current.Kind==Step.Trust || Current.Kind==Step.Account ? 9500 : 1800;
            if(Data.Now-lastPoll < (resumed?750:delay))return;
            switch(Current.Kind)
            {
                case Step.Wait:Run("evidence",true);break;
                case Step.Switch:Run("poll-switch",true);break;
                case Step.Restart:Run("poll-restart",true);break;
                case Step.Trust:case Step.Account:Run("refresh",true);break;
            }
        }
        bool Confirm(string message)
        {
            return MessageBox.Show(Window,message,"手机连接助手",MessageBoxButton.OKCancel,
                MessageBoxImage.Question,MessageBoxResult.Cancel)==MessageBoxResult.OK;
        }
        internal static Page EvidencePage(Evidence data)
        {
            if(data.Corroborated)
                return new Page(Step.Done,3,"模型请求已走第三方",
                    "本次提交和 CC Switch 的代理记录一致。请确认安卓端收到回复。","再次验证",
                    "已验证本次提交，后续请保持 CC Switch 运行。",true);
            if(data.Failed>0 || data.Other>0 || data.Sessions>1)
                return new Page(Step.Done,2,"需要再试一次",data.Message,"重新验证","请先暂停其他 Codex 任务。");
            return new Page(Step.Wait,2,"等待核对手机消息",data.Message,"再次核对","验证窗口为 30 分钟。");
        }
        internal async void Run(string action,bool silent)
        {
            Window.Dispatcher.VerifyAccess();
            if (!(SynchronizationContext.Current is DispatcherSynchronizationContext))
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Window.Dispatcher));
            if(Busy || closeRequested)return;
            if(action=="remove" && !Confirm("卸载本插件并撤销助手添加的路由设置？不会退出已登录的账号。"))return;
            if(action=="pause" && !Confirm("保留当前模型设置，暂停提交检查？暂停后助手不会拦截路由变化。"))return;
            if(action=="undo" && !Confirm("撤销助手添加的路由设置？CC Switch 自身的设置和凭据会保留。"))return;
            if(action=="change" && !Confirm("确认使用 CC Switch 当前的第三方路由？将替换之前的目标记录。"))return;
            Busy=true;
            Page previous=Current;
            long id=++operation;
            cancel=new CancellationTokenSource();
            CancellationToken token=cancel.Token;
            Action<string> note=delegate(string s){
                Window.Dispatcher.BeginInvoke(new Action(delegate {if(Busy && id==operation && !token.IsCancellationRequested)body.Text=s;}));
            };
            try
            {
                if(!silent)
                {
                    follow=false;
                    if(action=="test" || action=="login" || (action=="change" && previous.Index==1))
                        Render(new Page(Step.Busy,previous.Index,action=="test"?"正在离线自测":"正在准备登录",
                            "请稍候…","取消"));
                    else if(action!="switch" && action!="settings" && action!="info")
                        Render(new Page(Step.Busy,previous.Index,"正在检查电脑","正在核对登录与模型路由。","正在检查…"));
                }
                switch(action)
                {
                    case "switch":
                        await Task.Run(new Action(Windows.OpenSwitch));
                        follow=true;
                        if(previous.Kind!=Step.Switch) Render(await Task.Run(()=>flow.Read()));
                        return;
                    case "settings":
                        Windows.Settings(false);follow=true;return;
                    case "info":
                        var detail=await Task.Run(()=>flow.Detail());
                        MessageBox.Show(Window,detail,"连接详情",MessageBoxButton.OK,MessageBoxImage.Information);
                        follow=true;return;
                    case "test":
                        var result=await Task.Run(()=>SelfTest.Run(flow.Client.Exe,note,token));
                        Render(new Page(Step.Message,previous.Index,"本机自测通过",result,"返回连接助手","离线模拟未使用真实账号和手机。",true));return;
                    case "pause":case "undo":case "remove":
                        await Task.Run(delegate{if(action=="pause")flow.Store.Stop(false);else flow.Undo(action=="remove");});
                        Render(new Page(Step.Message,0,action=="pause"?"检查已暂停":action=="remove"?"插件已卸载":"已撤销路由更改",
                            action=="pause"?"保留了模型设置。再次连接后可恢复检查。":"已保留 ChatGPT 登录和 CC Switch 设置。请在方便时重开桌面应用。",
                            "返回连接助手"));return;
                    case "pair":case "verify":
                        if(!File.Exists(flow.Files.State) || !await Task.Run(()=>flow.ReadyForPair()))
                        {
                            Render(await Task.Run(()=>flow.Read()));
                            follow=true;return;
                        }
                        var cc=await Task.Run(()=>CCSwitch.Read(flow.Files.CC));
                        if(cc.Logging)await Task.Run(new Action(flow.Store.Mark));
                        if(action=="pair") Windows.Settings(true);
                        if(!cc.Logging)
                            Render(new Page(Step.Done,2,action=="pair"?"请扫描电脑上的二维码":"请开启用量记录",
                                "在 CC Switch 开启「记录请求用量」后，即可核对手机发来的请求。","开始验证"));
                        else
                            Render(new Page(Step.Wait,2,"在手机上试发一条消息",
                                "在安卓 ChatGPT 的 Remote 选这台电脑，发送“只回复 17”。助手会自动核对代理记录。",
                                "核对这条消息",action=="pair"?"首次使用请先在配对页点「添加」并扫码。":"请暂停其他任务，避免混淆测试结果。"));
                        follow=cc.Logging;return;
                    case "evidence":
                        var ev=await Task.Run(()=>flow.Store.Verify());
                        if(!silent || ev.Accepted>0 || ev.Other>0 || ev.Failed>0) Render(EvidencePage(ev));
                        follow=Current.Kind==Step.Wait;return;
                    case "poll-switch":
                        var sw=await Task.Run(()=>CCSwitch.Read(flow.Files.CC));
                        if(!sw.Ready){if(previous.Body!=Flow.SwitchPage(sw).Body)Render(Flow.SwitchPage(sw)); return;}
                        break;
                    case "poll-restart":
                        if(await Task.Run(delegate {var r=flow.Store.Current();return r!=null && Windows.Predates(r.Start,flow.Client.Exe);}))return;
                        break;
                    case "login":case "change":case "setup":
                        await Task.Run(()=>flow.Connect(action=="login" || (action=="change" && previous.Index==1),action=="change",token,note));
                        break;
                }
                Page next=await Task.Run(()=>flow.Read());
                Render(next);
                follow=next.Kind==Step.Restart || next.Kind==Step.Switch ||
                    (silent && (next.Kind==Step.Trust || next.Kind==Step.Account));
            }
            catch(Exception ex)
            {
                follow=false;
                string message=Flow.Notice(ex);
                if(ex is InvalidOperationException && (action=="evidence" || action=="verify" || action=="pair"))
                    message="请检查 CC Switch 的用量记录，然后重新验证。";
                if(token.IsCancellationRequested)
                    Render(new Page(Step.Message,previous.Index,"已取消","已停止本次操作。没有退出已有账号。","返回连接助手"));
                else if(action=="evidence")
                    Render(new Page(Step.Done,2,"需要重新验证",message,"重新验证"));
                else Render(new Page(Step.Retry,previous.Index,"暂时无法继续",message,"重新检查","可以从右上角「更多」查看详情或暂停检查。"));
            }
            finally
            {
                cancel.Dispose();cancel=null; Busy=false;lastPoll=Data.Now;
                if(closeRequested)Window.Close();
            }
        }
    }
}
