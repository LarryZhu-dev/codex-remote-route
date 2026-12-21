using System;
using System.IO;
using System.Linq;
using System.Text;

namespace RemoteRoute
{
    internal static class RouteConfigTests
    {
        const int Port = 15721;
        const string Base = "http://127.0.0.1:15721/v1";
        const string BuiltIn = "openai_base_url = \"" + Base + "\"\n";
        const string Active = "model_provider = 'custom'\n";
        const string Custom = "[model_providers.custom]\n" +
            "name = 'OpenAI'\nbase_url = \"" + Base + "\"\n" +
            "wire_api = 'responses'\nexperimental_bearer_token = 'PROXY_MANAGED'\n";
        const string Auth = "requires_openai_auth = true\n";
        const string Token = "sensitive-test-token";
        const string Extra = "# 用户注释\n[projects.'D:\\a:b.中文']\ntrust_level='trusted'\n";
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        static void Assert(bool success, string name)
        {
            if (!success) throw new InvalidOperationException("RouteConfig test failed: " + name);
        }

        static void Throws(Action callback, string name)
        {
            try { callback(); }
            catch (RouteException e)
            {
                Assert(!e.Message.Contains(Token), name + " error privacy");
                Assert(e.InnerException == null, name + " error chain");
                return;
            }
            Assert(false, name);
        }

