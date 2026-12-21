using System;
using System.IO;
using System.Threading;
using System.Windows;
namespace RemoteRoute
{
    internal static class TestAll
    {
        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                Console.OutputEncoding=new System.Text.UTF8Encoding(false);
                AppDomain.CurrentDomain.UnhandledException+=delegate(object sender,UnhandledExceptionEventArgs e){ try {var ex=e.ExceptionObject as Exception;Console.Error.WriteLine("UNHANDLED "+ex.GetType().Name+" "+ex.Message);}catch{} };
                if(args.Length>0 && args[0]=="ui") {Test("UI",WindowChecks.Run);return 0;}
                Test("TOML + sign-in store + rollback",RouteConfigTests.Run);
                Test("CC Switch + listener + actual proxy receipts",CCSwitchTests.Run);
                Test("Codex detection and install/remove",CodexTests.Run);
                Test("Isolated account states",KeyringTests.Run);
                Test("Embedded package",NativeRunner.Main);
                Test("Layout and viewbox",delegate{XamlCheck.Run("Panel.xaml");});
                Test("State transitions",FlowTests.Run);
                Test("Native panel action dispatch and offline self-test",WindowChecks.Run);
                Console.WriteLine("ALL NATIVE CHECKS PASSED");
                return 0;
            }
            catch (Exception e)
            {
                Console.WriteLine("TEST FAILED "+e.GetType().Name+" "+e.Message);
                Console.WriteLine(e.StackTrace);
                return 2;
            }
        }
        static void Test(string name,Action run)
        {
            Console.WriteLine("CHECK "+name);
            run();Console.WriteLine("PASS "+name);
        }
    }
}
