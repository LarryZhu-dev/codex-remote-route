namespace RemoteRoute
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Net;
    using System.Net.Sockets;
    using System.Runtime.InteropServices;
    using System.Security.Cryptography;
    using System.Text;
    using System.Web.Script.Serialization;

    internal static class CCSwitchTests
    {
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open16", CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int Open(string path, out IntPtr db);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int Exec(IntPtr db, byte[] sql, IntPtr cb, IntPtr userData, IntPtr error);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        private static extern int Close(IntPtr db);

        private static void Assert(bool okay, string test)
        {
            if (!okay) throw new Exception("CC Switch fixture: " + test);
        }

        private static void ExpectError(Action operation, string test)
        {
            try { operation(); }
            catch (InvalidOperationException e)
            {
                Assert(!e.Message.Contains("SECRET") && !e.Message.Contains("codex_"), test + " no raw data");
                return;
            }
            throw new Exception("CC Switch accepted invalid input: " + test);
        }

        private static void Write(string path, string sql)
        {
            IntPtr db = IntPtr.Zero;
            try
            {
                Assert(Open(path, out db) == 0, "create synthetic database");
                Assert(Exec(db, Encoding.UTF8.GetBytes(sql + "\0"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0, "insert synthetic data");
            }
            finally { if (db != IntPtr.Zero) Close(db); }
        }

        private static void SetState(string dir, string route, bool attach, bool pending, bool stack)
        {
            var value = new {
                version = 1, apps = new { codex = new {
                    mode = "proxy", attached = attach, proxy_route = route,
                    pending = pending ? new object() : null, stack = new { enabled = stack }
                }}
            };
            File.WriteAllText(Path.Combine(dir,"live-state.json"), new JavaScriptSerializer().Serialize(value));
        }

        private static CcState Read(string dir, bool healthy)
        {
            return CCSwitch.Inspect(dir, port => healthy && port == 15721, () => null);
        }

        private static void RunChecks(string dir)
        {
            const string name = "供应商A";
            const string config = "{ \"preserveCodexOfficialAuthOnSwitch\": true }";
            string file = Path.Combine(dir, "cc-switch.db");
            string settings = Path.Combine(dir,"settings.json");
            string live = Path.Combine(dir, "live-state.json");
            Assert(CCSwitch.Tag("abc") == "ba7816bf8f01cfea4141", "digest");
            Assert(!Read(dir, true).Installed && !Read(dir, true).Ready, "not installed");
            ExpectError(() => CCSwitch.Mark(dir), "missing database");
            Assert(!File.Exists(file), "did not create database");
            Write(file, @"
                CREATE TABLE proxy_config(app_type TEXT,listen_address TEXT,listen_port INTEGER,enable_logging INTEGER,auto_failover_enabled INTEGER);
                INSERT INTO proxy_config VALUES ('codex','127.0.0.1',15720,0,1), ('claude','127.0.0.1',15721,1,0);
                CREATE TABLE providers(id TEXT,app_type TEXT,category TEXT,provider_type TEXT,meta TEXT,in_failover_queue INTEGER);
                INSERT INTO providers VALUES
                    ('供应商A','codex',NULL,NULL,'{""apiFormat"":""openai_responses"",""unrelated"":""official""}',0),
                    ('vendor-B','codex',NULL,NULL,'{""apiFormat"":""openai_chat""}',0),
                    ('managed','codex','official',NULL,'{""apiFormat"":""openai_responses""}',0),
                    ('bound','codex',NULL,NULL,'{""apiFormat"":""openai_responses"",""authBinding"":{""authProvider"":""codex_oauth""}}',0);
                CREATE TABLE proxy_request_logs(app_type TEXT,provider_id TEXT,status_code INTEGER,session_id TEXT,input_tokens INTEGER,output_tokens INTEGER,data_source TEXT,created_at INTEGER);
                INSERT INTO proxy_request_logs VALUES ('codex','vendor-B',200,'codex_before',1,1,'proxy',strftime('%s','now'));
            ");
            Assert(!Read(dir, true).Ready, "incomplete configuration");
            SetState(dir, name, true, false, false);
            File.WriteAllText(settings, config);
            CcState active = Read(dir, true);
            Assert(active.Installed && active.Ready && active.TargetTag == CCSwitch.Tag(name) && active.Issue == null, "healthy mixed unicode");
            Assert(active.Port == 15721 && active.Logging && active.KeepLogin, "global listener settings");
            Assert(!Read(dir, false).Ready, "health failure");
            foreach (string route in new[] {"openai", "codex-official", "managed", "bound", "unknown", "x' OR 1=1--", null})
            {
                SetState(dir, route, true, false, false);
                CcState notOk = Read(dir, true);
                Assert(!notOk.Ready && !notOk.ThirdParty, "unknown/official target");
            }
            SetState(dir, "vendor-B", true, false, false);
            Assert(Read(dir,true).Ready && Read(dir,true).TargetTag != active.TargetTag, "switched provider");
            SetState(dir, name, false, false, false);
            Assert(!Read(dir,true).Ready, "not attached");
            SetState(dir, name, true, true, false);
            Assert(!Read(dir,true).Ready && Read(dir,true).Pending, "pending");
            SetState(dir, name, true, false, true);
            Assert(!Read(dir,true).Ready && Read(dir,true).Stack, "stack");
            SetState(dir, name, true, false, false);
            File.WriteAllText(settings, "{\"codexProxyWithoutOfficialLogin\":true}");
            Assert(!Read(dir,true).Ready && Read(dir,true).Paused, "paused");
            File.WriteAllText(settings, "{\"unifyCodexSessionHistory\":true}");
            Assert(!Read(dir,true).Ready && Read(dir,true).Unified, "unified");
            File.WriteAllText(settings, "{}");
            Write(file,"UPDATE proxy_config SET enable_logging=0");
            CcState noPreserve = Read(dir,true);
            Assert(noPreserve.Ready && !noPreserve.Logging && !noPreserve.KeepLogin, "active route does not depend on direct-mode login preference");
            File.WriteAllText(settings, config);
            Assert(Read(dir,true).Ready && Read(dir,true).KeepLogin, "preserved official login ready");
            Write(file,"UPDATE proxy_config SET enable_logging=1; UPDATE providers SET in_failover_queue=1 WHERE id='vendor-B'");
            Assert(!Read(dir,true).Ready && Read(dir,true).Failover, "extra failover");
            Write(file,"UPDATE providers SET in_failover_queue=0; UPDATE proxy_config SET listen_address='0.0.0.0'");
            Assert(!Read(dir,true).Ready && Read(dir,true).Port == 0, "public listener");
            Write(file,"UPDATE proxy_config SET listen_address='127.0.0.1',listen_port=70000");
            Assert(!Read(dir,true).Ready, "invalid port");
            Write(file,"UPDATE proxy_config SET listen_port=15721");
            string generation = "sample-";
            string session = CCSwitch.Tag(generation + "codex_example");
            long start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long baseline = CCSwitch.Mark(dir);
            Assert(baseline == 1, "watermark");
            Write(file, @"INSERT INTO proxy_request_logs VALUES
                ('codex','供应商A',200,'codex_example',2,1,'session_log',strftime('%s','now')),
                ('codex','供应商A',200,'codex_example',2,1,'proxy',1),
                ('claude','vendor-B',200,'codex_example',2,1,'proxy',strftime('%s','now'))");
            Func<Evidence> verification = () => CCSwitch.Verify(dir,baseline,start,active.TargetTag,session,generation);
            Assert(verification().Accepted == 0 && verification().Other == 0, "exclude imported old and non-codex data");
            Write(file, @"INSERT INTO proxy_request_logs VALUES
                ('codex','供应商A',200,'codex_example',7,6,'proxy',strftime('%s','now')),
                ('codex','供应商A',204,'codex_example',2,3,'proxy',strftime('%s','now'))");
            Evidence found = verification();
            Assert(found.Accepted == 2 && found.Corroborated && found.Matched && found.Tokens == 18 && found.Sessions == 1, "positive receipt");
            Assert(!CCSwitch.Verify(dir,baseline,start,active.TargetTag,null,generation).Corroborated, "no receipt");
            Assert(!CCSwitch.Verify(dir,baseline,start,active.TargetTag,session,"changed").Corroborated, "wrong generation");
            ExpectError(()=>CCSwitch.Verify(dir,baseline,start-1800001,active.TargetTag,session,generation), "expired");
            Write(file,"INSERT INTO proxy_request_logs VALUES ('codex','供应商A',200,NULL,2,3,'proxy',strftime('%s','now'))");
            Assert(!verification().Corroborated, "missing session");
            Write(file, @"INSERT INTO proxy_request_logs VALUES
                ('codex','供应商A',200,'codex_another',2,1,'proxy',strftime('%s','now')),
                ('codex','供应商A',429,'codex_example',2,1,'proxy',strftime('%s','now')),
                ('codex','vendor-B',200,'codex_example',2,1,'proxy',strftime('%s','now'))");
            Evidence conflict = verification();
            Assert(conflict.Other == 1 && conflict.Failed == 1 && conflict.Sessions == 2 && !conflict.Corroborated, "multiple targets and requests");
            Write(file,"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<1001) INSERT INTO proxy_request_logs SELECT 'codex','供应商A',200,'codex_example',1,1,'proxy',strftime('%s','now') FROM n;");
            ExpectError(()=>verification(), "large window");
            Write(file,"DROP TABLE proxy_request_logs");
            ExpectError(()=>verification(), "missing table");
            File.WriteAllText(live, "malformed SECRET");
            Assert(!Read(dir,true).Ready && !Read(dir,true).Issue.Contains("SECRET"), "no payload disclosure");
        }

        public static void Run()
        {
            string dir = Path.Combine(Path.GetTempPath(), "路由 Test " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                RunChecks(dir);
                using (var s = new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp))
                {
                    s.Bind(new IPEndPoint(IPAddress.Loopback,0));
                    s.Listen(1);
                    int port = ((IPEndPoint)s.LocalEndPoint).Port;
                    Assert(CCSwitch.ListenerPid(port) == Process.GetCurrentProcess().Id, "listener owner pid");
                    Assert(!CCSwitch.Probe(port), "other process is not CC Switch");
                }
            }
            finally
            {
                foreach (string filename in new[] { "live-state.json", "settings.json", "cc-switch.db",
                    "cc-switch.db-journal", "cc-switch.db-shm", "cc-switch.db-wal" })
                    File.Delete(Path.Combine(dir, filename));
                Directory.Delete(dir, false);
            }
        }
    }
}
