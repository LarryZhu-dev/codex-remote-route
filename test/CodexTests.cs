using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace RemoteRoute
{
    internal static class CodexTests
    {
        static void Ensure(bool valid, string check)
        {
            if (!valid) throw new Exception("Codex test failed: " + check);
        }

        static void ExpectSafeFailure(Action call)
        {
            try { call(); }
            catch (CodexException ex)
            {
                Ensure(ex.Message.Length <= 100 && !ex.Message.Contains("DO_NOT_LEAK"), "safe error");
                return;
            }
            throw new Exception("Expected CodexException");
        }

        static void Write(string file, string contents)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, contents, new UTF8Encoding(false));
        }

        static void BuildMarket(string folder)
        {
            string plugin = Path.Combine(folder, "plugins", "android-remote");
            Write(Path.Combine(folder, ".agents", "plugins", "marketplace.json"),
                "{\"name\":\"codex-remote-windows\",\"plugins\":[{\"name\":\"android-remote\","
              + "\"source\":{\"source\":\"local\",\"path\":\"./plugins/android-remote\"},"
              + "\"category\":\"Developer Tools\",\"policy\":{\"installation\":\"AVAILABLE\","
              + "\"authentication\":\"ON_INSTALL\"}}]}");
            Write(Path.Combine(plugin, "plugin.json"),
                "{\"$schema\":\"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json\","
              + "\"name\":\"android-remote\",\"version\":\"2.0.0\",\"description\":\"Synthetic route\"}");
            Write(Path.Combine(plugin, "skills", "route", "SKILL.md"),
                "---\nname: route\ndescription: Test fixture only.\n---\n\nNo actions.\n");
            string hooks = "[{\"hooks\":[{\"type\":\"command\",\"command\":\"test-only-untrusted\"}]}]";
            Write(Path.Combine(plugin, "hooks", "hooks.json"),
                "{\"hooks\":{\"UserPromptSubmit\":" + hooks + ",\"PreCompact\":" + hooks + "}}");
            Write(Path.Combine(plugin, "hooks", "Guard.exe"), "inert test fixture, never executed");
        }

        static void CheckHookParsing()
        {
            // Pure parser cases. Never change any Codex hook trust decisions.
            string record = "{\"eventName\":\"userPromptSubmit\","
                          + "\"pluginId\":\"android-remote@codex-remote-windows\",\"source\":\"plugin\","
                          + "\"trustStatus\":\"trusted\",\"enabled\":true}";
            Func<string,int> count = rows => Codex.CountTrusted(
                (Dictionary<string,object>)new JavaScriptSerializer().DeserializeObject(
                    "{\"data\":[{\"errors\":[],\"hooks\":[" + rows + "]}]}"));
            Ensure(count("") == 0, "empty hooks");
            Ensure(count(record + "," + record) == 1, "deduplicate");
            Ensure(count(record + "," + record.Replace("userPromptSubmit","preCompact")) == 2, "two kinds");
            Ensure(count(record.Replace("trusted","modified")) == 0, "modified");
            Ensure(count(record.Replace("trusted","untrusted")) == 0, "untrusted");
            Ensure(count(record.Replace("userPromptSubmit","preModelRequest")) == 0, "other event");
            Ensure(count(record.Replace("android-remote","other-plugin")) == 0, "plugin owner");
            Ensure(count(record.Replace("true","false")) == 0, "disabled");
        }

        public static void Run()
        {
            CheckHookParsing();
            string root = Path.Combine(Path.GetTempPath(), "rr-test-" + Guid.NewGuid().ToString("N"));
            string home = Path.Combine(root, "home");
            string market = Path.Combine(root, "插件 测试");
            var previous = new Dictionary<string, string>();
            Action<string, string> set = delegate(string key, string value)
            {
                if (!previous.ContainsKey(key)) previous[key] = Environment.GetEnvironmentVariable(key);
                Environment.SetEnvironmentVariable(key, value, EnvironmentVariableTarget.Process);
            };
            try
            {
                foreach (string key in new[] { "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "XDG_CACHE_HOME" })
                {
                    string path = Path.Combine(root, key);
                    Directory.CreateDirectory(path);
                    set(key, path);
                }
                set("CODEX_HOME",home);
                set("CODEX_SQLITE_HOME",home);
                foreach (string key in new[] { "OPENAI_API_KEY", "OPENAI_BASE_URL", "CODEX_ACCESS_TOKEN",
                                               "CODEX_API_KEY", "CODEX_CONFIG_PROFILE", "CODEX_CHATGPT_BASE_URL" })
                    set(key, null);
                set("GIT_CONFIG_NOSYSTEM","1");
                foreach (string key in new[] { "HTTP_PROXY", "ALL_PROXY", "HTTPS_PROXY", "WSS_PROXY", "WS_PROXY" })
                    set(key, "http://127.0.0.1:1");
                set("NO_PROXY", "127.0.0.1,localhost,::1");
                Write(Path.Combine(home, "config.toml"), "model_provider=\"custom\"\n"
                    + "openai_base_url=\"http://127.0.0.1:1/v1\"\nchatgpt_base_url=\"http://127.0.0.1:1/\"\n"
                    + "cli_auth_credentials_store=\"file\"\ncheck_for_update_on_startup=false\n"
                    + "[model_providers.custom]\nname=\"Test\"\nwire_api=\"responses\"\n"
                    + "base_url=\"http://127.0.0.1:1/v1\"\nrequires_openai_auth=false\n"
                    + "[analytics]\nenabled=false\n[feedback]\nenabled=false\n[skills.bundled]\nenabled=false\n");
                BuildMarket(market);
                var codex = new Codex(home, market);
                string exe = codex.Exe;
                Ensure(File.Exists(exe), "discovery");
                if (exe.IndexOf("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    set("PATH", null);
                    Ensure(codex.Exe == exe, "MSIX, empty PATH");
                    set("PATH", previous["PATH"]);
                }
                Ensure(codex.LoginState() == "out", "signed out");
                ExpectSafeFailure(() => codex.Login(new CancellationToken(true)));
                Ensure(!codex.Installed(), "initial state");
                ExpectSafeFailure(new Codex(home, Path.Combine(root, "DO_NOT_LEAK")).Install);
                codex.Install();
                Ensure(codex.Installed(), "installed");
                Ensure(codex.TrustedHooks() == 0, "hook count before review");
                codex.Install();
                Ensure(codex.Installed(), "idempotent install");
                string config = Path.Combine(home, "config.toml");
                string original = File.ReadAllText(config, Encoding.UTF8);
                string disabled = original.Replace("enabled = true", "enabled = false");
                Ensure(original != disabled, "plugin registration");
                Write(config, disabled);
                Ensure(!codex.Installed(), "plugin marked disabled");
                codex.Install();
                Ensure(codex.Installed(), "re-enable after explicit install");
                var other = new Codex(home, Path.Combine(root,"DO_NOT_LEAK"));
                ExpectSafeFailure(other.Remove);
                Ensure(codex.Installed(), "foreign marketplace untouched");
                Write(Path.Combine(market,"plugins","android-remote","hooks","Guard.exe"), "updated test marker");
                Ensure(!codex.Installed(), "detect changed hook asset");
                ExpectSafeFailure(codex.Install);
                codex.Remove();
                Ensure(!codex.Installed(), "uninstalled");
                codex.Install();
                Ensure(codex.Installed(), "repair by uninstalling and installing");
                codex.Remove();
                codex.Remove();
                Ensure(!File.Exists(Path.Combine(home, "auth.json")), "no credential creation");
            }
            finally
            {
                foreach (var kvp in previous)
                    Environment.SetEnvironmentVariable(kvp.Key,kvp.Value,EnvironmentVariableTarget.Process);
                if (Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\') + @"\rr-test-",
                    StringComparison.OrdinalIgnoreCase) && Directory.Exists(root))
                    Directory.Delete(root, true);
            }
        }
    }
}