        public static void Run()
        {
            string home = Path.Combine(Path.GetTempPath(), "Route 配置 " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(home);
            string file = Path.Combine(home, "config.toml");
            try
            {
                Assert(RouteConfig.Inspect(home, Port).Issue.Length > 0, "absent config");
                RoundTrip(home, BuiltIn, false, true);
                RoundTrip(home, "\uFEFF" + (BuiltIn + Extra).Replace("\n", "\r\n"), false, true);
                RoundTrip(home, BuiltIn.TrimEnd(), false, true);
                RoundTrip(home, BuiltIn + "\n[model_providers]\n" + Extra, false, true);
                RoundTrip(home, Active + Custom + Auth, true, false);
                RoundTrip(home, Active + Custom, true, false, "single");
                RoundTrip(home, Active + BuiltIn + Custom + "requires_openai_auth=false\n", false, false, "single");
                RoundTrip(home, "\uFEFF" + ("  \"model_provider\"   =   \"custom\"   # keep me\n" +
                    "context = 'custom'\n" + Custom + "requires_openai_auth=false\n" + Extra).
                    Replace("\n", "\r\n"), true, false, "double");
                RoundTrip(home, "  'model_provider'='custom' # comment\n" + BuiltIn + Custom + Extra,
                    false, false, "single");
                RoundTrip(home, Active + Custom + "request_max_retries=3\nstream_max_retries=2\n" +
                    "[model_providers.custom.capabilities]\nremote_compaction='unsupported'\n", true, false, "single");
                RoundTrip(home, "\uFEFF" + (Active + Custom + Auth + Extra).Replace("\n", "\r\n"), true, false);
                RoundTrip(home, BuiltIn + Custom, false, false);
                RoundTrip(home, BuiltIn + Active + Custom + Auth + Extra, false, false);
                RoundTrip(home, BuiltIn + Custom + "requires_openai_auth = false\n", false, false);
                RoundTrip(home, BuiltIn + Active + "[model_providers.custom]\n" +
                    "name='OpenAI'\nwire_api='responses'\nsupports_websockets=false\n" +
                    "base_url='" + Base + "/'\n" + Auth, false, false);
                RoundTrip(home, BuiltIn + Custom + "request_max_retries=1\nstream_max_retries=9\n" +
                    "stream_idle_timeout_ms=30_000\n[model_providers.custom.capabilities]\n" +
                    "remote_compaction = 'unsupported'\n" + Extra, false, false);
                RoundTrip(home, BuiltIn + Custom + Extra + "[projects]\n", false, false);
                RoundTrip(home, BuiltIn + "model_providers={custom={name='OpenAI',base_url='" + Base +
                    "',experimental_bearer_token='PROXY_MANAGED'}}\n", false, false);
                RoundTrip(home, BuiltIn +
                    "model_providers . custom . name = 'custom'\n" +
                    "\"model_providers\".custom.\"base_\\u0075rl\"='" + Base + "'\n" +
                    "'model_providers'.'custom'.experimental_bearer_token='PROXY_MANAGED'\n", false, false);
                RoundTrip(home, BuiltIn + "# openai_base_url = 'x'\n" +
                    "display = \"\"\"\n[model_providers.fake]\n" +
                    "chatgpt_base_url = 'x'\n\"\"\"\n" +
                    "instructions='''openai_base_url = \"x\"\n[profiles.untrusted]\n'''\n" +
                    "notify=[\n  'C:\\folder\\#[]', # escaped punctuation\n  'done',\n]\n" +
                    "nums=[1_000, +0.5E-2, 0x1a, 0b100, 0o271, -inf, nan, -33, 2e4]\n" +
                    "date = 2018-03-15 06:22:35.101+08:00\n" +
                    "times = [2026-12-18, 10:30:30.009, 2017-01-15T01:02:03Z]\n" +
                    "folded=\"\"\"a\\\n   b\"\"\"\n" +
                    "outside = {labels=['A', 'B'], dim = {wide = true}, nested.thing = '\\'}\n" +
                    "unicode = \"\\u4E2D\\U0001F680\"\n" +
                    "[[hooks.UserPromptSubmit]]\n[[hooks.UserPromptSubmit.hooks]]\n" +
                    "type='command'\ncommand='example'\n[[hooks.UserPromptSubmit.hooks]]\n" +
                    "type='command'\ncommand='another'\n[[hooks.UserPromptSubmit]]\n" +
                    "[[hooks.UserPromptSubmit.hooks]]\ncommand='last'\n" + Extra, false, true);
                RoundTrip(home, BuiltIn + "[mcp_servers.'test']\ncommand='app'\nargs=[]\n" +
                    "[mcp_servers.'test'.env]\nMY_TOKEN='" + Token + "'\n" +
                    "[plugins.\"addon@local\"]\nenabled=true\n" + Extra, false, true);

                string[] conflicts =
                {
                    "", "model_provider='openai'\n",
                    Active + BuiltIn, "model_provider='other'\n" + BuiltIn + Custom,
                    Active + Custom.Replace("PROXY_MANAGED", Token),
                    Active + Custom.Replace(Base, "https://example.invalid/"),
                    Active + Custom.Replace("experimental_bearer_token = 'PROXY_MANAGED'", ""),
                    "model_provider=\"\\u0063ustom\"\n" + Custom,
                    "model_provider='''custom'''\n" + Custom,
                    "cli_auth_credentials_store='" + Token + "'\n" + BuiltIn,
                    "model_provider=true\n" + BuiltIn, "forced_login_method='api'\n" + BuiltIn,
                    "guardian_model_provider='another'\n" + BuiltIn,
                    "chatgpt_base_url = 'https://example.invalid/" + Token + "'\n" + BuiltIn,
                    "openai_base_url='https://example.invalid/" + Token + "'\n" + Custom,
                    "openai_base_url='http://localhost:15721/v1'\n" + Custom,
                    BuiltIn + Custom.Replace(Base, Base + "?key=" + Token),
                    BuiltIn + Custom.Replace(Base, "http://127.0.0.1:13333/v1"),
                    BuiltIn + Custom.Replace("responses", "chat"),
                    BuiltIn + Custom.Replace("PROXY_MANAGED", Token),
                    BuiltIn + Custom + "env_key='" + Token + "'\n",
                    BuiltIn + Custom + "env_http_headers={X='test'}\n",
                    BuiltIn + Custom + "[model_providers.custom.auth]\ncommand='other'\n",
                    BuiltIn + Custom + "[model_providers.another]\nname='other'\n",
                    BuiltIn + Custom + "requires_openai_auth = 1\n",
                    BuiltIn + Custom + "request_max_retries = -3\n",
                    BuiltIn + Custom + "stream_max_retries = 1.5\n",
                    BuiltIn + Custom + "supports_websockets = 'yes'\n",
                    BuiltIn + "model_providers = {}\n",
                    BuiltIn + "[model_providers.custom]\nbase_url='" + Base + "'\n",
                    BuiltIn + "profile='other'\n",
                    BuiltIn + "[profiles.'another']\nmodel='x'\n",
                    BuiltIn + "[desktop]\nrunCodexInWindowsSubsystemForLinux=true\n",
                    BuiltIn + "features = { hooks = false }\n",
                    BuiltIn + "['features']\n\"h\\u006foks\"=false\n",
                    BuiltIn + "model_providers='unexpected'\n",
                    BuiltIn + "[[model_providers.custom]]\nname='x'\n",
                    BuiltIn + "unrelated = '''unfinished",
                    BuiltIn + "x = \"\\q\"\n",
                    BuiltIn + "x = \"\\uD800\"\n",
                    BuiltIn + "x = \"\\U00110000\"\n",
                    BuiltIn + "x = 2025-02-29\n",
                    BuiltIn + "x = 23:77:04\n",
                    BuiltIn + "x = +09.8\n",
                    BuiltIn + "x = 1__2\n",
                    BuiltIn + "x = 0xFFFFFFFFFFFFFFFF\n",
                    BuiltIn + "x = { y = true, y = false }\n",
                    BuiltIn + "x = [ 1 2 ]\n",
                    BuiltIn + "x = [ 1,, 2 ]\n",
                    BuiltIn + "x = [ 1  # unfinished\n",
                    BuiltIn + "x = 1\n[x]\n",
                    BuiltIn + "[x]\n[x]\n",
                    BuiltIn + "x = { y = true }\nx.z = 1\n",
                    BuiltIn + "x.y = 2\n[x]\n",
                    BuiltIn + "\"openai_base_\\u0075rl\" = '" + Base + "'\n",
                    BuiltIn + "x = [ true ] followed by invalid text\n",
                    BuiltIn + "x = \"" + (char)0 + "\"",
                    BuiltIn + "x = " + new string('[', 300) + new string(']', 300)
                };
                foreach (string conflict in conflicts) Reject(home, conflict);

                File.WriteAllBytes(file, new byte[] { 0xFF, 0xD8, 0x00, 0xEF });
                Assert(RouteConfig.Inspect(home, Port).Issue.Length != 0, "invalid utf8");

                File.WriteAllBytes(file, Utf8.GetBytes(BuiltIn));
                foreach (int port in new[] { -123, 0, 80, 65536, Int32.MaxValue })
                    Assert(RouteConfig.Inspect(home, port).Issue.Length != 0, "invalid port");

                // A plan is valid only for the exact source bytes it inspected.
                var plan = RouteConfig.Inspect(home, Port);
                File.AppendAllText(file, "# another edit\n", Utf8);
                byte[] external = File.ReadAllBytes(file);
                Throws(delegate { RouteConfig.Apply(home, Port, plan); }, "stale inspection");
                Assert(external.SequenceEqual(File.ReadAllBytes(file)), "other application changed file");
                plan = RouteConfig.Inspect(home, Port);
                plan.Suffix = "\nfoo = true\n";
                Throws(delegate { RouteConfig.Apply(home, Port, plan); }, "tampered patch");
                Throws(delegate { RouteConfig.Undo(home, Port, "", "# another edit\n", false); }, "tampered undo");
                Assert(external.SequenceEqual(File.ReadAllBytes(file)), "tampered state cannot remove text");

                plan = RouteConfig.Inspect(home, Port);
                RouteConfig.Apply(home, Port, plan);
                string replacement = File.ReadAllText(file, Utf8).Replace("15721", "15722");
                File.WriteAllText(file, replacement, Utf8);
                Throws(delegate { RouteConfig.Undo(home, Port, plan.Prefix, plan.Suffix, plan.HadTable); }, "changed generated settings");
                Assert(File.ReadAllText(file, Utf8) == replacement, "changed settings preserved");

                string unsafeText = BuiltIn + plan.Suffix + "unrelated = true\n";
                File.WriteAllText(file, unsafeText, Utf8);
                Throws(delegate { RouteConfig.Undo(home, Port, plan.Prefix, plan.Suffix, plan.HadTable); }, "undo must not change table scope");
                Assert(File.ReadAllText(file, Utf8) == unsafeText, "nested changes preserved");

                string fake = BuiltIn + "notes = '''" + plan.Suffix + "'''\n";
                File.WriteAllText(file, fake, Utf8);
                Throws(delegate { RouteConfig.Undo(home, Port, plan.Prefix, plan.Suffix, plan.HadTable); }, "matching string is not a table");
                Assert(File.ReadAllText(file, Utf8) == fake, "quoted table preserved");

                string clean = Active + Custom + Auth;
                File.WriteAllText(file, clean, Utf8);
                plan = RouteConfig.Inspect(home, Port);
                RouteConfig.Apply(home, Port, plan);
                File.AppendAllText(file, Extra, Utf8);
                RouteConfig.Undo(home, Port, plan.Prefix, plan.Suffix, plan.HadTable);
                Assert(File.ReadAllText(file, Utf8) == clean + Extra, "unrelated new edits retained");

                CheckLogin(home);
                Assert(Directory.GetFiles(home).Length == 1, "temporary file cleanup");
            }
            finally
            {
                File.Delete(file);
                Directory.Delete(home);
            }
        }

        static void RoundTrip(string home, string text, bool prefix, bool suffix, string providerEdit = "")
        {
            string file = Path.Combine(home, "config.toml");
            byte[] initial = Utf8.GetBytes(text);
            File.WriteAllBytes(file, initial);
            RoutePlan plan = RouteConfig.Inspect(home, Port);
            Assert(plan.Issue.Length == 0, "valid config (" + text.Length + ") " + plan.Issue);
            Assert(plan.NeedsChanges == (prefix || suffix || providerEdit != ""), "planned change");
            Assert(plan.ProviderEdit == providerEdit, "quoted provider edit");
            Assert(plan.EffectiveProvider == (providerEdit != "" ? "openai" : plan.Provider), "resulting provider");
            Assert((plan.Prefix.Length != 0) == prefix && (plan.Suffix.Length != 0) == suffix, "addition kind");
            Assert(!plan.Prefix.Contains(Token) && !plan.Suffix.Contains(Token), "recovery privacy");
            RouteConfig.Apply(home, Port, plan);
            RoutePlan complete = RouteConfig.Inspect(home, Port);
            Assert(complete.Issue == "" && !complete.NeedsChanges && complete.Provider == plan.EffectiveProvider, "resolved route");
            byte[] applied = File.ReadAllBytes(file);
            RouteConfig.Apply(home, Port, complete);
            Assert(applied.SequenceEqual(File.ReadAllBytes(file)), "no-op apply");
            RouteConfig.Undo(home, Port, plan.Prefix, plan.Suffix, plan.HadTable, plan.ProviderEdit);
            Assert(initial.SequenceEqual(File.ReadAllBytes(file)), "lossless undo");
        }

        static void CheckLogin(string home)
        {
            string file = Path.Combine(home, "config.toml");
            string path = Path.Combine(home, "auth.json");
            string local = BuiltIn + Custom + Extra;
            const string field = "cli_auth_credentials_store";
            foreach (var input in new[] {
                new [] {local, "add-lf"},
                new [] {"\uFEFF" + local.Replace("\n", "\r\n"), "add-crlf"},
                new [] {field + " = 'file'  # keep\n" + local, "single"},
                new [] {"\"" + field + "\" = \"file\" # \"file\"\n" + local, "double"},
                new [] {field + "='keyring'\n" + local, ""},
                new [] {field + "=\"keyring\"\n" + local, ""},
            })
            {
                byte[] initial = Utf8.GetBytes(input[0]);
                File.WriteAllBytes(file, initial);
                var plan = RouteConfig.InspectLogin(home, Port);
                Assert(plan.Issue == "" && plan.Change == input[1], "login plan " + input[1]);
                Assert(plan.NeedsChanges == (input[1] != ""), "login changes");
                Assert(RouteConfig.Inspect(home, Port).CredentialStore == (plan.NeedsChanges ? "file" : "keyring"),
                    "credential store");
                RouteConfig.ApplyLogin(home, Port, plan);
                var status = RouteConfig.InspectLogin(home, Port);
                Assert(status.Issue == "" && status.CredentialStore == "keyring" && !status.NeedsChanges,
                    "keyring enabled");
                RouteConfig.ApplyLogin(home, Port, status);
                RouteConfig.UndoLogin(home, Port, plan.Change);
                Assert(File.ReadAllBytes(file).SequenceEqual(initial), "login restored");
            }
            foreach (string input in new[] {
                BuiltIn, Custom, Active + Custom, Active + BuiltIn + Custom,
                field + "='auto'\n" + local, field + "='ephemeral'\n" + local,
                field + "=\"f\\u0069le\"\n" + local, field + "='''file'''\n" + local,
                local.Replace("PROXY_MANAGED", Token), local.Replace(Base, "https://example.invalid/" + Token)
            })
            {
                byte[] initial = Utf8.GetBytes(input);
                File.WriteAllBytes(file, initial);
                var plan = RouteConfig.InspectLogin(home, Port);
                Assert(plan.Issue != "" && !plan.Issue.Contains(Token) && !plan.NeedsChanges, "login rejected");
                Throws(delegate { RouteConfig.ApplyLogin(home, Port, plan); }, "login conflicts");
                Assert(File.ReadAllBytes(file).SequenceEqual(initial), "no change on conflict");
            }

            File.WriteAllText(file, local, Utf8);
            var pending = RouteConfig.InspectLogin(home, Port);
            File.AppendAllText(file, "# changed\n", Utf8);
            Throws(delegate { RouteConfig.ApplyLogin(home, Port, pending); }, "stale login plan");
            pending = RouteConfig.InspectLogin(home, Port);
            try
            {
                File.WriteAllText(path, Token, Utf8);
                Assert(RouteConfig.InspectLogin(home, Port).Issue != "", "existing identity");
                Throws(delegate { RouteConfig.ApplyLogin(home, Port, pending); }, "new credentials");
                Assert(File.ReadAllText(path, Utf8) == Token, "auth file unchanged");
                File.Delete(path);
                RouteConfig.ApplyLogin(home, Port, pending);
                File.WriteAllText(path, Token, Utf8);
                Throws(delegate { RouteConfig.UndoLogin(home, Port, pending.Change); }, "undo while signed in");
                Assert(File.ReadAllText(path, Utf8) == Token, "auth file untouched");
            }
            finally { File.Delete(path); }
            Throws(delegate { RouteConfig.UndoLogin(home, Port, "failed"); }, "bad login rollback enum");
            RouteConfig.UndoLogin(home, Port, pending.Change);
            Assert(File.ReadAllText(file, Utf8) == local + "# changed\n", "login safe rollback");

            string from = "\uFEFF" + (Active + "notes = 'custom'\n" + Custom + Extra).Replace("\n", "\r\n");
            File.WriteAllBytes(file, Utf8.GetBytes(from));
            var route = RouteConfig.Inspect(home, Port);
            RouteConfig.Apply(home, Port, route);
            var login = RouteConfig.InspectLogin(home, Port);
            RouteConfig.ApplyLogin(home, Port, login);
            File.AppendAllText(file, "# retained\r\n", Utf8);
            string edited = Utf8.GetString(File.ReadAllBytes(file));
            Assert(edited.Contains("model_provider = 'openai'") && edited.Contains("notes = 'custom'"),
                "only selected provider changed");
            Throws(delegate { RouteConfig.Undo(home, Port, route.Prefix, route.Suffix, route.HadTable, "double"); },
                "quoted provider spelling mismatch");
            RouteConfig.UndoLogin(home, Port, login.Change);
            RouteConfig.Undo(home, Port, route.Prefix, route.Suffix, route.HadTable, route.ProviderEdit);
            Assert(Utf8.GetString(File.ReadAllBytes(file)) == from + "# retained\r\n", "full rollback");

            File.WriteAllText(file, Active + Custom, Utf8);
            route = RouteConfig.Inspect(home, Port);
            route.ProviderEdit = "unsupported";
            Throws(delegate { RouteConfig.Apply(home, Port, route); }, "provider edit tampered");
            route = RouteConfig.Inspect(home, Port);
            RouteConfig.Apply(home, Port, route);
            string changed = File.ReadAllText(file, Utf8).Replace("PROXY_MANAGED", Token);
            File.WriteAllText(file, changed, Utf8);
            Throws(delegate { RouteConfig.Undo(home, Port, route.Prefix, route.Suffix, route.HadTable, route.ProviderEdit); },
                "current provider changed behind our back");
            Assert(File.ReadAllText(file, Utf8) == changed, "existing independent credentials preserved");
        }

        static void Reject(string home, string text)
        {
            string file = Path.Combine(home, "config.toml");
            byte[] before = Utf8.GetBytes(text);
            File.WriteAllBytes(file, before);
            RoutePlan plan = RouteConfig.Inspect(home, Port);
            Assert(!String.IsNullOrWhiteSpace(plan.Issue), "expected conflict (" + text.Length + ")");
            Assert(!plan.Issue.Contains(Token) && plan.Prefix.Length == 0 && plan.Suffix.Length == 0, "redaction");
            Throws(delegate { RouteConfig.Apply(home, Port, plan); }, "unsafe request");
            Assert(before.SequenceEqual(File.ReadAllBytes(file)), "refusal did not edit config");
        }
    }
}
