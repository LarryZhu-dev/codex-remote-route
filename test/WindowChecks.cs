using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Threading;
using System.Diagnostics;

namespace RemoteRoute
{
    internal static class WindowChecks
    {
        static void Check(bool okay,string step){if(!okay)throw new Exception(step);}
        static void Finish(Panel p)
        {
            var seconds=Stopwatch.StartNew();
            var frame=new DispatcherFrame();
            var t=new DispatcherTimer(DispatcherPriority.Background,Dispatcher.CurrentDispatcher) {Interval=TimeSpan.FromMilliseconds(70)};
            t.Tick+=delegate{if(!p.Busy || seconds.ElapsedMilliseconds>60000)frame.Continue=false;};
            t.Start();Dispatcher.PushFrame(frame);t.Stop();
            Check(!p.Busy,"UI timeout");
        }
        internal static void Run()
        {
            var root=Path.Combine(Path.GetTempPath(),"rr-ui-"+Guid.NewGuid().ToString("N"));
            var paths=new Paths(root,Path.Combine(root,"cc"));
            var engine=new Flow(paths);
            Console.WriteLine("UI creating");
            var panel=new Panel(engine);
            Console.WriteLine("UI constructed");
            try
            {
                panel.Window.ShowInTaskbar=false;
                panel.Window.ShowActivated=false;
                panel.Window.Opacity=0;
                panel.Window.Show();
                Console.WriteLine("UI shown");
                Finish(panel);
                Console.WriteLine("UI loaded "+panel.Current.Title);
                Check(panel.Current.Kind==Step.Switch || panel.Current.Kind==Step.Retry, "initial page");
                Check(!Directory.Exists(root),"no writes on open");
                var main=(Button)panel.Window.FindName("Primary");
                var more=(Button)panel.Window.FindName("More");
                Check(main.IsEnabled && more.IsEnabled,"control available");
                foreach (var page in new [] {Flow.LoginPage(),Flow.TrustPage(),Flow.PairPage(),
                    Panel.EvidencePage(new Evidence{Corroborated=true}),Flow.SwitchPage(new CcState{Installed=true,Port=15721})})
                {
                    panel.Render(page);
                    panel.Window.UpdateLayout();
                    var head=(TextBlock)panel.Window.FindName("Heading");
                    Check(head.Text==page.Title && head.ActualWidth>25 && main.IsEnabled && main.ActualWidth>150,"layout "+page.Kind);
                }
                var test=(MenuItem)more.ContextMenu.Items[1];
                Check((string)test.Tag=="test","self-test item");
                Console.WriteLine("UI test clicked");
                test.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(panel.Busy,"menu invokes self-test");
                Finish(panel);
                Check(panel.Current.Title=="本机自测通过","offline test result "+panel.Current.Title+" "+panel.Current.Body);
                Console.WriteLine("Offline test: "+panel.Current.Body);
                main.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Finish(panel);
                Check((panel.Current.Kind==Step.Switch || panel.Current.Kind==Step.Retry) && main.IsEnabled,"main navigation");
                Check(!Directory.Exists(root),"no config or state changes in UI test");
            }
            finally{Console.WriteLine("UI closing");panel.Window.Close();Console.WriteLine("UI closed");}
        }
    }
}
