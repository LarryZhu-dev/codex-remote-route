using System;
using System.IO;
using System.Text;
namespace RemoteRoute
{
    internal static class NativeRunner
    {
        static void Check(bool value,string message){if(!value)throw new Exception(message);}
        public static void Main()
        {
            string root=Path.Combine(Path.GetTempPath(),"remote-native-"+Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                Environment.SetEnvironmentVariable("CODEX_HOME",root);
                var paths=new Paths(root,Path.Combine(root,".cc"));
                Package.Stage(paths);
                Check(Package.Intact(paths),"package integrity");
                Check(File.Exists(Path.Combine(paths.Market,"plugins","android-remote","hooks","Guard.exe")),"guard");
                Check(File.Exists(Path.Combine(paths.Market,"plugins","android-remote","assets","icon.png")),"icon");
                Package.Clean(paths);
                Check(!Directory.Exists(paths.Market),"cleanup");
                Console.WriteLine("PASS - native package stage, integrity, hook resource and cleanup.");
            }
            finally
            {
                if(Directory.Exists(root))Directory.Delete(root,true);
            }
        }
    }
}
