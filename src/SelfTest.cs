using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace RemoteRoute
{
    using Map = Dictionary<string, object>;

    internal sealed class TestException : Exception
    {
        internal TestException(string message) : base(message) { }
    }

    // Synthetic model requests only. The temporary responder never forwards traffic.
    internal static class SelfTest
    {
        private const string Model = "gpt-6.3-astra";
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static JavaScriptSerializer Json()
        {
            return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024, RecursionLimit = 128 };
        }

        private static void Check(bool ok, string error)
        {
            if (!ok) throw new TestException(error);
        }

        private static string RandomId() { return Guid.NewGuid().ToString("N"); }

        internal static string Run(string codexExe, Action<string> progress, CancellationToken token)
        {
            if (progress == null) progress = delegate { };
            string root = null;
            try
            {
                token.ThrowIfCancellationRequested();
                Check(!String.IsNullOrEmpty(codexExe) && Path.IsPathRooted(codexExe) && File.Exists(codexExe)
                    && String.Equals(Path.GetFileName(codexExe), "codex.exe", StringComparison.OrdinalIgnoreCase),
                    "未找到本机 Codex，请打开桌面应用后重试。");
                string system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenAI", "Codex");
                foreach (string name in new[] { "requirements.toml", "managed_config.toml", "config.toml", "hooks.json" })
                    Check(!File.Exists(Path.Combine(system, name)), "电脑有系统级 Codex 设置，已跳过隔离自测。");
                string temporary = Path.GetFullPath(Path.GetTempPath());
                Check(!temporary.StartsWith(@"\\", StringComparison.Ordinal), "请使用本地临时目录运行自测。");
                string dir = Path.Combine(temporary, "CodexRouteCheck-" + RandomId());
                Check(!Directory.Exists(dir), "未能创建独立的自测目录。");
                root = Directory.CreateDirectory(dir).FullName;
                Directory.CreateDirectory(Path.Combine(root, "home"));
                Directory.CreateDirectory(Path.Combine(root, "project"));
                progress("正在准备离线环境…");
                using (var fixture = new Responder())
                {
                    File.WriteAllText(Path.Combine(root, "home", "config.toml"), Configuration(fixture), Utf8);
                    string[] providers = { null, "openai", "custom" };
                    string[] ids = new string[providers.Length];
                    using (var first = new Client(codexExe, root, fixture, token))
                    {
                        progress("正在测试默认会话和两种模型入口…");
                        for (int i = 0; i < ids.Length; ++i)
                        {
                            ids[i] = first.Thread(providers[i], null);
                            first.Turn(ids[i], providers[i], "message");
                        }
                    }
                    progress("正在重新打开会话，检查续聊与代理拒绝…");
                    using (var second = new Client(codexExe, root, fixture, token))
                    {
                        for (int i = 0; i < ids.Length; ++i)
                        {
                            second.Thread(providers[i], ids[i]);
                            second.Turn(ids[i], providers[i], "message");
                            second.Turn(ids[i], providers[i], "reject");
                            if (i > 0)
                            {
                                progress(i == 1 ? "正在测试内置入口的审查与压缩…" : "正在测试自定义入口的审查与压缩…");
                                second.Turn(ids[i], providers[i], "review");
                                second.Turn(ids[i], providers[i], "compact");
                            }
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    Check(!fixture.Unexpected, "发现不符合预期的测试请求，请检查 Codex 版本。");
                }
                return "本机离线自测通过，新建、续聊、审查和压缩均走同一模拟代理，拒绝请求后未观察到切换入口。";
            }
            catch (OperationCanceledException) { throw new TestException("已取消本机自测。"); }
            catch (TestException) { throw; }
            catch (SocketException) { throw new TestException("未能打开本地测试端口，请稍后重试。"); }
            catch (Exception) { throw new TestException("本机自测未完成，请确认 Codex 已安装并可正常启动。"); }
            finally { if (root != null) RemoveTemporary(root); }
        }

        private static void RemoveTemporary(string root)
        {
            string full = Path.GetFullPath(root);
            if (!String.Equals(Path.GetDirectoryName(full), Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/'),
                               StringComparison.OrdinalIgnoreCase)
                    || !Path.GetFileName(full).StartsWith("CodexRouteCheck-", StringComparison.Ordinal)) return;
            for (int n = 0; n < 12; n++)
            {
                try
                {
                    if (!Directory.Exists(full)) return;
                    if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) break;
                    // .NET Framework removes child junctions without following them.
                    Directory.Delete(full, true);
                    return;
                }
                catch (IOException) { Thread.Sleep(75); }
                catch (UnauthorizedAccessException) { Thread.Sleep(75); }
            }
            throw new TestException("已停止自测，但测试文件仍在使用中，请稍后再试。");
        }

        private static string Configuration(Responder fixture)
        {
            return String.Format(CultureInfo.InvariantCulture,
                "model=\"{0}\"\nmodel_provider=\"openai\"\nopenai_base_url=\"{1}/v1\"\n" +
                "chatgpt_base_url=\"{1}/chatgpt/\"\ncheck_for_update_on_startup=false\n" +
                "cli_auth_credentials_store=\"file\"\nweb_search=\"disabled\"\n" +
                "sandbox_mode=\"read-only\"\napproval_policy=\"on-request\"\n" +
                "[model_providers.custom]\nname=\"Local test route\"\nwire_api=\"responses\"\n" +
                "base_url=\"{1}/v1\"\nrequires_openai_auth=false\nsupports_websockets=false\n" +
                "request_max_retries=0\nstream_max_retries=0\n" +
                "[model_providers.custom.http_headers]\nx-local-route-check=\"{2}\"\n" +
                "[analytics]\nenabled=false\n[feedback]\nenabled=false\n[skills.bundled]\nenabled=false\n",
                Model, fixture.Url, fixture.RouteMarker);
        }

        private static void Isolate(ProcessStartInfo info, string root, string url)
        {
            var env = info.EnvironmentVariables;
            env.Clear();
            foreach (var name in new[] { "SystemRoot", "SystemDrive", "WINDIR", "PATHEXT", "PROCESSOR_ARCHITECTURE",
                    "PROGRAMFILES", "PROGRAMW6432", "ProgramData", "ALLUSERSPROFILE", "PATH", "LANG", "LC_ALL", "COMSPEC" })
            {
                string value = Environment.GetEnvironmentVariable(name);
                if (value != null) env[name] = value;
            }
            var folders = new Dictionary<string, string> {
                {"HOME", "profile"}, {"USERPROFILE", "profile"}, {"APPDATA", @"profile\roaming"},
                {"LOCALAPPDATA", @"profile\local"}, {"CODEX_HOME", "home"}, {"CODEX_SQLITE_HOME", "home"},
                {"TEMP", "temp"}, {"TMP", "temp"}, {"TMPDIR", "temp"},
                {"XDG_CONFIG_HOME", @"profile\config"}, {"XDG_CACHE_HOME", @"profile\cache"}
            };
            foreach (var item in folders)
                env[item.Key] = Directory.CreateDirectory(Path.Combine(root, item.Value)).FullName;
            env["GIT_CONFIG_NOSYSTEM"] = "1";
            env["GIT_CONFIG_GLOBAL"] = "NUL";
            env["OPENAI_API_KEY"] = "synthetic-loopback-only-" + RandomId();
            foreach (var key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "WS_PROXY", "WSS_PROXY" }) env[key] = url;
            env["NO_PROXY"] = "127.0.0.1,localhost,::1";
        }

        private static object Field(Map map, string name)
        {
            object value;
            return map != null && map.TryGetValue(name, out value) ? value : null;
        }
        private static Map Child(Map map, string name) { return Field(map, name) as Map; }
        private static string Text(Map map, string name) { return Field(map, name) as string; }
        private static string Normalize(string path)
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path.Substring(4);
            return Path.GetFullPath(path).TrimEnd('\\', '/');
        }

        private sealed class Client : IDisposable
        {
            private readonly Process process;
            private readonly string project;
            private readonly CancellationToken token;
            private readonly Responder fixture;
            private readonly BlockingCollection<string> lines = new BlockingCollection<string>();
            private readonly Queue<Map> pending = new Queue<Map>();
            private readonly JavaScriptSerializer codec = Json();
            private int seq;
            private bool started;

            internal Client(string exe, string root, Responder responder, CancellationToken cancellation)
            {
                project = Path.Combine(root, "project");
                fixture = responder;
                token = cancellation;
                var info = new ProcessStartInfo {
                    FileName = exe, Arguments = "app-server --stdio", WorkingDirectory = project,
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Utf8, StandardErrorEncoding = Encoding.UTF8
                };
                Isolate(info, root, responder.Url);
                process = new Process { StartInfo = info };
                process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs args)
                {
                    if (args.Data == null) lines.CompleteAdding();
                    else lines.Add(args.Data);
                };
                process.ErrorDataReceived += delegate { };
                try
                {
                    token.ThrowIfCancellationRequested();
                    started = process.Start();
                    Check(started, "无法启动隔离的 Codex 测试进程。");
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    var init = Call("initialize", new {
                        clientInfo = new { name = "codex_route_probe", version = "2.0.0" },
                        capabilities = new { experimentalApi = true, explicitGatewayOauth = true }
                    });
                    string home = Text(init, "codexHome");
                    Check(home != null && String.Equals(Normalize(home),Normalize(Path.Combine(root, "home")),
                          StringComparison.OrdinalIgnoreCase), "没有确认 Codex 使用隔离目录，已停止自测。");
                    Send(new { method = "initialized" });
                    Check(Field(Call("configRequirements/read", null), "requirements") == null,
                          "检测到受管设置，已跳过隔离自测。");
                    var cfg = Call("modelProvider/list", new { });
                    var names = new HashSet<string>();
                    foreach (var entry in (object[])cfg["data"])
                    {
                        var item = (Map)entry;
                        string id = Text(item, "id");
                        if (id != "openai" && id != "custom") continue;
                        Check(Text(item, "baseUrl") == fixture.Url + "/v1", "本地模型地址与自测配置不符，已停止。");
                        names.Add(id);
                    }
                    Check(names.Count == 2 && Text(cfg, "defaultProviderId") == "openai",
                        "未能确认两个模型入口均为本地地址，已停止自测。");
                }
                catch { Dispose(); throw; }
            }

            private void Send(object value)
            {
                token.ThrowIfCancellationRequested();
                byte[] bytes = Utf8.GetBytes(codec.Serialize(value) + "\n");
                Stream pipe = process.StandardInput.BaseStream;
                pipe.Write(bytes, 0, bytes.Length);
                pipe.Flush();
            }

            private Map Receive(Stopwatch timer)
            {
                token.ThrowIfCancellationRequested();
                string line;
                int left = 20000 - (int)timer.ElapsedMilliseconds;
                if (left <= 0 || !lines.TryTake(out line, left, token))
                    throw new TestException("Codex 未及时响应，请稍后重试本机自测。");
                Map message = (Map)codec.DeserializeObject(line);
                Check(!(message.ContainsKey("id") && message.ContainsKey("method")),
                      "自测收到意外的交互要求，已停止且未授权。");
                return message;
            }

            private Map Call(string method, object parameters)
            {
                var request = new Map { {"id", ++seq}, {"method",method} };
                if (parameters != null) request["params"] = parameters;
                Send(request);
                var timer = Stopwatch.StartNew();
                while (true)
                {
                    Map message = Receive(timer);
                    if (Object.Equals(Field(message,"id"), seq))
                    {
                        var result = Child(message, "result");
                        Check(result != null, "当前 Codex 无法执行此项测试，请检查应用版本。");
                        return result;
                    }
                    pending.Enqueue(message);
                }
            }

            internal string Thread(string provider, string id)
            {
                var args = new Map();
                if (id == null)
                {
                    args.Add("cwd",project);
                    args.Add("sandbox","read-only");
                    args.Add("approvalPolicy","on-request");
                    if (provider != null) args.Add("modelProvider", provider);
                }
                else
                {
                    args.Add("threadId", id);
                    args.Add("excludeTurns", true);
                }
                var response = Call(id == null ? "thread/start" : "thread/resume", args);
                var thread = Child(response,"thread");
                string actual = Text(thread,"id");
                string expected = provider ?? "openai";
                Check(actual != null && (id == null || actual == id) && Text(response,"modelProvider") == expected
                       && Text(thread,"modelProvider") == expected, "测试会话的模型入口发生变化，已停止。");
                return actual;
            }

            internal void Turn(string id, string provider, string phase)
            {
                pending.Clear();
                var frame = new TestFrame(provider, phase);
                int deniedBefore = Volatile.Read(ref fixture.DeniedProxyConnections);
                fixture.Current = frame;
                string turnId = null;
                string item = "agentMessage";
                if (phase == "compact")
                {
                    Call("thread/compact/start", new { threadId = id });
                    item = "contextCompaction";
                }
                else if (phase == "review")
                {
                    var review = Call("review/start", new { threadId = id, delivery = "inline",
                        target = new { type = "custom", instructions = "Review only the synthetic test fixture." } });
                    Check(Text(review,"reviewThreadId") == id, "测试审查会话不一致，已停止。");
                    turnId = Text(Child(review, "turn"), "id");
                    item = "exitedReviewMode";
                }
                else
                {
                    var turn = Call("turn/start", new { threadId = id,
                        input = new[] { new { type = "text", text = "Respond briefly." } } });
                    turnId = Text(Child(turn, "turn"), "id");
                }
                bool received = false;
                var watch = Stopwatch.StartNew();
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    Map msg = pending.Count > 0 ? pending.Dequeue() : Receive(watch);
                    var data = Child(msg, "params");
                    if (Text(data, "threadId") != id) continue;
                    string method = Text(msg, "method");
                    if (turnId == null && method == "turn/started") turnId = Text(Child(data, "turn"), "id");
                    if (method == "item/completed" && Text(data, "turnId") == turnId)
                    {
                        var done = Child(data,"item");
                        if (Text(done,"type") == item && (item != "agentMessage" || Text(done,"text") == frame.Marker))
                            received = true;
                    }
                    var current = Child(data,"turn");
                    if (method != "turn/completed" || turnId == null || Text(current,"id") != turnId) continue;
                    string result = Text(current, "status");
                    Check(!fixture.Unexpected && frame.Posts > 0 && !frame.WrongRoute, "请求未到达预期模型入口，自测没有通过。");
                    if (phase == "reject")
                    {
                        Check(result == "failed" && !received, "代理拒绝后仍收到回复，请核实模型入口。");
                        Check(Volatile.Read(ref fixture.DeniedProxyConnections) == deniedBefore,
                              "代理拒绝期间检测到其他联网尝试，请稍后重试。");
                    }
                    else
                        Check(result == "completed" && received, "未收到预期的测试回复，请检查 Codex 版本。");
                    break;
                }
            }

            public void Dispose()
            {
                try
                {
                    if (started)
                    {
                        try { process.StandardInput.Close(); } catch (IOException) { }
                        if (!process.WaitForExit(1500))
                        {
                            try { process.Kill(); } catch (InvalidOperationException) { }
                        }
                        process.WaitForExit();
                    }
                }
                finally { process.Dispose(); lines.Dispose(); }
            }
        }

        private sealed class TestFrame
        {
            internal readonly bool Custom, Reject, Compact;
            internal readonly string Marker;
            internal volatile bool WrongRoute;
            internal int Posts;

            internal TestFrame(string provider, string action)
            {
                Custom = provider == "custom";
                Reject = action == "reject";
                Compact = !Custom && action == "compact";
                Marker = action == "review"
                    ? "{\"findings\":[],\"overall_correctness\":\"patch is correct\",\"overall_explanation\":\"Synthetic test passed.\",\"overall_confidence_score\":1.0}"
                    : "ok_" + RandomId();
            }

            internal string Stream()
            {
                string message = "msg_" + RandomId();
                string response = "resp_" + RandomId();
                long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var events = new List<Map>();
                var part = new { type = "output_text", text = Marker, annotations = new object[0] };
                object output = new { id = message, type = "message", role = "assistant", status = "completed", content = new[] {part} };
                if (Compact) output = new { id = "cmp_" + RandomId(), type = "compaction", encrypted_content = "synthetic-" + RandomId() };
                object initial = Compact ? output : new { id = message, type = "message", role = "assistant", status = "in_progress", content = new object[0] };
                var usage = new { input_tokens = 10, output_tokens = 4, total_tokens = 14, input_tokens_details = new { cached_tokens = 0 },
                    output_tokens_details = new { reasoning_tokens = 0 } };
                var opening = new { id = response, @object = "response", created_at = created, model = Model, status = "in_progress",
                    output = new object[0], usage = usage };
                var closing = new { id = response, @object = "response", created_at = created, model = Model, status = "completed",
                    output = new[] {output}, usage = usage };
                events.Add(new Map { {"type","response.created"}, {"response",opening} });
                events.Add(new Map { {"type","response.output_item.added"}, {"output_index",0}, {"item",initial} });
                if (!Compact)
                {
                    var context = new Map { {"item_id",message}, {"content_index",0}, {"output_index",0} };
                    var empty = new { type = "output_text", text = "", annotations = new object[0] };
                    events.Add(new Map(context) { {"type","response.content_part.added"}, {"part",empty} });
                    events.Add(new Map(context) { {"type","response.output_text.delta"}, {"delta",Marker} });
                    events.Add(new Map(context) { {"type","response.output_text.done"}, {"text",Marker} });
                    events.Add(new Map(context) { {"type","response.content_part.done"}, {"part",part} });
                }
                events.Add(new Map { {"type","response.output_item.done"}, {"output_index",0}, {"item",output} });
                events.Add(new Map { {"type","response.completed"}, {"response",closing} });
                var text = new StringBuilder();
                var json = Json();
                for (int index = 0; index < events.Count; index++)
                {
                    var entry = events[index];
                    entry.Add("sequence_number", index);
                    text.Append("event: ").Append(entry["type"]).Append("\ndata: ").Append(json.Serialize(entry)).Append("\n\n");
                }
                return text.ToString();
            }
        }

        private sealed class Responder : IDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly Thread reader;
            private readonly string authority;
            internal readonly string Url;
            internal readonly string RouteMarker = RandomId();
            internal volatile TestFrame Current;
            internal volatile bool Unexpected;
            internal int DeniedProxyConnections;
            private volatile bool stopping;
            private volatile TcpClient active;

            internal Responder()
            {
                reader = new Thread(Accept) { IsBackground = true, Name = "Local Codex test" };
                try
                {
                    listener.Start(16);
                    authority = "127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
                    Url = "http://" + authority;
                    reader.Start();
                }
                catch { listener.Stop(); throw; }
            }

            private void Accept()
            {
                while (!stopping)
                {
                    try
                    {
                        using (var client = listener.AcceptTcpClient())
                        {
                            active = client;
                            if (stopping) return;
                            client.ReceiveTimeout = 2200;
                            client.SendTimeout = 2200;
                            using (NetworkStream raw = client.GetStream())
                            using (var buffered = new BufferedStream(raw, 8192))
                                Respond(buffered);
                        }
                    }
                    catch (ObjectDisposedException) { if (!stopping) Unexpected = true; }
                    catch (SocketException) { if (!stopping) Unexpected = true; }
                    catch (IOException) { /* The client may cancel a preflight socket during shutdown. */ }
                    catch (Exception) { if (!stopping) Unexpected = true; }
                    finally { active = null; }
                }
            }

            private static void Reply(Stream stream, string code, string body)
            {
                byte[] content = Utf8.GetBytes(body);
                var head = new StringBuilder("HTTP/1.1 ").Append(code).Append("\r\nConnection: close\r\n")
                    .Append("Cache-Control: no-store\r\nContent-Type: ")
                    .Append(code == "200 OK" ? "text/event-stream" : "application/json")
                    .Append("\r\nContent-Length: ").Append(content.Length.ToString(CultureInfo.InvariantCulture))
                    .Append("\r\n");
                if (code.StartsWith("426", StringComparison.Ordinal)) head.Append("Upgrade: websocket\r\n");
                byte[] header = Encoding.ASCII.GetBytes(head.Append("\r\n").ToString());
                stream.Write(header, 0, header.Length);
                stream.Write(content, 0, content.Length);
                stream.Flush();
            }

            private void Respond(Stream stream)
            {
                var timer = Stopwatch.StartNew();
                var header = new StringBuilder();
                int tail = 0;
                while (tail != 0x0d0a0d0a)
                {
                    int n = stream.ReadByte();
                    if (n < 0 || timer.ElapsedMilliseconds > 3200 || header.Length >= 49152) return;
                    header.Append((char)n);
                    tail = unchecked((tail << 8) | n);
                }
                string[] lines = header.ToString().Split(new[] {"\r\n"}, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;
                string[] request = lines[0].Split(' ');
                if (request.Length != 3 || request[0] == "CONNECT" || !request[1].StartsWith("/",StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref DeniedProxyConnections);
                    Reply(stream,"403 Forbidden","{}");
                    return;
                }
                var fields = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                for (int i=1; i<lines.Length; i++)
                {
                    int split = lines[i].IndexOf(':');
                    if (split > 0) fields[lines[i].Substring(0,split)] = lines[i].Substring(split+1).Trim();
                }
                string value;
                if (!fields.TryGetValue("Host",out value) || value != authority)
                {
                    Reply(stream,"403 Forbidden","{}");
                    return;
                }
                string path = request[1].Split('?')[0];
                if (path != "/v1/responses")
                {
                    if (path.EndsWith("/responses",StringComparison.Ordinal)) Unexpected = true;
                    Reply(stream,"404 Not Found","{}");
                    return;
                }
                if (request[0] == "GET" && fields.TryGetValue("Upgrade",out value)
                    && String.Equals(value,"websocket",StringComparison.OrdinalIgnoreCase))
                {
                    Reply(stream,"426 Upgrade Required","{\"error\":{\"message\":\"Use HTTP streaming instead.\"}}");
                    return;
                }
                int length;
                if (request[0] != "POST" || fields.ContainsKey("Transfer-Encoding")
                    || !fields.TryGetValue("Content-Length",out value)
                    || !Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out length)
                    || length < 2 || length > 8388608)
                {
                    Unexpected = true;
                    Reply(stream,"400 Bad Request","{}");
                    return;
                }
                byte[] body = new byte[length];
                for (int consumed = 0; consumed < length;)
                {
                    int count = stream.Read(body,consumed,length-consumed);
                    if (count <= 0 || timer.ElapsedMilliseconds > 5500) return;
                    consumed += count;
                }
                var data = (Map)Json().DeserializeObject(Utf8.GetString(body));
                TestFrame frame = Current;
                if (frame == null || Text(data, "model") != Model || !Object.Equals(Field(data,"stream"),true))
                {
                    Unexpected = true;
                    Reply(stream, "400 Bad Request","{}");
                    return;
                }
                bool custom = fields.TryGetValue("x-local-route-check",out value) && value == RouteMarker;
                if (frame.Custom != custom) frame.WrongRoute = true;
                Interlocked.Increment(ref frame.Posts);
                if (frame.Reject)
                    Reply(stream,"400 Bad Request","{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"Mock rejection\"}}");
                else
                    Reply(stream,"200 OK",frame.Stream());
            }

            public void Dispose()
            {
                stopping = true;
                listener.Stop();
                TcpClient pending = active;
                if (pending != null) pending.Close();
                reader.Join();
            }
        }
    }
}
