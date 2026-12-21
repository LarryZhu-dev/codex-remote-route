using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
namespace RemoteRoute
{
    internal static class Guard
    {
        internal static int Check(string[] args, Stream incoming, Stream outgoing, Paths paths)
        {
            bool compact = args.Length == 1 && args[0] == "--compact";
            string reason = "请重新打开「手机连接助手」，确认 CC Switch 本地路由。";
            try
            {
                if (!File.Exists(paths.State)) return 0;
                using (var reader = new StreamReader(incoming,Data.Utf8,true,4096,true))
                {
                    var builder = new StringBuilder();
                    char[] chars = new char[4096];
                    int count;
                    while ((count = reader.Read(chars,0,chars.Length)) > 0)
                    {
                        if (builder.Length + count > 32*1024*1024)
                            throw new SafeError("本次输入较大，未能安全核对模型路由。");
                        builder.Append(chars,0,count);
                    }
                    var json = Data.Serializer();
                    json.MaxJsonLength = 32*1024*1024;
                    var data = json.DeserializeObject(builder.ToString()) as Dictionary<string,object>;
                    object session, name;
                    if (data == null || !data.TryGetValue("hook_event_name",out name) ||
                        (string)name != (compact ? "PreCompact" : "UserPromptSubmit"))
                        throw new SafeError("无法确认 Codex 的检查事件。");
                    data.TryGetValue("session_id",out session);
                    new RouteStore(paths).CheckSubmission(session as string);
                }
                return 0;
            }
            catch (SafeError e) {reason = e.Message;}
            catch (RouteException e) {reason = e.Message;}
            catch (Exception) {}
            return Block(outgoing,compact,reason);
        }

        static int Block(Stream stream, bool compact, string reason)
        {
            string message = "本次操作已暂停。" + reason;
            var response = compact ?
                new Dictionary<string,object> {{"continue",false},{"stopReason",message},{"systemMessage",message}} :
                new Dictionary<string,object> {{"decision","block"},{"reason",message}};
            string json=Data.Serializer().Serialize(response);
            var text = new StringBuilder();
            foreach (char c in json)
                if (c > 127) text.Append("\\u"+((int)c).ToString("x4")); else text.Append(c);
            byte[] bytes=Encoding.ASCII.GetBytes(text.ToString()+"\n");
            stream.Write(bytes,0,bytes.Length);
            stream.Flush();
            return 0;
        }

        internal static int Main(string[] args)
        {
            if (args.Length != 1 || (args[0]!="--submit" && args[0]!="--compact")) return 1;
            try { return Check(args,Console.OpenStandardInput(),Console.OpenStandardOutput(),Paths.Local()); }
            catch
            {
                try { return Block(Console.OpenStandardOutput(),args[0]=="--compact","无法确认本机配置。"); }
                catch { return 2; }
            }
        }
    }
}
