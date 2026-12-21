using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace RemoteRoute
{
    // Installs only the six embedded components that make up this plugin.
    internal static class Package
    {
        internal const string Id = "android-remote@codex-remote-windows";
        internal const string PluginFolder = @"plugins\android-remote";
        internal static readonly string[] Files = new [] {
            @".agents\plugins\marketplace.json", PluginFolder+@"\plugin.json",
            PluginFolder+@"\skills\remote-route\SKILL.md", PluginFolder+@"\assets\icon.png",
            PluginFolder+@"\hooks\Guard.exe", PluginFolder+@"\hooks\hooks.json"
        };
        static readonly string[] Resources = { "marketplace", "plugin", "skill", "mark", "guard", "hooks" };


        public static byte[] Resource(string id)
        {
            using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("RemoteRoute."+id))
            {
                if (stream==null || stream.Length>2*1024*1024) throw new SafeError("程序中的插件不完整，请重新下载。");
                using(var mem=new MemoryStream())
                {
                    stream.CopyTo(mem);
                    return mem.ToArray();
                }
            }
        }

        static void MakeFolder(string dir)
        {
            if (String.IsNullOrEmpty(dir)) throw new SafeError("无法确认插件位置。");
            Directory.CreateDirectory(dir);
            if ((File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0)
                throw new SafeError("插件目录不是本机普通目录，已停止安装。");
        }
        static void EnsureParent(string root, string name)
        {
            string current = root;
            MakeFolder(current);
            foreach (string part in Path.GetDirectoryName(name).Split('\\'))
            {
                current=Path.Combine(current,part);
                MakeFolder(current);
            }
        }

        static string Command(string path)
        {
            // Prefer a single unquoted path valid in either default Windows host shell.
            // Other paths are supplied by Codex, without interpolating them into a shell script.
            if (Regex.IsMatch(path,@"^[a-zA-Z]:\\[\p{L}\p{N}_.\\\-~]+$"))
                return path;

            return "& \"$env:PLUGIN_ROOT\\hooks\\Guard.exe\"";
        }

        static byte[] Bytes(string root,int index)
        {
            byte[] content=Resource(Resources[index]);
            if(Resources[index]!="hooks") return content;
            string raw=Data.Utf8.GetString(content);
            // Target the installed copy whose bytes are covered by the plugin's trust fingerprint.
            string home=Directory.GetParent(Directory.GetParent(root).FullName).FullName;
            string exe=Path.Combine(home,@"plugins\cache\codex-remote-windows\android-remote\2.0.0\hooks\Guard.exe");
            string value=Data.Serializer().Serialize(Command(exe));
            string final=raw.Replace("@@EXEC@@",value.Substring(1,value.Length-2));
            Data.Serializer().DeserializeObject(final);
            return Data.Utf8.GetBytes(final);
        }

        public static bool Intact(Paths paths)
        {
            try
            {
                for(int i=0;i<Files.Length;i++)
                {
                    var name=Path.Combine(paths.Market,Files[i]);
                    if (!File.Exists(name) || (File.GetAttributes(name)&FileAttributes.ReparsePoint)!=0 ||
                        new FileInfo(name).Length>2097152 || !File.ReadAllBytes(name).SequenceEqual(Bytes(paths.Market,i))) return false;
                }
                return true;
            }
            catch { return false; }
        }

        public static void Stage(Paths paths)
        {
            MakeFolder(paths.DirectoryPath);
            for(int i=0;i<Files.Length;i++)
            {
                var name=Path.Combine(paths.Market,Files[i]);
                EnsureParent(paths.Market,Files[i]);
                byte[] data=Bytes(paths.Market,i);
                if (File.Exists(name))
                {
                    if ((File.GetAttributes(name)&FileAttributes.ReparsePoint)!=0)
                        throw new SafeError("插件文件路径已变化，安装暂停。");
                    if(new FileInfo(name).Length<=2097152 && File.ReadAllBytes(name).SequenceEqual(data)) continue;
                }
                Data.Write(name,data);
            }
            if(!Intact(paths)) throw new SafeError("插件资源校验失败，请重新打开连接助手。");
        }

        public static void Clean(Paths paths)
        {
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for(int i=Files.Length-1;i>=0;i--)
            {
                var name=Path.Combine(paths.Market,Files[i]);
                string p=Path.GetDirectoryName(name);
                while(p!=null && p.StartsWith(paths.Market+"\\",StringComparison.OrdinalIgnoreCase))
                {
                    if(Directory.Exists(p) && (File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)
                        throw new SafeError("插件文件夹已更改，已跳过清理。");
                    directories.Add(p);
                    p=Path.GetDirectoryName(p);
                }
                if(File.Exists(name) && (File.GetAttributes(name)&FileAttributes.ReparsePoint)==0 &&
                   new FileInfo(name).Length<=2097152 && File.ReadAllBytes(name).SequenceEqual(Bytes(paths.Market,i)))
                    File.Delete(name);
            }
            directories.Add(paths.Market);
            directories.Add(paths.DirectoryPath);
            foreach (string dir in directories.OrderByDescending(x=>x.Length))
                if(Directory.Exists(dir) && (File.GetAttributes(dir)&FileAttributes.ReparsePoint)==0 &&
                    !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir,false);
        }
    }
}
