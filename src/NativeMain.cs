using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;

namespace RemoteRoute
{
    internal static class NativeMain
    {
        [STAThread]
        static int Main()
        {
            bool created;
            using (var single = new Mutex(true,@"Local\CodexPhoneSetup."+CCSwitch.Tag(Environment.UserName),out created))
            {
                if(!created)
                {
                    using(var self=Process.GetCurrentProcess())
                    {
                        foreach(var other in Process.GetProcessesByName(self.ProcessName))
                            using(other)try{if(other.Id!=self.Id && other.SessionId==self.SessionId && Windows.BringUp(other))break;}catch{}
                    }
                    return 0;
                }
                try
                {
                    var app=new Application {ShutdownMode=ShutdownMode.OnMainWindowClose};
                    var view=new Panel(new Flow(Paths.Local()));
                    return app.Run(view.Window);
                }
                catch (Exception error)
                {
                    MessageBox.Show(Flow.Notice(error),"手机连接助手",MessageBoxButton.OK,MessageBoxImage.Warning);
                    return 1;
                }
                finally{single.ReleaseMutex();}
            }
        }
    }
}
