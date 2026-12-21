using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace RemoteRoute
{
    internal sealed class CcState
    {
        public bool Installed, Attached, ThirdParty, Healthy, Logging, KeepLogin, Paused, Unified, Stack, Failover, Pending, Ready;
        public int Port;
        public string TargetTag, Issue;
    }

    internal sealed class Evidence
    {
        public int Accepted, Failed, Other, Sessions;
        public long Tokens;
        public bool Matched, Corroborated;
        public string Message;
    }

    internal static class CCSwitch
    {
        private const string ExeName = "cc-switch.exe";
        private const string ProbeHeader = "x-cc-switch-loopback-probe";
        private const string TableError = "无法读取 CC Switch 路由数据，请确认版本和本地文件权限。";
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal static string Tag(string text)
        {
            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Utf8.GetBytes(text ?? ""));
                var output = new StringBuilder(20);
                for (int i = 0; i < 10; i++)
                    output.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
                return output.ToString();
            }
        }

        // An exact process image or registered installation, never a command line from a configuration file.
        private static string InstalledImage(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return null;
            try
            {
                path = path.Trim().Trim('"');
                if (path.Length < 4 || path[1] != ':' || path[2] != '\\') return null;
                if (!String.Equals(Path.GetFileName(path), ExeName, StringComparison.OrdinalIgnoreCase))
                    return null;
                string full = Path.GetFullPath(path);
                if (!File.Exists(full)) return null;
                var version = FileVersionInfo.GetVersionInfo(full);
                if (!String.Equals(version.ProductName, "CC Switch", StringComparison.OrdinalIgnoreCase)) return null;
                return full;
            }
            catch { return null; }
        }

        private static string Registered(RegistryHive hive, RegistryView view)
        {
            try
            {
                using (var root = RegistryKey.OpenBaseKey(hive, view))
                {
                    using (var app = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\cc-switch.exe", false))
                    {
                        if (app != null)
                        {
                            string file = InstalledImage(app.GetValue(null) as string);
                            if (file != null) return file;
                        }
                    }
                    using (var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", false))
                    {
                        if (uninstall == null) return null;
                        foreach (string id in uninstall.GetSubKeyNames())
                        {
                            using (var app = uninstall.OpenSubKey(id, false))
                            {
                                if (app == null || !String.Equals(app.GetValue("DisplayName") as string,
                                    "CC Switch", StringComparison.OrdinalIgnoreCase)) continue;
                                string location = app.GetValue("InstallLocation") as string;
                                if (!String.IsNullOrEmpty(location))
                                {
                                    string exe = InstalledImage(Path.Combine(location.Trim('"'), ExeName));
                                    if (exe != null) return exe;
                                }
                                string icon = app.GetValue("DisplayIcon") as string;
                                if (String.IsNullOrEmpty(icon)) continue;
                                int comma = icon.LastIndexOf(',');
                                string file = InstalledImage(comma < 0 ? icon : icon.Substring(0, comma));
                                if (file != null) return file;
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static string RunningImage()
        {
            try
            {
                Process[] processes = Process.GetProcessesByName("cc-switch");
                try
                {
                    foreach (var p in processes)
                    {
                        try
                        {
                            string exe = InstalledImage(p.MainModule.FileName);
                            if (exe != null) return exe;
                        }
                        catch { }
                    }
                }
                finally { foreach (Process p in processes) p.Dispose(); }
            }
            catch { }
            return null;
        }

        internal static string FindExe()
        {
            string running = RunningImage();
            if (running != null) return running;
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    string file = Registered(hive, view);
                    if (file != null) return file;
                }
            foreach (var dir in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles,
                                        Environment.SpecialFolder.ProgramFilesX86 })
            {
                string root = Environment.GetFolderPath(dir);
                if (String.IsNullOrWhiteSpace(root)) continue;
                foreach (var folder in new[] { "CC Switch", "CCSwitch", "cc-switch", @"Programs\CC Switch", @"Programs\cc-switch" })
                {
                    string candidate = InstalledImage(Path.Combine(root, folder, ExeName));
                    if (candidate != null) return candidate;
                }
            }
            return null;
        }

        private static Dictionary<string, object> Json(string text)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024, RecursionLimit = 64 };
            var value = serializer.DeserializeObject(text) as Dictionary<string, object>;
            if (value == null) throw new InvalidDataException();
            return value;
        }

        private static Dictionary<string, object> ReadJson(string file)
        {
            var info = new FileInfo(file);
            if (info.Length > 4 * 1024 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();
            return Json(File.ReadAllText(file, Utf8));
        }

        private static bool Flag(Dictionary<string, object> doc, string field)
        {
            object value;
            if (!doc.TryGetValue(field, out value)) return false;
            if (!(value is bool)) throw new InvalidDataException();
            return (bool)value;
        }

        internal static CcState Read(string ccFolder)
        {
            return Inspect(ccFolder, Probe, FindExe);
        }

        internal static CcState Inspect(string folder, Func<int, bool> probe, Func<string> find)
        {
            var state = new CcState();
            try
            {
                string dbFile = Path.Combine(folder, "cc-switch.db");
                string liveFile = Path.Combine(folder, "live-state.json");
                string settingsFile = Path.Combine(folder, "settings.json");
                state.Installed = File.Exists(dbFile) || find() != null;
                if (!state.Installed) state.Issue = "请先安装并打开 CC Switch。";
                else if (!File.Exists(liveFile) || !File.Exists(settingsFile) || !File.Exists(dbFile))
                    state.Issue = "请在 CC Switch 中设置 Codex 的第三方供应商。";
                if (state.Issue != null) return state;
                var live = ReadJson(liveFile);
                if (!Object.Equals(live["version"], 1)) throw new InvalidDataException();
                var apps = (Dictionary<string, object>)live["apps"];
                if (!apps.ContainsKey("codex"))
                {
                    state.Issue = "请在 CC Switch 中添加 Codex 供应商。";
                    return state;
                }
                var codex = (Dictionary<string, object>)apps["codex"];
                var settings = ReadJson(settingsFile);
                state.KeepLogin = Flag(settings, "preserveCodexOfficialAuthOnSwitch");
                state.Paused = Flag(settings, "codexProxyWithoutOfficialLogin");
                state.Unified = Flag(settings, "unifyCodexSessionHistory");
                object value;
                state.Attached = codex.TryGetValue("mode", out value) && Object.Equals(value, "proxy") && Flag(codex, "attached");
                state.Pending = codex.TryGetValue("pending", out value) && value != null;
                state.Stack = codex.TryGetValue("stack", out value) && Flag((Dictionary<string, object>)value, "enabled");
                string route = codex.TryGetValue("proxy_route", out value) ? value as string : null;
                if (route != null && (route.Length > 1024 || route.Contains("\0"))) throw new InvalidDataException();
                if (!String.IsNullOrWhiteSpace(route)) state.TargetTag = Tag(route);
                using (var db = new Database(dbFile))
                {
                    // Shared listener settings live in the "claude" row. Failover remains per application.
                    using (var row = db.Select(@"SELECT g.listen_address,g.listen_port,g.enable_logging,c.auto_failover_enabled
                        FROM proxy_config g CROSS JOIN proxy_config c WHERE g.app_type='claude' AND c.app_type='codex'"))
                    {
                        if (!row.Next()) throw new InvalidDataException();
                        state.Port = checked((int)row.Number(1));
                        state.Logging = row.Number(2) != 0;
                        state.Failover = row.Number(3) != 0;
                        if (row.Text(0) != "127.0.0.1" || state.Port < 1024 || state.Port > 65535)
                        {
                            state.Port = 0;
                            state.Issue = "请将 CC Switch 的监听地址设为 127.0.0.1，端口设为 1024 到 65535。";
                            return state;
                        }
                        if (row.Next()) throw new InvalidDataException();
                    }
                    if (state.Failover)
                    {
                        using (var queued = db.Select("SELECT 1 FROM providers WHERE app_type='codex' AND in_failover_queue=1 AND id<>? LIMIT 1"))
                        {
                            queued.Bind(1, route ?? "");
                            state.Failover = queued.Next();
                        }
                    }
                    state.ThirdParty = IsThirdParty(db, route);
                }
                state.Healthy = probe(state.Port);
                if (state.Pending) state.Issue = "CC Switch 正在修改设置，请稍候。";
                else if (!state.Attached) state.Issue = "在 CC Switch 选择 Codex，点击「路由 → 开始路由」。";
                else if (state.Paused) state.Issue = "在 CC Switch 关闭「暂停使用官方登录」。";
                else if (state.Unified) state.Issue = "请在 CC Switch 关闭「统一 Codex 会话历史」。";
                else if (state.Stack) state.Issue = "请在 CC Switch 使用单个第三方路由，退出聚合模式。";
                else if (state.Failover) state.Issue = "请在 CC Switch 关闭 Codex 自动故障转移或移除其他备用目标。";
                else if (!state.ThirdParty) state.Issue = "请选择第三方供应商作为 Codex 路由目标。";
                else if (!state.Healthy) state.Issue = "请打开 CC Switch，确认本地路由服务已启动。";
                // The direct-mode preference does not control a routed native Windows sign-in.
                state.Ready = state.Issue == null;
            }
            catch (InvalidOperationException) { state.Issue = TableError; }
            catch (Exception) { state.Issue = "未能确认 CC Switch 设置，请重新检查路由。"; }
            return state;
        }

        private static bool IsThirdParty(Database db, string route)
        {
            if (String.IsNullOrWhiteSpace(route) || String.Equals(route, "openai", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(route, "codex-official", StringComparison.OrdinalIgnoreCase)) return false;
            // Do not retrieve provider settings, login material, free-form metadata or usage scripts.
            using (var row = db.Select(@"SELECT lower(coalesce(category,'')), lower(coalesce(provider_type,'')),
                lower(coalesce(json_extract(nullif(meta,''),'$.providerType'),'')),
                lower(coalesce(json_extract(nullif(meta,''),'$.authBinding.authProvider'),'')),
                lower(coalesce(json_extract(nullif(meta,''),'$.apiFormat'),''))
                FROM providers WHERE app_type='codex' AND id=?"))
            {
                row.Bind(1, route);
                if (!row.Next()) return false;
                for (int i = 0; i < 4; i++)
                {
                    string field = row.Text(i);
                    if (field.Contains("official") || field.Contains("codex_oauth") || field.Contains("chatgpt")) return false;
                }
                string format = row.Text(4);
                return (format == "openai_responses" || format == "openai_chat" || format == "anthropic" || format == "anthropic_messages")
                       && !row.Next();
            }
        }

        internal static long Mark(string ccFolder)
        {
            try
            {
                using (var db = new Database(Path.Combine(ccFolder, "cc-switch.db")))
                using (var row = db.Select("SELECT coalesce(max(rowid),0) FROM proxy_request_logs"))
                {
                    if (row.Next()) return row.Number(0);
                }
            }
            catch (Exception) { }
            throw new InvalidOperationException("请确认 CC Switch 已开启「记录请求用量」。");
        }

        internal static Evidence Verify(string ccFolder, long rowid, long startMs, string targetTag, string sessionTag, string generation)
        {
            long elapsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - startMs;
            if (rowid < 0 || startMs < 1 || elapsed < 0 || elapsed >= 1800000
                || String.IsNullOrEmpty(generation) || String.IsNullOrEmpty(targetTag))
                throw new InvalidOperationException("请重新开始验证。");
            var report = new Evidence();
            var sessions = new HashSet<string>(StringComparer.Ordinal);
            bool missing = false;
            int count = 0;
            try
            {
                using (var db = new Database(Path.Combine(ccFolder, "cc-switch.db")))
                using (var row = db.Select(@"SELECT provider_id,status_code,session_id,coalesce(input_tokens,0)+coalesce(output_tokens,0)
                    FROM proxy_request_logs WHERE app_type='codex' AND data_source='proxy' AND rowid>? AND created_at>=?
                    ORDER BY rowid LIMIT 1001"))
                {
                    row.Bind(1, rowid);
                    row.Bind(2, startMs / 1000);
                    while (row.Next())
                    {
                        if (++count > 1000) break;
                        if (Tag(row.Text(0)) != targetTag) { report.Other++; continue; }
                        long code = row.Number(1);
                        if (code < 200 || code >= 300) { report.Failed++; continue; }
                        report.Accepted++;
                        report.Tokens = checked(report.Tokens + Math.Max(0L, row.Number(3)));
                        // CC Switch stores "codex_" plus the session ID. The hook tags this same form.
                        string sid = row.Text(2);
                        if (String.IsNullOrWhiteSpace(sid)) missing = true;
                        else sessions.Add(Tag(generation + sid));
                    }
                }
            }
            catch (Exception) { throw new InvalidOperationException("未能核实 CC Switch 的代理记录，请稍后再试。"); }
            if (count > 1000) throw new InvalidOperationException("请求过多，请重新验证一次手机操作。");
            report.Sessions = sessions.Count;
            report.Matched = !String.IsNullOrEmpty(sessionTag) && sessions.Contains(sessionTag);
            report.Corroborated = report.Matched && report.Accepted > 0 && !missing
                               && report.Other == 0 && report.Failed == 0 && report.Sessions == 1;
            if (report.Other > 0) report.Message = "检测到其他路由目标，请检查 CC Switch。";
            else if (report.Failed > 0) report.Message = "有代理请求失败，请查看 CC Switch。";
            else if (report.Accepted < 1) report.Message = "还没有代理成功记录，请等待手机收到回复。";
            else if (missing) report.Message = "代理记录缺少会话信息，无法确认本次操作。";
            else if (report.Sessions > 1) report.Message = "有多个会话在运行，请单独验证一条手机消息。";
            else if (report.Corroborated) report.Message = "本次提交和第三方代理记录的会话一致。";
            else if (String.IsNullOrEmpty(sessionTag)) report.Message = "代理已有记录，请确认已在 Codex 信任本插件。";
            else report.Message = "这条代理记录与本次会话不一致，请重新验证。";
            return report;
        }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref uint size, bool order, uint family, uint kind, uint reserved);

        // MIB_TCPTABLE_OWNER_PID holds a count followed by 24-byte LISTEN entries.
        internal static int ListenerPid(int port)
        {
            uint size = 0;
            if (GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0) != 122) return 0;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (size < 4 || size > 16 * 1024 * 1024) return 0;
                var buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    uint result = GetExtendedTcpTable(buffer, ref size, false, 2, 3, 0);
                    if (result == 122) continue;
                    if (result != 0 || size < 4) return 0;
                    int length = Marshal.ReadInt32(buffer);
                    if (length < 0 || length > (size - 4) / 24) return 0;
                    int pid = 0;
                    for (int i = 0; i < length; i++)
                    {
                        int index = 4 + i * 24;
                        int p = (Marshal.ReadByte(buffer, index+8) << 8) | Marshal.ReadByte(buffer, index+9);
                        if (p != port) continue;
                        int address = Marshal.ReadInt32(buffer, index + 4);
                        if (address == 0) return 0;
                        if (address != 0x0100007f) continue;
                        int owner = Marshal.ReadInt32(buffer, index + 20);
                        if (pid != 0 && pid != owner) return 0;
                        pid = owner;
                    }
                    return pid;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            return 0;
        }

        internal static bool Probe(int port)
        {
            try
            {
                if (port < 1024 || port > 65535) return false;
                int pid = ListenerPid(port);
                if (pid < 1) return false;
                using (var process = Process.GetProcessById(pid))
                {
                    if (InstalledImage(process.MainModule.FileName) == null) return false;
                    string nonce = Guid.NewGuid().ToString("N");
                    var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:"
                        + port.ToString(CultureInfo.InvariantCulture) + "/health");
                    request.Proxy = null;
                    request.AllowAutoRedirect = false;
                    request.KeepAlive = false;
                    request.Timeout = request.ReadWriteTimeout = 1500;
                    request.MaximumResponseHeadersLength = 16;
                    request.Headers[ProbeHeader] = nonce;
                    using (var response = (HttpWebResponse)request.GetResponse())
                    using (var stream = response.GetResponseStream())
                    {
                        if (response.StatusCode != HttpStatusCode.OK || response.Headers[ProbeHeader] != nonce
                            || response.ContentLength > 4096 || stream == null) return false;
                        byte[] buffer = new byte[4097];
                        int length = 0, bytes;
                        while (length < buffer.Length && (bytes = stream.Read(buffer, length, buffer.Length - length)) > 0)
                            length += bytes;
                        return length <= 4096 && Object.Equals(Json(Utf8.GetString(buffer, 0, length))["status"], "healthy")
                            && !process.HasExited && ListenerPid(port) == pid;
                    }
                }
            }
            catch { return false; }
        }

        private sealed class Database : IDisposable
        {
            private IntPtr handle;
            internal Database(string path)
            {
                if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException(TableError);
                try
                {
                    if (Sql.Open(Utf8.GetBytes(Path.GetFullPath(path) + "\0"), out handle, 1, IntPtr.Zero) != 0
                        || Sql.Timeout(handle, 850) != 0 || Sql.ReadOnly(handle, "main") != 1)
                        throw new InvalidOperationException(TableError);
                    using (var cmd = Select("PRAGMA trusted_schema=OFF")) cmd.Next();
                }
                catch { Dispose(); throw; }
            }

            internal Statement Select(string sql) { return new Statement(handle, sql); }
            public void Dispose()
            {
                if (handle != IntPtr.Zero) { Sql.Close(handle); handle = IntPtr.Zero; }
            }
        }

        private sealed class Statement : IDisposable
        {
            private IntPtr handle;
            internal Statement(IntPtr db, string sql)
            {
                if (Sql.Prepare(db, sql, -1, out handle, IntPtr.Zero) != 0)
                {
                    Dispose();
                    throw new InvalidOperationException(TableError);
                }
            }
            internal bool Next()
            {
                int code = Sql.Step(handle);
                if (code == 100) return true;
                if (code == 101) return false;
                throw new InvalidOperationException(TableError);
            }
            internal void Bind(int index, string value)
            {
                if (Sql.BindText(handle, index, value, -1, new IntPtr(-1)) != 0) throw new InvalidOperationException(TableError);
            }
            internal void Bind(int index, long value)
            {
                if (Sql.BindInt(handle, index, value) != 0) throw new InvalidOperationException(TableError);
            }
            internal long Number(int index)
            {
                if (Sql.ColumnType(handle, index) != 1) throw new InvalidOperationException(TableError);
                return Sql.ColumnInt(handle, index);
            }
            internal string Text(int index)
            {
                int kind = Sql.ColumnType(handle, index);
                if (kind == 5) return "";
                if (kind != 3) throw new InvalidOperationException(TableError);
                IntPtr data = Sql.ColumnText(handle, index);
                int size = Sql.ColumnSize(handle, index);
                if (size < 0 || size > 8192 || (size & 1) != 0 || data == IntPtr.Zero)
                    throw new InvalidOperationException(TableError);
                return Marshal.PtrToStringUni(data, size / 2);
            }
            public void Dispose()
            {
                if (handle != IntPtr.Zero) { Sql.Finish(handle); handle = IntPtr.Zero; }
            }
        }

        private static class Sql
        {
            private const string Lib = "winsqlite3.dll";
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_open_v2", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern int Open(byte[] path, out IntPtr db, int flags, IntPtr vfs);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_close", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern int Close(IntPtr db);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_busy_timeout", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern int Timeout(IntPtr db, int ms);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_db_readonly", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern int ReadOnly(IntPtr db, string name);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_prepare_v2", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern int Prepare(IntPtr db, string sql, int len, out IntPtr statement, IntPtr tail);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_step", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern int Step(IntPtr statement);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_finalize", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern int Finish(IntPtr statement);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_bind_text16", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
            internal static extern int BindText(IntPtr statement, int index, string text, int len, IntPtr destructor);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_bind_int64", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern int BindInt(IntPtr statement, int index, long value);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_column_int64", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern long ColumnInt(IntPtr statement, int index);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_column_type", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern int ColumnType(IntPtr statement, int index);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_column_text16", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern IntPtr ColumnText(IntPtr statement, int index);
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [DllImport(Lib, EntryPoint = "sqlite3_column_bytes16", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            internal static extern int ColumnSize(IntPtr statement, int index);
        }
    }
}
