using System;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace RemoteRoute
{
    // Standalone, offline integration probe, never included in the released application.
    // A keyring read is sufficient to prove separation from a file-only test credential.
    // The real Windows keyring is never written. Its secrets backend keeps a per-home
    // encryption passphrase even when the last Codex auth record is removed.
    internal static class KeyringTests
    {
        static readonly Encoding Utf8 = new UTF8Encoding(false);

        static void Ensure(bool valid, string test)
        {
            if (!valid) throw new Exception("Keyring probe: " + test);
        }

        static void WriteSettings(string home, string store, string mode)
        {
            string cfg =
                "cli_auth_credentials_store=\"" + store + "\"\n" +
                "model_provider=\"" + mode + "\"\n" +
                "openai_base_url=\"http://127.0.0.1:1/v1\"\n" +
                "chatgpt_base_url=\"http://127.0.0.1:1/\"\n" +
                "web_search=\"disabled\"\ncheck_for_update_on_startup=false\n" +
                "[model_providers.custom]\nname=\"local\"\nwire_api=\"responses\"\n" +
                "base_url=\"http://127.0.0.1:1/v1\"\n" +
                "experimental_bearer_token=\"PROXY_MANAGED\"\nrequires_openai_auth=false\n" +
                "[analytics]\nenabled=false\n[feedback]\nenabled=false\n" +
                "[skills.bundled]\nenabled=false\n";
            File.WriteAllText(Path.Combine(home, "config.toml"), cfg, Utf8);
        }

        static Process Spawn(Codex codex, string home, string args)
        {
            var options = new ProcessStartInfo
            {
                FileName = codex.Exe,
                WorkingDirectory = home,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Utf8,
                StandardErrorEncoding = Utf8
            };
            Ensure(options.EnvironmentVariables["CODEX_HOME"] == home, "home mismatch");
            Ensure(options.EnvironmentVariables["CODEX_SQLITE_HOME"] == home, "sqlite mismatch");
            return Process.Start(options);
        }

        static Dictionary<string,object> Read(Process p, int id, Stopwatch watch)
        {
            var parser = new JavaScriptSerializer();
            while (watch.ElapsedMilliseconds < 13000)
            {
                var line = p.StandardOutput.ReadLineAsync();
                Ensure(line.Wait(Math.Max(10,13000 - (int)watch.ElapsedMilliseconds)) && line.Result != null,
                    "stdio timeout");
                var item = (Dictionary<string,object>)parser.DeserializeObject(line.Result);
                if (!item.ContainsKey("id")) continue;
                Ensure(!item.ContainsKey("method") && !item.ContainsKey("error"), "unexpected RPC request");
                if (Object.Equals(item["id"], id)) return (Dictionary<string,object>)item["result"];
            }
            throw new Exception("Keyring probe: RPC timeout");
        }

        static string Account(Codex codex, string home)
        {
            using (var proc = Spawn(codex, home, "app-server --stdio"))
            {
                try
                {
                    var errors = proc.StandardError.BaseStream.CopyToAsync(Stream.Null);
                    var watch = Stopwatch.StartNew();
                    var input = new StreamWriter(proc.StandardInput.BaseStream, Utf8) { AutoFlush=true, NewLine="\n" };
                    input.WriteLine("{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"route_local_storage_test\",\"version\":\"1\"},\"capabilities\":{\"experimentalApi\":true,\"explicitGatewayOauth\":true}}}");
                    string loaded = (string)Read(proc, 1, watch)["codexHome"];
                    if (loaded.StartsWith(@"\\?\", StringComparison.Ordinal)) loaded=loaded.Substring(4);
                    Ensure(String.Equals(Path.GetFullPath(loaded), home, StringComparison.OrdinalIgnoreCase),
                        "app-server isolation");
                    input.WriteLine("{\"method\":\"initialized\"}");
                    input.WriteLine("{\"id\":2,\"method\":\"configRequirements/read\"}");
                    Ensure(Read(proc, 2, watch)["requirements"] == null, "machine policy");
                    input.WriteLine("{\"id\":3,\"method\":\"account/read\",\"params\":{\"refreshToken\":false}}");
                    var state = Read(proc, 3, watch);
                    object obj;
                    string result = "none";
                    if (state.TryGetValue("account", out obj) && obj != null)
                    {
                        var account = (Dictionary<string,object>)obj;
                        Ensure(Object.Equals(account["type"],"apiKey"), "unexpected account type");
                        result = "apiKey";
                    }
                    GC.KeepAlive(errors);
                    return result + " requireOpenAI=" + state["requiresOpenaiAuth"];
                }
                finally
                {
                    proc.StandardInput.Close();
                    if (!proc.WaitForExit(2200)) { proc.Kill(); proc.WaitForExit(1000); }
                }
            }
        }

        static bool TestFileCommand(Codex codex, string home, bool create)
        {
            string fileArgs = "-c \"cli_auth_credentials_store=\\\"file\\\"\" ";
            using (var process = Spawn(codex, home, fileArgs + (create ? "login --with-api-key" : "logout")))
            {
                var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                var err = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
                try
                {
                    if (create)
                    {
                        byte[] key = Encoding.ASCII.GetBytes("invalid-local-test-" + Guid.NewGuid().ToString("N") + "\n");
                        process.StandardInput.BaseStream.Write(key, 0, key.Length);
                        process.StandardInput.BaseStream.Flush();
                        Array.Clear(key,0,key.Length);
                    }
                    process.StandardInput.Close();
                    Ensure(process.WaitForExit(14000), "temporary file command timeout");
                    Task.WaitAll(new[] {output,err}, 800);
                    return process.ExitCode == 0;
                }
                finally
                {
                    if (!process.HasExited) { process.Kill(); process.WaitForExit(1000); }
                }
            }
        }

        static void Report(Codex codex, string home, string mode, string provider,
                           bool fileExpected, string expectedCli)
        {
            WriteSettings(home, mode, provider);
            string cli = codex.LoginState();
            string keyring = codex.KeyringState();
            string account = Account(codex, home);
            Ensure(File.Exists(Path.Combine(home, "auth.json")) == fileExpected, "unexpected auth artifact");
            Ensure(cli == expectedCli && keyring == "out", "unexpected CLI classification");
            if (expectedCli == "out") Ensure(account.StartsWith("none "), "empty account");
            Console.WriteLine("store={0} provider={1} authFile={2} CLI={3} keyringOverride={4} app-server={5}",
                              mode, provider, fileExpected, cli, keyring, account);
        }

        public static void Run()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                                      "OpenAI","Codex");
            foreach (string f in new[] {"requirements.toml","managed_config.toml","config.toml","hooks.json"})
                Ensure(!File.Exists(Path.Combine(dir,f)), "managed configuration present");
            string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                                       "kr-test-" + Guid.NewGuid().ToString("N"));
            Ensure(!Directory.Exists(root), "unique test directory");
            string home = Path.Combine(root, "home");
            Directory.CreateDirectory(home);
            var old = new Dictionary<string,string>();
            Action<string,string> env = delegate(string key,string value)
            {
                if (!old.ContainsKey(key)) old[key] = Environment.GetEnvironmentVariable(key);
                Environment.SetEnvironmentVariable(key,value,EnvironmentVariableTarget.Process);
            };
            try
            {
                foreach (string k in new[] { "USERPROFILE","HOME","LOCALAPPDATA","APPDATA","TEMP","TMP",
                                            "XDG_CONFIG_HOME","XDG_CACHE_HOME" })
                {
                    string path = Path.Combine(root,k);
                    Directory.CreateDirectory(path);
                    env(k,path);
                }
                foreach (string k in new[] { "CODEX_API_KEY","OPENAI_API_KEY","OPENAI_BASE_URL",
                                             "CODEX_ACCESS_TOKEN","CODEX_CHATGPT_BASE_URL","CODEX_CONFIG_PROFILE",
                                             "CODEX_APP_TOOLS_PIPE_PATH","CODEX_THREAD_ID","CODEX_SESSION_ID" })
                    env(k,null);
                env("CODEX_HOME",home); env("CODEX_SQLITE_HOME",home);
                foreach (string k in new[] {"HTTP_PROXY","HTTPS_PROXY","ALL_PROXY","WS_PROXY","WSS_PROXY"})
                    env(k, "http://127.0.0.1:1");
                env("NO_PROXY", "127.0.0.1,localhost,::1");
                var cli = new Codex(home, Path.Combine(root,"market"));
                Ensure(File.Exists(cli.Exe), "CLI available");
                Report(cli, home, "keyring", "openai", false, "out");
                Report(cli, home, "keyring", "custom", false, "out");
                WriteSettings(home, "file", "openai");
                Ensure(cli.LoginState() == "out", "temporary filesystem empty");
                try
                {
                    Ensure(TestFileCommand(cli, home, true), "CLI synthetic file save");
                    Report(cli, home, "file", "openai", true, "other");
                    Report(cli, home, "file", "custom", true, "other");
                    Report(cli, home, "keyring", "openai", true, "out");
                    Report(cli, home, "keyring", "custom", true, "out");
                    Report(cli, home, "file", "openai", true, "other");
                }
                finally
                {
                    WriteSettings(home, "file", "openai");
                    if (File.Exists(Path.Combine(home,"auth.json")))
                        Ensure(TestFileCommand(cli,home,false), "temporary file logout");
                }
                Report(cli, home, "file", "openai", false, "out");
                Report(cli, home, "keyring", "custom", false, "out");
                Ensure(!File.Exists(Path.Combine(home, "secrets", "codex_auth.age")), "no secrets writes");
                Console.WriteLine("PASS - isolated file round-trip + keyring read-only, no keyring writes.");
            }
            finally
            {
                foreach (var item in old)
                    Environment.SetEnvironmentVariable(item.Key,item.Value,EnvironmentVariableTarget.Process);
                if (Path.GetFullPath(root).StartsWith(Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory)
                    .TrimEnd('\\') + @"\kr-test-",StringComparison.OrdinalIgnoreCase) && Directory.Exists(root))
                    Directory.Delete(root,true);
            }
        }
    }
}
